using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.ModuleKit.Testing
{
    /// <summary>
    /// An <see cref="IModuleSettings"/> backed by a dictionary — no disk, no host.
    ///
    /// Under <see cref="RecordingHost"/> it is the module's STORE, the stand-in for its settings.json, and what
    /// RecordingHost.SettingsFor returns for a test to seed and assert on. A module does not get it from GetSettings: each
    /// GetSettings call hands out a fresh handle over it (FakeModuleSettingsHandle, N-bd-coordinator-01), as the app hands
    /// out a fresh instance read from settings.json on every call, so a module's Set() is seen here, and through any other
    /// handle, only once that handle has saved it. A Set() made on this store directly (a test seeding) is seen at once
    /// through every handle that has not Set that key itself.
    /// </summary>
    public sealed class FakeModuleSettings : IModuleSettings
    {
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>What the last successful Save() left (empty at the start): the "disk" a failed Save()
        /// puts the values back to.</summary>
        private Dictionary<string, string> _saved = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>How many times Save() was called, so a test can assert a pane actually persisted.</summary>
        public int SaveCount { get; private set; }

        /// <summary>
        /// Make Save() report failure, to exercise a module's degraded path.
        ///
        /// A failed Save() also puts the values back to what the last successful Save() left, because that
        /// is what the host's store shows a module afterwards: CompanionHost hands out a FRESH instance
        /// loaded from disk on every GetSettings, and a write that failed never reached the disk. Until
        /// 2026-09-30 this fake kept the Set() values through a failed Save(), so a module's degraded path
        /// read its own unsaved edits back and a test could assert the log line but never "the click did
        /// nothing" (N-blinkingled-02). Two consequences: seed a test's values before the module's first
        /// Save(), or Save() them yourself, or a later failed Save() puts them back too; and a module that
        /// holds ONE handle across a failed write would, under the shipped host, keep reading its own
        /// edits from that handle. The handle RecordingHost.GetSettings hands out drops them at a failed
        /// Save() and shows the disk instead, as this store always has (kept when the per-call handle came,
        /// N-bd-coordinator-01, so the self-tests written against it read the same), because the disk is the
        /// state every later GetSettings and every restart reads.
        /// </summary>
        public bool FailSaves { get; set; }

        public IReadOnlyDictionary<string, string> Values { get { return _values; } }

        public string Get(string key, string fallback)
        {
            string value;
            return key != null && _values.TryGetValue(key, out value) ? value : fallback;
        }

        /// <summary>Parsed with the invariant culture (F-A18), as MemoryModuleSettings and, from host 1.14.0, the host's own
        /// settings do. The in-tree writers store integers in it: the host's options pane for every Int field from 1.14.0
        /// (before that it stored some typed text raw), ModuleKit's SpeechStyleSettings and AgentBroker's BrokerSettings. The
        /// two parses differ only in their sign symbols; the current culture rejects an ASCII "-7" in ar-EG, fa-IR and
        /// he-IL.</summary>
        public int GetInt(string key, int fallback)
        {
            int parsed;
            string value = Get(key, null);
            return value != null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                ? parsed : fallback;
        }

        public bool GetBool(string key, bool fallback)
        {
            bool parsed;
            string value = Get(key, null);
            return value != null && bool.TryParse(value, out parsed) ? parsed : fallback;
        }

        public void Set(string key, string value)
        {
            if (key == null) return;
            // null is stored as "", as the host's settings do (RA-213): a module clearing a key with
            // Set(key, null) reads "" back under the app, and read the fallback here until 2026-10-01.
            _values[key] = value ?? "";
        }

        public bool Save()
        {
            SaveCount++;
            if (FailSaves) { RevertToSaved(); return false; }
            _saved = new Dictionary<string, string>(_values, StringComparer.Ordinal);
            return true;
        }

        /// <summary>The failed write never landed: read back what the disk still holds.</summary>
        private void RevertToSaved()
        {
            _values.Clear();
            foreach (KeyValuePair<string, string> kv in _saved) _values[kv.Key] = kv.Value;
        }
    }

    /// <summary>
    /// What <see cref="RecordingHost.GetSettings"/> hands out, a new one on every call: a handle over the module's
    /// <see cref="FakeModuleSettings"/> store that keeps its own unsaved Set() values to itself (N-bd-coordinator-01).
    /// CompanionHost builds a fresh ModuleSettings from settings.json on every GetSettings, so in the app a Set() on one
    /// handle is not seen through another handle, or through any later GetSettings, until that handle saves it; this
    /// handle keeps that. Until this handle came (2026-12-01) every GetSettings returned the store itself, so a module
    /// that took a second handle and counted on an unsaved Set() from the first passed its self-test and lost the value in
    /// the app.
    ///
    /// READ-THROUGH, where it differs from the host's handle on purpose: a key this handle holds no unsaved value for is
    /// read from the store on every Get, where the host's handle read the file once, when it was made. A self-test that
    /// seeds settings through RecordingHost.SettingsFor after Init therefore still reaches the handle the module took at
    /// Init. AgentFlow's self-tests point the module at their fake CDP servers that way, and on 2026-11-30 a witness build
    /// whose handle copied the store when it was made dropped that seed: the module used its default port, the owner's
    /// real editor (AgentFlow's CdpGuard now refuses it under DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT). The same
    /// copy-at-creation shape failed 52 module self-test assertions on 2026-11-14. The COST is the other side of the same
    /// gap: a module holding two handles at once sees, through the older one, a value the newer one has since saved, where
    /// the app's older handle keeps what settings.json held when it was made. A self-test here cannot catch a module that
    /// relies on that staleness, or one that is hurt by it.
    ///
    /// Save() puts only this handle's unsaved values into the store and then saves the store. The host's handle writes
    /// settings.json whole from its own copy: what the file held when the handle was made, plus its own Set() values. So in
    /// the app, an older handle's Save() puts back the old value of a key that a newer handle saved in the meantime. Here
    /// that key keeps the newer value, and a self-test cannot catch a module that loses a setting that way (F-R1). The
    /// save is counted on the store's SaveCount and fails under its FailSaves, where the store goes back to what its last
    /// successful Save() left (see FakeModuleSettings.FailSaves). Either way this handle holds nothing unsaved afterwards
    /// and reads the store again, so after a failed Save() it shows the disk, as the store always has.
    /// </summary>
    internal sealed class FakeModuleSettingsHandle : IModuleSettings
    {
        private readonly FakeModuleSettings _store;
        private readonly Dictionary<string, string> _unsaved = new Dictionary<string, string>(StringComparer.Ordinal);

        internal FakeModuleSettingsHandle(FakeModuleSettings store) { _store = store; }

        public string Get(string key, string fallback)
        {
            string value;
            if (key != null && _unsaved.TryGetValue(key, out value)) return value;
            return _store.Get(key, fallback);
        }

        /// <summary>Parsed with the invariant culture, as the store's GetInt is (F-A18).</summary>
        public int GetInt(string key, int fallback)
        {
            int parsed;
            string value = Get(key, null);
            return value != null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)
                ? parsed : fallback;
        }

        public bool GetBool(string key, bool fallback)
        {
            bool parsed;
            string value = Get(key, null);
            return value != null && bool.TryParse(value, out parsed) ? parsed : fallback;
        }

        public void Set(string key, string value)
        {
            if (key == null) return;
            // null is stored as "", as the store and the host's settings do (RA-213).
            _unsaved[key] = value ?? "";
        }

        public bool Save()
        {
            foreach (KeyValuePair<string, string> kv in _unsaved) _store.Set(kv.Key, kv.Value);
            _unsaved.Clear();
            return _store.Save();
        }
    }

    /// <summary>
    /// An <see cref="IModuleStorage"/> pointing at a fresh temp directory, deleted on Dispose. Wrap it in a
    /// using so a self-test leaves nothing behind:
    /// <code>using (var storage = new TempModuleStorage("mymodule")) { ... }</code>
    /// </summary>
    public sealed class TempModuleStorage : IModuleStorage, IDisposable
    {
        private readonly string _directory;

        public TempModuleStorage(string moduleId)
        {
            _directory = Path.Combine(Path.GetTempPath(),
                "dp-modulekit-" + (moduleId ?? "module") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        public string DataDirectory { get { return _directory; } }

        public void Dispose()
        {
            try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
        }
    }

    /// <summary>
    /// The pet manager a module gets when it did NOT declare <see cref="ModulePermissions.Companions"/>: every
    /// verb refuses with a reason and nothing throws. Mirrors the host's own denying bridge, so a module can
    /// prove it degrades gracefully rather than crashing on a permission it forgot to declare.
    /// </summary>
    public sealed class DenyingCompanionManager : ICompanionManager
    {
        // "Companions", not "Pets": the flag was renamed by the 1.0.0 rebase and this string is the
        // `out string error` the ABI promises as the REASON, so an author who reads it greps the enum
        // for a member that does not exist. Corrected 2026-09-17.
        private const string Denied = "This module has not declared the Companions permission.";

        public int MaxCompanions { get { return 16; } }
        public bool IsAtMax { get { return true; } }
        public string CompanionsDirectory { get { return ""; } }
        public IReadOnlyList<CompanionTypeInfo> InstalledTypes() { return new List<CompanionTypeInfo>(); }
        public bool TryReadTypeXml(string typeId, out string animationsXml, out string error) { animationsXml = null; error = Denied; return false; }
        public IReadOnlyList<CompanionCount> OnScreenMix() { return new List<CompanionCount>(); }
        public bool SpawnOne(string typeId) { return false; }
        public bool RemoveOne(string typeId) { return false; }
        public bool ValidateXml(string animationsXml, out string error) { error = Denied; return false; }
        public ICompanionPreview SpawnPreview(string animationsXml, out string error) { error = Denied; return null; }
        public bool InstallType(string typeId, string animationsXml, out string error) { error = Denied; return false; }
        public bool UninstallType(string typeId, out string error) { error = Denied; return false; }
    }

    /// <summary>A pet handle for driving a module's event handlers.</summary>
    public sealed class FakeCompanion : ICompanion
    {
        public FakeCompanion() : this(1, "") { }
        public FakeCompanion(int id, string typeId) { Id = id; TypeId = typeId ?? ""; }

        public int Id { get; private set; }
        public bool IsBusy { get; set; }
        public string TypeId { get; private set; }
    }

    /// <summary>A no-op registration handle (hotkeys, responders).</summary>
    public sealed class NoopDisposable : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() { Disposed = true; }
    }
}
