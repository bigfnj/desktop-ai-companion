using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using DesktopAICompanion.ModuleKit;   // CrossSessionLock (F358)

namespace DesktopAICompanion
{
    /// <summary>
    /// Main for the application. Once the application is started, this class will create all objects.
    /// </summary>
    class Program
    {
        /// <summary>
        /// StartUp is the main program.
        /// </summary>
        public static StartUp Mainthread;
        internal static bool ResourceChurnSelfTestActive { get; private set; }

        public static LocalData MyData;
        public static string InitialXmlOverride = "";
        /// <summary>The localxml= path <see cref="InitialXmlOverride"/> was read from, empty on any other launch: the start-up
        /// notice names this file, not the selected pet, when it cannot run (N-petload-localxml-notice-01).</summary>
        internal static string InitialXmlOverridePath = "";
        // A request may deliberately have no pane. Publish its payload in the same operation as the request.
        private sealed class RestartRequest
        {
            internal readonly string ReopenPane;
            internal RestartRequest(string reopenPane) { ReopenPane = reopenPane; }
        }
        private static RestartRequest pendingRestart;
        /// <summary>Parsed from <c>--reopen-options=&lt;pane&gt;</c> on this launch (set by the previous
        /// instance's <see cref="LaunchReplacement"/> after a module-install restart). Consumed once, after
        /// the tray/host are up, to reopen Settings on the same pane the user was just on.</summary>
        internal static string ReopenOptionsPane;

        /// <summary>Parsed from <c>--replaces-process=&lt;pid&gt;:&lt;start ticks&gt;</c> on this launch (N-audit-1201-F-C29): the
        /// process whose Restart to apply started this one, which may still hold module DLLs the launch's swap must move.
        /// Null on any other launch, and once <see cref="WaitForReplacedProcess"/> has waited for it.</summary>
        internal static string ReplacesProcessArgument;

        internal const string ReplacesProcessPrefix = "--replaces-process=";

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            // Keep this first, before startup initializes WinForms or creates a handle:
            // an exception no catch takes is logged and ends the process with a named
            // exit, never the runtime's own message and 0xE0434352 (N-bd-host-policy-1-07). See LastChance.
            LastChance.Install();
            if (args != null && Array.IndexOf(args, FatalExitSelfTest.Flag) >= 0)
            {
                Environment.ExitCode = FatalExitSelfTest.Run(args);
                return;
            }
            if (args != null && Array.IndexOf(args, LastChance.SelfTestFlag) >= 0)
            {
                LastChance.ThrowForSelfTest();
                return;
            }
            // Refuse misspelled diagnostics before a self-test, reset, or normal launch can touch data.
            string unknownSwitch = FindUnknownSwitch(args);
            if (unknownSwitch != null)
            {
                Console.Error.WriteLine("Unknown command-line switch: " + unknownSwitch);
                Console.Error.WriteLine("Check the switch spelling, or launch without switches to start the app.");
                Environment.Exit(2);
                return;
            }
            if (args != null && Array.IndexOf(args, StartUp.PetRosterSelfTestFlag) >= 0)
            {
                Environment.Exit(StartUp.RunPetRosterSelfTest() ? 0 : 1);
                return;
            }
            if (args != null && Array.IndexOf(args, Plugins.PetStudioModuleSelfTest.FilesFlag) >= 0)
            {
                Environment.Exit(Plugins.PetStudioModuleSelfTest.RunFiles() ? 0 : 1);
                return;
            }
            if (args != null && Array.IndexOf(args, WpfOptionsSelfTest.PreferencesSelectionFlag) >= 0)
            {
                Environment.Exit(WpfOptionsSelfTest.RunPreferencesSelection() ? 0 : 1);
                return;
            }
            // net10 no longer reads DPI awareness from app.config's ApplicationConfigurationSection
            // (defaults to SystemAware otherwise), so set PerMonitorV2 explicitly before any UI.
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // The smart-fortunes ONNX runtime + its System.* deps + the bge-small model live inside the
            // Fortunes MODULE package (modules\fortunes\), not beside the exe: the base ships none of it
            // and the module resolves them from its own folder. Nothing to arrange here.

            // The embed/smart self-tests moved to the Fortunes module with the ONNX engine (S3d): run them
            // via --fortunes-engine-selftest, which loads the module and exercises Embedder + SmartFortunes
            // inside its own AssemblyLoadContext.
            // "Clear all settings and modules" from the installer. Runs before any UI and exits: the MSI
            // invokes it after laying down the new payload, so the next launch is a first launch. The app
            // owns the deleting because AppPaths owns where the data IS -- see FactoryReset.
            if (args != null && Array.IndexOf(args, FactoryReset.Flag) >= 0)
            {
                Environment.Exit(FactoryReset.Run());
            }
            // CompanionTypeRegistry refcount lifecycle (in-process port of pettyperegistry-selftest.ps1).
            if (args != null && Array.IndexOf(args, "--pettyperegistry-selftest") >= 0)
            {
                Environment.Exit(CompanionTypeRegistrySelfTest.Run() ? 0 : 1);
            }
            // Runtime hardening: animation/geometry/limit invariants (in-process reflection half of
            // runtime-hardening-selftest.ps1; the source-text checks stay in the PowerShell script).
            if (args != null && Array.IndexOf(args, "--hardening-selftest") >= 0)
            {
                Environment.Exit(RuntimeHardeningSelfTest.Run() ? 0 : 1);
            }
            // Module audio: the decode seam and the barge-in ramp, asserted with no audio device (a CI runner
            // has none, and opening DirectSound is the live smoke script's job, not a gate's).
            if (args != null && Array.IndexOf(args, "--audio-selftest") >= 0)
            {
                Environment.Exit(AudioOutputSelfTest.Run() ? 0 : 1);
            }
            // Plugin pipeline: loads the bundled test-module DLL via AssemblyLoadContext against a
            // recording host and asserts Init + contributions + event dispatch (S1). Skips-pass if absent.
            // Any module's OWN self-test, by convention rather than registration: --module-selftest=<id>
            // loads modules\<id> through the real loader and invokes its static SelfTest(out string). A new
            // module needs no edit here to become testable; see docs\module-authoring.md.
            if (args != null)
            {
                string conventionModuleId = DesktopAICompanion.Plugins.ModuleConventionSelfTest.FindRequestedId(args);
                if (conventionModuleId != null)
                {
                    Environment.Exit(
                        DesktopAICompanion.Plugins.ModuleConventionSelfTest.Run(conventionModuleId) ? 0 : 1);
                }
            }
            if (args != null && Array.IndexOf(args, Plugins.ModuleHostSelfTest.ClassicInputFlag) >= 0)
            {
                Environment.Exit(Plugins.ModuleHostSelfTest.RunClassicInput() ? 0 : 1);
            }
            if (args != null && Array.IndexOf(args, "--module-host-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.Plugins.ModuleHostSelfTest.Run() ? 0 : 1);
            }
            // Fortunes module (S3): loads the real Fortunes.dll, proves the embedded welcome corpus parsed in
            // the module's load context and the personalized (Windows-username) welcome fires once on spawn.
            if (args != null && Array.IndexOf(args, "--fortunes-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.Plugins.FortunesModuleSelfTest.Run() ? 0 : 1);
            }
            // Fortunes engine relocation (S3c-1): loads the real Fortunes.dll and reflectively runs the
            // module's engine probe, proving the relocated dumb engine works in the module's load context.
            if (args != null && Array.IndexOf(args, "--fortunes-engine-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.Plugins.FortunesEngineSelfTest.Run() ? 0 : 1);
            }
            // The slow half of the smart suite: a cold-cache warm of a 1,500-line sample, proving Pick serves
            // the warmed prefix before the pool finishes. ~18s, so it gets its own flag rather than padding
            // every local gate run, but CI runs it. This was the base's --smart-progress-selftest, which lost
            // its caller in the S3d move to the module and sat orphaned until the corpus bug turned it up.
            if (args != null && Array.IndexOf(args, "--fortunes-smart-progress-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.Plugins.FortunesEngineSelfTest.RunProgressive() ? 0 : 1);
            }
            // AI-brain module (S4a): loads the real AiBrain.dll in isolation and proves its boundary +
            // DORMANCY (wires nothing, reacts to nothing) so the base still owns the brain until the S4b flip.
            if (args != null && Array.IndexOf(args, "--aibrain-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.Plugins.AiBrainModuleSelfTest.Run() ? 0 : 1);
            }
            // Companion Studio module: loads the real PetStudio.dll and proves its analyzer agrees with the host's
            // own validator -- the claim that justifies source-linking the parser instead of copying it.
            if (args != null && Array.IndexOf(args, "--petstudio-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.Plugins.PetStudioModuleSelfTest.Run() ? 0 : 1);
            }
            if (args != null && Array.IndexOf(args, WpfOptionsSelfTest.ResultDialogFlag) >= 0)
                Environment.Exit(WpfOptionsSelfTest.RunResultDialog() ? 0 : 1);
            // WPF settings shell (S5b): the schema renderer + Load/Save round-trip, headless on the STA thread.
            if (args != null && Array.IndexOf(args, "--wpf-options-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.WpfOptionsSelfTest.Run() ? 0 : 1);
            }
            // Questions by the clock (app 1.6.0): the rules, the queue, the card's placement and window, the host entry.
            if (args != null && Array.IndexOf(args, "--trayquestions-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.TrayQuestionsSelfTest.Run() ? 0 : 1);
            }
            // Fullscreen-awareness diagnostic: per-monitor scan length + relocation-decision logic.
            if (args != null && Array.IndexOf(args, "--fullscreen-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.FullscreenScan.SelfTest() ? 0 : 1);
            }
            // Window-map diagnostic: monitor assignment logic + a bounded live z-order walk.
            if (args != null && Array.IndexOf(args, "--desktopwindows-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.DesktopWindows.SelfTest() ? 0 : 1);
            }
            // BUG-001 recovery wiring: the TaskbarCreated listener and the WM_CLOSE orderly exit.
            if (args != null && Array.IndexOf(args, ProcessIcon.StartupExitTestFlag) >= 0)
            {
                Environment.Exit(ProcessIcon.StartupExitSelfTest() ? 0 : 1);
            }
            if (args != null && Array.IndexOf(args, "--traywatcher-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.ProcessIcon.SelfTest() ? 0 : 1);
            }
            if (args != null && Array.IndexOf(args, "--catalog-gallery-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.CatalogTickVariantSelfTest.RunGallery() ? 0 : 1);
            }
            if (args != null && Array.IndexOf(args, "--catalog-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.RemoteCatalogClient.SelfTest() ? 0 : 1);
            }
            // The second process of --catalog-selftest's two-process legs (marathon-1201 tick lane, round three): one catalog
            // operation on a scratch library under this process's TEMP, its result written to a file, then exit. Before any
            // startup: no window, no module, no settings.
            if (args != null && Array.IndexOf(args, DesktopAICompanion.CatalogTickVariantSelfTest.PeerFlag) >= 0)
            {
                Environment.Exit(DesktopAICompanion.CatalogTickVariantSelfTest.Peer(args));
            }
            if (args != null && Array.IndexOf(args, "--online-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.RemoteCatalogClient.OnlineSelfTest() ? 0 : 1);
            }
            if (args != null)
            {
                const string reopenPrefix = "--reopen-options=";
                foreach (string arg in args)
                    if (arg != null && arg.StartsWith(reopenPrefix, StringComparison.OrdinalIgnoreCase))
                    { ReopenOptionsPane = arg.Substring(reopenPrefix.Length); break; }
                // Read by ReplacesProcessFrom, the parse --module-host-selftest hands to the one-shot consumer
                // (N-audit-1201-F-C29); runtime-hardening-selftest.ps1 pins this assignment ahead of the StartUp below.
                ReplacesProcessArgument = ReplacesProcessFrom(args);
            }
            if (args != null)
            {
                foreach (string arg in args)
                {
                    if (arg == null ||
                        !arg.StartsWith("--catalog-parse-file=", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string catalogPath = arg.Substring("--catalog-parse-file=".Length);
                    string resultPath = Path.Combine(
                        Path.GetTempPath(), "dp-catalog-parse.txt");
                    // THE APP'S OWN READ of a catalog file, for the gate and the publish scripts
                    // (feature/catalog-insight). It was a hand diagnostic with no automated consumer (RA-246),
                    // and nothing ran this parser over the repository's catalog.json, which is how a catalog
                    // every installed app refused reached master on 2026-10-06 (BUG-014). Now
                    // packaging\Test-ContentCatalogIntegrity.ps1 (the gate and CI) and New-ContentCatalog.ps1
                    // (before it writes) run it, through packaging\AppCatalogParser.ps1.
                    //
                    // The bytes go through ParseBytes, the door a fetched catalog takes (the download cap and
                    // strict UTF-8), and the app block through the launch check's own refusing read. Any entry
                    // the app would refuse is a FAIL, although the app itself now skips such an entry and keeps
                    // the rest: every host released before this change refuses the WHOLE catalog for one bad
                    // entry, and the catalog on master is served to all of them. Every refusal is listed, one
                    // per line, so the publisher sees all of them at once rather than one per run.
                    //
                    // The verdict goes to the marker AND to stdout, the F295/F348 convention, so the person who
                    // ran it reads it where they typed the command rather than in %TEMP%. Exit 0 PASS, 1 FAIL.
                    var catalogLines = new System.Collections.Generic.List<string>();
                    bool catalogPassed = false;
                    try
                    {
                        byte[] catalogBytes = File.ReadAllBytes(catalogPath);
                        var parsedCatalog = DesktopAICompanion.RemoteCatalogClient.ParseBytes(catalogBytes);
                        string appVersion = DesktopAICompanion.RemoteCatalogClient.ParseAppVersion(
                            DesktopAICompanion.SecureDownload.DecodeUtf8(catalogBytes), true);
                        string counts = "companions=" + parsedCatalog.Pets.Count +
                            " packs=" + parsedCatalog.Packs.Count +
                            " modules=" + parsedCatalog.Modules.Count +
                            " app=" + (appVersion.Length > 0 ? appVersion : "(none)");
                        // A refused tick variant fails too, although its entry is kept with the classic file: it is a
                        // publishing mistake, and a variant nobody can install is an upgrade that silently never
                        // arrives (N-shipped-shimeji-tick-01). It is counted apart so the line says which kind it is.
                        int refusedCount = parsedCatalog.Rejected.Count + parsedCatalog.VariantsRefused.Count;
                        counts += " tick=" + parsedCatalog.TickVariantCount;
                        if (refusedCount == 0)
                        {
                            catalogPassed = true;
                            catalogLines.Add("catalog_parse=PASS " + counts);
                        }
                        else
                        {
                            catalogLines.Add("catalog_parse=FAIL " + refusedCount +
                                (refusedCount == 1 ? " entry" : " entries") +
                                " refused by this app's parser (" + counts + " accepted)");
                            foreach (DesktopAICompanion.CatalogRejection refused in parsedCatalog.Rejected)
                                catalogLines.Add("refused: " + refused);
                            foreach (DesktopAICompanion.CatalogRejection refused in parsedCatalog.VariantsRefused)
                                catalogLines.Add("refused: " + refused);
                        }
                    }
                    catch (Exception ex)
                    {
                        catalogLines.Add("catalog_parse=FAIL " + (ex is DesktopAICompanion.CatalogRejectedException
                            ? "the whole catalog is refused: "
                            : "the file could not be read: ") + ex.Message);
                    }
                    string catalogVerdict = string.Join(Environment.NewLine, catalogLines.ToArray());
                    try { File.WriteAllText(resultPath, catalogVerdict + Environment.NewLine); }
                    catch { }
                    Console.Out.WriteLine(catalogVerdict);
                    Environment.Exit(catalogPassed ? 0 : 1);
                }
            }
            if (args != null && Array.IndexOf(args, "--security-selftest") >= 0)
            {
                Environment.Exit(DesktopAICompanion.SecuritySelfTest.Run(Console.Out) ? 0 : 1);
            }
            // Shimeji parity (tools/ShimejiParity/CONTRACT.md): one scenario, headless, written as a trace. Refused
            // outside an overridden test data root; it opens no window and reads no real input or display.
            if (args != null && Array.IndexOf(args, Shimeji.ShimejiWindowSelfTest.Flag) >= 0)
            {
                Environment.Exit(Shimeji.ShimejiWindowSelfTest.Run(Console.Out,
                    Array.IndexOf(args, Shimeji.ShimejiWindowSelfTest.KeepScratchFlag) >= 0) ? 0 : 1);
            }
            int parityAt = args == null ? -1 : Array.IndexOf(args, Shimeji.ParityRunCommand.Flag);
            if (parityAt >= 0)
            {
                Environment.Exit(Shimeji.ParityRunCommand.Execute(args, parityAt, Console.Out));
            }

            RuntimeResourceChurnConfiguration resourceChurn = null;
            if (args != null &&
                Array.IndexOf(args, "--resource-churn-selftest") >= 0)
            {
                string churnError;
                if (!RuntimeResourceChurnConfiguration.TryCreate(
                        out resourceChurn,
                        out churnError))
                {
                    Debug.WriteLine(
                        "Resource churn self-test rejected: " + churnError);
                    Environment.Exit(2);
                }
                ResourceChurnSelfTestActive = true;
            }

            // A replacement claims its slot only once the process it replaces has gone (N-startup-fatal-slot-order-01): a fatal
            // exit starts its replacement while it still holds its own slot, so the replacement took slot 2, or was refused as a
            // third instance beside a second one. The wait's line is kept until the log below has started.
            var replacedWait = new System.Collections.Generic.List<string>();
            Action waitForReplaced = () => WaitForReplacedProcess(replacedWait.Add);
            IDisposable instanceLease = OpenStartupSlot(() => AppPaths.DataRoot, TryAcquireInstanceSlot,
                TryProbeDataRootWritable, (message, caption, icon) => MessageBox.Show(message, caption, MessageBoxButtons.OK, icon), waitForReplaced);
            if (instanceLease == null) return;
            try
            {
                // Rotate the diagnostic log before anything worth recording happens, and only once this
                // instance owns a slot, for the same reason the settings load waits: a rejected third
                // launch must not touch application data, including this. The slot decides the folder: the
                // second instance logs beside, not over, the first one's live file (N-audit-1106-221).
                DiagnosticLog.Start(InstanceSlotOf(instanceLease));
                foreach (string line in replacedWait)
                    DiagnosticLog.Write(LogCategory.App, "info", null, line);

                // A pre-rename Run entry is moved onto this executable HERE, at launch (RA-267): every
                // self-test flag has exited above, this instance owns a slot, and the log can record it.
                // Until now the rewrite lived only in StartupRegistration.Set, i.e. behind a Preferences
                // Apply that a user who upgraded with autostart on had no reason to press, because the pane
                // already showed the box ticked while Windows ran an entry pointing at the uninstalled
                // product's directory. Nothing is written when there is no legacy entry.
                if (StartupRegistration.MigrateLegacy())
                    DiagnosticLog.Write(LogCategory.App, "info", null,
                        "autostart: moved the pre-rename Run entry onto this executable");

                // Load/migrate mutable settings only after this instance owns a cross-session
                // slot, so a rejected third launch cannot write application data.
                MyData = new LocalData();

                // Apply the user's logging choices as soon as settings exist. Start() above already opened
                // the file with defaults, deliberately: the lines written between launch and this point are
                // the ones that explain a settings-load failure, and they would be lost if logging waited
                // for the settings that failed to load.
                try
                {
                    DiagnosticLog.Configure(
                        MyData.GetDiagnosticLog(),
                        MyData.GetDiagnosticLogMaxKilobytes(),
                        MyData.GetDiagnosticLogKeep(),
                        MyData.GetDiagnosticLogMutedCategories(),
                        MyData.GetDiagnosticLogMutedModules());
                }
                catch (Exception) { }
                if (!string.IsNullOrWhiteSpace(MyData.SettingsWarning))
                {
                    MessageBox.Show(
                        "DesktopAICompanion could not fully access its settings storage. " +
                        "It will continue with settings held in memory, but changes " +
                        "may not be saved.\r\n\r\n" +
                        MyData.SettingsWarning,
                        "Settings storage unavailable",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                // An unreadable settings.json that was replaced (from the backup, an earlier version's settings or the
                // defaults) and kept aside: said once, in its own box, because the box above says changes may not be
                // saved, which is false on this path (N-audit-1106-032). Until then a reset to defaults said nothing.
                if (!string.IsNullOrWhiteSpace(MyData.SettingsRecoveryNotice))
                {
                    DiagnosticLog.Write(LogCategory.App, "warn", null, "settings: " + MyData.SettingsRecoveryNotice);
                    MessageBox.Show(
                        MyData.SettingsRecoveryNotice,
                        "Settings recovered",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }

                // Check and parse the arguments
                const string SearchStringLocalXml = "localxml=";
                const string SearchStringWebXml = "webxml=";
                const string SearchStringInstall = "install=";
			    foreach (string s in args)
                {
                    if (s.StartsWith(SearchStringLocalXml, StringComparison.OrdinalIgnoreCase))
                    {
                        string localXmlPath = s.Substring(SearchStringLocalXml.Length);
                        try
                        {
                            InitialXmlOverride = ReadBoundedUtf8File(
                                localXmlPath,
                                CompanionXmlValidator.MaximumXmlBytes);
                            InitialXmlOverridePath = localXmlPath;
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(
                                "Could not load the requested local companion: " + ex.Message,
                                "Invalid companion",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Error);
                            return;
                        }
                    }
                    else if (s.StartsWith(SearchStringWebXml, StringComparison.OrdinalIgnoreCase) ||
                             s.StartsWith(SearchStringInstall, StringComparison.OrdinalIgnoreCase))
                    {
                        MessageBox.Show(
                            "Remote and legacy installer companion arguments are disabled. " +
                            "Import a bounded local XML file instead.",
                            "Unsupported companion source",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                        return;
                    }
                }

                // Show the system tray icon.
                using (ProcessIcon pi = new ProcessIcon())
                {
                    RegisterFatalExit(pi.RemoveForFatalExit, StartReplacement);
                    pi.Display();

                    RuntimeResourceChurn resourceChurnRunner = null;
                    System.Windows.Forms.Timer openTimer = null;
                    try
                    {
                        RunHostStartup(pi,
                            delegate { Mainthread = new StartUp(pi); },
                            delegate
                            {
                                if (resourceChurn != null)
                                    resourceChurnRunner = new RuntimeResourceChurn(Mainthread, resourceChurn);
                                if (!string.IsNullOrEmpty(ReopenOptionsPane))
                                {
                                    string paneToOpen = ReopenOptionsPane;
                                    ReopenOptionsPane = null;
                                    openTimer = new System.Windows.Forms.Timer { Interval = 1 };
                                    openTimer.Tick += delegate
                                    {
                                        openTimer.Stop();
                                        openTimer.Dispose();
                                        openTimer = null;
                                        if (!pi.ExitRequested) DesktopAICompanion.Wpf.OptionsShell.Open(paneToOpen);
                                    };
                                    openTimer.Start();
                                }
                            },
                            delegate(AppLifetime lifetime) { Application.Run(lifetime); });
                    }
                    finally
                    {
                        if (openTimer != null) openTimer.Dispose();
                        if (resourceChurnRunner != null)
                            resourceChurnRunner.Dispose();
                        if (Mainthread != null) Mainthread.Dispose();
                        Mainthread = null;
                        ResourceChurnSelfTestActive = false;
                    }
                }
            }
            finally
            {
                CompleteInstanceLifecycle(
                    instanceLease,
                    LaunchReplacement);
            }
        }

        // Initialization and form creation may pump installer messages. A delivered exit must survive
        // the return from the nested pump, even when Application.Exit had no outer loop to end.
        internal static void RunHostStartup(ProcessIcon pi, Action initialize, Action prepare, Action<AppLifetime> run)
        {
            if (pi.ExitRequested) return;
            initialize();
            if (pi.ExitRequested) return;
            using (var lifetime = new AppLifetime(pi.RequestSessionEndExit))
            {
                if (pi.ExitRequested) return;
                prepare();
                if (!pi.ExitRequested) run(lifetime);
            }
        }

        /// <summary>Only -- switches are reserved; existing localxml=/webxml=/install= inputs stay intact. An argument
        /// that is not a switch as written but CARRIES one is refused too: one that starts with "--" once its leading
        /// quotes and whitespace are skipped, or that holds a switch after a space or a comma inside it.</summary>
        internal static string FindUnknownSwitch(string[] args)
        {
            if (args == null) return null;
            string[] known = {
                StartUp.PetRosterSelfTestFlag, FactoryReset.Flag, "--pettyperegistry-selftest", "--hardening-selftest", "--audio-selftest",
                "--module-host-selftest", Plugins.ModuleHostSelfTest.ClassicInputFlag, "--fortunes-selftest", "--fortunes-engine-selftest",
                "--fortunes-smart-progress-selftest", "--aibrain-selftest", "--petstudio-selftest", Plugins.PetStudioModuleSelfTest.FilesFlag,
                WpfOptionsSelfTest.PreferencesSelectionFlag,
                WpfOptionsSelfTest.ResultDialogFlag, "--wpf-options-selftest", "--trayquestions-selftest", "--fullscreen-selftest",
                "--desktopwindows-selftest", "--traywatcher-selftest", ProcessIcon.StartupExitTestFlag, "--catalog-selftest", "--catalog-gallery-selftest", "--catalog-peer",
                "--online-selftest", "--security-selftest", "--resource-churn-selftest",
                Shimeji.ParityRunCommand.Flag, Shimeji.ShimejiWindowSelfTest.Flag, LastChance.SelfTestFlag, FatalExitSelfTest.Flag
            };
            foreach (string arg in args)
            {
                if (arg == null) continue;
                // A flag list that reached this process as ONE argument (N-bd-w7-host-1-01). A PowerShell array passed
                // through powershell.exe -File arrives as "'--hardening-selftest','--audio-selftest'", which starts with
                // a quote, so the first cut of this check, which looked only at arguments starting with "--", let it
                // through and the build started as the full app: every module, a companion on the desktop, the network
                // update checks and a real Scroll Lock blink, for ten minutes of a burn-down run. Every dispatch above
                // matches a flag spelled exactly, so an argument like this can never select a self-test; refusing it is
                // the only answer that does not start the app. The legacy companion inputs are exempt, as Main reads them
                // as written and their value is a path or an address, which may hold " --" as data.
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    if (IsLegacyCompanionInput(arg)) continue;
                    if (arg.TrimStart(SwitchQuoteOrSpace).StartsWith("--", StringComparison.Ordinal) ||
                        HoldsSwitchAfterSeparator(arg)) return arg;
                    continue;
                }
                // A known switch does not make the rest of its argument its value when that rest holds another switch:
                // "--reopen-options=Modules --hardening-selftest" would start the full app as a restart.
                if (HoldsSwitchAfterSeparator(arg)) return arg;
                if (Array.IndexOf(known, arg) >= 0) continue;
                // A modifier is a switch only beside the diagnostic it modifies (marathon 2026-12-01, F-B19): the window
                // self-test reads --keep-scratch, and refusing it here exited 2 before that diagnostic could run. Alone, or
                // beside any other diagnostic, it stays refused, since nothing else reads it.
                if (string.Equals(arg, Shimeji.ShimejiWindowSelfTest.KeepScratchFlag, StringComparison.Ordinal) &&
                    Array.IndexOf(args, Shimeji.ShimejiWindowSelfTest.Flag) >= 0) continue;
                if (arg.StartsWith("--module-selftest=", StringComparison.OrdinalIgnoreCase))
                {
                    // Reuse dispatch's normalization so an empty/quoted-empty diagnostic cannot
                    // become "no diagnostic requested" and fall through to normal app startup.
                    if (string.IsNullOrWhiteSpace(Plugins.ModuleConventionSelfTest.FindRequestedId(new[] { arg })))
                        return arg;
                    continue;
                }
                if (arg.StartsWith("--catalog-parse-file=", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith("--reopen-options=", StringComparison.OrdinalIgnoreCase) ||
                    arg.StartsWith(ReplacesProcessPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                return arg;
            }
            return null;
        }

        private static readonly char[] SwitchQuoteOrSpace = { '"', '\'', ' ', '\t', '\r', '\n' };

        /// <summary>The three inputs Main reads as companion arguments, matched the way Main matches them.</summary>
        private static bool IsLegacyCompanionInput(string arg)
        {
            return arg.StartsWith("localxml=", StringComparison.OrdinalIgnoreCase) ||
                   arg.StartsWith("webxml=", StringComparison.OrdinalIgnoreCase) ||
                   arg.StartsWith("install=", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether <paramref name="arg"/> holds "--" after a whitespace or a comma, quotes between them
        /// allowed: the joints a collapsed flag list keeps, "a --b", "'a' '--b'" and "'a','--b'".</summary>
        private static bool HoldsSwitchAfterSeparator(string arg)
        {
            for (int i = 0; i < arg.Length; i++)
            {
                if (!char.IsWhiteSpace(arg[i]) && arg[i] != ',') continue;
                int at = i + 1;
                while (at < arg.Length && (arg[at] == '"' || arg[at] == '\'')) at++;
                if (at + 1 < arg.Length && arg[at] == '-' && arg[at + 1] == '-') return true;
            }
            return false;
        }

        /// <param name="reopenPane">Optional pane title the relaunched instance should reopen Settings on
        /// (e.g. "Modules" after installing a module), passed through to the replacement process as
        /// <c>--reopen-options=&lt;pane&gt;</c>. Null/empty means the relaunch starts with Settings closed,
        /// same as a normal launch.</param>
        internal static void RequestRestart(string reopenPane = null)
        {
            Interlocked.Exchange(ref pendingRestart, new RestartRequest(reopenPane));
        }

        /// <summary>The pane title threaded into the next <see cref="LaunchReplacement"/>'s
        /// <c>--reopen-options=</c> argument, for self-test verification only.</summary>
        internal static string RestartReopenPaneForSelfTest { get { return Volatile.Read(ref pendingRestart)?.ReopenPane; } }

        internal static bool TryRequestRestartAfterSave(
            Func<bool> save,
            Action requestRestart)
        {
            if (save == null) throw new ArgumentNullException("save");
            if (requestRestart == null)
                throw new ArgumentNullException("requestRestart");
            if (!save()) return false;
            requestRestart();
            return true;
        }

        internal static void CompleteInstanceLifecycle(
            IDisposable instanceLease,
            Action<string> launchReplacement)
        {
            if (instanceLease == null)
                throw new ArgumentNullException("instanceLease");
            if (launchReplacement == null)
                throw new ArgumentNullException("launchReplacement");

            instanceLease.Dispose();
            LaunchRequestedReplacement(launchReplacement);
        }

        // Once one thread claims this request, the other cannot repeat its launch. A fatal exit need not wait
        // for an orderly launch already in flight; the OS might not have created that process yet.
        private static void LaunchRequestedReplacement(Action<string> startReplacement)
        {
            RestartRequest request = Interlocked.Exchange(ref pendingRestart, null);
            if (request != null) startReplacement(request.ReopenPane);
        }

        private static void LaunchReplacement(string reopenPane)
        {
            try
            {
                StartReplacement(reopenPane);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "DesktopAICompanion closed, but its replacement could not be started: " +
                    ex.Message,
                    "Restart failed",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        /// <summary>The fatal thread can own neither the instance lease nor the UI. Only the native tray removal
        /// and a replacement already requested by this process belong here. A tray failure still permits restart.</summary>
        internal static void RegisterFatalExit(Action removeTray, Action<string> startReplacement)
        {
            LastChance.RegisterExitStep(delegate
            {
                try { removeTray(); }
                catch (Exception failure) { LastChance.ReportExitFailure(failure); }
                LaunchRequestedReplacement(startReplacement);
            });
        }

        private static void StartReplacement(string reopenPane)
        {
            ProcessStartInfo info;
            using (Process self = Process.GetCurrentProcess())
                info = ReplacementStartInfo(Application.ExecutablePath, reopenPane, self.Id, StartTicksOf(self));
            using (Process replacement = Process.Start(info))
            {
                // Release only our process handle. The replacement keeps running.
            }
        }

        /// <summary>
        /// The replacement's start (N-audit-1201-F-C29): <c>--reopen-options=</c> as before, and
        /// <c>--replaces-process=&lt;pid&gt;:&lt;start ticks&gt;</c>, this process's id and its start time (UTC ticks, 0 when it
        /// could not be read). The replacement waits for this process to exit, bounded, before its launch-time module removals
        /// and update swaps (StartUp.ApplyPendingModuleChanges): even on an orderly restart the instance lease can be released while
        /// a module DLL this process had loaded (a foreground thread a module left, a slow shutdown) could still block the
        /// Directory.Move the swap makes, and the update stayed staged with the reason in the log only. The start time keeps a
        /// reused process id from being waited for; with no start time (0) the replacement waits for nothing at all. Pure.
        /// </summary>
        internal static ProcessStartInfo ReplacementStartInfo(string executablePath, string reopenPane, int processId, long startTicks)
        {
            var info = new ProcessStartInfo(executablePath);
            if (!string.IsNullOrEmpty(reopenPane))
                info.ArgumentList.Add("--reopen-options=" + reopenPane);
            info.ArgumentList.Add(ReplacesProcessPrefix + processId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
                Math.Max(0L, startTicks).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return info;
        }

        /// <summary>The value of this launch's first <c>--replaces-process=</c> switch, or null when it has none: what Main
        /// stores in <see cref="ReplacesProcessArgument"/> for <see cref="WaitForReplacedProcess"/>. Pure.</summary>
        internal static string ReplacesProcessFrom(string[] args)
        {
            if (args == null) return null;
            foreach (string arg in args)
                if (arg != null && arg.StartsWith(ReplacesProcessPrefix, StringComparison.OrdinalIgnoreCase))
                    return arg.Substring(ReplacesProcessPrefix.Length);
            return null;
        }

        /// <summary>A process's start time as UTC ticks, or 0 when it cannot be read.</summary>
        internal static long StartTicksOf(Process process)
        {
            try { return process.StartTime.ToUniversalTime().Ticks; }
            catch { return 0; }
        }

        /// <summary>How long the replacement waits for the process it replaces before it touches the module folders: ten
        /// seconds, after which the launch goes on and a swap still blocked keeps its update staged and says why (F-V02).</summary>
        internal const int ReplacedProcessWaitMilliseconds = 10000;

        /// <summary>The replacement's wait (N-audit-1201-F-C29), once, for the process named by this launch's
        /// <c>--replaces-process=</c>; a launch without one waits for nothing. What happened goes to <paramref name="log"/>.</summary>
        internal static void WaitForReplacedProcess(Action<string> log)
        {
            string argument = Interlocked.Exchange(ref ReplacesProcessArgument, null);
            if (argument == null) return;
            string outcome = WaitForProcessExit(argument, ReplacedProcessWaitMilliseconds);
            if (log != null) log("restart: " + outcome);
        }

        /// <summary>
        /// Wait up to <paramref name="timeoutMilliseconds"/> for the process <paramref name="argument"/> names
        /// ("&lt;pid&gt;:&lt;start ticks&gt;") to exit, and say what happened. A process that is gone, or whose start time is not
        /// the one named (its id was reused), is not waited for. Never throws.
        ///
        /// BOTH HALVES OF THE IDENTITY OR NO WAIT (N-audit-1201-F-C29, the review's sixth point). A start time of 0 (the
        /// sender could not read its own) and a process whose start time cannot be read now are not compared, and the wait
        /// is skipped: the id alone may be a reused one, and waiting on it would hold an unrelated process's bounded ten
        /// seconds in front of every module change. The wait is a scheduling hint either way, never proof of parentage.
        /// </summary>
        internal static string WaitForProcessExit(string argument, int timeoutMilliseconds)
        {
            int colon = (argument ?? "").IndexOf(':');
            int processId;
            long startTicks;
            if (colon <= 0 ||
                !int.TryParse(argument.Substring(0, colon), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out processId) ||
                !long.TryParse(argument.Substring(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out startTicks) ||
                processId <= 0)
                return "the replaced process '" + CatalogText.Echo(argument ?? "", 40) + "' could not be read; nothing was waited for";
            Process previous;
            try { previous = Process.GetProcessById(processId); }
            catch (Exception) { return "the replaced process " + processId + " had already exited"; }
            using (previous)
            {
                try
                {
                    if (startTicks == 0)
                        return "the replaced process " + processId + " came with no start time, so it cannot be told from a reused id; nothing was waited for";
                    long runningTicks = StartTicksOf(previous);
                    if (runningTicks == 0)
                        return "process " + processId + " has a start time that cannot be read, so it cannot be told from a reused id; nothing was waited for";
                    if (runningTicks != startTicks)
                        return "process " + processId + " is not the one replaced (its id was reused); nothing was waited for";
                    var waited = Stopwatch.StartNew();
                    if (previous.WaitForExit(Math.Max(0, timeoutMilliseconds)))
                        return "the replaced process " + processId + " exited after " + waited.ElapsedMilliseconds + " ms";
                    return "the replaced process " + processId + " was still running after " + timeoutMilliseconds +
                           " ms; the module folders are handled anyway";
                }
                catch (Exception ex) { return "the replaced process " + processId + " could not be waited for (" + ex.GetType().Name + ")"; }
            }
        }

        /// <summary>How long a slot's file lease is retried before the slot counts as unavailable. The
        /// file step can fail transiently (a scanner holding the lock file); a held MUTEX never does.</summary>
        private const int InstanceSlotTimeoutMilliseconds = 1000;

        /// <summary>The lease path of instance slot 1 or 2 under the data root; the lock file the lease
        /// holds is this plus ".lock". One definition, read by <see cref="FactoryReset"/> too, so the reset
        /// probes the same slots the launch takes (RA-245).</summary>
        internal static string InstanceSlotPath(int slot)
        {
            return InstanceSlotPath(AppPaths.DataRoot, slot);
        }

        /// <summary>The same path under a given data root, so the refusal probe below can be asserted on a scratch root.</summary>
        internal static string InstanceSlotPath(string dataRoot, int slot)
        {
            return Path.Combine(dataRoot, ".instance-slot-" + slot);
        }

        /// <summary>Take instance slot 1 or 2, waiting at most <paramref name="timeoutMilliseconds"/> for
        /// its file lease; null when it is held elsewhere or the data root cannot be written.</summary>
        internal static IDisposable TryAcquireInstanceSlot(int slot, int timeoutMilliseconds)
        {
            return TryAcquireInstanceSlot(AppPaths.DataRoot, slot, timeoutMilliseconds);
        }

        /// <summary>The two-step probe Main hands <see cref="OpenStartupSlot"/>, under a given root, so --module-host-selftest
        /// can claim a startup slot the way a launch does (N-startup-fatal-slot-order-01).</summary>
        internal static IDisposable AcquireStartupSlot(string root)
        {
            return TryAcquireInstanceSlot(root);
        }

        internal static IDisposable TryAcquireInstanceSlot(string root, int slot, int timeoutMilliseconds)
        {
            string path = InstanceSlotPath(root, slot);
            IDisposable lease = CrossSessionLock.TryAcquire(
                CrossSessionLock.BuildGlobalMutexName("Instance" + slot, path),
                path,
                timeoutMilliseconds);
            return lease == null ? null : new InstanceSlotLease(slot, lease);
        }

        /// <summary>Which slot a lease from <see cref="TryAcquireInstanceSlot(int, int)"/> holds: 1 or 2, and 0
        /// for anything else. The diagnostic log reads it so the second instance logs in its own folder
        /// (N-audit-1106-221, <see cref="DiagnosticLog.DirectoryForSlot"/>).</summary>
        internal static int InstanceSlotOf(IDisposable lease)
        {
            var slotLease = lease as InstanceSlotLease;
            return slotLease == null ? 0 : slotLease.Slot;
        }

        /// <summary>A slot's lease that remembers which slot it is. The lease is carried rather than the
        /// number returned beside it, so the two-step probe below keeps its single "slot 1, else slot 2"
        /// expression and the answer cannot disagree with the lease actually held.</summary>
        private sealed class InstanceSlotLease : IDisposable
        {
            private readonly IDisposable _inner;
            internal readonly int Slot;

            internal InstanceSlotLease(int slot, IDisposable inner)
            {
                Slot = slot;
                _inner = inner;
            }

            public void Dispose()
            {
                _inner.Dispose();
            }
        }

        internal delegate bool DataRootProbe(string root, out string fault);

        // A failed first lookup has no slot or log yet. Report it before attempting either. waitForReplaced runs before the
        // slot is asked for: a replacement started by a fatal exit is launched while its predecessor still holds its slot, and
        // the fatal thread cannot release that lease (a mutex belongs to the thread that took it), so the replacement waits,
        // bounded, for the predecessor's exit, which releases it (N-startup-fatal-slot-order-01).
        internal static IDisposable OpenStartupSlot(Func<string> resolveRoot, Func<string, IDisposable> acquireSlot,
            DataRootProbe probeWritable, Action<string, string, MessageBoxIcon> report, Action waitForReplaced)
        {
            string root;
            try { root = resolveRoot(); }
            catch (Exception ex)
            {
                Exception cause = ex.GetBaseException();
                ReportDataRootFault("(unresolvable)", cause.GetType().Name + ": " + cause.Message, report);
                return null;
            }

            waitForReplaced();
            IDisposable lease = acquireSlot(root);
            if (lease != null) return lease;

            // A refused slot can also mean its lock file or directory could not be written (RA-247).
            string dataRootFault;
            if (!probeWritable(root, out dataRootFault))
            {
                ReportDataRootFault(root, dataRootFault, report);
                return null;
            }
            report("Application is already running! Only 2 instances are allowed.", "Information", MessageBoxIcon.Information);
            return null;
        }

        private static void ReportDataRootFault(string root, string fault, Action<string, string, MessageBoxIcon> report)
        {
            report("DesktopAICompanion cannot write to its data folder, so it cannot start:\r\n" +
                (root ?? "(unknown)") + "\r\n\r\n" + fault + "\r\n\r\n" +
                "A portable copy keeps its data beside the executable: move it to a folder you can " +
                "write to, or set " + AppPaths.DataRootOverrideEnvironmentVariable + " to one.",
                "Data folder not writable", MessageBoxIcon.Error);
        }

        private static IDisposable TryAcquireInstanceSlot(string root)
        {
            // A held slot is a definite answer, so it is asked with no wait first (RA-250): the second
            // allowed instance used to sit for the whole 1000 ms lease timeout on slot 1, which a live
            // process owned and was never going to release, before it tried slot 2, and a third launch paid
            // both timeouts before its refusal. The patient attempts stay for the one thing the wait is FOR,
            // a transient failure to open a free slot's lock file, so a slot that answered "held" at once
            // is retried at length only when neither slot could be taken immediately, which is the refusal
            // path or a transient, never the second instance's normal start.
            IDisposable lease = TryAcquireInstanceSlot(root, 1, 0) ?? TryAcquireInstanceSlot(root, 2, 0);
            if (lease != null) return lease;
            lease = TryAcquireInstanceSlot(root, 1, InstanceSlotTimeoutMilliseconds);
            return lease ?? TryAcquireInstanceSlot(root, 2, InstanceSlotTimeoutMilliseconds);
        }

        /// <summary>
        /// Whether the data root can be created and written: the question a refused slot cannot answer on
        /// its own (RA-247). Creates the directory and opens, then deletes, one probe file inside it. Any
        /// failure is "no", with the exception's own words, because that text is what the message box can
        /// tell a user whose log cannot be written.
        /// </summary>
        internal static bool TryProbeDataRootWritable(out string fault)
        {
            string root;
            try { root = AppPaths.DataRoot; }
            catch (Exception ex)
            {
                fault = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
            return TryProbeDataRootWritable(root, out fault);
        }

        /// <summary>The probe above for a given data root: the self-test's seam, so it runs on a scratch root.</summary>
        internal static bool TryProbeDataRootWritable(string root, out string fault)
        {
            fault = null;
            try
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    fault = "no data folder is configured";
                    return false;
                }
                Directory.CreateDirectory(root);
                using (new FileStream(
                    Path.Combine(root, ".instance-probe"),
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete,
                    1,
                    FileOptions.DeleteOnClose))
                {
                }
                // THE SLOTS' OWN LOCK FILES (marathon 2026-12-01, F-B20). The file above is a different file, so a root that
                // takes new files while both slot files are read-only (or one is, beside a live instance) passed this probe,
                // and the refusal was reported as two running instances with none running. A lock file this process may not
                // open for writing refuses the launch as surely as a held one; one a live instance holds (no sharing) is
                // the other answer and is left to the running-instance message.
                for (int slot = 1; slot <= 2; slot++)
                {
                    string lockPath = InstanceSlotPath(root, slot) + ".lock";
                    if (!File.Exists(lockPath)) continue;
                    try
                    {
                        using (new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None))
                        {
                        }
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        fault = "the instance lock file " + lockPath + " cannot be written (" + ex.GetType().Name + ": " + ex.Message + ")";
                        return false;
                    }
                    catch (IOException)
                    {
                        // Held: a running instance has it open.
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                fault = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        // ONE Main. The #else branch that sat here was the upstream Store build's entry point: it named a
        // LocalData.LocalData type and Windows.Storage, neither of which exists in this repository, so it never
        // compiled and only hid ~20 errors behind a lost DefineConstants; IsApplicationInstalled beside it had no
        // caller (F283). The PORTABLE symbol went with them.

        private static string ReadBoundedUtf8File(string path, int maximumBytes)
        {
            CompanionXmlValidator.RetainedLocalXmlFile retained;
            string pathError;
            if (!CompanionXmlValidator.TryOpenLocalXmlFile(
                    path,
                    out retained,
                    out pathError))
                throw new InvalidDataException(pathError);

            using (retained)
            using (var stream = retained.OpenRead(4096))
            {
                if (stream.Length > maximumBytes)
                    throw new InvalidDataException(
                        "The local companion XML exceeds its size limit.");
                using (var memory = new MemoryStream(
                    (int)Math.Min(stream.Length, maximumBytes)))
                {
                    byte[] buffer = new byte[8192];
                    int total = 0;
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        total = checked(total + read);
                        if (total > maximumBytes)
                            throw new InvalidDataException(
                                "The local companion XML exceeds its size limit.");
                        memory.Write(buffer, 0, read);
                    }

                    byte[] bytes = memory.ToArray();
                    int offset = bytes.Length >= 3 &&
                                 bytes[0] == 0xEF &&
                                 bytes[1] == 0xBB &&
                                 bytes[2] == 0xBF
                        ? 3
                        : 0;
                    return new System.Text.UTF8Encoding(false, true).GetString(
                        bytes,
                        offset,
                        bytes.Length - offset);
                }
            }
        }
    }

    internal sealed class RuntimeResourceChurnConfiguration
    {
        internal string MarkerPath;
        internal int Cycles;
        internal int IntervalMilliseconds;
        internal int MinimumDurationMilliseconds;
        // The ceiling on the self-extension described in RuntimeResourceChurn.CycleTimer_Tick. The
        // driver computes it to sit inside its own completion deadline, so a box too slow to reach a
        // verdict still publishes a marker and earns a specific failure instead of the generic
        // "did not publish its completion marker".
        internal int MaximumDurationMilliseconds;
        internal int ExitDelayMilliseconds;

        internal static bool TryCreate(
            out RuntimeResourceChurnConfiguration configuration,
            out string error)
        {
            configuration = null;
            error = null;
            try
            {
                string configuredRoot =
                    Environment.GetEnvironmentVariable(
                        "DESKTOP_AI_COMPANION_DATA_ROOT");
                if (string.IsNullOrWhiteSpace(configuredRoot) ||
                    !Path.IsPathRooted(configuredRoot))
                    throw new InvalidOperationException(
                        "DESKTOP_AI_COMPANION_DATA_ROOT must name an absolute isolated directory.");

                string root = Path.GetFullPath(configuredRoot)
                    .TrimEnd(Path.DirectorySeparatorChar);
                string temp = Path.GetFullPath(Path.GetTempPath())
                    .TrimEnd(Path.DirectorySeparatorChar);
                string requiredPrefix =
                    temp + Path.DirectorySeparatorChar +
                    "DesktopAICompanion-ResourceSoak-";
                if (!root.StartsWith(
                        requiredPrefix,
                        StringComparison.OrdinalIgnoreCase) ||
                    root.Length <= requiredPrefix.Length)
                    throw new InvalidOperationException(
                        "The resource churn data root must use the temporary " +
                        "DesktopAICompanion-ResourceSoak-* boundary.");

                configuration = new RuntimeResourceChurnConfiguration
                {
                    MarkerPath = Path.Combine(
                        root,
                        "resource-churn-result.json"),
                    Cycles = ReadBoundedInteger(
                        "DESKTOPPET_RESOURCE_CHURN_CYCLES",
                        32,
                        4,
                        1000),
                    IntervalMilliseconds = ReadBoundedInteger(
                        "DESKTOPPET_RESOURCE_CHURN_INTERVAL_MS",
                        250,
                        50,
                        5000),
                    MinimumDurationMilliseconds = ReadBoundedInteger(
                        "DESKTOPPET_RESOURCE_CHURN_MIN_DURATION_MS",
                        10000,
                        1000,
                        900000),
                    MaximumDurationMilliseconds = ReadBoundedInteger(
                        "DESKTOPPET_RESOURCE_CHURN_MAX_DURATION_MS",
                        120000,
                        1000,
                        1800000),
                    ExitDelayMilliseconds = ReadBoundedInteger(
                        "DESKTOPPET_RESOURCE_CHURN_EXIT_DELAY_MS",
                        5000,
                        1000,
                        30000)
                };
                if (configuration.MaximumDurationMilliseconds <
                    configuration.MinimumDurationMilliseconds)
                    throw new InvalidOperationException(
                        "DESKTOPPET_RESOURCE_CHURN_MAX_DURATION_MS must not be below the minimum duration.");
                return true;
            }
            catch (Exception ex)
            {
                configuration = null;
                error = ex.Message;
                return false;
            }
        }

        private static int ReadBoundedInteger(
            string name,
            int fallback,
            int minimum,
            int maximum)
        {
            string value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            int parsed;
            if (!int.TryParse(value, out parsed) ||
                parsed < minimum ||
                parsed > maximum)
                throw new InvalidOperationException(
                    name + " is outside its diagnostic bound.");
            return parsed;
        }
    }

    internal sealed class RuntimeResourceChurn : IDisposable
    {
        private readonly StartUp runtime;
        private readonly RuntimeResourceChurnConfiguration configuration;
        private readonly System.Windows.Forms.Timer cycleTimer;
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private System.Windows.Forms.Timer exitTimer;
        private bool finished;
        private int cycles;
        private int speechAndPetCycles;
        private int trayAndMenuCycles;

        // Per-STEP GDI/USER accounting. The soak reports whole-process growth, which proves a leak
        // exists but not which of the three churn steps produced it -- and chasing that by reading code
        // found nothing, because every explicit GDI site in the churn path disposes correctly. These
        // counters answer "which step" directly, and keep answering it for the next leak.
        private long petGdi, petUser, trayGdi, trayUser, menuGdi, menuUser, questionGdi, questionUser;
        private int questionCardCycles;

        // The tick-companion step (N-shimeji-1106-04): a pack member with a WAV clip, staged, run in two windows and played
        // into this output, which has a mixer and NO device (the soak makes no sound, and the decode still runs). One for
        // the run, created before the baseline so its own mixer is not counted as growth.
        private readonly AudioOutput tickAudio;
        private long tickGdi, tickUser;
        private int tickCompanionCycles;

        // Post-finalization readings, taken at the start and end of churning. Their difference is the
        // only figure that distinguishes a real leak from finalizer lag; see SettleAndSample.
        private int baselineGdi, baselineUser, baselineHandles;
        private int settledGdi, settledUser, settledHandles;

        // Post-finalization readings taken periodically DURING the run, so the shape can be read and not
        // just the endpoints. A true leak is linear in cycles; a warming cache (fonts, brushes, the first
        // sprite decode) rises and then flattens. Endpoint-only figures cannot tell those apart, which is
        // what left BUG-004 ambiguous after the first measurement.
        private readonly JsonArray settledSeries = new JsonArray();
        private const int SettledSampleEveryCycles = 40;

        // Two settled samples is the floor the verdict needs: one cannot distinguish a warming cache
        // from a leak, because there is no second point to take a slope from. The driver asserts the
        // same number, and this is the field that lets the loop meet it rather than report short.
        private const int MinimumSettledSamples = 2;
        private bool extendedForSettledSamples;

        [DllImport("user32.dll")]
        private static extern int GetGuiResources(IntPtr process, int flags);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        private const int GrGdiObjects = 0;
        private const int GrUserObjects = 1;

        private static void SampleGui(out int gdi, out int user)
        {
            IntPtr me = GetCurrentProcess();
            gdi = GetGuiResources(me, GrGdiObjects);
            user = GetGuiResources(me, GrUserObjects);
        }

        /// <summary>Kernel handle count, which is finalizer-bound in exactly the same way.</summary>
        private static int SampleHandles()
        {
            using (Process self = Process.GetCurrentProcess()) return self.HandleCount;
        }

        internal RuntimeResourceChurn(
            StartUp runtime,
            RuntimeResourceChurnConfiguration configuration)
        {
            this.runtime = runtime ??
                throw new ArgumentNullException("runtime");
            this.configuration = configuration ??
                throw new ArgumentNullException("configuration");
            cycleTimer = new System.Windows.Forms.Timer
            {
                Interval = configuration.IntervalMilliseconds
            };
            cycleTimer.Tick += CycleTimer_Tick;
            tickAudio = new AudioOutput();
            tickAudio.StartSilentForTest();
            // Baseline AFTER full finalization, so the figure this run is judged against does not
            // include whatever happened to be awaiting a finalizer when churning began.
            SettleAndSample(out baselineGdi, out baselineUser, out baselineHandles);
            cycleTimer.Start();
        }

        /// <summary>
        /// Collect, run finalizers, collect again, then read the OS counters.
        ///
        /// BUG-004. Sampling raw GDI/USER while churning measures a sawtooth: native handles held by
        /// Bitmap/Font/Icon/Form finalizers are released only when the GC runs, so the same healthy build
        /// reads "+206" or "-24" depending purely on where the last sample landed relative to a
        /// collection. Measured 2026-09-10: GDI climbed to 193, dropped to 58 in one sample, then climbed
        /// again -- and the historical "GDI -24" PASS was a run that happened to end just after a
        /// collection, so it was never evidence of health.
        ///
        /// Forcing finalization first turns an unanswerable question ("is this growth a leak or timing?")
        /// into the answerable one: after everything collectable HAS been collected, did the process
        /// permanently lose handles? A true leak survives this; finalizer lag does not.
        /// </summary>
        private static void SettleAndSample(out int gdi, out int user, out int handles)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            SampleGui(out gdi, out user);
            handles = SampleHandles();
        }

        private void CycleTimer_Tick(object sender, EventArgs e)
        {
            cycleTimer.Stop();
            try
            {
                RunCycle(cycles);
                cycles++;
                if (cycles >= configuration.Cycles &&
                    elapsed.ElapsedMilliseconds >=
                        configuration.MinimumDurationMilliseconds)
                {
                    // THE RUN EXTENDS ITSELF RATHER THAN ENDING SHORT OF A VERDICT.
                    //
                    // A settled sample lands every SettledSampleEveryCycles cycles, but this loop used
                    // to end on wall clock alone, so how many samples a run produced depended on how
                    // fast the box happened to be turning cycles. Nothing tied the two together: the
                    // driver's documented default asks for 15 target cycles while the FIRST settled
                    // sample is at cycle 40, so every sample the soak has ever published came from the
                    // minimum-duration overrun rather than from the cycle target.
                    //
                    // Measured 2026-09-28 while running the release gates: the documented default
                    // published 1 settled sample and threw "Increase -DurationSeconds", then passed
                    // unchanged on the next run. That is a red that says nothing about the build, and
                    // it teaches people to re-run rather than read.
                    //
                    // Cycling on until the verdict has its samples costs an idle box nothing -- it is
                    // past cycle 80 well before the minimum duration elapses -- and costs a loaded one
                    // a few seconds. MaximumDurationMilliseconds bounds it.
                    if (settledSeries.Count >= MinimumSettledSamples ||
                        elapsed.ElapsedMilliseconds >=
                            configuration.MaximumDurationMilliseconds)
                    {
                        Finish(true, null);
                        return;
                    }
                    extendedForSettledSamples = true;
                }
                cycleTimer.Start();
            }
            catch (Exception ex)
            {
                Finish(false, ex);
            }
        }

        private void RunCycle(int cycle)
        {
            int gdi0, user0, gdi1, user1;
            string astral = char.ConvertFromUtf32(0x1F642);
            string speech =
                "Resource churn " + cycle + " " + astral +
                " exercises text, bubble paint, and companion image ownership.";
            SampleGui(out gdi0, out user0);
            if (!runtime.RunResourceChurnPetCycle(speech))
                throw new InvalidOperationException(
                    "The speech/pet churn path did not complete.");
            SampleGui(out gdi1, out user1);
            petGdi += gdi1 - gdi0;
            petUser += user1 - user0;
            speechAndPetCycles++;

            // The About/Help dialogs are now themed WPF windows (the WinForms AboutBox/FormHelp were retired).
            // They aren't exercised in this GDI/handle-leak WinForms soak: showing a modal WPF dialog headlessly
            // in a loop is fragile, and the WPF chrome isn't what this harness measures. The speech/pet/tray/menu
            // churn below is the meaningful coverage.

            SampleGui(out gdi0, out user0);
            if (!runtime.RefreshTrayIconForResourceChurn())
                throw new InvalidOperationException(
                    "The tray icon refresh path did not complete.");
            SampleGui(out gdi1, out user1);
            trayGdi += gdi1 - gdi0;
            trayUser += user1 - user0;

            SampleGui(out gdi0, out user0);
            ContextMenus.RefreshSpeechMenuItem();
            SampleGui(out gdi1, out user1);
            menuGdi += gdi1 - gdi0;
            menuUser += user1 - user0;
            trayAndMenuCycles++;

            // App 1.6.0: a question card per cycle, shown and closed -- a new WPF window each time, so a leak in it
            // grows with every question a module asks.
            SampleGui(out gdi0, out user0);
            if (!runtime.RunResourceChurnQuestionCycle(cycle))
                throw new InvalidOperationException(
                    "The question card churn path did not complete.");
            SampleGui(out gdi1, out user1);
            questionGdi += gdi1 - gdi0;
            questionUser += user1 - user0;
            questionCardCycles++;

            // Tick companions (the Shimeji runtime, 1.9.0 on): their windows, the staged pair, the tick host and the WAV
            // clip's decode, none of which the classic pet step above reaches. The settled series below judges them with
            // the rest; the per-step figures say which step grew.
            SampleGui(out gdi0, out user0);
            string tickFailure = Shimeji.ShimejiWindowSelfTest.RunResourceChurnTickCycle(tickAudio, cycle);
            if (tickFailure != null)
                throw new InvalidOperationException(
                    "The tick companion churn path did not complete: " + tickFailure);
            SampleGui(out gdi1, out user1);
            tickGdi += gdi1 - gdi0;
            tickUser += user1 - user0;
            tickCompanionCycles++;

            if (cycle > 0 && cycle % SettledSampleEveryCycles == 0)
            {
                int sg, su, sh;
                SettleAndSample(out sg, out su, out sh);
                settledSeries.Add(new JsonObject
                {
                    ["cycle"] = cycle,
                    ["gdi"] = sg,
                    ["user"] = su,
                    ["handles"] = sh,
                });
            }
        }

        private void Finish(bool passed, Exception failure)
        {
            if (finished) return;
            finished = true;
            cycleTimer.Stop();
            elapsed.Stop();
            // The exit timer is armed whatever the verdict's own sampling and write do (N-audit-1106-242). `finished` is
            // set above, so a throw from here used to reach CycleTimer_Tick's catch, whose Finish(false, ex) returned at
            // once: no exit timer was armed and the soak never exited, with no marker to say why. A failed write now
            // fails the run by its exit code and says so on stderr, and the process still leaves.
            try
            {
                SettleAndSample(out settledGdi, out settledUser, out settledHandles);
                WriteMarker(passed, failure);
                if (!passed) Environment.ExitCode = 1;
            }
            catch (Exception verdictFailure)
            {
                Environment.ExitCode = 1;
                try { Console.Error.WriteLine("resource churn: the verdict could not be written: " + verdictFailure.GetType().Name + ": " + verdictFailure.Message); }
                catch { }
            }

            exitTimer = new System.Windows.Forms.Timer
            {
                Interval = configuration.ExitDelayMilliseconds
            };
            exitTimer.Tick += ExitTimer_Tick;
            exitTimer.Start();
        }

        private void WriteMarker(bool passed, Exception failure)
        {
            string markerDirectory =
                Path.GetDirectoryName(configuration.MarkerPath);
            Directory.CreateDirectory(markerDirectory);
            var result = new JsonObject
            {
                ["result"] = passed ? "PASS" : "FAIL",
                ["cycles"] = cycles,
                ["targetCycles"] = configuration.Cycles,
                ["elapsedMilliseconds"] = elapsed.ElapsedMilliseconds,
                ["minimumDurationMilliseconds"] =
                    configuration.MinimumDurationMilliseconds,
                ["speechAndPetCycles"] = speechAndPetCycles,
                ["trayAndMenuCycles"] = trayAndMenuCycles,
                ["questionCardCycles"] = questionCardCycles,
                ["tickCompanionCycles"] = tickCompanionCycles,
                // Net GDI/USER attributable to each step across the whole run. A step that allocates
                // and frees nets ~0; a step that leaks grows roughly linearly with cycles.
                ["petGdiNet"] = petGdi,
                ["petUserNet"] = petUser,
                ["trayGdiNet"] = trayGdi,
                ["trayUserNet"] = trayUser,
                ["menuGdiNet"] = menuGdi,
                ["menuUserNet"] = menuUser,
                ["questionGdiNet"] = questionGdi,
                ["questionUserNet"] = questionUser,
                ["tickGdiNet"] = tickGdi,
                ["tickUserNet"] = tickUser,
                // The leak verdict: counters after full finalization, at the start and end of churning.
                ["baselineGdiSettled"] = baselineGdi,
                ["baselineUserSettled"] = baselineUser,
                ["baselineHandlesSettled"] = baselineHandles,
                ["settledGdi"] = settledGdi,
                ["settledUser"] = settledUser,
                ["settledHandles"] = settledHandles,
                ["settledGdiGrowth"] = settledGdi - baselineGdi,
                ["settledUserGrowth"] = settledUser - baselineUser,
                ["settledSeries"] = settledSeries,
                ["settledSampleCount"] = settledSeries.Count,
                ["minimumSettledSamples"] = MinimumSettledSamples,
                ["maximumDurationMilliseconds"] =
                    configuration.MaximumDurationMilliseconds,
                ["extendedForSettledSamples"] = extendedForSettledSamples,
                ["error"] = failure == null
                    ? null
                    : failure.GetType().Name + ": " + failure.Message
            };
            string temporary =
                configuration.MarkerPath + ".tmp-" +
                Process.GetCurrentProcess().Id;
            File.WriteAllText(
                temporary,
                result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
            if (File.Exists(configuration.MarkerPath))
                File.Delete(configuration.MarkerPath);
            File.Move(temporary, configuration.MarkerPath);
        }

        private void ExitTimer_Tick(object sender, EventArgs e)
        {
            exitTimer.Stop();
            Application.Exit();
        }

        public void Dispose()
        {
            cycleTimer.Stop();
            cycleTimer.Tick -= CycleTimer_Tick;
            cycleTimer.Dispose();
            tickAudio.Dispose();
            if (exitTimer != null)
            {
                exitTimer.Stop();
                exitTimer.Tick -= ExitTimer_Tick;
                exitTimer.Dispose();
                exitTimer = null;
            }
        }
    }
}
