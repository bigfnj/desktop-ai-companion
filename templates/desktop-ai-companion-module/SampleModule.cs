using System;
using System.Collections.Generic;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.SampleModule
{
    /// <summary>
    /// SAMPLE_DISPLAY_NAME.
    ///
    /// A module is one public class implementing <see cref="IModule"/>. The host finds it by reflection,
    /// loads it in its own collectible AssemblyLoadContext, and calls <see cref="Init"/> once at startup and
    /// <see cref="Shutdown"/> once on the way out. Everything the module can do it does through
    /// <see cref="IHost"/> — it never references the app.
    ///
    /// Two rules worth internalising:
    ///   * Declare only the <see cref="ModulePermissions"/> you use. They are shown to the user before
    ///     install, and a service you did not declare hands back a refusing stand-in rather than throwing.
    ///   * Nothing here may throw. A module that throws in Init is skipped with a log line; a module that
    ///     throws in a tray click takes the click, not the pet, but neither is a good look.
    /// </summary>
    public sealed class SampleModule : IModule
    {
        private IHost _host;
        private ModulePaths _paths;
        private int _pokeCount;

        public ModuleInfo Info { get; } = new ModuleInfo
        {
            // The id is the module's identity everywhere: the folder, the settings key, the self-test flag,
            // the catalog entry. Changing it later orphans the user's settings.
            Id = "samplemodule",
            Name = "SAMPLE_DISPLAY_NAME",
            Version = "1.0.0",
            // Raise this only when you call an ABI member a newer host introduced. A module that requires a
            // host newer than the one shipped is refused forever, with a legible reason.
            MinHostVersion = "SAMPLE_MIN_HOST",
            Permissions = ModulePermissions.Speech | ModulePermissions.Storage,
        };

        public void Init(IHost host)
        {
            _host = host;

            // The host provisions a per-module data directory; ModulePaths wraps it. It SURVIVES a module
            // update, so durable state belongs here — never beside the installed exe. There is no temp
            // fallback: the shipped host always provisions the directory, and a test host that hands none
            // (the app's --module-selftest host does, on purpose) gets a module that runs on defaults and
            // persists nothing, and says so once in the log. Every path member throws until a root exists,
            // so check HasRoot before you write rather than catching the exception.
            _paths = ModulePaths.FromStorage(host.GetStorage(Info.Id), Info.Id);
            if (!_paths.HasRoot) host.Log(Info.Id, _paths.Warning);

            // React to the pet. Handlers run on the UI thread; keep them quick and never throw.
            host.CompanionPoked += OnPetPoked;

            // A tray entry. Group/Order place it among the host's own items; IconPng is raw PNG bytes so the
            // ABI stays free of System.Drawing.
            //
            // PROJECT CONVENTION: every tray entry carries its OWN icon, and no two share one. The tray is
            // shared by the host and every installed module, so an icon-less row reads as a rendering bug
            // next to its neighbours, and two rows with the same glyph look like duplicates of each other.
            // Ship a 32x32 ARGB PNG as an EmbeddedResource and read it with EmbeddedResources.LoadBytes.
            // Adding a row at all should be deliberate: fold related actions into one entry with
            // BuildChildren rather than growing the top level.
            host.AddTrayItems(new List<TrayItem>
            {
                new TrayItem
                {
                    Label = "Say hello",
                    Group = 50,
                    Order = 0,
                    // The tray click does not care whether speech was on (there is nowhere to say so);
                    // the pane's "Test it" below does, which is why SayHello reports it.
                    Click = () => SayHello(),
                    IconPng = EmbeddedResources.LoadBytes(typeof(SampleModule).Assembly, "icon.png"),
                },
            });

            // A settings pane. You declare fields as DATA and the host renders them, so a module needs no UI
            // framework. Load/Save round-trip through IModuleSettings, which the host persists as plain JSON
            // in your own data folder.
            //
            // It does NOT encrypt a Secret field, and this comment said it did until 2026-09-17. Secret
            // controls how the value is DISPLAYED (write-only, "leave blank to keep it"); IModuleSettings
            // never sees the schema, so it cannot know which key you declared that way. If you store an API
            // key, encrypt it yourself -- modules/AiBrain uses DPAPI and is the worked example. Save() writes
            // atomically on hosts built after 2026-11-14 (older hosts: a plain write), and a damaged file is
            // kept as settings.json.corrupt-<utc>; there is no cross-process lock: CrossSessionLock ships beside you.
            //
            // An Int field's Min/Max ARE honoured by the host as of 1.1.5, and were decoration before that,
            // so keep validating in your own Save if you support an older host.
            //
            // Layout is data too: EnabledWhen, FullWidth and PinTop (1.1.6); CardEnabledWhen to grey a whole
            // card, Collapsible/StartCollapsed to fold one, the FilePath/FolderPath kinds and ListCard.MasterToggle
            // (host 1.4.0). docs/module-authoring.md lists each with the host version it needs. Set one and raise
            // MinHostVersion above to that version, so an older host refuses the module with a reason instead of
            // loading it and failing on the member it does not have.
            host.AddOptionsPane(new OptionsPane
            {
                Title = "SAMPLE_DISPLAY_NAME",
                Schema = new List<SettingField>
                {
                    new SettingField
                    {
                        Id = "greeting",
                        Label = "What to say",
                        Kind = SettingKind.Text,
                        Group = "SAMPLE_DISPLAY_NAME",
                    },
                    new SettingField
                    {
                        Id = "enabled",
                        Label = "React when the pet is poked",
                        Kind = SettingKind.Bool,
                        Group = "SAMPLE_DISPLAY_NAME",
                    },
                },
                Load = LoadPaneValues,
                Save = SavePaneValues,
                Actions = new[]
                {
                    new PaneAction { Label = "Test it", InvokeAsync = TestAsync, Group = "SAMPLE_DISPLAY_NAME" },
                },
            });
        }

        /// <summary>Release anything that outlives a normal collection: timers, windows, hotkeys, handles.
        /// The load context is unloaded after this returns.</summary>
        public void Shutdown()
        {
            if (_host != null) _host.CompanionPoked -= OnPetPoked;
            _host = null;
        }

        private void OnPetPoked(PokeInfo poke)
        {
            try
            {
                if (!Settings().GetBool("enabled", true)) return;
                _pokeCount++;
                if (_pokeCount % 3 != 0) return;   // don't talk over every poke
                SayHello();
            }
            catch { /* a module must never throw into the host */ }
        }

        /// <summary>Ask the companion to say the greeting. True when the request was made; false when it was
        /// not, which today means the user's global speech switch is off. Returned rather than swallowed so a
        /// caller can report the refusal: the tray click does not care, the pane's "Test it" must.</summary>
        private bool SayHello()
        {
            if (_host == null) return false;
            // Respect the user's global speech switch rather than talking over a silenced pet.
            if (!_host.SpeechEnabled) return false;
            _host.SayAll(Settings().Get("greeting", "Hello!"));
            return true;
        }

        // The status beside the pane's button. The two markers matter: the host colours a result that
        // starts with ✓ green and one that starts with ✗ red, so a line without either reads as neither.
        //
        // A REQUEST, not a delivery. IHost.SayAll is void and the host drops the line silently when no
        // companion is on screen (PluginApi.cs says so on SayAll), so "Said it." would be a claim this module
        // cannot check -- and it was the status here, printed even when speech was switched off (F379).
        // The BlinkingLed module is the worked example of a Test button that reports what it observed.
        internal const string TestSpokeStatus = "✓ Asked the companion to say it (nothing shows if no companion is on screen).";
        internal const string TestSpeechOffStatus = "✗ Speech is switched off in the companion's own settings, so nothing was said.";

        private System.Threading.Tasks.Task<string> TestAsync()
        {
            bool asked = SayHello();
            // The returned string is shown next to the button.
            return System.Threading.Tasks.Task.FromResult(asked ? TestSpokeStatus : TestSpeechOffStatus);
        }

        // ONE handle, taken on first use and kept. Each IHost.GetSettings call reads and parses the settings
        // file afresh and hands back an independent dictionary, so a module that fetches per call pays a
        // file parse per read and can lose a write when two of its own handles disagree (PluginApi.cs on
        // IModuleSettings). Hold the handle; call Save() on it when you change something (F330).
        private IModuleSettings _settings;
        private IModuleSettings Settings()
        {
            if (_settings == null && _host != null) _settings = _host.GetSettings(Info.Id);
            return _settings ?? new MemoryModuleSettings();
        }

        private IReadOnlyDictionary<string, string> LoadPaneValues()
        {
            IModuleSettings settings = Settings();
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "greeting", settings.Get("greeting", "Hello!") },
                { "enabled", settings.GetBool("enabled", true) ? "true" : "false" },
            };
        }

        private bool SavePaneValues(IReadOnlyDictionary<string, string> values)
        {
            IModuleSettings settings = Settings();
            string value;
            if (values.TryGetValue("greeting", out value)) settings.Set("greeting", value);
            if (values.TryGetValue("enabled", out value)) settings.Set("enabled", value);
            if (settings.Save()) return true;
            // A FAILED WRITE DROPS THE HELD HANDLE. The host's settings object keeps every Set() in memory whether
            // or not Save() landed, so the one handle above would go on reading the edit the disk never got: the
            // pane would show it as saved and the poke would say it, until a restart quietly took it back. The
            // next Settings() call fetches a fresh handle, and the host builds that one from the file, so after a
            // failed save the module reads what is actually persisted.
            _settings = null;
            return false;
        }

        /// <summary>
        /// The module's self-test, reached by REFLECTION from the host (which keeps no compile-time
        /// reference to any module), so keep this signature exactly as it is. Run it with no host change at
        /// all:
        ///
        ///     DesktopAICompanion.exe --module-selftest=samplemodule
        ///
        /// For an IN-TREE module, then add the id to $Covered in tests\Test-ModuleSelfTests.ps1 (the one
        /// runner both the gate and CI call), to $RequiredModules in tests\Invoke-SelfTests.ps1 and to
        /// $moduleProjects in build.ps1; build.ps1 refuses an undeclared module with the same instruction. An
        /// out-of-tree module runs the flag in its own CI. (This used to say "add that flag to
        /// tests\run-gate.ps1 and .github\workflows\build.yml", two files that stopped carrying a flag list on
        /// 2026-09-17; the second runner they described was retired outright by F397.)
        ///
        /// Assert what a user would otherwise have to discover: that Init contributes what you expect, that
        /// settings round-trip AND are persisted (Save() observed, not merely a value read back through the
        /// same handle that wrote it), and that behaviour fires. Never SKIP silently — the gate fails on a
        /// SKIP precisely because a skipped test reads exactly like a passing one.
        /// </summary>
        public static bool SelfTest(out string detail)
        {
            var probe = new SelfTestProbe();
            try
            {
                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                using (var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("samplemodule"))
                {
                    host.UseStorage("samplemodule", storage);

                    var module = new SampleModule();
                    module.Init(host);

                    probe.Check("contributes a tray item", host.TrayItems.Count == 1);
                    probe.Check("contributes a settings pane", host.OptionsPanes.Count == 1);
                    probe.Check("declares the permissions it uses",
                        module.Info.Permissions.HasFlag(ModulePermissions.Speech) &&
                        module.Info.Permissions.HasFlag(ModulePermissions.Storage));

                    // Settings round-trip through the pane's own Load/Save delegates.
                    OptionsPane pane = host.OptionsPanes[0];
                    probe.Check("the pane saves",
                        pane.Save(new Dictionary<string, string> { { "greeting", "hi" }, { "enabled", "true" } }));
                    IReadOnlyDictionary<string, string> loaded = pane.Load();
                    probe.Check("the pane reloads what it saved", loaded["greeting"] == "hi");
                    // PERSISTED, not merely readable. The module holds one settings handle, so Load() reads
                    // what Save() Set() on the same object whether or not Save() was ever called on it, and the
                    // round-trip above passed on a SavePaneValues that skipped Save() -- under the shipped
                    // host that module loses every pane edit at the next restart (RA-334). The fake counts
                    // Save() calls for exactly this; nothing else in this test calls it, so the count is 1.
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings fake = host.SettingsFor("samplemodule");
                    probe.Check("the pane persisted (Save() was called once)", fake.SaveCount == 1);
                    // And the degraded path is honest: a store that refuses the write makes Save report false and
                    // the pane reads back what the disk still holds, not the edit that never landed. Under the
                    // shipped host that takes SavePaneValues dropping its handle, because the host's settings
                    // object keeps a failed edit in memory. FakeModuleSettings puts the values back on a failed
                    // Save() instead, so with fake.FailSaves this passed a module that kept reading its unsaved
                    // edit (N-audit-1106-268). The held handle is swapped for UnwritableSettings, which fails a
                    // write the way the host's object does, and the fake stays the disk the module reads again.
                    module._settings = new UnwritableSettings();
                    probe.Check("a failed Save() is reported as a failure",
                        !pane.Save(new Dictionary<string, string> { { "greeting", "later" }, { "enabled", "true" } }));
                    probe.Check("a failed Save() leaves the last persisted value in place", pane.Load()["greeting"] == "hi");
                    // The handle the module fetched again after the failed Save() (the Load() above): whatever object
                    // the host hands out, and RecordingHost hands out a new one per GetSettings since ModuleKit 078634a5,
                    // as the app's host does, it is not the unwritable one and it reads the host's store, which still
                    // holds the last saved value. A module that kept the unwritable handle reads its unsaved "later".
                    probe.Check("WITNESS: after a failed Save() the module reads the host's settings again",
                        module._settings != null && !(module._settings is UnwritableSettings) &&
                        module._settings.Get("greeting", null) == "hi");

                    // Behaviour: the third poke speaks.
                    host.RaiseCompanionPoked(new PokeInfo());
                    host.RaiseCompanionPoked(new PokeInfo());
                    probe.Check("stays quiet on the first pokes", host.SaidLines.Count == 0);
                    host.RaiseCompanionPoked(new PokeInfo());
                    probe.Check("speaks on the third poke", host.SaidLines.Count == 1);
                    probe.Check("says what the setting holds",
                        host.SaidLines.Count == 1 && host.SaidLines[0] == "hi");

                    // The pane's "Test it" reports what happened, not a fixed success (F379). With speech off
                    // it must say so and speak nothing; with speech on it must ask, and say it asked rather
                    // than that the line was heard, because the host drops the line when no companion is out.
                    PaneAction test = pane.Actions[0];
                    int saidBefore = host.SaidLines.Count;
                    host.SpeechEnabled = false;
                    string offStatus = test.InvokeAsync().GetAwaiter().GetResult();
                    probe.Check("'Test it' reports a refusal when speech is off",
                        offStatus != null && offStatus.StartsWith("✗", StringComparison.Ordinal));
                    probe.Check("'Test it' speaks nothing when speech is off", host.SaidLines.Count == saidBefore);
                    host.SpeechEnabled = true;
                    string onStatus = test.InvokeAsync().GetAwaiter().GetResult();
                    probe.Check("WITNESS: 'Test it' reports a request when speech is on",
                        onStatus != null && onStatus.StartsWith("✓", StringComparison.Ordinal));
                    probe.Check("WITNESS: 'Test it' asks the companion to speak when speech is on",
                        host.SaidLines.Count == saidBefore + 1);

                    module.Shutdown();
                }
            }
            catch (Exception ex) { probe.Exception(ex); }
            return probe.Finish(out detail);
        }

        /// <summary>The host's settings object when its file cannot be written: Set() lands in memory, Save()
        /// reports false, and the object keeps the edit. SelfTest's stand-in for it, since ModuleKit's
        /// FakeModuleSettings puts a failed Save()'s values back instead.</summary>
        private sealed class UnwritableSettings : IModuleSettings
        {
            private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.Ordinal);
            public string Get(string key, string fallback) { string v; return key != null && _values.TryGetValue(key, out v) ? v : fallback; }
            public int GetInt(string key, int fallback) { int n; return int.TryParse(Get(key, null), out n) ? n : fallback; }
            public bool GetBool(string key, bool fallback) { bool b; return bool.TryParse(Get(key, null), out b) ? b : fallback; }
            public void Set(string key, string value) { if (key != null) _values[key] = value ?? ""; }
            public bool Save() { return false; }
        }
    }
}
