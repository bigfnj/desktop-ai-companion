using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using DesktopAICompanion.ModuleKit;   // AtomicFile / CrossSessionLock, compiled from ModuleKit's files (F358)
// System.ComponentModel, System.Diagnostics, System.Runtime.InteropServices, System.Security.AccessControl,
// System.Security.Cryptography, System.Security.Principal and System.Threading were imported here for the
// CrossSessionLock and AtomicFile bodies F358 moved out; nothing left in this file used them (RA-336, proved
// by the warnings-as-errors build of the host and of CoreTests, which both compile this file).

namespace DesktopAICompanion
{
    /// <summary>Versioned persisted settings owned by <see cref="LocalData"/>.</summary>
    internal sealed class AppSettingsDocument
    {
        public const int CurrentSchemaVersion = 2;
        public const int MaximumAutoStartPets = 16;
        public const int MaximumOnScreenPets = 16;   // total pets across all types (matches MAX_SHEEPS)
        public const int MaximumPetIdLength = 128;
        public const int MaximumPetSizeEntries = 256;   // bounds the per-pet size-override list
        public const int MaximumXmlBytes = 12 * 1024 * 1024;
        public const int MaximumLegacyImageCharacters = 16 * 1024 * 1024;
        public const int MaximumLegacyIconCharacters = 1024 * 1024;
        // Generous on purpose: an extended-length Windows path can pass 260 characters, and a chosen sound
        // silently reverting to the built-in because it sat deep in OneDrive would be indistinguishable
        // from the feature not working.
        public const int MaximumNotificationSoundPathLength = 1024;

        // A KEY THE FILE LEAVES OUT (N-bd-w4-options-ui-1-02). The serializer builds this document through its
        // parameterless constructor and then sets only the keys the file carries, so a field's initializer here IS what
        // an absent key reads as. A non-nullable field has no way to say "absent", and with no initializer it read as
        // its CLR default: a hand-edited settings.json, or a test seed, without "volume" muted the app, one without
        // "speechEnabled" turned speech off, and one without "speechDurationSeconds" was clamped to 2 s. So every
        // non-nullable field whose fresh-install value is not the CLR default carries that value here as well as in
        // CreateDefault, and CoreTests ("Settings partial document") holds the two equal field by field, by reflection,
        // so a field added later without its initializer fails there rather than in a user's file.
        //
        // Deliberately NOT the rest of CreateDefault. A nullable field's null and a reference field's null are the
        // recorded "absent" every reader already handles (the ?? true getters, Normalize's list and string repairs),
        // and two of them are signals a default would erase: randomDrop* absent is what triggers LocalData's one-time
        // import, and an update check absent must stay absent, not become an invented true. schemaVersion is the third:
        // absent means a document from before versioning, which Normalize upgrades (the pre-v2 pet-mix seed), so it has
        // no initializer either. Rejected: reading the file over a whole CreateDefault() document, which would erase
        // all three of those signals at once.
        [JsonPropertyName("schemaVersion"), JsonPropertyOrder(1)]
        public int SchemaVersion;

        [JsonPropertyName("volume"), JsonPropertyOrder(2)]
        public double Volume = 0.3;

        [JsonPropertyName("scaleLevel"), JsonPropertyOrder(3)]
        public int ScaleLevel = 1;

        // Global fractional size as a PERCENT (25..400, 100 = 1x). 0 = follow the legacy ScaleLevel above.
        // Lets the size slider go BELOW 1x, which the integer level cannot express.
        [JsonPropertyName("scalePercent"), JsonPropertyOrder(15)]
        public int ScalePercent;

        [JsonPropertyName("autoStartCompanions"), JsonPropertyOrder(4)]
        public int AutoStartPets = 1;

        [JsonPropertyName("multiScreen"), JsonPropertyOrder(5)]
        public bool MultiScreen;

        [JsonPropertyName("windowForeground"), JsonPropertyOrder(6)]
        public bool WindowForeground;

        [JsonPropertyName("stealTaskbarFocus"), JsonPropertyOrder(7)]
        public bool StealTaskbarFocus;

        [JsonPropertyName("speechEnabled"), JsonPropertyOrder(8)]
        public bool SpeechEnabled = true;

        [JsonPropertyName("speechDurationSeconds"), JsonPropertyOrder(9)]
        public int SpeechDurationSeconds = 6;

        [JsonPropertyName("xml"), JsonPropertyOrder(10)]
        public string Xml;

        [JsonPropertyName("images"), JsonPropertyOrder(11)]
        public string Images;

        [JsonPropertyName("icon"), JsonPropertyOrder(12)]
        public string Icon;

        // Where "xml" above came from (app 1.5.1, lane feature/stale-pet-xml): "pack:<sha256>" when it is a verbatim
        // copy of the default companion's own file, which a newer file then replaces at launch, or "custom:<sha256>"
        // when the user supplied it directly (a file dropped on a companion, or localxml=), which nothing replaces.
        // The hash is that of the "xml" value it describes, so a marker an older build carried through untouched
        // while changing the xml describes nothing and is ignored. Absent in a doc written before 1.5.1, which
        // ActiveCompanionSource then judges by the copy's header name. A plain string, not a nullable pair, because
        // absent, empty and unmatched all mean the same thing to its one reader.
        [JsonPropertyName("xmlSource"), JsonPropertyOrder(48)]
        public string XmlSource;

        // The on-screen pet mix: how many pets of each type to spawn/restore. id "" = the active/
        // default pet (the one described by Xml above); other ids are pet folder ids. Introduced in
        // schema v2; migrated from the single AutoStartPets count for older docs (see Normalize).
        [JsonPropertyName("companions"), JsonPropertyOrder(13)]
        public List<CompanionCountEntry> Pets;

        // Per-pet size overrides: pet id -> scale level (1/2/3). Absent = follow the global ScaleLevel;
        // id "" is the active/default pet. Optional (older docs carry none). Sits alongside the pet mix.
        [JsonPropertyName("companionSizes"), JsonPropertyOrder(14)]
        public List<CompanionSizeEntry> PetSizes;

        // Which monitor a pet TYPE is pinned to. Absent from the list = unpinned, which is the default and
        // means the pet behaves as it always has: it spawns on a random screen and may be relocated off a
        // monitor a fullscreen app has taken. A pin is an explicit instruction and is honoured strictly --
        // a pinned pet HIDES rather than moving, because "put Hornet on monitor 2" is not a preference the
        // app should quietly override the first time a game starts.
        [JsonPropertyName("companionMonitors"), JsonPropertyOrder(36)]
        public List<CompanionMonitorEntry> PetMonitors;

        // UI theme for the settings window: "system" (follow the OS), "light", or "dark". Optional
        // (older docs default to "system" on load).
        [JsonPropertyName("themeMode"), JsonPropertyOrder(15)]
        public string ThemeMode;

        // Audio output device GUID (DirectSound) for host-owned playback; "" = the default device. Optional.
        [JsonPropertyName("audioDeviceId"), JsonPropertyOrder(16)]
        public string AudioDeviceId;

        // Pet type ids whose animation sounds are muted (per-pet sound toggle, B3). Absent from this list =
        // sound on (the default). id "" is the active/default pet. Optional (older docs mute nothing).
        [JsonPropertyName("mutedCompanions"), JsonPropertyOrder(17)]
        public List<string> MutedPets;

        // Pack main members (type ids) whose companions do NOT arrive as an egg (grimoire/06 section 2): the
        // "Arrive as an egg" preference, offered only when the pack's startup member is an egg. Absent from this
        // list = on (the default), the way mutedCompanions records only the exceptions. Optional (older docs: on).
        [JsonPropertyName("companionsNoEggArrival"), JsonPropertyOrder(60)]
        public List<string> EggArrivalOff;

        // The real id of the active/default pet, so per-pet settings (size/sound) key by the actual pet
        // rather than the "" active-slot placeholder. Default = the built-in eSheep. Set when the user picks
        // a pet ("Use"/restore). Optional (older docs default to the built-in).
        [JsonPropertyName("activeCompanionId"), JsonPropertyOrder(18)]
        public string ActivePetId;

        // Delivered startup warnings for this selection's current fallback episode. Store fingerprints only.
        [JsonPropertyName("startupNoticeCauses"), JsonPropertyOrder(61), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string> StartupNoticeCauses;

        // Master "don't say the same message twice in a row" guard, enforced in the host's SayAll so it covers
        // every speaker (AI brain, fortunes, welcome, ...). A Preferences toggle, default ON. Nullable so a
        // doc written before this field existed loads as null (absent) — distinct from an explicit false —
        // and GetSuppressRepeats() treats null as ON. (A plain bool + DefaultValueHandling.Populate defaulted
        // to false in practice, leaving the guard silently disabled.)
        [JsonPropertyName("suppressRepeats"), JsonPropertyOrder(19)]
        public bool? SuppressRepeats;

        // Random-drop cadence: periodically speak an unprompted line (a fortune/insight). Rehomed here out
        // of the retired AiSettings blob (S5c). Nullable so a doc written before this field existed loads as
        // null (absent) — LocalData then one-time-migrates the values from the legacy ai-settings.json; the
        // GetRandomDrop* accessors treat null as the field defaults (off / 15 min / ±3 min).
        [JsonPropertyName("randomDropEnabled"), JsonPropertyOrder(20)]
        public bool? RandomDropEnabled;

        // Two global audio master switches, nullable so a pre-existing settings file defaults them ON (the
        // same reason RandomDropEnabled is nullable): the pet's own <sound> SFX, and module notification
        // sounds (chimes) played through IHost.PlaySound. Off silences that whole category regardless of the
        // finer per-pet mute / per-module toggles.
        [JsonPropertyName("companionSoundsEnabled"), JsonPropertyOrder(30)]
        public bool? PetSoundsEnabled;

        [JsonPropertyName("notificationSoundsEnabled"), JsonPropertyOrder(31)]
        public bool? NotificationSoundsEnabled;

        // When a module's question is first shown by the clock, a companion the user can see also says so in its bubble
        // (app 1.6.0, lane feature/tray-questions). Off by default (owner, 2026-10-15): the card is the question; the
        // bubble line is an opt-in nudge. Nullable like its neighbours, so a file written before 1.6.0 reads as off.
        [JsonPropertyName("questionHeadsUp"), JsonPropertyOrder(49)]
        public bool? QuestionHeadsUp;

        // Full path to the sound the user picked for notifications (IHost.PlayNotificationSound and the
        // Preferences preview). "" or absent = the BUILT-IN chime, which is why this is a plain string and
        // not nullable like the two switches above: there, "absent" had to stay distinguishable from an
        // explicit false. Here absent and empty mean the identical thing, so a null would only add a state
        // every reader has to collapse anyway.
        //
        // A PATH, not the bytes. Copying the file into application data would mean a second copy to keep in
        // step, a size cap to enforce in two places, and a file to remove on reset; a path that has gone
        // stale instead falls back to the built-in at play time, which is the behaviour a vanished chime
        // should have had regardless.
        [JsonPropertyName("notificationSoundPath"), JsonPropertyOrder(47)]
        public string NotificationSoundPath;

        [JsonPropertyName("randomDropMinutes"), JsonPropertyOrder(21)]
        public int? RandomDropMinutes;

        [JsonPropertyName("randomDropJitterMinutes"), JsonPropertyOrder(22)]
        public int? RandomDropJitterMinutes;

        // Which module speaks the FIRST poke of a fresh right-click session ("" = default & random: any
        // registered poke responder may win, including none of them). Stored as a LIST keyed by pet type id
        // rather than a single scalar, because per-pet voices are a planned follow-up (BACKLOG #16) and a
        // scalar here would need a migration to get there; the entry with id "" is the global/all-pets
        // choice, which is the only one today's UI writes. Absent/empty list = the default.
        [JsonPropertyName("triggerSpeech"), JsonPropertyOrder(23)]
        public List<TriggerSpeechEntry> TriggerSpeech;

        // Once a week, ask the content catalog whether an installed module has a newer build (notify only —
        // nothing downloads or installs itself). A Preferences toggle, default ON, and one of the three weekly
        // checks that reach the network without the user asking, which is exactly why it is switchable. The
        // stored key and the field keep their original "monthly" name from the cadence this started with
        // (RA-299): renaming the key would need a migration for a label nobody reads. Nullable for the same
        // reason as SuppressRepeats: a doc written before this field existed must load as "absent" and be
        // treated as ON, not as an explicit false.
        [JsonPropertyName("monthlyModuleUpdateCheck"), JsonPropertyOrder(24)]
        public bool? MonthlyModuleUpdateCheck;

        // Which pet speaks a message addressed to nobody in particular (IHost.SayAll). Empty = the oldest pet
        // on screen. Before this, SayAll drew a bubble on EVERY pet at the same instant, which the ABI's own
        // comment already called out as reading like a bug. Stored as a pet TYPE id, not a live pet handle,
        // because the choice has to survive the pet being removed and re-added.
        [JsonPropertyName("defaultSpeakingCompanion"), JsonPropertyOrder(32)]
        public string DefaultSpeakingPet;

        // Nullable for the same reason as MonthlyModuleUpdateCheck: a doc written before this field existed
        // must read as "absent" and be treated as ON, not as an explicit false.
        [JsonPropertyName("appUpdateCheck"), JsonPropertyOrder(33)]
        public bool? AppUpdateCheck;

        // The throttle and the cache for that check, so a launch does not hit the network more than once a
        // day and the footer can show a known-newer version without waiting on (or needing) a request.
        [JsonPropertyName("appUpdateLastCheckUtc"), JsonPropertyOrder(34)]
        public string AppUpdateLastCheckUtc;

        [JsonPropertyName("appUpdateLatestVersion"), JsonPropertyOrder(35)]
        public string AppUpdateLatestVersion;

        // The same throttle-and-cache shape as appUpdate*, for modules and pets.
        //
        // Caching the RESULT and not just the timestamp is the whole point. The module check already existed
        // and already ran, but it threw its findings away and only raised a balloon, so the Modules pane
        // still knew nothing when you opened it and you still had to press a button. A pane can only render
        // an update the instant it opens if the last answer is written down.
        //
        // Compact single strings rather than lists: these are a cache, not user data. Nothing else reads
        // them, a stale or malformed entry costs one redundant network check, and a List<T> would need its
        // own equality and clone helpers in three more places (see PetMonitorsEqual/ClonePetMonitors).
        [JsonPropertyName("moduleUpdateLastCheckUtc"), JsonPropertyOrder(37)]
        public string ModuleUpdateLastCheckUtc;

        // moduleUpdateOffers (order 38) and companionUpdateStaleIds (order 41) were REMOVED
        // 2026-09-17. Both were written on every update check and read by nothing: their getters had
        // zero call sites while their *LastCheckUtc twins are read, which is what made each pair look
        // symmetric. They were visible in the user's settings.json and looked like the data source
        // for an update badge; the pane and the notification both read the live scan instead, so
        // anyone debugging "why doesn't the badge show the offer" would have chased a write-only
        // string.
        //
        // The orders are deliberately NOT renumbered. JsonPropertyOrder controls serialisation order
        // only, a gap in it means nothing, and shifting every later field would churn the key order
        // in every user's file for no reason. An old file that still carries either key loads fine:
        // System.Text.Json ignores unknown properties, so the orphan sits there inert until the file
        // is next rewritten.

        // Nullable for the same reason as the two above it: a doc written before this field existed must
        // read as absent and be treated as ON, not as an explicit false.
        [JsonPropertyName("companionUpdateCheck"), JsonPropertyOrder(39)]
        public bool? PetUpdateCheck;

        [JsonPropertyName("companionUpdateLastCheckUtc"), JsonPropertyOrder(40)]
        public string PetUpdateLastCheckUtc;

        // Nullable, absent-reads-as-ON, for the same reason as the update checks above: the log is the only
        // record of a fault nobody predicted, so a doc written before this field existed must keep logging
        // rather than silently stop. Turning it OFF is a deliberate act, and the pane says what is recorded.
        [JsonPropertyName("diagnosticLog"), JsonPropertyOrder(42)]
        public bool? DiagnosticLog;

        // Kilobytes, not megabytes: the useful content is one launch's worth of startup lines, and a cap
        // small enough to attach to an issue is worth more than one that holds a week of history.
        [JsonPropertyName("diagnosticLogMaxKilobytes"), JsonPropertyOrder(43)]
        public int DiagnosticLogMaxKilobytes = 512;

        // How many files to keep, current included. Two means "this run and the one before", which is the
        // minimum that survives the reflex of restarting an app whose tray icon vanished.
        [JsonPropertyName("diagnosticLogKeep"), JsonPropertyOrder(44)]
        public int DiagnosticLogKeep = 2;

        // "Modules;Tray", categories NOT to record. Muted rather than enabled so that absent means
        // everything, which is what a fresh install should mean.
        [JsonPropertyName("diagnosticLogMutedCategories"), JsonPropertyOrder(45)]
        public string DiagnosticLogMutedCategories;

        // "aibrain;fortunes", module ids whose own log lines are dropped. Same polarity and same reason:
        // absent means every module is recorded, so a module author gets output without configuring first.
        [JsonPropertyName("diagnosticLogMutedModules"), JsonPropertyOrder(46)]
        public string DiagnosticLogMutedModules;

        // A tick-clock companion's per-type switches (lane feature/shimeji-host-settings, grimoire/06 section 2):
        // Breeding, Transients, Transformation, WindowActions, and "toggle:<id>" for each of the type's header
        // toggles. Only a choice the user made is here; a switch absent from the list follows its default (the
        // lifecycle switches on, window actions off, a toggle its own `default`), which the runtime knows and this
        // document does not. Keyed by companion type id, as the source keys them by image set.
        [JsonPropertyName("companionSwitches"), JsonPropertyOrder(50)]
        public List<CompanionSwitchEntry> CompanionSwitches;

        // Keep in sync with CompanionCatalog.BuiltInPetId (which AppSettingsStore can't reference — it compiles
        // into the SecureDownload-free CoreTests set).
        internal const string DefaultActivePetId = "eSheep";

        // System.Text.Json requires the extension-data sink to be a PROPERTY (a field is rejected). Kept
        // non-null with an Ordinal comparer so deserialization adds unknown fields into this instance
        // (preserving the comparer), which is what round-trips a future-schema doc's unknown data.
        [JsonExtensionData]
        public Dictionary<string, JsonElement> ExtensionData { get; set; } =
            new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        public static AppSettingsDocument CreateDefault()
        {
            return new AppSettingsDocument
            {
                SchemaVersion = CurrentSchemaVersion,
                Volume = 0.3,
                ScaleLevel = 1,
                AutoStartPets = 1,
                MultiScreen = false,
                WindowForeground = false,
                StealTaskbarFocus = false,
                SpeechEnabled = true,
                SpeechDurationSeconds = 6,
                Xml = "",
                Images = "",
                Icon = "",
                XmlSource = "",
                Pets = new List<CompanionCountEntry>(),
                PetSizes = new List<CompanionSizeEntry>(),
                PetMonitors = new List<CompanionMonitorEntry>(),
                ThemeMode = "system",
                AudioDeviceId = "",
                MutedPets = new List<string>(),
                EggArrivalOff = new List<string>(),
                ActivePetId = DefaultActivePetId,
                SuppressRepeats = true,
                RandomDropEnabled = false,
                PetSoundsEnabled = true,
                NotificationSoundsEnabled = true,
                NotificationSoundPath = "",
                QuestionHeadsUp = false,
                RandomDropMinutes = 15,
                RandomDropJitterMinutes = 3,
                MonthlyModuleUpdateCheck = true,
                DefaultSpeakingPet = "",
                AppUpdateCheck = true,
                AppUpdateLastCheckUtc = "",
                AppUpdateLatestVersion = "",
                ModuleUpdateLastCheckUtc = "",
                PetUpdateCheck = true,
                PetUpdateLastCheckUtc = "",
                DiagnosticLog = true,
                DiagnosticLogMaxKilobytes = 512,
                DiagnosticLogKeep = 2,
                DiagnosticLogMutedCategories = "",
                DiagnosticLogMutedModules = "",
                TriggerSpeech = new List<TriggerSpeechEntry>(),
                CompanionSwitches = new List<CompanionSwitchEntry>()
            };
        }

        /// <summary>Upgrade known older schemas and clamp every externally persisted range.</summary>
        public bool Normalize()
        {
            bool changed = false;
            int originalSchema = SchemaVersion;

            if (SchemaVersion < CurrentSchemaVersion)   // covers legacy v0 and v1 docs
            {
                SchemaVersion = CurrentSchemaVersion;
                changed = true;
            }

            if (double.IsNaN(Volume) || double.IsInfinity(Volume))
            {
                Volume = 0.3;
                changed = true;
            }
            double volume = Math.Max(0.0, Math.Min(1.0, Volume));
            if (Math.Abs(volume - Volume) > double.Epsilon)
            {
                Volume = volume;
                changed = true;
            }
            int scale = ScalePolicy.ClampLevel(ScaleLevel);
            if (scale != ScaleLevel) { ScaleLevel = scale; changed = true; }
            if (ScalePercent != 0)                      // 0 = follow the legacy level; else clamp to 25..400
            {
                int pct = ScalePolicy.ClampPercent(ScalePercent);
                if (pct != ScalePercent) { ScalePercent = pct; changed = true; }
            }
            int pets = Math.Max(1, Math.Min(MaximumAutoStartPets, AutoStartPets));
            if (pets != AutoStartPets) { AutoStartPets = pets; changed = true; }
            int speech = Math.Max(2, Math.Min(30, SpeechDurationSeconds));
            if (speech != SpeechDurationSeconds)
            {
                SpeechDurationSeconds = speech;
                changed = true;
            }
            changed |= NormalizePayload(ref Xml, MaximumXmlBytes, MaximumXmlBytes);
            changed |= NormalizePayload(
                ref Images,
                MaximumLegacyImageCharacters,
                MaximumLegacyImageCharacters);
            changed |= NormalizePayload(
                ref Icon,
                MaximumLegacyIconCharacters,
                MaximumLegacyIconCharacters);

            // Upgrading a pre-v2 doc: seed the on-screen pet mix from the old single count so the first
            // launch after upgrade restores the same number of pets (id "" = the active/default pet).
            // AutoStartPets is already clamped above.
            if (originalSchema < 2 && (Pets == null || Pets.Count == 0))
            {
                Pets = new List<CompanionCountEntry> { new CompanionCountEntry { Id = "", Count = AutoStartPets } };
                changed = true;
            }
            changed |= NormalizePetMix();
            changed |= NormalizePetSizes();
            changed |= NormalizePetMonitors();
            changed |= NormalizeCompanionSwitches();
            changed |= NormalizeTriggerSpeech();
            string theme = NormalizeThemeMode(ThemeMode);
            if (!string.Equals(theme, ThemeMode, StringComparison.Ordinal)) { ThemeMode = theme; changed = true; }
            string device = NormalizeAudioDeviceId(AudioDeviceId);
            if (!string.Equals(device, AudioDeviceId, StringComparison.Ordinal)) { AudioDeviceId = device; changed = true; }
            string sound = NormalizeNotificationSoundPath(NotificationSoundPath);
            if (!string.Equals(sound, NotificationSoundPath, StringComparison.Ordinal)) { NotificationSoundPath = sound; changed = true; }
            changed |= NormalizeMutedPets();
            changed |= NormalizeEggArrivalOff();
            string active = NormalizeActivePetId(ActivePetId);
            if (!string.Equals(active, ActivePetId, StringComparison.Ordinal)) { ActivePetId = active; changed = true; }
            changed |= NormalizeRandomDrop();
            return changed;
        }

        // Clamp the random-drop cadence to the same bounds the old AiSettings enforced (center 1..9999,
        // jitter 0..center-1 so the interval stays positive). Only touches present values — null means
        // "absent, awaiting LocalData's one-time migration" and is deliberately left null.
        private bool NormalizeRandomDrop()
        {
            bool changed = false;
            if (RandomDropMinutes.HasValue)
            {
                int m = Math.Max(1, Math.Min(9999, RandomDropMinutes.Value));
                if (m != RandomDropMinutes.Value) { RandomDropMinutes = m; changed = true; }
            }
            if (RandomDropJitterMinutes.HasValue)
            {
                int center = RandomDropMinutes ?? 15;
                int j = Math.Max(0, Math.Min(center - 1, RandomDropJitterMinutes.Value));
                if (j != RandomDropJitterMinutes.Value) { RandomDropJitterMinutes = j; changed = true; }
            }
            return changed;
        }

        // The active pet id must name a real pet, so an empty/unsafe value falls back to the built-in
        // (unlike the "" that means "the active slot" in the pet mix / muted list).
        internal static string NormalizeActivePetId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return DefaultActivePetId;
            id = id.Trim();
            if (id.Length > MaximumPetIdLength) return DefaultActivePetId;
            foreach (char c in id)
                if (c == '/' || c == '\\' || c == ':' || char.IsControl(c)) return DefaultActivePetId;
            return id;
        }

        // Validate the muted-pets list: drop null/unsafe ids, dedupe (case-insensitive), cap the count.
        private bool NormalizeMutedPets()
        {
            List<string> original = MutedPets;
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (MutedPets != null)
                foreach (string raw in MutedPets)
                {
                    string id = raw ?? "";
                    if (!IsAcceptablePetId(id) || !seen.Add(id)) continue;
                    if (result.Count >= MaximumPetSizeEntries) break;
                    result.Add(id);
                }
            MutedPets = result;
            if (original == null) return true;
            if (original.Count != result.Count) return true;
            for (int i = 0; i < result.Count; i++)
                if (!string.Equals(original[i] ?? "", result[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // The egg-arrival exceptions: the muted list's rule (safe ids, case-insensitive dedupe, capped), with "" (the
        // active slot) refused, since a pack member is always named by its own type id.
        private bool NormalizeEggArrivalOff()
        {
            List<string> original = EggArrivalOff;
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (EggArrivalOff != null)
                foreach (string raw in EggArrivalOff)
                {
                    string id = raw ?? "";
                    if (id.Length == 0 || !IsAcceptablePetId(id) || !seen.Add(id)) continue;
                    if (result.Count >= MaximumPetSizeEntries) break;
                    result.Add(id);
                }
            EggArrivalOff = result;
            if (original == null) return true;
            if (original.Count != result.Count) return true;
            for (int i = 0; i < result.Count; i++)
                if (!string.Equals(original[i] ?? "", result[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Normalize the audio device id: null/whitespace/over-long -> "" (the default device).</summary>
        internal static string NormalizeAudioDeviceId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "";
            id = id.Trim();
            return id.Length > 128 ? "" : id;
        }

        /// <summary>
        /// The chosen notification sound. Blank, over-long, control-character-bearing and relative paths
        /// all collapse to "" = the built-in chime, so nothing downstream has to reason about a half-valid
        /// path. Relative is refused rather than resolved because it would resolve against the process
        /// working directory, which for a shell-launched app is wherever the user happened to be.
        ///
        /// Deliberately NOT an existence check, even though it is the obvious one to add here. Normalize
        /// runs on every LOAD, so a file on a network share that had not reconnected yet — or a USB drive,
        /// or a profile still syncing — would have the user's choice quietly erased by whichever launch
        /// happened to be early, with nothing on screen to explain it. Whether the bytes are playable is
        /// answered where the user can be told: at pick time, and as a fallback at play time.
        /// </summary>
        internal static string NormalizeNotificationSoundPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            path = path.Trim();
            if (path.Length > MaximumNotificationSoundPathLength) return "";
            foreach (char c in path) if (char.IsControl(c)) return "";
            try { if (!Path.IsPathRooted(path)) return ""; }
            catch { return ""; }
            return path;
        }

        /// <summary>Clamp the settings-window theme to one of "system" / "light" / "dark" (default system).</summary>
        internal static string NormalizeThemeMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return "system";
            switch (mode.Trim().ToLowerInvariant())
            {
                case "light": return "light";
                case "dark": return "dark";
                default: return "system";
            }
        }

        // Validate the persisted pet mix on every load: drop null/unsafe-id entries, clamp each count
        // to [1, MaximumOnScreenPets], dedupe by id (summing counts), then cap the running total across
        // all types to MaximumOnScreenPets. Deliberately does NOT call SecureDownload.IsSafeId (the core
        // regression test project does not compile it); the runtime load path applies the full safe-id
        // check where files are actually opened. id "" (the active/default pet) is allowed.
        private bool NormalizePetMix()
        {
            List<CompanionCountEntry> original = Pets;
            var merged = new List<CompanionCountEntry>();
            var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (Pets != null)
            {
                foreach (CompanionCountEntry entry in Pets)
                {
                    if (entry == null) continue;
                    string id = entry.Id ?? "";
                    if (!IsAcceptablePetId(id)) continue;
                    int count = Math.Max(1, Math.Min(MaximumOnScreenPets, entry.Count));
                    int existing;
                    if (indexById.TryGetValue(id, out existing))
                        merged[existing].Count = Math.Min(
                            MaximumOnScreenPets,
                            merged[existing].Count + count);
                    else
                    {
                        indexById[id] = merged.Count;
                        merged.Add(new CompanionCountEntry { Id = id, Count = count });
                    }
                }
            }

            var result = new List<CompanionCountEntry>();
            int total = 0;
            foreach (CompanionCountEntry entry in merged)
            {
                if (total >= MaximumOnScreenPets) break;
                int count = Math.Min(entry.Count, MaximumOnScreenPets - total);
                result.Add(new CompanionCountEntry { Id = entry.Id, Count = count });
                total += count;
            }

            Pets = result;
            return !PetMixEquals(original, result);
        }

        private static bool IsAcceptablePetId(string id)
        {
            if (id == null) return false;
            if (id.Length == 0) return true;                 // the active/default pet
            if (id.Length > MaximumPetIdLength) return false;
            foreach (char c in id)
                if (c == '/' || c == '\\' || c == ':' || char.IsControl(c)) return false;
            return true;
        }

        internal static bool PetMixEquals(List<CompanionCountEntry> a, List<CompanionCountEntry> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                CompanionCountEntry x = a[i], y = b[i];
                if (x == null || y == null) return false;
                if (!string.Equals(x.Id ?? "", y.Id ?? "", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (x.Count != y.Count) return false;
            }
            return true;
        }

        internal static List<CompanionCountEntry> ClonePetMix(List<CompanionCountEntry> source)
        {
            if (source == null) return null;
            var copy = new List<CompanionCountEntry>(source.Count);
            foreach (CompanionCountEntry entry in source)
                copy.Add(entry == null ? null : new CompanionCountEntry { Id = entry.Id, Count = entry.Count });
            return copy;
        }

        // Validate the per-pet size overrides on every load: drop null/unsafe-id entries and any whose
        // level is outside the valid range (out of range means "no override" -> follow the global size),
        // dedupe by id (last wins), then cap the list. Mirrors NormalizePetMix; id "" (active pet) allowed.
        private bool NormalizePetSizes()
        {
            List<CompanionSizeEntry> original = PetSizes;
            var merged = new List<CompanionSizeEntry>();
            var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (PetSizes != null)
            {
                foreach (CompanionSizeEntry entry in PetSizes)
                {
                    if (entry == null) continue;
                    string id = entry.Id ?? "";
                    if (!IsAcceptablePetId(id)) continue;
                    bool hasLevel = entry.Level >= ScalePolicy.MinimumLevel &&
                                    entry.Level <= ScalePolicy.MaximumLevel;
                    bool hasPercent = entry.Percent >= ScalePolicy.MinimumPercent &&
                                      entry.Percent <= ScalePolicy.MaximumPercent;
                    if (!hasLevel && !hasPercent) continue;                 // absence = follow global
                    int level = hasLevel ? entry.Level : 0;
                    int percent = hasPercent ? entry.Percent : 0;
                    int existing;
                    if (indexById.TryGetValue(id, out existing))
                    {
                        merged[existing].Level = level;                     // last wins
                        merged[existing].Percent = percent;
                    }
                    else
                    {
                        indexById[id] = merged.Count;
                        merged.Add(new CompanionSizeEntry { Id = id, Level = level, Percent = percent });
                    }
                }
            }

            List<CompanionSizeEntry> result = merged.Count > MaximumPetSizeEntries
                ? merged.GetRange(0, MaximumPetSizeEntries)
                : merged;
            PetSizes = result;
            return !PetSizesEqual(original, result);
        }

        // Validate the per-pet monitor pins on every load, as every other persisted list is (RA-300): drop
        // null entries, unsafe or empty ids (a pin is keyed by a real pet type; SetPetMonitor refuses "") and
        // negative displays (negative is "unpinned", which is absence), dedupe by id case-insensitively with
        // the last entry winning (SetPetMonitor's own rule), then cap the list. The display's UPPER bound is
        // deliberately not checked here: it is validated against the live screen list at READ time, so a pin to
        // an unplugged monitor survives the unplugging and returns with the screen. Until 2026-10-01 this list
        // was the only one Normalize left alone, while GetPetMonitor scans it per spawn and per fullscreen tick.
        private bool NormalizePetMonitors()
        {
            List<CompanionMonitorEntry> original = PetMonitors;
            var merged = new List<CompanionMonitorEntry>();
            var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (PetMonitors != null)
            {
                foreach (CompanionMonitorEntry entry in PetMonitors)
                {
                    if (entry == null) continue;
                    string id = entry.Id ?? "";
                    if (id.Length == 0 || !IsAcceptablePetId(id)) continue;
                    if (entry.Display < 0) continue;                        // negative = unpinned = absent
                    int existing;
                    if (indexById.TryGetValue(id, out existing))
                        merged[existing].Display = entry.Display;            // last wins
                    else
                    {
                        indexById[id] = merged.Count;
                        merged.Add(new CompanionMonitorEntry { Id = id, Display = entry.Display });
                    }
                }
            }

            List<CompanionMonitorEntry> result = merged.Count > MaximumPetSizeEntries
                ? merged.GetRange(0, MaximumPetSizeEntries)
                : merged;
            PetMonitors = result;
            return !PetMonitorsEqual(original, result);
        }

        internal static bool PetMonitorsEqual(List<CompanionMonitorEntry> a, List<CompanionMonitorEntry> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return (a == null ? 0 : a.Count) == (b == null ? 0 : b.Count);
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                CompanionMonitorEntry x = a[i], y = b[i];
                if (x == null || y == null) { if (x != y) return false; continue; }
                if (!string.Equals(x.Id, y.Id, StringComparison.Ordinal) || x.Display != y.Display) return false;
            }
            return true;
        }

        internal static List<CompanionMonitorEntry> ClonePetMonitors(List<CompanionMonitorEntry> source)
        {
            var result = new List<CompanionMonitorEntry>();
            if (source == null) return result;
            foreach (CompanionMonitorEntry entry in source)
                if (entry != null && !string.IsNullOrEmpty(entry.Id))
                    result.Add(new CompanionMonitorEntry { Id = entry.Id, Display = entry.Display });
            return result;
        }

        /// <summary>The longest switch key kept: "toggle:" and a header toggle's id, which the format bounds only by
        /// the document's own size.</summary>
        public const int MaximumCompanionSwitchKeyLength = 160;

        /// <summary>The most switch choices kept, across every type (a type has four named switches and its toggles).</summary>
        public const int MaximumCompanionSwitchEntries = 1024;

        // Validated on every load like the lists above: drop null entries, unsafe or empty type ids, and empty, over-long
        // or control-character keys; dedupe by (type id case-insensitively, key exactly, since toggle ids are
        // case-sensitive) with the last entry winning, the setter's own rule; then cap. The key's meaning is NOT judged
        // here: a toggle a later version of the companion no longer declares is kept, harmless, and is back in force if
        // the toggle returns.
        private bool NormalizeCompanionSwitches()
        {
            List<CompanionSwitchEntry> original = CompanionSwitches;
            var merged = new List<CompanionSwitchEntry>();
            var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            if (CompanionSwitches != null)
            {
                foreach (CompanionSwitchEntry entry in CompanionSwitches)
                {
                    if (entry == null) continue;
                    string id = entry.Id ?? "";
                    if (id.Length == 0 || !IsAcceptablePetId(id)) continue;
                    if (!IsAcceptableSwitchKey(entry.Key)) continue;
                    string identity = id.ToUpperInvariant() + "\n" + entry.Key;
                    int existing;
                    if (indexByKey.TryGetValue(identity, out existing))
                        merged[existing].On = entry.On;                     // last wins
                    else
                    {
                        indexByKey[identity] = merged.Count;
                        merged.Add(new CompanionSwitchEntry { Id = id, Key = entry.Key, On = entry.On });
                    }
                }
            }

            List<CompanionSwitchEntry> result = merged.Count > MaximumCompanionSwitchEntries
                ? merged.GetRange(0, MaximumCompanionSwitchEntries)
                : merged;
            CompanionSwitches = result;
            return !CompanionSwitchesEqual(original, result);
        }

        internal static bool IsAcceptableSwitchKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > MaximumCompanionSwitchKeyLength) return false;
            foreach (char c in key)
                if (char.IsControl(c)) return false;
            return true;
        }

        internal static bool CompanionSwitchesEqual(List<CompanionSwitchEntry> a, List<CompanionSwitchEntry> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return (a == null ? 0 : a.Count) == (b == null ? 0 : b.Count);
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                CompanionSwitchEntry x = a[i], y = b[i];
                if (x == null || y == null) { if (x != y) return false; continue; }
                if (!string.Equals(x.Id, y.Id, StringComparison.Ordinal) ||
                    !string.Equals(x.Key, y.Key, StringComparison.Ordinal) || x.On != y.On) return false;
            }
            return true;
        }

        internal static List<CompanionSwitchEntry> CloneCompanionSwitches(List<CompanionSwitchEntry> source)
        {
            var result = new List<CompanionSwitchEntry>();
            if (source == null) return result;
            foreach (CompanionSwitchEntry entry in source)
                if (entry != null && !string.IsNullOrEmpty(entry.Id))
                    result.Add(new CompanionSwitchEntry { Id = entry.Id, Key = entry.Key, On = entry.On });
            return result;
        }
        internal static bool PetSizesEqual(List<CompanionSizeEntry> a, List<CompanionSizeEntry> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                CompanionSizeEntry x = a[i], y = b[i];
                if (x == null || y == null) return false;
                if (!string.Equals(x.Id ?? "", y.Id ?? "", StringComparison.OrdinalIgnoreCase))
                    return false;
                if (x.Level != y.Level) return false;
                if (x.Percent != y.Percent) return false;
            }
            return true;
        }

        internal static List<CompanionSizeEntry> ClonePetSizes(List<CompanionSizeEntry> source)
        {
            if (source == null) return null;
            var copy = new List<CompanionSizeEntry>(source.Count);
            foreach (CompanionSizeEntry entry in source)
                copy.Add(entry == null ? null : new CompanionSizeEntry { Id = entry.Id, Level = entry.Level, Percent = entry.Percent });
            return copy;
        }

        // Trigger-speech entries mirror the per-pet-size list exactly (bounded, de-duplicated by id with
        // last-wins, dropped when the id is unacceptable). The module id itself is only length-bounded here,
        // not checked against installed modules: a module can be uninstalled and later reinstalled, and
        // silently dropping the choice in between would lose the user's setting. An unresolvable choice is
        // handled at read time (falls back to the default) instead.
        private bool NormalizeTriggerSpeech()
        {
            List<TriggerSpeechEntry> original = TriggerSpeech;
            var merged = new List<TriggerSpeechEntry>();
            var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (TriggerSpeech != null)
            {
                foreach (TriggerSpeechEntry entry in TriggerSpeech)
                {
                    if (entry == null) continue;
                    string id = entry.Id ?? "";
                    // "" is the valid global/all-pets key here (unlike PetSizes, where "" is meaningless).
                    if (id.Length > 0 && !IsAcceptablePetId(id)) continue;
                    string module = (entry.Module ?? "").Trim();
                    if (module.Length > 64) module = module.Substring(0, 64);
                    int existing;
                    if (indexById.TryGetValue(id, out existing))
                        merged[existing].Module = module;                      // last wins
                    else
                    {
                        indexById[id] = merged.Count;
                        merged.Add(new TriggerSpeechEntry { Id = id, Module = module });
                    }
                }
            }

            List<TriggerSpeechEntry> result = merged.Count > MaximumPetSizeEntries
                ? merged.GetRange(0, MaximumPetSizeEntries)
                : merged;
            TriggerSpeech = result;
            return !TriggerSpeechEqual(original, result);
        }

        internal static bool TriggerSpeechEqual(List<TriggerSpeechEntry> a, List<TriggerSpeechEntry> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                TriggerSpeechEntry x = a[i], y = b[i];
                if (x == null || y == null) return false;
                if (!string.Equals(x.Id ?? "", y.Id ?? "", StringComparison.OrdinalIgnoreCase)) return false;
                if (!string.Equals(x.Module ?? "", y.Module ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        internal static List<TriggerSpeechEntry> CloneTriggerSpeech(List<TriggerSpeechEntry> source)
        {
            if (source == null) return null;
            var copy = new List<TriggerSpeechEntry>(source.Count);
            foreach (TriggerSpeechEntry entry in source)
                copy.Add(entry == null ? null : new TriggerSpeechEntry { Id = entry.Id, Module = entry.Module });
            return copy;
        }

        private static bool NormalizePayload(
            ref string value,
            int maximumCharacters,
            int maximumBytes)
        {
            string original = value;
            value = value ?? "";
            try
            {
                if (value.Length > maximumCharacters ||
                    new UTF8Encoding(false, true).GetByteCount(value) > maximumBytes)
                    value = "";
            }
            catch (EncoderFallbackException)
            {
                value = "";
            }
            return !string.Equals(original, value, StringComparison.Ordinal);
        }
    }

    /// <summary>One entry in the on-screen pet mix: a pet type id and how many of it to show.</summary>
    internal sealed class CompanionCountEntry
    {
        [JsonPropertyName("id")]
        public string Id;

        [JsonPropertyName("count")]
        public int Count;
    }

    /// <summary>A pet TYPE pinned to one monitor. Absent = unpinned (spawn anywhere, relocate if covered).</summary>
    internal sealed class CompanionMonitorEntry
    {
        [JsonPropertyName("id")]
        public string Id;

        /// <summary>Zero-based index into Screen.AllScreens. Validated at READ time, never at write time:
        /// monitors are unplugged, and a pin to a screen that is gone must degrade to "unpinned" rather than
        /// hide the pet for ever on a display that does not exist.</summary>
        [JsonPropertyName("display")]
        public int Display;
    }

    /// <summary>One choice the user made for a tick companion type's switch (Breeding, Transients, Transformation,
    /// WindowActions, or "toggle:&lt;id&gt;"). Absent = the switch's default.</summary>
    internal sealed class CompanionSwitchEntry
    {
        [JsonPropertyName("id")]
        public string Id;

        [JsonPropertyName("key")]
        public string Key;

        [JsonPropertyName("on")]
        public bool On;
    }

    /// <summary>One per-pet size override: a pet type id with its legacy scale level (1/2/3) and, since the
    /// size slider, a fractional <see cref="Percent"/> that takes precedence when set. (This summary sat stacked
    /// on CompanionMonitorEntry, naming the level alone, until RA-301.)</summary>
    internal sealed class CompanionSizeEntry
    {
        [JsonPropertyName("id")]
        public string Id;

        [JsonPropertyName("level")]
        public int Level;

        // Fractional size as a PERCENT (25..400). 0 = fall back to Level above. New; older docs carry none.
        [JsonPropertyName("percent")]
        public int Percent;
    }

    /// <summary>One poke-speech source choice: a pet type id ("" = all pets, the only id today's UI writes)
    /// and the module id that should speak its first poke ("" = default &amp; random). Per-pet ids are
    /// reserved for the planned per-pet-voice work (BACKLOG #16) — the shape is here now so that lands
    /// without a settings migration.</summary>
    internal sealed class TriggerSpeechEntry
    {
        [JsonPropertyName("id")]
        public string Id;

        [JsonPropertyName("module")]
        public string Module;
    }

    // An explicit setter names its fields or the keys it controls. Keep them until this write commits or rolls back.
    internal sealed class SettingsWriteIntent
    {
        private readonly HashSet<string> _fields = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _keys = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        internal void AddFields(params string[] fields)
        {
            foreach (string field in fields) _fields.Add(field);
        }

        internal void AddKey(string field, string key)
        {
            HashSet<string> keys;
            if (!_keys.TryGetValue(field, out keys))
            {
                keys = new HashSet<string>(StringComparer.Ordinal);
                _keys.Add(field, keys);
            }
            keys.Add(key);
        }

        internal bool Contains(string field) { return _fields.Contains(field) || _keys.ContainsKey(field); }

        internal HashSet<string> KeysFor(string field)
        {
            HashSet<string> keys;
            return _keys.TryGetValue(field, out keys) ? keys : null;
        }

        // A successful write from another thread supersedes an earlier choice in the still-open batch.
        internal void Except(SettingsWriteIntent newer)
        {
            _fields.ExceptWith(newer._fields);
            foreach (var entry in newer._keys)
            {
                HashSet<string> keys = KeysFor(entry.Key);
                if (keys == null) continue;
                keys.ExceptWith(entry.Value);
                if (keys.Count == 0) _keys.Remove(entry.Key);
            }
        }
    }

    /// <summary>
    /// Atomic JSON settings persistence with a previous-version backup, corrupt-file preservation,
    /// schema migration, and one-time import from the historical DesktopAICompanion.config formats.
    /// </summary>
    internal sealed class AppSettingsStore
    {
        private const int MaximumSettingsFileBytes = 12 * 1024 * 1024;
        private const int ProcessLockTimeoutMilliseconds = 10000;
        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        // The document POCO persists via public FIELDS, so IncludeFields is required (STJ ignores fields
        // otherwise -> a silent empty write). MaxDepth mirrors the old JsonTextReader bound; WriteIndented
        // matches the previous Formatting.Indented; the relaxed encoder keeps raw XML/base64 in xml/images/
        // icon readable (not \uXXXX-escaped). Default null handling is kept on purpose: absent nullable keys
        // load as null and null values are written explicitly, preserving the absent-vs-null distinction the
        // nullable settings (suppressRepeats / randomDrop*) rely on.
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
            WriteIndented = true,
            MaxDepth = 32,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private enum ReadResult
        {
            Missing,
            Loaded,
            Unreadable,
            FutureSchema,
            // The file is there but could not be OPENED or read (marathon 2026-12-01, F-A32): another program holding it
            // open for writing, a denied ACL, a device error. That says nothing about its content, so it is never treated
            // as Unreadable, which keeps a "corrupt" copy, deletes the primary and restores the older backup over it.
            Inaccessible
        }

        // A sync or backup client usually holds settings.json for milliseconds, so the launch read is tried a few times
        // before the session falls back to read-only (F-A32). About half a second in all, only when the open is refused.
        private const int InaccessibleReadAttempts = 5;
        private const int InaccessibleReadRetryMilliseconds = 100;

        private static readonly object ProcessLock = new object();

        private readonly string _filePath;
        private readonly string _backupPath;
        private readonly string _mutexName;
        private readonly IList<string> _legacyFiles;
        private readonly int _processLockTimeoutMilliseconds;
        private bool _writesBlockedByFutureSchema;
        private bool _writesBlockedByLoadFailure;
        private AppSettingsDocument _baseline;

        // FilePath was here: a public getter no caller, test or tool ever read (RA-304). The callers that
        // construct a store already hold the path they gave it.
        public string BackupPath { get { return _backupPath; } }
        public string LastRecoveryFile { get; private set; }
        public string LastLoadWarning { get; private set; }
        /// <summary>
        /// What the last Load did about an UNREADABLE settings.json: where the rejected file was kept and what the
        /// session runs on instead (the backup, an earlier version's settings, or the defaults); null when the primary
        /// read cleanly or was missing. Separate from <see cref="LastLoadWarning"/> on purpose (N-audit-1106-032):
        /// that one says storage is unavailable and changes may not be saved, which is false here, since the store
        /// wrote the recovered document back and saves normally. Until this existed the path said nothing at all, and
        /// a user whose settings had just been reset to defaults had no way to learn the file was kept.
        /// </summary>
        public string LastRecoveryNotice { get; private set; }
        public bool IsReadOnlyFallback { get { return _writesBlockedByLoadFailure; } }
        /// <summary>
        /// Why the last <see cref="Save(AppSettingsDocument)"/> refused, naming the file, when it refused because settings.json
        /// is there but cannot be read (N-settings-unreadable-refusal-01); null after any other outcome. Until this existed the
        /// refusal was a bare false, so every caller said "could not be saved" or nothing, and none said which file to look at.
        /// LocalData carries it up to the callers (<see cref="LocalData.LastSaveRefusal"/>). Per thread: the save that set it
        /// ran on the reading thread, so a background writer's refusal is never read as another operation's.
        /// </summary>
        public string LastSaveRefusal { get { return t_lastSaveRefusal; } private set { t_lastSaveRefusal = value; } }

        [ThreadStatic] private static string t_lastSaveRefusal;

        /// <summary>The words <see cref="LastSaveRefusal"/> holds for an unreadable settings file at <paramref name="path"/>.
        /// A claim about the settings file only (another store, such as the Run-at-startup value, may have been written), and
        /// a restart only tries to keep a copy (PreserveCorruptPrimary is best-effort).</summary>
        internal static string UnreadableSaveRefusal(string path)
        {
            return "The settings file could not be read, so this change was not written to it: " + path +
                ". Correct or remove that file, or restart DesktopAICompanion: a restart tries to keep a copy of that file, then" +
                " recovers from the backup copy, or else from an earlier version's settings or the defaults.";
        }

        public AppSettingsStore(string filePath, IEnumerable<string> legacyFiles)
            : this(
                filePath,
                legacyFiles,
                ProcessLockTimeoutMilliseconds)
        {
        }

        internal AppSettingsStore(
            string filePath,
            IEnumerable<string> legacyFiles,
            int processLockTimeoutMilliseconds)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Settings path is required.", "filePath");
            if (!AppPaths.IsFullyQualifiedPath(filePath))
                throw new ArgumentException("Settings path must be absolute.", "filePath");
            if (processLockTimeoutMilliseconds < 1 ||
                processLockTimeoutMilliseconds > 60 * 60 * 1000)
                throw new ArgumentOutOfRangeException(
                    "processLockTimeoutMilliseconds");

            _filePath = Path.GetFullPath(filePath);
            _backupPath = _filePath + ".bak";
            _mutexName = BuildMutexName(_filePath);
            _processLockTimeoutMilliseconds =
                processLockTimeoutMilliseconds;
            _legacyFiles = new List<string>();
            if (legacyFiles != null)
            {
                foreach (string path in legacyFiles)
                {
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    try { AddUnique(_legacyFiles, Path.GetFullPath(path)); }
                    catch { }
                }
            }
        }

        public AppSettingsDocument Load()
        {
            lock (ProcessLock)
            {
                LastLoadWarning = null;
                LastRecoveryNotice = null;
                try
                {
                    AppSettingsDocument loaded =
                        WithFileLock(LoadCore);
                    _writesBlockedByLoadFailure = false;
                    return loaded;
                }
                catch (Exception ex)
                {
                    _writesBlockedByLoadFailure = true;
                    AppSettingsDocument fallback =
                        Clone(_baseline) ??
                        AppSettingsDocument.CreateDefault();
                    fallback.Normalize();
                    LastLoadWarning =
                        "Settings storage is unavailable. DesktopAICompanion is using " +
                        "an in-memory read-only fallback for this session. " +
                        ex.Message;
                    return fallback;
                }
            }
        }

        public bool Save(AppSettingsDocument settings) { return Save(settings, null); }

        internal bool Save(AppSettingsDocument settings, SettingsWriteIntent writes)
        {
            if (settings == null) return false;
            lock (ProcessLock)
            {
                LastSaveRefusal = null;
                if (_writesBlockedByLoadFailure) return false;
                try
                {
                    return WithFileLock(delegate { return SaveMerged(settings, writes); });
                }
                catch
                {
                    return false;
                }
            }
        }

        private AppSettingsDocument LoadCore()
        {
            _writesBlockedByFutureSchema = false;
            AppSettingsDocument loaded;
            bool changed;

            ReadResult primaryResult = TryRead(_filePath, out loaded, out changed);
            for (int attempt = 1; primaryResult == ReadResult.Inaccessible && attempt < InaccessibleReadAttempts; attempt++)
            {
                System.Threading.Thread.Sleep(InaccessibleReadRetryMilliseconds);
                primaryResult = TryRead(_filePath, out loaded, out changed);
            }
            // Still held: the file is left exactly as it is and Load takes its read-only fallback, which says that changes
            // may not be saved this session (F-A32). Nothing is called corrupt and the backup is not written over it.
            if (primaryResult == ReadResult.Inaccessible)
                throw new IOException(
                    "The settings file could not be opened for reading (another program may be holding it open), " +
                    "so it was left untouched: " + _filePath);
            if (primaryResult == ReadResult.Loaded)
            {
                if (changed)
                    SaveDuringLoad(
                        loaded,
                        "Normalized settings could not be persisted.");
                _baseline = Clone(loaded);
                return loaded;
            }
            if (primaryResult == ReadResult.FutureSchema)
                return AdoptFutureSchemaReadOnly(loaded);

            // Null unless settings.json was there and unreadable; then each way out below says which source replaced it.
            bool primaryUnreadable = primaryResult == ReadResult.Unreadable;
            string preserved = primaryUnreadable ? PreserveCorruptPrimary() : null;

            ReadResult backupResult = TryRead(_backupPath, out loaded, out changed);
            if (backupResult == ReadResult.Loaded)
            {
                if (primaryUnreadable)
                    NoteRecovery(preserved, "restored them from the backup copy (" + _backupPath + ")");
                SaveDuringLoad(
                    loaded,
                    "Recovered settings could not be restored to the primary file.");
                _baseline = Clone(loaded);
                return loaded;
            }
            if (backupResult == ReadResult.FutureSchema)
            {
                if (primaryUnreadable)
                    NoteRecovery(preserved, "is reading the backup copy, which a newer version wrote");
                return AdoptFutureSchemaReadOnly(loaded);
            }

            if (LegacySettingsReader.TryRead(_legacyFiles, out loaded))
            {
                if (primaryUnreadable)
                    NoteRecovery(preserved, "imported the settings an earlier version left behind");
                loaded.Normalize();
                SaveDuringLoad(
                    loaded,
                    "Migrated settings could not be persisted.");
                _baseline = Clone(loaded);
                return loaded;
            }

            if (primaryUnreadable)
                NoteRecovery(preserved, "started again from the default settings, because the backup copy could not be used either");
            loaded = AppSettingsDocument.CreateDefault();
            SaveDuringLoad(
                loaded,
                "Default settings could not be persisted.");
            _baseline = Clone(loaded);
            return loaded;
        }

        /// <summary>
        /// A document a NEWER build wrote (primary or backup) is read and never written this session, and the
        /// user is told. SAID OUT LOUD, like the read-only fallback: both paths block every write for the whole
        /// session, and only that one told anyone until 2026-09-26. A newer build writes schemaVersion 3, and
        /// going back to this one then left the user changing settings, watching several controls report
        /// success (they discard SaveMerged's false), and finding everything reverted, with nothing anywhere
        /// saying why. One body for the two read paths (RA-303); it was pasted twice.
        ///
        /// The advice names BOTH files (N-audit-1106-256). It used to say "move the file aside" and name settings.json
        /// only, but every save by the newer build rotates its previous document into settings.json.bak, so after its
        /// second save the backup is newer-schema too: a user who moved settings.json aside came straight back here,
        /// through the backup read in LoadCore, to the same read-only session and a warning naming a file that was no
        /// longer there.
        /// </summary>
        private AppSettingsDocument AdoptFutureSchemaReadOnly(AppSettingsDocument loaded)
        {
            _writesBlockedByFutureSchema = true;
            LastLoadWarning =
                "These settings were written by a NEWER version of DesktopAICompanion "
                + "(schema " + loaded.SchemaVersion.ToString(CultureInfo.InvariantCulture)
                + "; this build understands "
                + AppSettingsDocument.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)
                + "). They are being READ but nothing will be SAVED this session, so that "
                + "the newer file is not damaged. Install the newer version again, or move "
                + "both settings files aside to start fresh: "
                + _filePath + " and its backup " + _backupPath;
            _baseline = Clone(loaded);
            return loaded;
        }

        private void SaveDuringLoad(
            AppSettingsDocument settings,
            string warning)
        {
            if (!SaveCore(settings) &&
                string.IsNullOrEmpty(LastLoadWarning))
                LastLoadWarning = warning;
        }

        private bool SaveMerged(AppSettingsDocument settings, SettingsWriteIntent writes)
        {
            if (_writesBlockedByFutureSchema ||
                settings.SchemaVersion > AppSettingsDocument.CurrentSchemaVersion)
                return false;

            AppSettingsDocument existing;
            bool changed;
            ReadResult result = TryRead(_filePath, out existing, out changed);
            if (result == ReadResult.FutureSchema)
            {
                _writesBlockedByFutureSchema = true;
                return false;
            }
            // A file that could not be opened cannot be merged with, and writing this caller's document whole over it
            // would drop every field another instance saved (F-A32). The save fails and says so.
            if (result == ReadResult.Inaccessible) return false;
            // Replacing malformed settings would rotate them over the last good backup. Load owns recovery. The refusal names
            // the file, so the caller can say which one to look at (N-settings-unreadable-refusal-01).
            if (result == ReadResult.Unreadable) LastSaveRefusal = UnreadableSaveRefusal(_filePath);
            if (result == ReadResult.Unreadable) return false;

            settings.Normalize();
            AppSettingsDocument target =
                result == ReadResult.Loaded ? existing : Clone(settings);
            string durableSettingsJson = null;
            if (result == ReadResult.Loaded)
            {
                // Compare values under the lease, before the merge edits this document in place. If TryRead
                // repaired a value, the normalized snapshot still needs to be written back to disk.
                if (writes != null && !changed)
                    durableSettingsJson = JsonSerializer.Serialize(existing, JsonOptions);
                target.Normalize();
                MergeChangedFields(settings, _baseline, target, writes);
                // The merged lists as the merge left them, before the caps (F-A37 rework): what both checks below protect.
                AppSettingsDocument merged = Clone(target);
                // The merged document again (marathon 2026-12-01, F-B18): each side was normalized alone, but a pair with
                // an invariant between its fields can arrive half from each, as the random-drop interval and its jitter do.
                target.Normalize();
                // A merged list that Normalize then cut or altered fails the save, with the file left exactly as it was,
                // rather than answering true for a partial write (F-A37 review and rework, the lead's rulings). Checked in two
                // halves, each with its own killing mutation: the changes this caller asked for, then every other entry of
                // the merged list, which is the other instance's (8a33755a checked only the first, so at 15 of 16 pets a
                // caller raising its own pet to 16 cut the other instance's alpha and still answered true).
                if (!KeepsListChanges(settings, _baseline, target)) return false;
                if (!KeepsOtherListEntries(settings, _baseline, merged, target)) return false;
            }

            if (!SaveCore(target, durableSettingsJson)) return false;

            // The baseline follows the values this caller observed/wrote, not unrelated fields
            // merged from another process. A later save therefore changes only newly edited fields.
            _baseline = Clone(settings);
            return true;
        }

        private ReadResult TryRead(
            string path,
            out AppSettingsDocument settings,
            out bool changed)
        {
            settings = null;
            changed = false;
            try
            {
                if (!File.Exists(path)) return ReadResult.Missing;
                string json = ReadBoundedUtf8(path, MaximumSettingsFileBytes);
                settings = JsonSerializer.Deserialize<AppSettingsDocument>(json, JsonOptions);
                if (settings == null) return ReadResult.Unreadable;
                if (settings.SchemaVersion > AppSettingsDocument.CurrentSchemaVersion)
                {
                    // Use the fields this version understands for the current session, but never
                    // rewrite a document owned by a newer version and discard its unknown data.
                    settings.Normalize();
                    return ReadResult.FutureSchema;
                }
                changed = settings.Normalize();
                return ReadResult.Loaded;
            }
            catch (FileNotFoundException)
            {
                settings = null;
                return ReadResult.Missing;
            }
            catch (DirectoryNotFoundException)
            {
                settings = null;
                return ReadResult.Missing;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // The open or the read failed, not the content (F-A32). The size limit and the strict decoder throw
                // InvalidDataException and DecoderFallbackException, which are not IOExceptions, so they stay Unreadable.
                settings = null;
                return ReadResult.Inaccessible;
            }
            catch
            {
                settings = null;
                return ReadResult.Unreadable;
            }
        }

        /// <summary>How many durable writes this store has completed. A self-test seam for the write
        /// coalescing in LocalData (F361): the saving is stated as a COUNT of writes, which this makes
        /// checkable, rather than as a timing.</summary>
        public int DurableWrites { get; private set; }

        private bool SaveCore(AppSettingsDocument settings, string durableSettingsJson = null)
        {
            try
            {
                string json = JsonSerializer.Serialize(settings, JsonOptions);
                // The request was checked under the file lease. An already-durable choice keeps its backup.
                if (string.Equals(json, durableSettingsJson, StringComparison.Ordinal)) return true;
                if (StrictUtf8.GetByteCount(json) > MaximumSettingsFileBytes)
                    return false;
                bool written = AtomicFile.TryWriteAllText(_filePath, json, _backupPath);
                if (written) DurableWrites++;
                return written;
            }
            catch
            {
                return false;
            }
        }

        private static void MergeChangedFields(
            AppSettingsDocument current,
            AppSettingsDocument baseline,
            AppSettingsDocument target,
            SettingsWriteIntent writes)
        {
            bool all = baseline == null;
            bool Wrote(string field) { return writes != null && writes.Contains(field); }
            if (all || current.SchemaVersion != baseline.SchemaVersion)
                target.SchemaVersion = current.SchemaVersion;
            if (all || Wrote(nameof(current.Volume)) || current.Volume != baseline.Volume)
                target.Volume = current.Volume;
            if (all || Wrote(nameof(current.ScaleLevel)) || current.ScaleLevel != baseline.ScaleLevel)
                target.ScaleLevel = current.ScaleLevel;
            // ScalePercent belongs here for the same reason ScaleLevel does, and was the ONE persisted field
            // missing from both this method and Clone. Diffed against all 50 members of the document: every
            // other one appears in both. Nothing in the app writes it today -- it arrives from a hand-edited
            // settings.json or an older build -- so the loss showed up only on the recovery path, where
            // SaveMerged cannot read the old file and clones the in-memory document instead. The value went
            // to 0, which means "follow the legacy level", and every pet without a per-pet override silently
            // reverted to 100% while Save returned true.
            if (all || current.ScalePercent != baseline.ScalePercent)
                target.ScalePercent = current.ScalePercent;
            if (all || Wrote(nameof(current.AutoStartPets)) || current.AutoStartPets != baseline.AutoStartPets)
                target.AutoStartPets = current.AutoStartPets;
            if (all || Wrote(nameof(current.MultiScreen)) || current.MultiScreen != baseline.MultiScreen)
                target.MultiScreen = current.MultiScreen;
            if (all || Wrote(nameof(current.WindowForeground)) || current.WindowForeground != baseline.WindowForeground)
                target.WindowForeground = current.WindowForeground;
            if (all || Wrote(nameof(current.StealTaskbarFocus)) || current.StealTaskbarFocus != baseline.StealTaskbarFocus)
                target.StealTaskbarFocus = current.StealTaskbarFocus;
            if (all || Wrote(nameof(current.SpeechEnabled)) || current.SpeechEnabled != baseline.SpeechEnabled)
                target.SpeechEnabled = current.SpeechEnabled;
            if (all || Wrote(nameof(current.SpeechDurationSeconds)) || current.SpeechDurationSeconds != baseline.SpeechDurationSeconds)
                target.SpeechDurationSeconds = current.SpeechDurationSeconds;
            if (all || Wrote(nameof(current.Xml)) || !string.Equals(current.Xml, baseline.Xml, StringComparison.Ordinal))
                target.Xml = current.Xml;
            if (all || Wrote(nameof(current.Images)) || !string.Equals(current.Images, baseline.Images, StringComparison.Ordinal))
                target.Images = current.Images;
            if (all || Wrote(nameof(current.Icon)) || !string.Equals(current.Icon, baseline.Icon, StringComparison.Ordinal))
                target.Icon = current.Icon;
            if (all || Wrote(nameof(current.XmlSource)) || !string.Equals(current.XmlSource, baseline.XmlSource, StringComparison.Ordinal))
                target.XmlSource = current.XmlSource;
            // The list-valued settings merge PER KEY when another instance has moved the same list since this caller loaded
            // (marathon 2026-12-01, F-A37); see MergeKeyedList.
            // PersistObservedPetMix submits a changed screen snapshot. Merge its per-pet delta so a
            // concurrent addition or removal by another instance survives.
            if (all || !AppSettingsDocument.PetMixEquals(current.Pets, baseline.Pets))
                target.Pets = all || AppSettingsDocument.PetMixEquals(target.Pets, baseline.Pets)
                    ? AppSettingsDocument.ClonePetMix(current.Pets)
                    : MergeKeyedList(current.Pets, baseline.Pets, target.Pets,
                        e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Count == y.Count,
                        e => new CompanionCountEntry { Id = e.Id, Count = e.Count });
            if (all || Wrote(nameof(current.PetSizes)) || !AppSettingsDocument.PetSizesEqual(current.PetSizes, baseline.PetSizes))
                target.PetSizes = all || AppSettingsDocument.PetSizesEqual(target.PetSizes, baseline.PetSizes)
                    ? AppSettingsDocument.ClonePetSizes(current.PetSizes)
                    : MergeKeyedList(current.PetSizes, baseline.PetSizes, target.PetSizes,
                        e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Level == y.Level && x.Percent == y.Percent,
                        e => new CompanionSizeEntry { Id = e.Id, Level = e.Level, Percent = e.Percent },
                        writes?.KeysFor(nameof(current.PetSizes)));
            if (all || Wrote(nameof(current.PetMonitors)) || !AppSettingsDocument.PetMonitorsEqual(current.PetMonitors, baseline.PetMonitors))
                target.PetMonitors = all || AppSettingsDocument.PetMonitorsEqual(target.PetMonitors, baseline.PetMonitors)
                    ? AppSettingsDocument.ClonePetMonitors(current.PetMonitors)
                    : MergeKeyedList(current.PetMonitors, baseline.PetMonitors, target.PetMonitors,
                        e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Display == y.Display,
                        e => new CompanionMonitorEntry { Id = e.Id, Display = e.Display },
                        writes?.KeysFor(nameof(current.PetMonitors)));
            if (all || Wrote(nameof(current.ThemeMode)) || !string.Equals(current.ThemeMode, baseline.ThemeMode, StringComparison.Ordinal))
                target.ThemeMode = current.ThemeMode;
            if (all || Wrote(nameof(current.AudioDeviceId)) || !string.Equals(current.AudioDeviceId, baseline.AudioDeviceId, StringComparison.Ordinal))
                target.AudioDeviceId = current.AudioDeviceId;
            if (all || Wrote(nameof(current.MutedPets)) || !StringListEquals(current.MutedPets, baseline.MutedPets))
                target.MutedPets = all || StringListEquals(target.MutedPets, baseline.MutedPets)
                    ? (current.MutedPets == null ? null : new List<string>(current.MutedPets))
                    : MergeKeyedList(current.MutedPets, baseline.MutedPets, target.MutedPets,
                        id => id.ToUpperInvariant(), (x, y) => true, id => id,
                        writes?.KeysFor(nameof(current.MutedPets)));
            if (all || Wrote(nameof(current.EggArrivalOff)) || !StringListEquals(current.EggArrivalOff, baseline.EggArrivalOff))
                target.EggArrivalOff = all || StringListEquals(target.EggArrivalOff, baseline.EggArrivalOff)
                    ? (current.EggArrivalOff == null ? null : new List<string>(current.EggArrivalOff))
                    : MergeKeyedList(current.EggArrivalOff, baseline.EggArrivalOff, target.EggArrivalOff,
                        id => id.ToUpperInvariant(), (x, y) => true, id => id,
                        writes?.KeysFor(nameof(current.EggArrivalOff)));
            bool activePetChanged = all || !string.Equals(current.ActivePetId, baseline.ActivePetId, StringComparison.OrdinalIgnoreCase);
            if (activePetChanged || Wrote(nameof(current.ActivePetId)))
            {
                if (activePetChanged || !string.Equals(target.ActivePetId, current.ActivePetId, StringComparison.OrdinalIgnoreCase))
                    target.StartupNoticeCauses = null;
                target.ActivePetId = current.ActivePetId;
            }
            if (string.Equals(target.ActivePetId, current.ActivePetId, StringComparison.OrdinalIgnoreCase) &&
                (all || !StringListEquals(current.StartupNoticeCauses, baseline.StartupNoticeCauses)))
                target.StartupNoticeCauses = current.StartupNoticeCauses == null ? null :
                    MergeKeyedList(current.StartupNoticeCauses, all ? null : baseline.StartupNoticeCauses,
                        target.StartupNoticeCauses, hash => hash, (x, y) => true, hash => hash);
            if (all || Wrote(nameof(current.SuppressRepeats)) || current.SuppressRepeats != baseline.SuppressRepeats)
                target.SuppressRepeats = current.SuppressRepeats;
            if (all || Wrote(nameof(current.RandomDropEnabled)) || current.RandomDropEnabled != baseline.RandomDropEnabled)
                target.RandomDropEnabled = current.RandomDropEnabled;
            if (all || Wrote(nameof(current.PetSoundsEnabled)) || current.PetSoundsEnabled != baseline.PetSoundsEnabled)
                target.PetSoundsEnabled = current.PetSoundsEnabled;
            if (all || Wrote(nameof(current.NotificationSoundsEnabled)) || current.NotificationSoundsEnabled != baseline.NotificationSoundsEnabled)
                target.NotificationSoundsEnabled = current.NotificationSoundsEnabled;
            // A new field is only persisted once it is named HERE as well as in Clone: Save reads the file
            // back and copies across the fields that moved, so one that is not listed is silently dropped
            // and Save still returns true. Found by the round-trip assertion in --audio-selftest, which
            // is the only thing between this trap and a setting that never sticks.
            if (all || Wrote(nameof(current.NotificationSoundPath)) || !string.Equals(current.NotificationSoundPath, baseline.NotificationSoundPath, StringComparison.Ordinal))
                target.NotificationSoundPath = current.NotificationSoundPath;
            if (all || Wrote(nameof(current.QuestionHeadsUp)) || current.QuestionHeadsUp != baseline.QuestionHeadsUp)
                target.QuestionHeadsUp = current.QuestionHeadsUp;
            if (all || Wrote(nameof(current.RandomDropMinutes)) || current.RandomDropMinutes != baseline.RandomDropMinutes)
                target.RandomDropMinutes = current.RandomDropMinutes;
            if (all || Wrote(nameof(current.RandomDropJitterMinutes)) || current.RandomDropJitterMinutes != baseline.RandomDropJitterMinutes)
                target.RandomDropJitterMinutes = current.RandomDropJitterMinutes;
            if (all || Wrote(nameof(current.MonthlyModuleUpdateCheck)) || current.MonthlyModuleUpdateCheck != baseline.MonthlyModuleUpdateCheck)
                target.MonthlyModuleUpdateCheck = current.MonthlyModuleUpdateCheck;
            if (all || Wrote(nameof(current.DefaultSpeakingPet)) || !string.Equals(current.DefaultSpeakingPet, baseline.DefaultSpeakingPet, StringComparison.Ordinal))
                target.DefaultSpeakingPet = current.DefaultSpeakingPet;
            if (all || Wrote(nameof(current.AppUpdateCheck)) || current.AppUpdateCheck != baseline.AppUpdateCheck)
                target.AppUpdateCheck = current.AppUpdateCheck;
            if (all || Wrote(nameof(current.AppUpdateLastCheckUtc)) || !string.Equals(current.AppUpdateLastCheckUtc, baseline.AppUpdateLastCheckUtc, StringComparison.Ordinal))
                target.AppUpdateLastCheckUtc = current.AppUpdateLastCheckUtc;
            if (all || Wrote(nameof(current.AppUpdateLatestVersion)) || !string.Equals(current.AppUpdateLatestVersion, baseline.AppUpdateLatestVersion, StringComparison.Ordinal))
                target.AppUpdateLatestVersion = current.AppUpdateLatestVersion;
            if (all || Wrote(nameof(current.ModuleUpdateLastCheckUtc)) || !string.Equals(current.ModuleUpdateLastCheckUtc, baseline.ModuleUpdateLastCheckUtc, StringComparison.Ordinal))
                target.ModuleUpdateLastCheckUtc = current.ModuleUpdateLastCheckUtc;
            if (all || Wrote(nameof(current.PetUpdateCheck)) || current.PetUpdateCheck != baseline.PetUpdateCheck)
                target.PetUpdateCheck = current.PetUpdateCheck;
            if (all || Wrote(nameof(current.PetUpdateLastCheckUtc)) || !string.Equals(current.PetUpdateLastCheckUtc, baseline.PetUpdateLastCheckUtc, StringComparison.Ordinal))
                target.PetUpdateLastCheckUtc = current.PetUpdateLastCheckUtc;
            if (all || Wrote(nameof(current.DiagnosticLog)) || current.DiagnosticLog != baseline.DiagnosticLog)
                target.DiagnosticLog = current.DiagnosticLog;
            if (all || Wrote(nameof(current.DiagnosticLogMaxKilobytes)) || current.DiagnosticLogMaxKilobytes != baseline.DiagnosticLogMaxKilobytes)
                target.DiagnosticLogMaxKilobytes = current.DiagnosticLogMaxKilobytes;
            if (all || Wrote(nameof(current.DiagnosticLogKeep)) || current.DiagnosticLogKeep != baseline.DiagnosticLogKeep)
                target.DiagnosticLogKeep = current.DiagnosticLogKeep;
            if (all || Wrote(nameof(current.DiagnosticLogMutedCategories)) || !string.Equals(current.DiagnosticLogMutedCategories, baseline.DiagnosticLogMutedCategories, StringComparison.Ordinal))
                target.DiagnosticLogMutedCategories = current.DiagnosticLogMutedCategories;
            if (all || Wrote(nameof(current.DiagnosticLogMutedModules)) || !string.Equals(current.DiagnosticLogMutedModules, baseline.DiagnosticLogMutedModules, StringComparison.Ordinal))
                target.DiagnosticLogMutedModules = current.DiagnosticLogMutedModules;
            if (all || Wrote(nameof(current.TriggerSpeech)) || !AppSettingsDocument.TriggerSpeechEqual(current.TriggerSpeech, baseline.TriggerSpeech))
                target.TriggerSpeech = all || AppSettingsDocument.TriggerSpeechEqual(target.TriggerSpeech, baseline.TriggerSpeech)
                    ? AppSettingsDocument.CloneTriggerSpeech(current.TriggerSpeech)
                    : MergeKeyedList(current.TriggerSpeech, baseline.TriggerSpeech, target.TriggerSpeech,
                        e => (e.Id ?? "").ToUpperInvariant(),
                        (x, y) => string.Equals(x.Module ?? "", y.Module ?? "", StringComparison.OrdinalIgnoreCase),
                        e => new TriggerSpeechEntry { Id = e.Id, Module = e.Module },
                        writes?.KeysFor(nameof(current.TriggerSpeech)));
            if (all || Wrote(nameof(current.CompanionSwitches)) || !AppSettingsDocument.CompanionSwitchesEqual(current.CompanionSwitches, baseline.CompanionSwitches))
                target.CompanionSwitches = all || AppSettingsDocument.CompanionSwitchesEqual(target.CompanionSwitches, baseline.CompanionSwitches)
                    ? AppSettingsDocument.CloneCompanionSwitches(current.CompanionSwitches)
                    : MergeKeyedList(current.CompanionSwitches, baseline.CompanionSwitches, target.CompanionSwitches,
                        e => (e.Id ?? "").ToUpperInvariant() + "\n" + (e.Key ?? ""), (x, y) => x.On == y.On,
                        e => new CompanionSwitchEntry { Id = e.Id, Key = e.Key, On = e.On },
                        writes?.KeysFor(nameof(current.CompanionSwitches)));
        }

        /// <summary>
        /// A three-way merge of one list-valued setting, keyed (marathon 2026-12-01, F-A37). Each of these lists is a set of
        /// per-key choices (a pet's mute, size, monitor pin or egg arrival, a poke voice, a type's switch, a mix entry), and
        /// the merge used to copy this caller's WHOLE list over the latest document whenever it differed from the caller's
        /// baseline, so every key another instance changed since this caller loaded was undone: A muted alpha, B muted
        /// bravo, both saves answered true, and only bravo stayed muted. Called only when the latest document's list has
        /// itself moved off this caller's baseline; otherwise the caller's list is taken whole, exactly as before.
        ///
        /// Each key this caller added, removed or changed against its baseline is applied to the latest list: a changed or
        /// re-added key takes the caller's value in the latest list's position, a removed key is left out, an added key is
        /// appended in the caller's order. Every other key keeps the latest list's value and order, including a key the
        /// other instance removed. A key both changed is the caller's, the later writer's, as a scalar field is.
        /// </summary>
        internal static List<T> MergeKeyedList<T>(
            List<T> current, List<T> baseline, List<T> latest,
            Func<T, string> keyOf, Func<T, T, bool> sameValue, Func<T, T> clone,
            HashSet<string> writtenKeys = null) where T : class
        {
            Dictionary<string, T> mine = IndexByKey(current, keyOf);
            Dictionary<string, T> before = IndexByKey(baseline, keyOf);
            var result = new List<T>();
            var placed = new HashSet<string>(StringComparer.Ordinal);
            if (latest != null)
                foreach (T entry in latest)
                {
                    if (entry == null) continue;
                    string key = keyOf(entry);
                    if (!placed.Add(key)) continue;
                    T now, was;
                    bool inMine = mine.TryGetValue(key, out now);
                    bool inBefore = before.TryGetValue(key, out was);
                    bool explicitlyWritten = writtenKeys != null && writtenKeys.Contains(key);
                    bool untouched = !explicitlyWritten && inMine == inBefore && (!inMine || sameValue(now, was));
                    if (untouched) result.Add(clone(entry));
                    else if (inMine) result.Add(clone(now));
                }
            if (current != null)
                foreach (T entry in current)
                {
                    if (entry == null) continue;
                    string key = keyOf(entry);
                    if (placed.Contains(key)) continue;
                    T was;
                    if (before.TryGetValue(key, out was) && sameValue(entry, was) &&
                        (writtenKeys == null || !writtenKeys.Contains(key))) continue;   // the other instance removed it
                    placed.Add(key);
                    result.Add(clone(entry));
                }
            return result;
        }

        /// <summary>
        /// Whether every list change this caller made survived into the document about to be written (F-A37 review). Each
        /// list is capped by Normalize: the pet mix at <see cref="AppSettingsDocument.MaximumOnScreenPets"/> pets in all,
        /// the per-pet lists at their entry counts. A key merge can therefore carry both instances' additions past a cap
        /// that each alone was under (15 of 16 pets, and two instances each adding one), and Normalize then cuts the later
        /// addition off the end while SaveMerged answered true. Every key this caller added or changed against its
        /// baseline must be in the written list with this caller's value, and every key it removed must be absent. One
        /// line per list, with the merge's own keys, so each list's check stands alone.
        /// </summary>
        private static bool KeepsListChanges(AppSettingsDocument current, AppSettingsDocument baseline, AppSettingsDocument written)
        {
            bool all = baseline == null;
            if (!KeepsKeyedChanges(current.Pets, all ? null : baseline.Pets, written.Pets,
                    e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Count == y.Count)) return false;
            if (!KeepsKeyedChanges(current.MutedPets, all ? null : baseline.MutedPets, written.MutedPets,
                    id => id.ToUpperInvariant(), (x, y) => true)) return false;
            if (!KeepsKeyedChanges(current.EggArrivalOff, all ? null : baseline.EggArrivalOff, written.EggArrivalOff,
                    id => id.ToUpperInvariant(), (x, y) => true)) return false;
            if (!KeepsKeyedChanges(current.PetSizes, all ? null : baseline.PetSizes, written.PetSizes,
                    e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Level == y.Level && x.Percent == y.Percent)) return false;
            if (!KeepsKeyedChanges(current.PetMonitors, all ? null : baseline.PetMonitors, written.PetMonitors,
                    e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Display == y.Display)) return false;
            if (!KeepsKeyedChanges(current.TriggerSpeech, all ? null : baseline.TriggerSpeech, written.TriggerSpeech,
                    e => (e.Id ?? "").ToUpperInvariant(),
                    (x, y) => string.Equals(x.Module ?? "", y.Module ?? "", StringComparison.OrdinalIgnoreCase))) return false;
            if (!KeepsKeyedChanges(current.CompanionSwitches, all ? null : baseline.CompanionSwitches, written.CompanionSwitches,
                    e => (e.Id ?? "").ToUpperInvariant() + "\n" + (e.Key ?? ""), (x, y) => x.On == y.On)) return false;
            return true;
        }

        /// <summary>
        /// The other half of the merged list's protection (F-A37 rework): every entry of the merged, not yet normalized,
        /// list whose key this caller did NOT change against its baseline must be in the written list with the same value.
        /// Those entries are the latest document's, so the other instance's; with <see cref="KeepsListChanges"/> the two
        /// halves cover the whole merged list. One line per list, with the merge's own keys.
        /// </summary>
        private static bool KeepsOtherListEntries(AppSettingsDocument current, AppSettingsDocument baseline,
            AppSettingsDocument merged, AppSettingsDocument written)
        {
            bool all = baseline == null;
            if (!KeepsOtherEntries(current.Pets, all ? null : baseline.Pets, merged.Pets, written.Pets,
                    e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Count == y.Count)) return false;
            if (!KeepsOtherEntries(current.MutedPets, all ? null : baseline.MutedPets, merged.MutedPets, written.MutedPets,
                    id => id.ToUpperInvariant(), (x, y) => true)) return false;
            if (!KeepsOtherEntries(current.EggArrivalOff, all ? null : baseline.EggArrivalOff, merged.EggArrivalOff, written.EggArrivalOff,
                    id => id.ToUpperInvariant(), (x, y) => true)) return false;
            if (!KeepsOtherEntries(current.PetSizes, all ? null : baseline.PetSizes, merged.PetSizes, written.PetSizes,
                    e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Level == y.Level && x.Percent == y.Percent)) return false;
            if (!KeepsOtherEntries(current.PetMonitors, all ? null : baseline.PetMonitors, merged.PetMonitors, written.PetMonitors,
                    e => (e.Id ?? "").ToUpperInvariant(), (x, y) => x.Display == y.Display)) return false;
            if (!KeepsOtherEntries(current.TriggerSpeech, all ? null : baseline.TriggerSpeech, merged.TriggerSpeech, written.TriggerSpeech,
                    e => (e.Id ?? "").ToUpperInvariant(),
                    (x, y) => string.Equals(x.Module ?? "", y.Module ?? "", StringComparison.OrdinalIgnoreCase))) return false;
            if (!KeepsOtherEntries(current.CompanionSwitches, all ? null : baseline.CompanionSwitches, merged.CompanionSwitches, written.CompanionSwitches,
                    e => (e.Id ?? "").ToUpperInvariant() + "\n" + (e.Key ?? ""), (x, y) => x.On == y.On)) return false;
            return true;
        }

        private static bool KeepsOtherEntries<T>(List<T> current, List<T> baseline, List<T> merged, List<T> written,
            Func<T, string> keyOf, Func<T, T, bool> sameValue) where T : class
        {
            if (merged == null) return true;
            Dictionary<string, T> mine = IndexByKey(current, keyOf);
            Dictionary<string, T> before = IndexByKey(baseline, keyOf);
            Dictionary<string, T> after = IndexByKey(written, keyOf);
            foreach (T entry in merged)
            {
                if (entry == null) continue;
                string key = keyOf(entry);
                T own, was, now;
                bool inMine = mine.TryGetValue(key, out own);
                bool inBefore = before.TryGetValue(key, out was);
                bool changedByCaller = inMine && (!inBefore || !sameValue(own, was));
                if (changedByCaller) continue;   // the caller's own change: KeepsListChanges' half
                if (!after.TryGetValue(key, out now) || !sameValue(entry, now)) return false;
            }
            return true;
        }

        private static bool KeepsKeyedChanges<T>(List<T> current, List<T> baseline, List<T> written,
            Func<T, string> keyOf, Func<T, T, bool> sameValue) where T : class
        {
            Dictionary<string, T> mine = IndexByKey(current, keyOf);
            Dictionary<string, T> before = IndexByKey(baseline, keyOf);
            Dictionary<string, T> after = IndexByKey(written, keyOf);
            foreach (KeyValuePair<string, T> pair in mine)
            {
                T was, now;
                if (before.TryGetValue(pair.Key, out was) && sameValue(pair.Value, was)) continue;   // not this caller's change
                if (!after.TryGetValue(pair.Key, out now) || !sameValue(pair.Value, now)) return false;
            }
            foreach (string key in before.Keys)
                if (!mine.ContainsKey(key) && after.ContainsKey(key)) return false;
            return true;
        }

        private static Dictionary<string, T> IndexByKey<T>(List<T> list, Func<T, string> keyOf) where T : class
        {
            var index = new Dictionary<string, T>(StringComparer.Ordinal);
            if (list != null)
                foreach (T entry in list)
                    if (entry != null) index[keyOf(entry)] = entry;   // last wins, the normalizers' own rule
            return index;
        }

        internal static bool StringListEquals(List<string> a, List<string> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!string.Equals(a[i] ?? "", b[i] ?? "", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        internal static AppSettingsDocument Clone(AppSettingsDocument source)
        {
            if (source == null) return null;
            Dictionary<string, JsonElement> extension = null;
            if (source.ExtensionData != null)
            {
                extension = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, JsonElement> item in source.ExtensionData)
                    extension[item.Key] = item.Value.Clone();
            }

            return new AppSettingsDocument
            {
                SchemaVersion = source.SchemaVersion,
                Volume = source.Volume,
                ScaleLevel = source.ScaleLevel,
                ScalePercent = source.ScalePercent,
                AutoStartPets = source.AutoStartPets,
                MultiScreen = source.MultiScreen,
                WindowForeground = source.WindowForeground,
                StealTaskbarFocus = source.StealTaskbarFocus,
                SpeechEnabled = source.SpeechEnabled,
                SpeechDurationSeconds = source.SpeechDurationSeconds,
                Xml = source.Xml,
                Images = source.Images,
                Icon = source.Icon,
                XmlSource = source.XmlSource,
                Pets = AppSettingsDocument.ClonePetMix(source.Pets),
                PetSizes = AppSettingsDocument.ClonePetSizes(source.PetSizes),
                PetMonitors = AppSettingsDocument.ClonePetMonitors(source.PetMonitors),
                ThemeMode = source.ThemeMode,
                AudioDeviceId = source.AudioDeviceId,
                MutedPets = source.MutedPets == null ? null : new List<string>(source.MutedPets),
                EggArrivalOff = source.EggArrivalOff == null ? null : new List<string>(source.EggArrivalOff),
                ActivePetId = source.ActivePetId,
                StartupNoticeCauses = source.StartupNoticeCauses == null ? null : new List<string>(source.StartupNoticeCauses),
                SuppressRepeats = source.SuppressRepeats,
                RandomDropEnabled = source.RandomDropEnabled,
                PetSoundsEnabled = source.PetSoundsEnabled,
                NotificationSoundsEnabled = source.NotificationSoundsEnabled,
                NotificationSoundPath = source.NotificationSoundPath,
                QuestionHeadsUp = source.QuestionHeadsUp,
                RandomDropMinutes = source.RandomDropMinutes,
                RandomDropJitterMinutes = source.RandomDropJitterMinutes,
                MonthlyModuleUpdateCheck = source.MonthlyModuleUpdateCheck,
                DefaultSpeakingPet = source.DefaultSpeakingPet,
                AppUpdateCheck = source.AppUpdateCheck,
                AppUpdateLastCheckUtc = source.AppUpdateLastCheckUtc,
                AppUpdateLatestVersion = source.AppUpdateLatestVersion,
                ModuleUpdateLastCheckUtc = source.ModuleUpdateLastCheckUtc,
                PetUpdateCheck = source.PetUpdateCheck,
                PetUpdateLastCheckUtc = source.PetUpdateLastCheckUtc,
                DiagnosticLog = source.DiagnosticLog,
                DiagnosticLogMaxKilobytes = source.DiagnosticLogMaxKilobytes,
                DiagnosticLogKeep = source.DiagnosticLogKeep,
                DiagnosticLogMutedCategories = source.DiagnosticLogMutedCategories,
                DiagnosticLogMutedModules = source.DiagnosticLogMutedModules,
                TriggerSpeech = AppSettingsDocument.CloneTriggerSpeech(source.TriggerSpeech),
                CompanionSwitches = AppSettingsDocument.CloneCompanionSwitches(source.CompanionSwitches),
                ExtensionData = extension
            };
        }

        private T WithFileLock<T>(Func<T> action)
        {
            using (CrossSessionLock.Acquire(
                _mutexName,
                _filePath,
                _processLockTimeoutMilliseconds,
                "settings"))
                return action();
        }

        private static string BuildMutexName(string path)
        {
            return CrossSessionLock.BuildGlobalMutexName("AppSettings", path);
        }

        private static string ReadBoundedUtf8(string path, int maximumBytes)
        {
            using (var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                8192,
                FileOptions.SequentialScan))
            {
                if (stream.Length > maximumBytes)
                    throw new InvalidDataException("Settings file exceeds its size limit.");
                using (var memory = new MemoryStream((int)stream.Length))
                {
                    byte[] buffer = new byte[8192];
                    int total = 0;
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total = checked(total + read);
                        if (total > maximumBytes)
                            throw new InvalidDataException(
                                "Settings file exceeds its size limit.");
                        memory.Write(buffer, 0, read);
                    }
                    // A UTF-8 byte-order mark is the encoding's signature, not text (marathon 2026-12-01, F-B17): the strict
                    // decoder keeps it as U+FEFF and the JSON reader refuses that as a value's start, so a settings.json an
                    // editor re-saved with a mark was classed unreadable and replaced by the older backup or the defaults.
                    // AtomicFile writes no mark, so the next save drops it. The AI settings store fixed the same shape (F098).
                    byte[] bytes = memory.ToArray();
                    int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                    return StrictUtf8.GetString(bytes, start, bytes.Length - start);
                }
            }
        }

        /// <summary>The recovery notice for an unreadable settings.json (<see cref="LastRecoveryNotice"/>): what replaced
        /// it, and where the rejected file was kept, or that it could not be kept.</summary>
        private void NoteRecovery(string preserved, string outcome)
        {
            LastRecoveryNotice =
                "Your settings file could not be read, so DesktopAICompanion " + outcome + ". "
                + (preserved != null
                    ? "The unreadable file was kept as " + preserved + "."
                    : "A copy of the unreadable file could not be kept.");
        }

        /// <summary>Copies the unreadable primary aside and removes it. Returns the copy's path whenever the copy was made
        /// (even when the primary could not then be removed), so the notice never says a file that exists was lost; null
        /// when no copy could be made (the primary is then left as it was).</summary>
        private string PreserveCorruptPrimary()
        {
            string copied = null;
            try
            {
                string directory = Path.GetDirectoryName(_filePath);
                Directory.CreateDirectory(directory);
                string name = Path.GetFileNameWithoutExtension(_filePath) +
                    ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture) +
                    "-" + Guid.NewGuid().ToString("N") + Path.GetExtension(_filePath);
                string recovery = Path.Combine(directory, name);
                File.Copy(_filePath, recovery, false);
                copied = recovery;
                // Named as soon as the copy exists, so a delete that fails still leaves the copy named
                // (N-settings-recovery-file-unset-01).
                LastRecoveryFile = recovery;
                File.Delete(_filePath);
            }
            catch
            {
                // Keep the unreadable primary untouched if it cannot be preserved safely.
            }
            return copied;
        }

        private static void AddUnique(ICollection<string> values, string candidate)
        {
            foreach (string value in values)
            {
                if (string.Equals(value, candidate, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            values.Add(candidate);
        }
    }

    // CrossSessionLock and AtomicFile are compiled from ModuleKit's files (DesktopAICompanion_Portable.csproj
    // source-links them, F358). The copies that sat here were the originals ModuleKit lifted on 2026-08-18 and
    // then diverged from by one line; the host's five-argument ReplaceExisting seam, which nothing injected,
    // went with them.

    /// <summary>Strict, read-only importer for historical appSettings and userSettings XML.</summary>
    internal static class LegacySettingsReader
    {
        private const long MaximumLegacyConfigurationBytes = 12L * 1024L * 1024L;

        public static bool TryRead(
            IEnumerable<string> candidates,
            out AppSettingsDocument settings)
        {
            AppSettingsDocument imported = AppSettingsDocument.CreateDefault();
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (candidates != null)
            {
                foreach (string path in candidates)
                    ReadCandidate(path, values);
            }

            bool found = false;
            found |= ApplyString(values, "xml", delegate (string value) { imported.Xml = value; });
            found |= ApplyString(values, "Images", delegate (string value) { imported.Images = value; });
            found |= ApplyString(values, "Icon", delegate (string value) { imported.Icon = value; });
            found |= ApplyBool(values, "Multiscreen", delegate (bool value) { imported.MultiScreen = value; });
            found |= ApplyBool(values, "WinForeground", delegate (bool value) { imported.WindowForeground = value; });
            found |= ApplyBool(values, "StealTaskbarFocus", delegate (bool value) { imported.StealTaskbarFocus = value; });
            found |= ApplyBool(values, "SpeechEnabled", delegate (bool value) { imported.SpeechEnabled = value; });
            found |= ApplyInt(values, "Scale", delegate (int value) { imported.ScaleLevel = value; });
            found |= ApplyInt(values, "AutostartPets", delegate (int value) { imported.AutoStartPets = value; });
            found |= ApplyInt(values, "SpeechDuration", delegate (int value) { imported.SpeechDurationSeconds = value; });

            string volumeText;
            if (values.TryGetValue("Volume", out volumeText))
            {
                double volume;
                if (TryParseDouble(volumeText, out volume))
                {
                    // The old default was normalized ("0.3"), while the old UI persisted integer
                    // percentages ("30"). Accept both representations during the one-time import.
                    if (volume > 1.0) volume /= 100.0;
                    imported.Volume = volume;
                    found = true;
                }
            }

            imported.Normalize();
            settings = imported;
            return found;
        }

        private static void ReadCandidate(
            string path,
            IDictionary<string, string> values)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
                var file = new FileInfo(path);
                if (file.Length > MaximumLegacyConfigurationBytes) return;

                var readerSettings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersFromEntities = 0,
                    MaxCharactersInDocument = MaximumLegacyConfigurationBytes
                };
                var document = new XmlDocument { XmlResolver = null };
                using (XmlReader reader = XmlReader.Create(path, readerSettings))
                    document.Load(reader);

                XmlNodeList appSettings = document.SelectNodes("/configuration/appSettings/add");
                if (appSettings != null)
                {
                    foreach (XmlNode node in appSettings)
                    {
                        string key = Attribute(node, "key");
                        string value = Attribute(node, "value");
                        AddFirst(values, key, value);
                    }
                }

                XmlNodeList userSettings =
                    document.SelectNodes("/configuration/userSettings/*/setting");
                if (userSettings != null)
                {
                    foreach (XmlNode node in userSettings)
                    {
                        string key = Attribute(node, "name");
                        XmlNode valueNode = node.SelectSingleNode("value");
                        AddFirst(values, key, valueNode == null ? null : valueNode.InnerText);
                    }
                }
            }
            catch
            {
                // A malformed candidate does not block later candidates or fresh defaults.
            }
        }

        private static string Attribute(XmlNode node, string name)
        {
            if (node == null || node.Attributes == null) return null;
            XmlAttribute attribute = node.Attributes[name];
            return attribute == null ? null : attribute.Value;
        }

        private static void AddFirst(
            IDictionary<string, string> values,
            string key,
            string value)
        {
            if (string.IsNullOrWhiteSpace(key) || value == null || values.ContainsKey(key))
                return;
            values[key] = value;
        }

        private static bool ApplyString(
            IDictionary<string, string> values,
            string key,
            Action<string> apply)
        {
            string value;
            if (!values.TryGetValue(key, out value)) return false;
            apply(value ?? "");
            return true;
        }

        private static bool ApplyBool(
            IDictionary<string, string> values,
            string key,
            Action<bool> apply)
        {
            string text;
            bool value;
            if (!values.TryGetValue(key, out text) || !bool.TryParse(text, out value))
                return false;
            apply(value);
            return true;
        }

        private static bool ApplyInt(
            IDictionary<string, string> values,
            string key,
            Action<int> apply)
        {
            string text;
            int value;
            if (!values.TryGetValue(key, out text) ||
                !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return false;
            apply(value);
            return true;
        }

        private static bool TryParseDouble(string text, out double value)
        {
            return double.TryParse(
                    text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
        }
    }
}
