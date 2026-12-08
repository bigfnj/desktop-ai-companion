using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace DesktopAICompanion
{
    /// <summary>
    /// Runtime facade over the versioned settings store. Values are held in one normalized snapshot;
    /// every durable update replaces the JSON file atomically.
    /// </summary>
    public class LocalData
    {
        private readonly object _sync = new object();
        private readonly AppSettingsStore _store;
        private AppSettingsDocument _settings;
        private int _startupNoticeGeneration;

        public string SettingsWarning { get; private set; }
        /// <summary>The store's notice that an unreadable settings.json was replaced and where it was kept
        /// (AppSettingsStore.LastRecoveryNotice); null on an ordinary load.</summary>
        public string SettingsRecoveryNotice { get; private set; }

        /// <summary>
        /// Why this instance's last durable write refused, naming the file, when settings.json could not be read
        /// (AppSettingsStore.LastSaveRefusal, N-settings-unreadable-refusal-01); null after a write that succeeded or refused
        /// for another reason. Set under the same lock as the write, so a caller that reads it right after a setter answered
        /// false on its own thread reads that setter's reason. Each user-visible caller shows it through
        /// <see cref="DescribeSaveFailure"/>.
        /// </summary>
        public string LastSaveRefusal { get { return t_lastSaveRefusal; } }

        /// <summary>How many durable writes have been asked of the store on this thread. A caller that cannot tell whether
        /// a false came from this store (the settings window's Apply, which also applies module panes) compares it before
        /// and after.</summary>
        public int SaveAttempts { get { return t_saveAttempts; } }

        // Per thread, not per process (N-settings-unreadable-refusal-01, review finding 6): an operation runs on one thread,
        // so the count it compares and the refusal it then reads are its own writes'. A background writer, such as the
        // catalog check's SetPetUpdateResult, moves only its own thread's.
        [ThreadStatic] private static int t_saveAttempts;
        [ThreadStatic] private static string t_lastSaveRefusal;

        /// <summary><paramref name="message"/>, followed by <see cref="LastSaveRefusal"/> when there is one.</summary>
        public string DescribeSaveFailure(string message)
        {
            string refusal = LastSaveRefusal;
            return string.IsNullOrEmpty(refusal) ? message : message + " " + refusal;
        }

        /// <summary><paramref name="message"/>, followed by the refusal only when this thread asked the store for a write
        /// since <paramref name="attemptsBefore"/>: the shared formatter for a failure line, so an older refusal is never
        /// borrowed.</summary>
        public string DescribeSaveFailureSince(string message, int attemptsBefore)
        {
            return SaveAttempts != attemptsBefore ? DescribeSaveFailure(message) : message;
        }

        // Every durable write goes through here, so LastSaveRefusal always describes this thread's latest one.
        private bool SaveToStore(AppSettingsDocument settings, SettingsWriteIntent writes)
        {
            t_saveAttempts++;
            bool saved = _store.Save(settings, writes);
            t_lastSaveRefusal = saved ? null : _store.LastSaveRefusal;
            return saved;
        }

        public LocalData()
            : this(new AppSettingsStore(AppPaths.SettingsFile, BuildLegacyCandidates()))
        {
        }

        internal LocalData(AppSettingsStore store)
        {
            _store = store ?? throw new ArgumentNullException("store");
            LoadSettings();
        }

        public void LoadSettings()
        {
            lock (_sync)
            {
                _startupNoticeGeneration++;
                _settings = _store.Load() ?? AppSettingsDocument.CreateDefault();
                SettingsWarning = _store.LastLoadWarning;
                SettingsRecoveryNotice = _store.LastRecoveryNotice;
                MigrateRandomDropIfAbsent();
                _settings.Normalize();
            }
        }

        public bool SetVolume(double volume)
        {
            volume = NormalizeVolume(volume);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.Volume)),
                delegate { return Math.Abs(_settings.Volume - volume) > 0.000001; },
                delegate { _settings.Volume = volume; });
        }

        public float GetVolume()
        {
            lock (_sync)
                return (float)NormalizeVolume(_settings.Volume);
        }

        public bool SetScale(int level)
        {
            level = ScalePolicy.ClampLevel(level);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.ScaleLevel)),
                delegate { return _settings.ScaleLevel != level; },
                delegate { _settings.ScaleLevel = level; });
        }


        /// <summary>The effective rendering/movement factor: 1x, 2x, or 4x.</summary>
        public bool GetMultiscreen()
        {
            lock (_sync) return _settings.MultiScreen;
        }

        public bool SetMultiscreen(bool multi)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.MultiScreen)),
                delegate { return _settings.MultiScreen != multi; },
                delegate { _settings.MultiScreen = multi; });
        }

        public bool GetWindowForeground()
        {
            lock (_sync) return _settings.WindowForeground;
        }

        public bool SetWindowForeground(bool foreground)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.WindowForeground)),
                delegate { return _settings.WindowForeground != foreground; },
                delegate { _settings.WindowForeground = foreground; });
        }

        public bool SetStealTaskbarFocus(bool steal)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.StealTaskbarFocus)),
                delegate { return _settings.StealTaskbarFocus != steal; },
                delegate { _settings.StealTaskbarFocus = steal; });
        }

        public bool GetStealTaskbarFocus()
        {
            lock (_sync) return _settings.StealTaskbarFocus;
        }

        public int GetAutoStartPets()
        {
            lock (_sync)
                return Math.Max(
                    1,
                    Math.Min(AppSettingsDocument.MaximumAutoStartPets, _settings.AutoStartPets));
        }

        public bool SetAutoStartPets(int autostart)
        {
            autostart = Math.Max(
                1,
                Math.Min(AppSettingsDocument.MaximumAutoStartPets, autostart));
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.AutoStartPets)),
                delegate { return _settings.AutoStartPets != autostart; },
                delegate { _settings.AutoStartPets = autostart; });
        }

        // The on-screen pet mix (which pet types, and how many of each, to restore next launch).
        // Returns a deep copy so callers can't mutate the stored snapshot.
        internal System.Collections.Generic.List<CompanionCountEntry> GetPetMix()
        {
            lock (_sync)
                return AppSettingsDocument.ClonePetMix(_settings.Pets)
                    ?? new System.Collections.Generic.List<CompanionCountEntry>();
        }

        // Lifecycle notifications describe this instance's screen. An unchanged observation has no claim
        // on an id another instance removed. A changed observation contributes only its per-id delta.
        internal bool PersistObservedPetMix(List<CompanionCountEntry> pets)
        {
            var value = AppSettingsDocument.ClonePetMix(pets) ?? new List<CompanionCountEntry>();
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.Pets)),
                delegate { return !AppSettingsDocument.PetMixEquals(_settings.Pets, value); },
                delegate { _settings.Pets = value; }, reapplyUnchanged: false);
        }

        /// <summary>
        /// The monitor a pet TYPE is pinned to, or -1 for unpinned (the default).
        ///
        /// Validated against the CURRENT screen list on every read, never on write: monitors get unplugged,
        /// and a pin to a display that no longer exists must read as "unpinned" so the pet still appears.
        /// Storing the stale value is deliberate -- plug the screen back in and the pin returns.
        /// </summary>
        public int GetPetMonitor(string id, int screenCount)
        {
            if (string.IsNullOrEmpty(id) || screenCount <= 0) return -1;
            lock (_sync)
            {
                if (_settings.PetMonitors == null) return -1;
                foreach (CompanionMonitorEntry entry in _settings.PetMonitors)
                {
                    if (entry == null || !string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
                    return entry.Display >= 0 && entry.Display < screenCount ? entry.Display : -1;
                }
                return -1;
            }
        }

        /// <summary>Pin a pet type to a monitor, or pass a negative display to unpin it.</summary>
        public bool SetPetMonitor(string id, int display)
        {
            string key = (id ?? "").Trim();
            if (key.Length == 0 || key.Length > AppSettingsDocument.MaximumPetIdLength) return false;
            return Update(writes => writes.AddKey(nameof(AppSettingsDocument.PetMonitors), key.ToUpperInvariant()),
                delegate
                {
                    int current = -1;
                    if (_settings.PetMonitors != null)
                        foreach (CompanionMonitorEntry e in _settings.PetMonitors)
                            if (e != null && string.Equals(e.Id, key, StringComparison.OrdinalIgnoreCase)) { current = e.Display; break; }
                    return current != display;
                },
                delegate
                {
                    if (_settings.PetMonitors == null) _settings.PetMonitors = new List<CompanionMonitorEntry>();
                    _settings.PetMonitors.RemoveAll(delegate(CompanionMonitorEntry e)
                        { return e == null || string.Equals(e.Id, key, StringComparison.OrdinalIgnoreCase); });
                    if (display >= 0) _settings.PetMonitors.Add(new CompanionMonitorEntry { Id = key, Display = display });
                });
        }

        /// <summary>
        /// The user's choice for one per-type switch of a tick companion (Breeding, Transients, Transformation,
        /// WindowActions, or "toggle:&lt;id&gt;" for a header toggle), or null while the type follows the switch's
        /// default. Read on every decision the companion makes, so a change applies to live companions without a
        /// restart (Shimeji.TickTypeSwitches decides the default).
        /// </summary>
        public bool? GetCompanionSwitch(string id, string key)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(key)) return null;
            lock (_sync) return FindCompanionSwitchNoLock(id, key);
        }

        private bool? FindCompanionSwitchNoLock(string id, string key)
        {
            if (_settings.CompanionSwitches == null) return null;
            foreach (CompanionSwitchEntry e in _settings.CompanionSwitches)
                if (e != null && string.Equals(e.Key, key, StringComparison.Ordinal) &&
                    string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))
                    return e.On;
            return null;
        }

        /// <summary>Record the user's choice for one switch of a companion type; null forgets it, so the default
        /// applies again. False when the id or key is unusable or the durable write failed.</summary>
        public bool SetCompanionSwitch(string id, string key, bool? on)
        {
            string typeId = (id ?? "").Trim();
            if (typeId.Length == 0 || typeId.Length > AppSettingsDocument.MaximumPetIdLength) return false;
            if (!AppSettingsDocument.IsAcceptableSwitchKey(key)) return false;
            return Update(writes => writes.AddKey(nameof(AppSettingsDocument.CompanionSwitches), typeId.ToUpperInvariant() + "\n" + key),
                delegate { return FindCompanionSwitchNoLock(typeId, key) != on; },
                delegate
                {
                    if (_settings.CompanionSwitches == null) _settings.CompanionSwitches = new List<CompanionSwitchEntry>();
                    _settings.CompanionSwitches.RemoveAll(delegate (CompanionSwitchEntry e)
                    {
                        return e == null || (string.Equals(e.Key, key, StringComparison.Ordinal) &&
                                             string.Equals(e.Id, typeId, StringComparison.OrdinalIgnoreCase));
                    });
                    if (on.HasValue) _settings.CompanionSwitches.Add(new CompanionSwitchEntry { Id = typeId, Key = key, On = on.Value });
                });
        }

        // GetPetSizeLevel(string) and the GetPetSizeLevelNoLock behind it were here. The public wrapper went on
        // 2026-09-27 with a note that the NoLock form "is used by the size-override paths in this file"; it was
        // not. Those paths need the whole entry (Percent first, then the legacy Level) and read it through
        // FindPetSizeEntryNoLock below, so a clamped Level alone could never have served them (F359).

        // GetEffectivePetScaleFactor(string) was here. Its doc said "used when a pet type is staged";
        // nothing called it. Staging reads the factor through ScalePolicy directly.

        // --- Fractional size (the size slider; percent 25..400). Precedence: per-pet percent, else the global
        // percent, else the legacy 1x/2x/4x level. A pet override that only carries a legacy Level still works. ---

        /// <summary>The effective FRACTIONAL rendering/movement factor for a pet, honouring a sub-1 size.</summary>
        public double GetEffectivePetScaleFactorD(string id)
        {
            lock (_sync)
            {
                CompanionSizeEntry entry = FindPetSizeEntryNoLock(id);
                if (entry != null)
                {
                    if (entry.Percent >= ScalePolicy.MinimumPercent)
                        return ScalePolicy.FactorFromPercent(entry.Percent);
                    if (entry.Level >= ScalePolicy.MinimumLevel && entry.Level <= ScalePolicy.MaximumLevel)
                        return ScalePolicy.FactorFromLevel(entry.Level);
                }
                if (_settings.ScalePercent >= ScalePolicy.MinimumPercent)
                    return ScalePolicy.FactorFromPercent(_settings.ScalePercent);
                return ScalePolicy.FactorFromLevel(ScalePolicy.ClampLevel(_settings.ScaleLevel));
            }
        }

        /// <summary>The effective size PERCENT (25..400) for a pet, for the slider UI.</summary>
        public int GetEffectivePetScalePercent(string id)
        {
            lock (_sync)
            {
                CompanionSizeEntry entry = FindPetSizeEntryNoLock(id);
                if (entry != null)
                {
                    if (entry.Percent >= ScalePolicy.MinimumPercent) return ScalePolicy.ClampPercent(entry.Percent);
                    if (entry.Level >= ScalePolicy.MinimumLevel && entry.Level <= ScalePolicy.MaximumLevel)
                        return ScalePolicy.PercentFromLevel(entry.Level);
                }
                if (_settings.ScalePercent >= ScalePolicy.MinimumPercent) return ScalePolicy.ClampPercent(_settings.ScalePercent);
                return ScalePolicy.PercentFromLevel(ScalePolicy.ClampLevel(_settings.ScaleLevel));
            }
        }

        private CompanionSizeEntry FindPetSizeEntryNoLock(string id)
        {
            string key = id ?? "";
            if (_settings.PetSizes != null)
                foreach (CompanionSizeEntry entry in _settings.PetSizes)
                    if (entry != null &&
                        string.Equals(entry.Id ?? "", key, StringComparison.OrdinalIgnoreCase))
                        return entry;
            return null;
        }

        /// <summary>Set (25..400) or clear (0/out of range -&gt; follow global) a pet's size percent override.</summary>
        internal bool SetPetScalePercent(string id, int percent)
        {
            string key = id ?? "";
            bool clear = percent < ScalePolicy.MinimumPercent || percent > ScalePolicy.MaximumPercent;
            int value = clear ? 0 : percent;
            return Update(writes => writes.AddKey(nameof(AppSettingsDocument.PetSizes), key.ToUpperInvariant()),
                delegate
                {
                    CompanionSizeEntry current = FindPetSizeEntryNoLock(key);
                    int currentPercent = current != null && current.Percent >= ScalePolicy.MinimumPercent
                        ? current.Percent : 0;
                    // Clearing also removes a legacy level-only override, whose percent is already zero.
                    return clear ? current != null : currentPercent != value;
                },
                delegate
                {
                    var list = _settings.PetSizes ?? new List<CompanionSizeEntry>();
                    list.RemoveAll(delegate (CompanionSizeEntry e)
                    {
                        return e == null ||
                            string.Equals(e.Id ?? "", key, StringComparison.OrdinalIgnoreCase);
                    });
                    if (!clear) list.Add(new CompanionSizeEntry { Id = key, Percent = value });
                    _settings.PetSizes = list;
                });
        }

        /// <summary>
        /// The module that should speak a pet's first poke ("" = default &amp; random). <paramref name="petId"/>
        /// is reserved for per-pet voices (BACKLOG #16): today only the global entry ("") is written, and a
        /// per-pet lookup falls back to it, so adding per-pet UI later needs no settings migration.
        /// </summary>
        public string GetTriggerSpeechModule(string petId)
        {
            lock (_sync)
            {
                string specific = FindTriggerSpeechNoLock(petId ?? "");
                if (!string.IsNullOrEmpty(specific)) return specific;
                return string.IsNullOrEmpty(petId) ? "" : FindTriggerSpeechNoLock("");
            }
        }

        private string FindTriggerSpeechNoLock(string key)
        {
            if (_settings.TriggerSpeech != null)
                foreach (TriggerSpeechEntry entry in _settings.TriggerSpeech)
                    if (entry != null &&
                        string.Equals(entry.Id ?? "", key, StringComparison.OrdinalIgnoreCase))
                        return entry.Module ?? "";
            return "";
        }

        /// <summary>Every pet id that currently has its OWN speech choice, excluding the "" all-pets entry.
        /// Backs the tray's "reset all pets", which is the only way back once a per-pet choice outlives the
        /// pet it was made for (the Preferences reset deliberately clears only the global entry).</summary>
        public List<string> TriggerSpeechPetIds()
        {
            var ids = new List<string>();
            lock (_sync)
            {
                if (_settings.TriggerSpeech != null)
                    foreach (TriggerSpeechEntry entry in _settings.TriggerSpeech)
                        if (entry != null && !string.IsNullOrEmpty(entry.Id)) ids.Add(entry.Id);
            }
            return ids;
        }

        /// <summary>Set (module id) or clear ("" = default &amp; random) the poke speaker for a pet id
        /// ("" = all pets). Per-pet entries are written by the tray's Pet Speech cascade; the Preferences
        /// dropdown writes the "" entry.</summary>
        public bool SetTriggerSpeechModule(string petId, string moduleId)
        {
            string key = petId ?? "";
            string module = (moduleId ?? "").Trim();
            return Update(writes => writes.AddKey(nameof(AppSettingsDocument.TriggerSpeech), key.ToUpperInvariant()),
                delegate
                {
                    return !string.Equals(FindTriggerSpeechNoLock(key), module, StringComparison.OrdinalIgnoreCase);
                },
                delegate
                {
                    var list = _settings.TriggerSpeech ?? new List<TriggerSpeechEntry>();
                    list.RemoveAll(delegate (TriggerSpeechEntry e)
                    {
                        return e == null ||
                            string.Equals(e.Id ?? "", key, StringComparison.OrdinalIgnoreCase);
                    });
                    if (module.Length > 0) list.Add(new TriggerSpeechEntry { Id = key, Module = module });
                    _settings.TriggerSpeech = list;
                });
        }

        /// <summary>The settings-window theme mode: "system", "light", or "dark".</summary>
        public string GetThemeMode()
        {
            lock (_sync) return AppSettingsDocument.NormalizeThemeMode(_settings.ThemeMode);
        }

        public bool SetThemeMode(string mode)
        {
            string value = AppSettingsDocument.NormalizeThemeMode(mode);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.ThemeMode)),
                delegate { return !string.Equals(AppSettingsDocument.NormalizeThemeMode(_settings.ThemeMode), value, StringComparison.Ordinal); },
                delegate { _settings.ThemeMode = value; });
        }

        /// <summary>The chosen audio output device GUID (DirectSound); "" = the default device.</summary>
        public string GetAudioDeviceId()
        {
            lock (_sync) return AppSettingsDocument.NormalizeAudioDeviceId(_settings.AudioDeviceId);
        }

        public bool SetAudioDeviceId(string id)
        {
            string value = AppSettingsDocument.NormalizeAudioDeviceId(id);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.AudioDeviceId)),
                delegate { return !string.Equals(AppSettingsDocument.NormalizeAudioDeviceId(_settings.AudioDeviceId), value, StringComparison.Ordinal); },
                delegate { _settings.AudioDeviceId = value; });
        }

        /// <summary>True unless the pet type's animation sound is muted (per-pet sound toggle). id "" = active.</summary>
        public bool IsPetSoundEnabled(string id)
        {
            lock (_sync) return !IsPetMutedNoLock(id ?? "");
        }

        private bool IsPetMutedNoLock(string key)
        {
            if (_settings.MutedPets != null)
                foreach (string m in _settings.MutedPets)
                    if (string.Equals(m ?? "", key, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal bool SetPetSoundEnabled(string id, bool enabled)
        {
            string key = id ?? "";
            return Update(writes => writes.AddKey(nameof(AppSettingsDocument.MutedPets), key.ToUpperInvariant()),
                delegate { return IsPetMutedNoLock(key) == enabled; },   // muted==enabled means the state must flip
                delegate
                {
                    var list = _settings.MutedPets ?? new List<string>();
                    list.RemoveAll(delegate (string m) { return string.Equals(m ?? "", key, StringComparison.OrdinalIgnoreCase); });
                    if (!enabled) list.Add(key);
                    _settings.MutedPets = list;
                });
        }

        /// <summary>"Arrive as an egg" for a pack's main member (type id): on unless the user turned it off. Only
        /// asked when the pack's startup member is an egg (grimoire/06 section 2).</summary>
        public bool GetArriveAsEgg(string id)
        {
            lock (_sync) return !IsEggArrivalOffNoLock(id ?? "");
        }

        private bool IsEggArrivalOffNoLock(string key)
        {
            if (key.Length == 0 || _settings.EggArrivalOff == null) return false;
            foreach (string m in _settings.EggArrivalOff)
                if (string.Equals(m ?? "", key, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal bool SetArriveAsEgg(string id, bool enabled)
        {
            string key = id ?? "";
            if (key.Length == 0) return false;
            return Update(writes => writes.AddKey(nameof(AppSettingsDocument.EggArrivalOff), key.ToUpperInvariant()),
                delegate { return IsEggArrivalOffNoLock(key) == enabled; },   // off==enabled means the state must flip
                delegate
                {
                    var list = _settings.EggArrivalOff ?? new List<string>();
                    list.RemoveAll(delegate (string m) { return string.Equals(m ?? "", key, StringComparison.OrdinalIgnoreCase); });
                    if (!enabled) list.Add(key);
                    _settings.EggArrivalOff = list;
                });
        }

        /// <summary>The real id of the active/default pet (so per-pet size/sound key by the actual pet, not
        /// the "" active-slot placeholder). Defaults to the built-in pet.</summary>
        public string GetActivePetId()
        {
            lock (_sync) return AppSettingsDocument.NormalizeActivePetId(_settings.ActivePetId);
        }

        public bool SetActivePetId(string id)
        {
            string value = AppSettingsDocument.NormalizeActivePetId(id);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.ActivePetId)),
                delegate { return !string.Equals(AppSettingsDocument.NormalizeActivePetId(_settings.ActivePetId), value, StringComparison.OrdinalIgnoreCase); },
                delegate
                {
                    _settings.ActivePetId = value;
                    _settings.StartupNoticeCauses = null;
                    _startupNoticeGeneration++;
                });
        }

        // A healthy launch ends the episode, including any delivery still waiting for its tray icon.
        internal void ClearStartupNotices()
        {
            lock (_sync)
            {
                _startupNoticeGeneration++;
                Update(writes => writes.AddFields(nameof(AppSettingsDocument.StartupNoticeCauses)),
                    () => _settings.StartupNoticeCauses != null, () => _settings.StartupNoticeCauses = null, reapplyUnchanged: false);
            }
        }

        // Called on delivery to the tray sink, which can occur after startup when the tray icon becomes ready.
        internal Action PrepareStartupNotice(string id, string causeHash)
        {
            lock (_sync)
            {
                int generation = ++_startupNoticeGeneration;
                bool AlreadySubmitted() { return _settings.StartupNoticeCauses != null && _settings.StartupNoticeCauses.Contains(causeHash); }
                if (AlreadySubmitted()) return null;
                return () => Update(writes => writes.AddFields(nameof(AppSettingsDocument.StartupNoticeCauses)),
                    () => generation == _startupNoticeGeneration && string.Equals(GetActivePetId(), id, StringComparison.OrdinalIgnoreCase) && !AlreadySubmitted(),
                    () =>
                    {
                        if (_settings.StartupNoticeCauses == null) _settings.StartupNoticeCauses = new List<string>();
                        _settings.StartupNoticeCauses.Add(causeHash);
                    }, reapplyUnchanged: false);
            }
        }

        /// <summary>Global master switch for the pet's own animation SFX (the &lt;sound&gt; in a pet's XML).
        /// Off silences every pet's sounds, on top of the per-pet mute. Defaults on.</summary>
        public bool GetPetSoundsEnabled()
        {
            lock (_sync) return _settings.PetSoundsEnabled ?? true;
        }

        public bool SetPetSoundsEnabled(bool enabled)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.PetSoundsEnabled)),
                delegate { return (_settings.PetSoundsEnabled ?? true) != enabled; },
                delegate { _settings.PetSoundsEnabled = enabled; });
        }

        /// <summary>Global master switch for module notification sounds (chimes) played via IHost.PlaySound.
        /// Off makes PlaySound a no-op so a module falls back to a silent bubble. Defaults on.</summary>
        public bool GetNotificationSoundsEnabled()
        {
            lock (_sync) return _settings.NotificationSoundsEnabled ?? true;
        }

        public bool SetNotificationSoundsEnabled(bool enabled)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.NotificationSoundsEnabled)),
                delegate { return (_settings.NotificationSoundsEnabled ?? true) != enabled; },
                delegate { _settings.NotificationSoundsEnabled = enabled; });
        }

        /// <summary>Whether a companion mentions a module's question when its card first appears by the clock (app
        /// 1.6.0). Off by default; a file from before 1.6.0 reads as off.</summary>
        public bool GetQuestionHeadsUp()
        {
            lock (_sync) return _settings.QuestionHeadsUp ?? false;
        }

        public bool SetQuestionHeadsUp(bool enabled)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.QuestionHeadsUp)),
                delegate { return (_settings.QuestionHeadsUp ?? false) != enabled; },
                delegate { _settings.QuestionHeadsUp = enabled; });
        }

        /// <summary>The sound file the user chose for notifications; "" = the built-in chime. The switch
        /// above still wins: a chosen file is silent while notification sounds are off.</summary>
        public string GetNotificationSoundPath()
        {
            lock (_sync) return AppSettingsDocument.NormalizeNotificationSoundPath(_settings.NotificationSoundPath);
        }

        /// <summary>Persist a chosen sound, or "" to go back to the built-in. Takes the path as given: the
        /// caller validates that the file is DECODABLE before getting here (OptionsShell), because the only
        /// place that can tell the user their pick was refused is the place they picked it.</summary>
        public bool SetNotificationSoundPath(string path)
        {
            string value = AppSettingsDocument.NormalizeNotificationSoundPath(path);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.NotificationSoundPath)),
                delegate { return !string.Equals(AppSettingsDocument.NormalizeNotificationSoundPath(_settings.NotificationSoundPath), value, StringComparison.Ordinal); },
                delegate { _settings.NotificationSoundPath = value; });
        }

        public bool GetSpeechEnabled()
        {
            lock (_sync) return _settings.SpeechEnabled;
        }

        public bool SetSpeechEnabled(bool enabled)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.SpeechEnabled)),
                delegate { return _settings.SpeechEnabled != enabled; },
                delegate { _settings.SpeechEnabled = enabled; });
        }

        public int GetSpeechDuration()
        {
            lock (_sync)
                return Math.Max(2, Math.Min(30, _settings.SpeechDurationSeconds));
        }

        public bool SetSpeechDuration(int seconds)
        {
            seconds = Math.Max(2, Math.Min(30, seconds));
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.SpeechDurationSeconds)),
                delegate { return _settings.SpeechDurationSeconds != seconds; },
                delegate { _settings.SpeechDurationSeconds = seconds; });
        }

        /// <summary>Master "don't say the same message twice in a row" guard (host-enforced across modules).
        /// Absent (null in an older doc) counts as ON, so the guard is the default without a settings edit.</summary>
        public bool GetSuppressRepeats()
        {
            lock (_sync) return _settings.SuppressRepeats ?? true;
        }

        public bool SetSuppressRepeats(bool on)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.SuppressRepeats)),
                delegate { return _settings.SuppressRepeats != on; },
                delegate { _settings.SuppressRepeats = on; });
        }

        /// <summary>Weekly "is a newer build of an installed module published?" check (notify only; nothing
        /// installs itself; the member and stored key keep the "monthly" name of the cadence this began with,
        /// RA-299). Absent (null in an older doc) counts as ON, matching a fresh install's default —
        /// otherwise everyone upgrading from 1.4.1 would silently never be told about a module fix.</summary>
        public bool GetMonthlyModuleUpdateCheck()
        {
            lock (_sync) return _settings.MonthlyModuleUpdateCheck ?? true;
        }

        public bool SetMonthlyModuleUpdateCheck(bool on)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.MonthlyModuleUpdateCheck)),
                delegate { return _settings.MonthlyModuleUpdateCheck != on; },
                delegate { _settings.MonthlyModuleUpdateCheck = on; });
        }

        /// <summary>The pet TYPE that speaks a message addressed to nobody in particular. "" = the oldest pet
        /// on screen, which is also the fallback when the chosen type is not currently out.</summary>
        public string GetDefaultSpeakingPet()
        {
            lock (_sync) return _settings.DefaultSpeakingPet ?? "";
        }

        public bool SetDefaultSpeakingPet(string typeId)
        {
            string v = (typeId ?? "").Trim();
            if (v.Length > AppSettingsDocument.MaximumPetIdLength) v = "";
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.DefaultSpeakingPet)),
                delegate { return !string.Equals(_settings.DefaultSpeakingPet, v, StringComparison.Ordinal); },
                delegate { _settings.DefaultSpeakingPet = v; });
        }

        /// <summary>Whether launch may check once a week whether a newer app version exists. Absent (an older
        /// doc) reads as ON, matching a fresh install. Notify-only: nothing downloads or installs.</summary>
        public bool GetAppUpdateCheck()
        {
            lock (_sync) return _settings.AppUpdateCheck ?? true;
        }

        public bool SetAppUpdateCheck(bool on)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.AppUpdateCheck)),
                delegate { return _settings.AppUpdateCheck != on; },
                delegate { _settings.AppUpdateCheck = on; });
        }

        /// <summary>When the app version was last looked up, so a launch checks at most once a week
        /// (AppUpdateCheck.CheckInterval). DateTimeOffset.MinValue when never (or unparseable, which is
        /// treated the same). Reads through the same ParseStamp as the module and pet stamps below: until
        /// 2026-09-30 this one carried its own copy of the parse while the comment down there said the
        /// helper was shared by all three (F360).</summary>
        public DateTimeOffset GetAppUpdateLastCheckUtc()
        {
            lock (_sync) return ParseStamp(_settings.AppUpdateLastCheckUtc);
        }

        /// <summary>The newest version the last check saw, cached so the footer can offer the link without
        /// waiting on (or needing) a request. "" when nothing newer is known.</summary>
        public string GetAppUpdateLatestVersion()
        {
            lock (_sync) return _settings.AppUpdateLatestVersion ?? "";
        }

        /// <summary>Record the outcome of a check: the moment it ran, and the newest version it saw.</summary>
        public bool SetAppUpdateResult(DateTimeOffset checkedUtc, string latestVersion)
        {
            string stamp = checkedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
            string v = (latestVersion ?? "").Trim();
            if (v.Length > 64) v = "";
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.AppUpdateLastCheckUtc), nameof(AppSettingsDocument.AppUpdateLatestVersion)),
                delegate
                {
                    return !string.Equals(_settings.AppUpdateLastCheckUtc, stamp, StringComparison.Ordinal)
                        || !string.Equals(_settings.AppUpdateLatestVersion, v, StringComparison.Ordinal);
                },
                delegate
                {
                    _settings.AppUpdateLastCheckUtc = stamp;
                    _settings.AppUpdateLatestVersion = v;
                });
        }

        // ---- module and pet update checks -------------------------------------------------------------
        // Same shape as the app check above: a stamp so a launch does not hit the network more than once a
        // week, and the RESULT so a pane can render an available update the instant it opens rather than
        // after the user presses a button. The parse helper is shared so all three read a bad stamp the same
        // way -- as "never checked", which errs towards checking again rather than towards going quiet.

        private static DateTimeOffset ParseStamp(string raw)
        {
            DateTimeOffset when;
            if (!DateTimeOffset.TryParse(raw ?? "", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out when))
                return DateTimeOffset.MinValue;
            return when;
        }

        /// <summary>When modules were last checked against the catalog. MinValue when never.</summary>
        public DateTimeOffset GetModuleUpdateLastCheckUtc()
        {
            lock (_sync) return ParseStamp(_settings.ModuleUpdateLastCheckUtc);
        }

        // GetModuleUpdateOffers was removed 2026-09-17: zero call sites, while the value was written
        // on every update check. It looked like the data source for an update badge and was not -- the
        // pane and the notification both read the scan's live result, not the persisted string. Anyone
        // debugging "why doesn't the badge show the offer" would have chased this. Its twin
        // GetModuleUpdateLastCheckUtc IS read, which is what made the pair look symmetric.

        /// <summary>Record WHEN a module check last ran. Not what it found: see the note in
        /// AppSettingsStore about the offers key, which was written on every check and read by
        /// nothing. The timestamp is read -- it is what keeps the check on a schedule.</summary>
        public bool SetModuleUpdateResult(DateTimeOffset checkedUtc)
        {
            string stamp = checkedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.ModuleUpdateLastCheckUtc)),
                delegate
                {
                    return !string.Equals(_settings.ModuleUpdateLastCheckUtc, stamp, StringComparison.Ordinal);
                },
                delegate
                {
                    _settings.ModuleUpdateLastCheckUtc = stamp;
                });
        }

        /// <summary>Whether pets may be checked against the catalog on a schedule. Absent reads as ON.</summary>
        public bool GetPetUpdateCheck()
        {
            lock (_sync) return _settings.PetUpdateCheck ?? true;
        }

        public bool SetPetUpdateCheck(bool on)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.PetUpdateCheck)),
                delegate { return _settings.PetUpdateCheck != on; },
                delegate { _settings.PetUpdateCheck = on; });
        }

        /// <summary>When pets were last checked against the catalog. MinValue when never.</summary>
        public DateTimeOffset GetPetUpdateLastCheckUtc()
        {
            lock (_sync) return ParseStamp(_settings.PetUpdateLastCheckUtc);
        }

        // --- diagnostic log -------------------------------------------------------------------------
        // Absent reads as ON, matching the update checks: a doc written before these existed must keep
        // logging rather than silently stop, because the log is the only record of an unpredicted fault.

        /// <summary>Whether the diagnostic log is written at all. Absent means yes.</summary>
        public bool GetDiagnosticLog()
        {
            lock (_sync) return _settings.DiagnosticLog ?? true;
        }

        public bool SetDiagnosticLog(bool value)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.DiagnosticLog)),
                delegate { return (_settings.DiagnosticLog ?? true) != value; },
                delegate { _settings.DiagnosticLog = value; });
        }

        /// <summary>Cap per file, in KB. Clamped on read so a hand-edited settings file cannot ask for a
        /// zero-byte log (which silently records nothing) or a gigabyte one.</summary>
        public int GetDiagnosticLogMaxKilobytes()
        {
            lock (_sync)
            {
                int v = _settings.DiagnosticLogMaxKilobytes;
                if (v <= 0) return 512;
                return Math.Min(65536, Math.Max(16, v));
            }
        }

        public bool SetDiagnosticLogMaxKilobytes(int value)
        {
            int v = Math.Min(65536, Math.Max(16, value));
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.DiagnosticLogMaxKilobytes)),
                delegate { return _settings.DiagnosticLogMaxKilobytes != v; },
                delegate { _settings.DiagnosticLogMaxKilobytes = v; });
        }

        /// <summary>How many files to keep, current included. Two survives the restart reflex.</summary>
        public int GetDiagnosticLogKeep()
        {
            lock (_sync)
            {
                int v = _settings.DiagnosticLogKeep;
                if (v <= 0) return 2;
                return Math.Min(20, Math.Max(1, v));
            }
        }

        public bool SetDiagnosticLogKeep(int value)
        {
            int v = Math.Min(20, Math.Max(1, value));
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.DiagnosticLogKeep)),
                delegate { return _settings.DiagnosticLogKeep != v; },
                delegate { _settings.DiagnosticLogKeep = v; });
        }

        /// <summary>Categories NOT recorded, "Modules;Tray". "" means everything.</summary>
        public string GetDiagnosticLogMutedCategories()
        {
            lock (_sync) return _settings.DiagnosticLogMutedCategories ?? "";
        }

        public bool SetDiagnosticLogMutedCategories(string value)
        {
            string v = Clamp(value);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.DiagnosticLogMutedCategories)),
                delegate { return !string.Equals(_settings.DiagnosticLogMutedCategories, v, StringComparison.Ordinal); },
                delegate { _settings.DiagnosticLogMutedCategories = v; });
        }

        /// <summary>Module ids whose own lines are dropped, "aibrain;fortunes". "" means every module.</summary>
        public string GetDiagnosticLogMutedModules()
        {
            lock (_sync) return _settings.DiagnosticLogMutedModules ?? "";
        }

        public bool SetDiagnosticLogMutedModules(string value)
        {
            string v = Clamp(value);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.DiagnosticLogMutedModules)),
                delegate { return !string.Equals(_settings.DiagnosticLogMutedModules, v, StringComparison.Ordinal); },
                delegate { _settings.DiagnosticLogMutedModules = v; });
        }

        // GetPetUpdateStaleIds was removed 2026-09-17, same shape as GetModuleUpdateOffers above:
        // written on every companion update check, read by nothing.

        /// <summary>Record WHEN a companion check last ran. Same shape as SetModuleUpdateResult
        /// above: the stale-id list it used to persist alongside was read by nothing.</summary>
        public bool SetPetUpdateResult(DateTimeOffset checkedUtc)
        {
            string stamp = checkedUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.PetUpdateLastCheckUtc)),
                delegate
                {
                    return !string.Equals(_settings.PetUpdateLastCheckUtc, stamp, StringComparison.Ordinal);
                },
                delegate
                {
                    _settings.PetUpdateLastCheckUtc = stamp;
                });
        }

        /// <summary>Bound a cached list so a pathological catalog cannot grow settings.json without limit.
        /// Dropping an over-long value costs one redundant check, which is the harmless direction.</summary>
        private static string Clamp(string value)
        {
            string v = (value ?? "").Trim();
            return v.Length > 2048 ? "" : v;
        }

        /// <summary>Random-drop cadence (rehomed out of AiSettings, S5c). Absent (null) reads as the field
        /// default: off / 15 minutes / plus-or-minus 3 minutes.</summary>
        public bool GetRandomDropEnabled()
        {
            lock (_sync) return _settings.RandomDropEnabled ?? false;
        }

        public int GetRandomDropMinutes()
        {
            lock (_sync) return _settings.RandomDropMinutes ?? 15;
        }

        public int GetRandomDropJitterMinutes()
        {
            lock (_sync) return _settings.RandomDropJitterMinutes ?? 3;
        }

        /// <summary>Persist all three random-drop fields together (the Preferences pane edits them as a set).</summary>
        public bool SetRandomDrop(bool enabled, int minutes, int jitter)
        {
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.RandomDropEnabled), nameof(AppSettingsDocument.RandomDropMinutes), nameof(AppSettingsDocument.RandomDropJitterMinutes)),
                delegate
                {
                    return _settings.RandomDropEnabled != enabled
                        || _settings.RandomDropMinutes != minutes
                        || _settings.RandomDropJitterMinutes != jitter;
                },
                delegate
                {
                    _settings.RandomDropEnabled = enabled;
                    _settings.RandomDropMinutes = minutes;
                    _settings.RandomDropJitterMinutes = jitter;
                });
        }

        /// <summary>
        /// One-time bridge (S5c): random-drop moved out of the legacy <c>ai-settings.json</c> into
        /// <c>settings.json</c>. A settings doc written before the move has these keys absent (null); seed
        /// them once from the legacy file if it still exists, else the field defaults. Idempotent (once the
        /// values are non-null this no-ops) and self-contained (no AiSettings dependency), so it keeps
        /// working after the AI cluster is removed. Not persisted here — the seeded values are durable on the
        /// next settings write; until then this simply re-runs harmlessly with the same result.
        /// </summary>
        private void MigrateRandomDropIfAbsent()
        {
            if (_settings.RandomDropEnabled.HasValue
                || _settings.RandomDropMinutes.HasValue
                || _settings.RandomDropJitterMinutes.HasValue)
                return;

            bool enabled = false;
            int minutes = 15;
            int jitter = 3;
            try
            {
                string legacy = AppPaths.AiSettingsFile;
                if (File.Exists(legacy))
                {
                    JsonNode o = JsonNode.Parse(File.ReadAllText(legacy, Encoding.UTF8));
                    if (o != null)
                    {
                        enabled = JsonRead.BoolOrNull(o["RandomDropEnabled"]) ?? enabled;
                        minutes = JsonRead.IntOrNull(o["RandomDropMinutes"]) ?? minutes;
                        jitter = JsonRead.IntOrNull(o["RandomDropJitterMinutes"]) ?? jitter;
                    }
                }
            }
            catch { /* legacy file absent or unreadable: keep the defaults */ }

            _settings.RandomDropEnabled = enabled;
            _settings.RandomDropMinutes = minutes;
            _settings.RandomDropJitterMinutes = jitter;
        }

        // The second parameter was `string folder`, and this body never read it. Its one caller
        // computed "external" or "" to pass in, so the branch at the call site was dead too.
        //
        // The xml and its source marker (ActiveCompanionSource) are ONE write since 1.5.1: a marker saved apart from the
        // xml it describes could be left describing the previous one, and its hash would then disown it anyway.
        public bool SetXml(string xml, string source)
        {
            string value = xml ?? "";
            string marker = source ?? "";
            return Update(writes => writes.AddFields(nameof(AppSettingsDocument.Xml), nameof(AppSettingsDocument.XmlSource)),
                delegate
                {
                    return !string.Equals(_settings.Xml, value, StringComparison.Ordinal) ||
                           !string.Equals(_settings.XmlSource ?? "", marker, StringComparison.Ordinal);
                },
                delegate { _settings.Xml = value; _settings.XmlSource = marker; });
        }

        /// <summary>
        /// Atomically commit all persisted assets for a staged pet, with the source marker of its xml (see
        /// ActiveCompanionSource). The in-memory snapshot is restored if durable persistence is blocked or fails.
        /// </summary>
        public bool TrySetPetAssets(string xml, string images, string icon, string xmlSource)
        {
            lock (_sync)
            {
                AppSettingsDocument before = CloneSettings(_settings);
                _settings.Xml = xml ?? "";
                _settings.Images = images ?? "";
                _settings.Icon = icon ?? "";
                _settings.XmlSource = xmlSource ?? "";
                _settings.Normalize();
                var writes = new SettingsWriteIntent();
                writes.AddFields(nameof(AppSettingsDocument.Xml), nameof(AppSettingsDocument.Images),
                    nameof(AppSettingsDocument.Icon), nameof(AppSettingsDocument.XmlSource));
                if (SaveToStore(_settings, writes)) return true;
                _settings = before;
                return false;
            }
        }

        public string GetXml()
        {
            lock (_sync) return _settings.Xml ?? "";
        }

        /// <summary>Settings.json's "xmlSource": what the xml above is a copy of, or "" when unknown.</summary>
        public string GetXmlSource()
        {
            lock (_sync) return _settings.XmlSource ?? "";
        }

        public string GetImages()
        {
            lock (_sync) return _settings.Images ?? "";
        }

        public string GetIcon()
        {
            lock (_sync) return _settings.Icon ?? "";
        }

        // SetIcon(string) was here: a public setter no caller, test or tool ever reached (RA-304). The legacy
        // icon payload is read for the migration path and written by nothing since the pet library took over.

        // ---- coalesced writes (F361, F308) ----
        //
        // Every setter is one full-document durable write on the UI thread: ~130 ms at the default pet's
        // 1.17 MB, because the active pet's XML is embedded in settings.json, and ~1 s extrapolated at the
        // largest shipped pet. An Apply of the Preferences page ran 22 setters, so it was 22 writes of the
        // same file. Inside a batch the setters apply in memory and answer true; Commit performs the ONE
        // write and returns its durable result, rolling every setter in the batch back on failure. The
        // read-back pattern the panes rely on keeps its meaning: a value read after Commit is the store's.
        //
        // NOT a debounced background writer, deliberately. The setters' bools are read as durable results
        // (OptionsWindow.ApplyCurrent shows "could not be saved" on false) and a deferred write would make
        // them lies. The batch belongs to the thread that opened it: a setter from another thread while
        // one is open writes through at once, and it is applied to BOTH the live document and the batch's
        // rollback point, with the rollback point (not the live document) being what reaches disk. So the
        // batch's uncommitted setters never land on disk ahead of their Commit, and a rollback cannot discard
        // the other thread's write, in memory or on the next save. Until 2026-10-01 the write-through saved the
        // LIVE document and the rollback restored the pre-batch snapshot: a pool-thread update stamp was lost
        // from memory by a rollback, while the batch's abandoned values sat on disk behind the "could not be
        // saved" dialog (RA-305, RA-306, RA-307; this comment claimed the opposite). Un-embedding the payload,
        // which is the fix for the per-write COST, is a schema change recorded in the register as a later
        // release.
        private int _batchDepth;
        private int _batchThreadId;
        private bool _batchDirty;
        private bool _batchAbandoned;
        private bool _batchReapplyUnchanged;
        private SettingsWriteIntent _batchWrites;
        private AppSettingsDocument _batchBefore;

        /// <summary>A scope of setters that share one durable write. See <see cref="BeginBatch"/>.</summary>
        public sealed class Batch : IDisposable
        {
            private LocalData _owner;
            private bool _decided;
            internal Batch(LocalData owner) { _owner = owner; }

            /// <summary>The one durable write for everything set since <see cref="BeginBatch"/>. False means
            /// nothing was written and every setter in the batch has been rolled back. An inner scope's
            /// Commit answers true and leaves the write to the outermost.</summary>
            public bool Commit()
            {
                LocalData owner = _owner;
                if (owner == null || _decided) return false;
                _decided = true;
                return owner.EndBatch(true);
            }

            /// <summary>Disposed without <see cref="Commit"/>: nothing is written and the setters are rolled back.
            /// For an INNER scope the rollback happens when the outermost scope ends: its Commit then answers
            /// false and rolls every setter in the batch back, because a nested scope abandoned halfway cannot
            /// be separated from the outer scope's own changes (RA-308; until 2026-10-01 the inner scope's
            /// setters stayed applied and the outermost Commit wrote them).</summary>
            public void Dispose()
            {
                LocalData owner = _owner;
                _owner = null;
                if (owner != null && !_decided) { _decided = true; owner.EndBatch(false); }
            }
        }

        /// <summary>Open a batch on the calling thread. Nestable; the outermost Commit is the durable one.</summary>
        /// <param name="reapplyUnchanged">True for explicit choices such as Reset. False for a submitted
        /// form whose untouched controls may be stale. Nested scopes share the outermost scope's mode.</param>
        public Batch BeginBatch(bool reapplyUnchanged)
        {
            lock (_sync)
            {
                if (_batchDepth == 0)
                {
                    _batchBefore = CloneSettings(_settings);
                    _batchThreadId = Thread.CurrentThread.ManagedThreadId;
                    _batchDirty = false;
                    _batchAbandoned = false;
                    _batchReapplyUnchanged = reapplyUnchanged;
                    _batchWrites = new SettingsWriteIntent();
                }
                _batchDepth++;
                return new Batch(this);
            }
        }

        private bool EndBatch(bool commit)
        {
            lock (_sync)
            {
                if (_batchDepth == 0) return false;
                _batchDepth--;
                if (_batchDepth > 0)
                {
                    // An inner scope: the outermost decides, and an inner scope abandoned without Commit
                    // decides it the other way (RA-308).
                    if (!commit) _batchAbandoned = true;
                    return commit;
                }
                AppSettingsDocument before = _batchBefore;
                _batchBefore = null;
                SettingsWriteIntent writes = _batchWrites;
                _batchWrites = null;
                bool dirty = _batchDirty;
                bool abandoned = _batchAbandoned;
                _batchDirty = false;
                _batchAbandoned = false;
                if (!dirty) return !abandoned;
                if (commit && !abandoned && SaveToStore(_settings, writes)) return true;
                _settings = before;
                return false;
            }
        }

        private bool InBatchOnThisThread
        {
            get { return _batchDepth > 0 && Thread.CurrentThread.ManagedThreadId == _batchThreadId; }
        }

        private bool Update(Action<SettingsWriteIntent> mark, Func<bool> changed, Action apply, bool reapplyUnchanged = true)
        {
            lock (_sync)
            {
                bool different = changed();
                if (!different && !reapplyUnchanged) return true;
                if (!different && InBatchOnThisThread && !_batchReapplyUnchanged) return true;
                if (InBatchOnThisThread)
                {
                    // Applied in memory; the batch's Commit is the durable write, and its rollback point
                    // is the snapshot BeginBatch took.
                    if (different) apply();
                    _settings.Normalize();
                    // Apply submits whole controls, including compound values. Its ordinary three-way merge
                    // keeps a sibling's unedited members of such a control; Reset names them all explicitly.
                    if (_batchReapplyUnchanged && reapplyUnchanged) mark(_batchWrites);
                    _batchDirty = true;
                    return true;
                }
                var writes = new SettingsWriteIntent();
                mark(writes);
                // A changed observation uses the store's three-way merge. Its field still supersedes
                // an earlier pending batch intent after a successful write-through.
                SettingsWriteIntent mergeWrites = reapplyUnchanged ? writes : new SettingsWriteIntent();
                if (_batchDepth > 0)
                {
                    // Another thread, while a batch is open on its owner (RA-305, RA-306, RA-307): applied to
                    // the live document AND to the batch's rollback point, and the ROLLBACK POINT is what is
                    // written, so the batch's uncommitted setters stay off disk and a later rollback keeps
                    // this write. `apply` closes over _settings, so the rollback point is applied to by
                    // standing in for it for the length of the call. Both documents are restored if the
                    // write fails, because the setter's bool is read as a durable result.
                    AppSettingsDocument liveBefore = CloneSettings(_settings);
                    AppSettingsDocument pointBefore = CloneSettings(_batchBefore);
                    if (different) apply();
                    _settings.Normalize();
                    AppSettingsDocument live = _settings;
                    _settings = _batchBefore;
                    try { if (changed()) apply(); _settings.Normalize(); }
                    finally { _batchBefore = _settings; _settings = live; }
                    if (SaveToStore(_batchBefore, mergeWrites))
                    {
                        _batchWrites.Except(writes);
                        return true;
                    }
                    _settings = liveBefore;
                    _batchBefore = pointBefore;
                    return false;
                }
                AppSettingsDocument before = CloneSettings(_settings);
                if (different) apply();
                _settings.Normalize();
                if (SaveToStore(_settings, mergeWrites)) return true;
                _settings = before;
                return false;
            }
        }

        private static AppSettingsDocument CloneSettings(AppSettingsDocument source)
        {
            return AppSettingsStore.Clone(source);
        }

        private static double NormalizeVolume(double volume)
        {
            if (double.IsNaN(volume) || double.IsInfinity(volume)) return 0.3;
            return Math.Max(0.0, Math.Min(1.0, volume));
        }

        // No Properties.Settings mirror. Eleven fields of the generated settings object were written on every
        // load and save "for old extension code" that does not exist in this repository, and nothing read them
        // back; the ApplicationSettingsBase machinery they dragged in (Settings.settings, Settings1.Designer.cs,
        // Settings.cs) went with them (F362). settings.json, through AppSettingsStore, is the one store.

        // The legacy candidates are the two DesktopPet-era paths and nothing else. A third candidate,
        // ConfigurationManager.OpenExeConfiguration(PerUserRoamingAndLocal).FilePath, was built here at every
        // construction until 2026-09-30 (N-deadcode-06, RA-309). It is this process's own per-version
        // user.config, which no build ever wrote (nothing in the repository's history calls
        // ApplicationSettingsBase.Save) and which can never name the DesktopPet-era file the migration reads, so
        // it could not feed the migration it was kept for; and it cost a System.Configuration load plus an
        // exe-config parse on every launch. Measured cold, in fresh interleaved processes against a variant
        // without the call: median 36 ms (31 to 41 ms) on an idle box, median 226 ms (100 to 960 ms) with
        // another checkout's gate running, against 0.001 ms without the call either way. Deleted rather than
        // made lazy, because a candidate that can never match is not worth loading System.Configuration for
        // on any path; the register carries the measurement.
        private static IEnumerable<string> BuildLegacyCandidates()
        {
            return new List<string>(AppPaths.LegacySettingsFiles);
        }
    }
}
