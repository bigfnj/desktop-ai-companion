using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DesktopAICompanion.Ai;

namespace DesktopAICompanion
{
    /// <summary>
    /// StartUp class. This class will initialize the entire application and define some constants.
    /// </summary>
    public sealed partial class StartUp : IDisposable, DesktopAICompanion.Options.ICompanionRuntime
    {
        /// <summary>
        /// Maximal sheeps (too much sheeps will cover too much the screen and would not be nice to see).
        /// </summary>
        public const int MAX_SHEEPS = 16;

        /// <summary>
        /// DEBUG TYPE. If you press "SHIFT" by starting the application, a debug Window will appear.
        /// </summary>
        public enum DEBUG_TYPE
        {
            /// <summary>
            /// Only info, to show what is happening.
            /// </summary>
            info = 1,
            /// <summary>
            /// Something important happened or something that was not expected.
            /// </summary>
            warning = 2,
            /// <summary>
            /// An error is occurred. The application need to do something that was not expected.
            /// </summary>
            error = 3,
        }

        /// <summary>
        /// A timer to allow some times to the sheeps to die, before the application will close definitively.
        /// </summary>
        private readonly System.Windows.Forms.Timer timer1 =
            new System.Windows.Forms.Timer();

        /// <summary>
        /// Each sheep is in a different form.
        /// </summary>
        readonly FormCompanion[] sheeps = new FormCompanion[MAX_SHEEPS];
        readonly RetiringValueRegistry<FormCompanion> retiringPets =
            new RetiringValueRegistry<FormCompanion>();

        /// <summary>
        /// Debug window, used only if SHIFT was pressed by starting the application.
        /// </summary>
        static FormDebug debug = null;
        static readonly object debugLock = new object();

        /// <summary>
        /// Number of currently active sheeps.
        /// </summary>
        int iSheeps = 0;

        /// <summary>
        /// The XML file where all animations are defined.
        /// </summary>
        Xml xml;

        /// <summary>
        /// Class of the animations. All animations are stored there.
        /// </summary>
        Animations animations;

        // Extra pet types spawned "alongside" the active one (id -> loaded Xml/Animations + refcount).
        // The active pair above (xml/animations) is the default type and is never in the registry; only
        // extra types are reference-counted and disposed when their last pet closes. UI-thread only.
        readonly CompanionTypeRegistry registry = new CompanionTypeRegistry();
        readonly Dictionary<FormCompanion, CompanionTypeRegistry.Entry> petEntries =
            new Dictionary<FormCompanion, CompanionTypeRegistry.Entry>();
        AudioOutput audioOutput;   // host-owned audio output (B1): plays animation sounds, later TTS
        // Startup spawn plan: the persisted pet mix flattened to one id per pet, spawned one-per-tick.
        List<string> spawnPlan;
        int spawnPlanIndex;

        /// <summary>
        /// Process Icon. The tray icon on the taskbar.
        /// </summary>
        readonly ProcessIcon pi;


        bool disposed;


        // Poke-escalation state (right-clicking the sheep). Thresholds are tunable; the sass lines
        // live in PokeReactions so more can be slotted in later.
        //
        // PER PET, not per app. This state used to be three shared fields, which was invisible while every
        // reaction was broadcast to every pet: poke Pearl three times and then Rick once, and Rick answered at
        // the sass tier because he inherited Pearl's count. Once the sass goes only to the pet you clicked
        // that becomes plainly wrong, and the 12s rich-reaction cooldown was worse -- poking four pets in turn
        // produced one reaction and three silences, which reads as broken rather than as a cooldown.
        // A weak table so a removed pet's state is collected with it and nothing has to be cleaned up.
        private sealed class PokeState
        {
            public int Count;
            public DateTime LastPokeUtc = DateTime.MinValue;
            public DateTime LastReactionUtc = DateTime.MinValue;
        }
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FormCompanion, PokeState> pokeStates =
            new System.Runtime.CompilerServices.ConditionalWeakTable<FormCompanion, PokeState>();
        const double PokeResetSeconds = 7.0;   // a pause this long starts a fresh poke session
        const int PokeIgnoreFrom = 3;          // pokes 3-4: ignore (turn away, no words)
        const int PokeSassFrom   = 5;          // pokes 5-11: verbal sass
        const int PokeEscapeAt   = 12;         // poke 12: bathtub escape

        // Poke 1 of a session offers a "rich" reaction (an AI quip / a fortune / nothing) through the
        // arbitrated poke-responder chain. Its cooldown is deliberately INDEPENDENT of PokeResetSeconds:
        // the 7s reset governs the sass ladder, while this longer window stops a rich reaction from firing
        // on every brief pause. A poke-1 inside the cooldown simply stays silent (the sass ladder still
        // advances normally underneath), so the pet doesn't become a quip vending machine.
        const double PokeReactionCooldownSeconds = 12.0;

        /// <summary>Polls the pet's fall on launch and speaks a fortune once it has settled (see below).</summary>
        System.Windows.Forms.Timer landTimer;
        int landPrevY = int.MinValue;   // pet's last Y; it's falling only while Y increases
        int landStable;                 // consecutive polls with no downward movement
        int landTicks;                  // total polls (for the min-delay + safety cap)

        /// <summary>Random-drop timer: periodically speaks a fortune at a randomized interval
        /// (the Fortunes module owns the fortune itself). Null when the feature is disabled.</summary>
        System.Windows.Forms.Timer dropTimer;
        EventHandler dropTimerHandler;

        /// <summary>Random source for the jittered random-drop interval.</summary>
        readonly Random aiRand = new Random();

        /// <summary>Drives the weekly module-update check (AppUpdateCheck.ContentInterval). Null when no module ever loaded.</summary>
        System.Windows.Forms.Timer moduleUpdateTimer;
        EventHandler moduleUpdateTimerHandler;
        bool moduleUpdateCheckRunning;

        /// <summary>Set as the first act of <see cref="KillSheeps"/> and never cleared: the app is on its way
        /// out, and nothing may spawn, restage or persist behind the exit (F312).</summary>
        private bool shuttingDown;

        /// <summary>Set while <see cref="ReloadPetType"/> is swapping one type's pets, so the respawns are
        /// not announced to modules as new arrivals. See the note in AddSheepCore.</summary>
        bool reloadInProgress;

        /// <summary>True while the default companion runs a companion XML the user loaded by hand (a drop, or
        /// localxml=) rather than a companion's own file. Such a default is not that file's to update, so
        /// <see cref="ReloadPetType"/> does not ask for a restart on its behalf: the restart would run the same XML.
        /// Set where the default is staged, at launch and in <see cref="LoadNewXMLFromString"/>.</summary>
        bool activeSlotIsCustom;
        private const int ModuleUpdateFirstPassMilliseconds = 2 * 60 * 1000;        // let launch settle first
        private const int ModuleUpdateCadenceMilliseconds = 6 * 60 * 60 * 1000;     // then notice a month rolling over

        /// <summary>
        /// Constructor. Called when application is started.
        /// </summary>
        /// <param name="processIcon">ProcessIcon class, to change icon when a new pet is selected.</param>
        // Plugin host bridge + module loader (S1). Modules load in the ctor and receive lifecycle
        // events raised from the existing hook points below; the current features stay in place alongside.
        internal DesktopAICompanion.Plugins.CompanionHost Host { get; private set; }
        private DesktopAICompanion.Plugins.ModuleHost moduleHost;
        /// <summary>Currently loaded modules (Modules pane display), or empty before/without a host.</summary>
        internal IReadOnlyList<DesktopAICompanion.Modules.IModule> LoadedModules
        {
            get { return moduleHost != null ? moduleHost.Modules : Array.Empty<DesktopAICompanion.Modules.IModule>(); }
        }

        /// <summary>The loaded modules as the loader ADMITTED them, id and permissions (N-audit-1201-F-C01): what the host's
        /// permission gate answers from, never the modules' live Info. Empty before or without a host.</summary>
        internal IReadOnlyList<DesktopAICompanion.Plugins.ModuleAdmission> AdmittedModules
        {
            get { return moduleHost != null ? moduleHost.Admissions : Array.Empty<DesktopAICompanion.Plugins.ModuleAdmission>(); }
        }

        /// <summary>The permissions the module loaded from <paramref name="folder"/> was admitted with, or null when none was
        /// loaded from it: the baseline of the Modules pane's update question (N-audit-1201-F-C01), never the module's Info.</summary>
        internal DesktopAICompanion.Modules.ModulePermissions? AdmittedModulePermissionsOf(string folder)
        {
            return moduleHost != null ? moduleHost.AdmittedPermissionsOf(folder) : null;
        }

        /// <summary>The id the module loaded from <paramref name="folder"/> was admitted under (Codex ff5c1ae9, point 3b), or
        /// null when none was loaded from it: what an uninstall records, never a fresh read of the module's Info.</summary>
        internal string AdmittedModuleIdOf(string folder)
        {
            return moduleHost != null ? moduleHost.AdmittedIdOf(folder) : null;
        }

        private readonly Dictionary<string, string> moduleRemovalNotices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal IReadOnlyDictionary<string, string> ModuleRemovalNotices => moduleRemovalNotices;

        /// <summary>Why an update or reinstall staged for a folder was not applied at this start, by folder
        /// (N-audit-1201-F-V02): the Modules pane says it on the row in place of "applies at the next restart".</summary>
        private readonly Dictionary<string, string> moduleUpdateNotices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal IReadOnlyDictionary<string, string> ModuleUpdateNotices => moduleUpdateNotices;

        /// <summary>A new update, reinstall or install of <paramref name="folder"/> was handed over in this session, so what this
        /// start said about the folder's last one no longer describes it (N-audit-1201-F-V02): a row whose payload was
        /// refused at launch read "discarded" over a freshly staged replacement until the next start. On the UI thread, as the
        /// Modules pane that calls it.</summary>
        internal void SupersedeModuleUpdateNotice(string folder)
        {
            if (!string.IsNullOrEmpty(folder)) moduleUpdateNotices.Remove(folder);
        }

        /// <summary>The three launch steps <see cref="ApplyPendingModuleChanges"/> takes, so --module-host-selftest can record
        /// their order with steps of its own. <see cref="Live"/> is the shipped wiring.</summary>
        internal sealed class PendingModuleSteps
        {
            internal Action<Action<string>> WaitForReplacedProcess;
            internal Func<string, Action<string>, Action<string, string>, IReadOnlyList<string>> ProcessRemovals;
            internal Action<string, Action<string>, Action<string, string>> ProcessUpdates;

            internal static PendingModuleSteps Live()
            {
                return new PendingModuleSteps
                {
                    WaitForReplacedProcess = Program.WaitForReplacedProcess,
                    ProcessRemovals = DesktopAICompanion.Plugins.PendingModuleRemovals.ProcessPending,
                    ProcessUpdates = DesktopAICompanion.Plugins.PendingModuleUpdates.ProcessPending,
                };
            }
        }

        /// <summary>
        /// The launch's pending module changes, before the loader runs. FIRST the wait for the process this one replaces
        /// (N-audit-1201-F-C29: Restart to apply launched the replacement without waiting, so a DLL the old process still had
        /// loaded could block the folder moves below). Then every Uninstall from the Modules pane: its target was left on disk
        /// because its DLL was still locked by the process that asked to remove it, and this fresh process never loads it, so
        /// it is free to delete now rather than re-lock it. Then every Update the same way, for the same locking reason. Order
        /// matters there too: removals first, so an uninstall that raced an update wins rather than the staged copy
        /// resurrecting the module the user just removed. Returns the removals that could not finish, for LoadFrom.
        /// Since N-startup-fatal-slot-order-01 Main takes that one-shot wait before it claims its startup slot, so on a live
        /// launch this first step finds the argument consumed and returns at once; it stays as the order's first step.
        /// </summary>
        internal static IReadOnlyList<string> ApplyPendingModuleChanges(string modulesDir, Action<string> log,
            Action<string, string> removalFailed, Action<string, string> updateFailed, PendingModuleSteps steps)
        {
            steps.WaitForReplacedProcess(log);
            IReadOnlyList<string> stillRemoving = steps.ProcessRemovals(modulesDir, log, removalFailed);
            steps.ProcessUpdates(modulesDir, log, updateFailed);
            return stillRemoving;
        }

        /// <summary>Module folders that did not end up running, so the Modules pane can say so instead of
        /// showing them as installed-and-waiting forever.</summary>
        internal IReadOnlyList<DesktopAICompanion.Plugins.ModuleLoadFailure> ModuleFailures
        {
            get
            {
                return moduleHost != null
                    ? moduleHost.Failures
                    : Array.Empty<DesktopAICompanion.Plugins.ModuleLoadFailure>();
            }
        }

        public StartUp(ProcessIcon processIcon)
        {
            pi = processIcon ?? throw new ArgumentNullException("processIcon");
            // F-A30: a disposed entry leaves the tick-entry table and, once its preview has none left, the preview's record.
            WirePreviewRecords(registry, previewPacks, tickEntries);
            uiContext = SynchronizationContext.Current;
            uiThreadId = Thread.CurrentThread.ManagedThreadId;

                // If SHIFT key was pressed, open Debug window. Or DESKTOP_AI_COMPANION_DEBUG_WINDOW=1 (app 1.6.0): the
                // smoke tests need the debug window, and a synthesised SHIFT is unreliable -- a slow first start
                // reads the keys after the press is released, and some sessions drop synthetic input outright
                // (measured 2026-10-15: GetAsyncKeyState never saw an injected SHIFT from an agent's shell). Local and
                // per process, like DESKTOP_AI_COMPANION_DATA_ROOT; it opens what SHIFT opens and nothing more.
            Keys ks = Control.ModifierKeys;
            if (ks == Keys.Shift || DebugWindowRequestedByEnvironment())
            {
                var debugWindow = new FormDebug();
                debugWindow.FormClosed += delegate
                {
                    lock (debugLock)
                        if (ReferenceEquals(debug, debugWindow))
                            debug = null;
                };
                lock (debugLock) debug = debugWindow;
                debugWindow.Show();
                AddDebugInfo(DEBUG_TYPE.info, "debug window started");
            }
            
            LoadActivePet(pi.ShowStartupBalloon,
                out xml, out animations, out activeSlotIsCustom);

                // Set animation icon
            ApplyTrayIcon(xml);

                // Wait 1 second, before starting first animation
            timer1.Tag = "A";
            timer1.Tick += new EventHandler(Timer1_Tick);
            timer1.Interval = 1000;
            timer1.Enabled = true;


            InitDropTriggers();

            // Plugin host: load modules from <baseDir>\modules; each receives lifecycle events + host
            // services. A load/init failure is isolated so a bad module never stops the pet from starting.
            Host = new DesktopAICompanion.Plugins.CompanionHost(this);
            moduleHost = new DesktopAICompanion.Plugins.ModuleHost();
            // Before any module loads, so a module may ask a question from its Init (app 1.6.0).
            CreateQuestions();
            // B1: play the engine-selected animation sound through the host-owned AudioOutput directly.
            // The base owns playback now (Option B); the S2 module-era AnimationStarted routing is retired,
            // so the Sound module is inert (removed in B4). Volume comes from the user's setting. Cleared in
            // Dispose so a torn-down output is never held.
            audioOutput = new AudioOutput();
            audioOutput.SetDevice(Program.MyData != null ? Program.MyData.GetAudioDeviceId() : "");
            Animations.SoundSink = (petTypeId, animId, data, loop) =>
            {
                AudioOutput a = audioOutput;
                LocalData d = Program.MyData;
                // Global "pet sounds" master switch first, then the per-pet mute (B3), then the fullscreen sound rule
                // (app 1.5.0): a companion hidden behind a game keeps ticking, and its animation sounds must not.
                if (a != null && d != null && d.GetPetSoundsEnabled() && d.IsPetSoundEnabled(petTypeId) &&
                    !SoundHeldForFullscreen())
                    a.Play(data, loop, d.GetVolume());
            };
            try
            {
                string modulesDir = System.IO.Path.Combine(AppContext.BaseDirectory, "modules");
                // The pending module changes, in ApplyPendingModuleChanges' order: the wait for a process this launch
                // replaces, the uninstalls, then the update swaps. A removal that could not finish is handed to the loader so
                // this launch does not load and lock what is left of it (F352); a swap that failed is said on its row
                // (N-audit-1201-F-V02), as a removal that failed always was.
                IReadOnlyList<string> stillRemoving = ApplyPendingModuleChanges(
                    modulesDir, msg => AddDebugInfo(DEBUG_TYPE.info, "[module] " + msg),
                    (folder, message) => moduleRemovalNotices[folder] = message,
                    (folder, message) => moduleUpdateNotices[folder] = message,
                    PendingModuleSteps.Live());
                int loadedModules = moduleHost.LoadFrom(modulesDir, Host, msg => AddDebugInfo(DEBUG_TYPE.info, "[module] " + msg), stillRemoving);
                if (loadedModules > 0) AddDebugInfo(DEBUG_TYPE.info, loadedModules + " module(s) loaded");
            }
            catch (Exception moduleEx) { AddDebugInfo(DEBUG_TYPE.warning, "module host init failed: " + moduleEx.Message); }

            // The shared Claude Code sign-in's grant (host 1.8.0): a module the MSI or a hand placed in the modules folder never
            // passed the Modules pane's update question, so the user is asked here, once per start, for each loaded module
            // that declares it and holds no answer (CompanionHost.AskForSignInGrantsAsync). After the load, so the modules
            // are published and the card can name them; not awaited, so a launch never waits on the user.
            AskForSignInGrants();

            // All three arm OUTSIDE the module try/catch. ArmModuleUpdateCheck used to sit inside it and
            // behind `loadedModules > 0`, which meant a module-host failure silently took the update check
            // with it. The pet check must run with zero modules installed, so it could never have lived
            // there at all. None of them are awaited: a launch must not wait on the network, and a network
            // failure must not read as a module problem.
            ArmAppUpdateCheck();
            ArmModuleUpdateCheck();
            ArmPetUpdateCheck();
        }

        /// <summary>The start question for the shared Claude Code sign-in, for the modules that loaded (see the call).</summary>
        private void AskForSignInGrants()
        {
            try
            {
                var infos = new List<DesktopAICompanion.Modules.ModuleInfo>();
                foreach (DesktopAICompanion.Modules.IModule m in LoadedModules)
                {
                    try { if (m != null && m.Info != null) infos.Add(m.Info); }
                    catch { }
                }
                DesktopAICompanion.Plugins.CompanionHost host = Host;
                if (host != null) _ = host.AskForSignInGrantsAsync(infos);
            }
            catch (Exception ex) { AddDebugInfo(DEBUG_TYPE.warning, "[credentials] the sign-in question could not be asked: " + ex.GetType().Name); }
        }

        /// <summary>
        /// Ask once, in the background, whether a newer app version exists. Deliberately NOT awaited and
        /// deliberately outside the module try/catch above: a launch must not be delayed, and a network
        /// failure here must not look like a module problem.
        ///
        /// The throttle lives in AppUpdateCheck.ShouldCheck (at most once a week, CheckInterval), so calling this on every
        /// launch is cheap. Notify-only: the outcome is a cached version string the Preferences footer may
        /// render as a link.
        /// </summary>
        private void ArmAppUpdateCheck()
        {
            try
            {
                LocalData data = Program.MyData;
                if (data == null || !data.GetAppUpdateCheck()) return;
                string current = System.Windows.Forms.Application.ProductVersion;
                _ = AppUpdateCheck.MaybeCheckAsync(data, current, System.Threading.CancellationToken.None);
            }
            catch { }
        }

        /// <summary>Where a tick companion staged smaller than asked is said, once per staging (the stand-in review of
        /// feature/shimeji-host-limits, N3): the diagnostic log; a self-test records the lines instead.</summary>
        internal static Action<string> TickSizeNoticeSink = delegate (string line)
        {
            try { DiagnosticLog.Write(LogCategory.Companions, "info", null, line); }
            catch { }
        };

        /// <summary>The line for a tick companion whose frames were staged below the user's size to fit the frame pixel
        /// budget (Xml.SizeLoweredForBudgetFrom): its name, the size asked for and the size used, as the size pane's
        /// percentages.</summary>
        internal static string TickSizeLoweredLine(Xml staged)
        {
            System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
            string name = staged.AnimationXML == null || staged.AnimationXML.Header == null ? "" : staged.AnimationXML.Header.Petname;
            return "tick companion '" + name + "' is drawn at " + Math.Round(staged.ScaleFactorD * 100.0).ToString(inv)
                + "%, not the " + Math.Round(staged.SizeLoweredForBudgetFrom * 100.0).ToString(inv)
                + "% asked for: its frames at that size would pass the runtime's frame pixel budget";
        }

        // Stages the startup selection before a tray icon is applied or any companion window opens.
        internal static void LoadActivePet(Action<string, Action> notify, out Xml xml, out Animations animations, out bool activeSlotIsCustom)
        {
            xml = null;
            animations = null;
            // Key the active/default pet by its real id (persisted activePetId) so per-pet size/sound follow
            // the actual pet, not the "" active-slot placeholder. Defaults to the built-in pet.
            string activeId = Program.MyData != null ? Program.MyData.GetActivePetId() : CompanionCatalog.BuiltInPetId;

            // WHICH DEFINITION THE DEFAULT COMPANION RUNS (app 1.5.1, BACKLOG N-stale-pet-xml-01). Until 1.5.1 this
            // took the full copy saved in settings.json whenever there was one and never read the companion's own
            // file, so a companion updated after it was picked kept its old definition through every restart, the
            // owner's pink_sheep three weeks behind its fix. Now the companion file wins over a copy OF it that differs
            // from it, a companion XML loaded by hand is kept, and localxml= still comes first. The rule and the cost
            // that remains are on ActiveCompanionSource: an undeclared 1.5.0 copy is judged by its header name, which
            // different companions can share and a hand-edit keeps, so such a copy is replaced too, and is first kept
            // in a side file in the data folder (Commit, below).
            ActiveCompanionSource.Choice choice = ActiveCompanionSource.Resolve(
                Program.InitialXmlOverride, activeId, Program.MyData.GetXml(), Program.MyData.GetXmlSource(),
                CompanionCatalog.TryReadPetXml);
            string candidate = choice.Xml;
            string candidateSource = choice.Source;
            // False only when the copy already in settings is what runs after the file was rejected: nothing to write.
            bool persistCandidate = true;

            string error = choice.Reason;
            string notice = null;
            string noticeCause = null;
            string selectedId = activeId;
            double activeFactor = Program.MyData.GetEffectivePetScaleFactorD(activeId);
            bool fellBackToBuiltIn = false;
            bool staged = candidate != null && TryStageRuntime(candidate, activeFactor, out xml, out animations, out error);
            if (!staged && choice.Fallback != null)
            {
                // The companion file did not stage. The copy in settings ran before this launch and still can, which
                // is never worse than 1.5.0 was; it stays in settings exactly as it is.
                AddDebugInfo(DEBUG_TYPE.warning,
                    "[companions] the companion file for '" + activeId + "' was rejected (" + error +
                    "); running the copy saved in settings instead");
                candidate = choice.Fallback;
                persistCandidate = false;
                choice = new ActiveCompanionSource.Choice
                {
                    Xml = candidate, Source = Program.MyData.GetXmlSource(),
                    Kind = ActiveCompanionSource.Kind.SettingsCopy, Reason = "its companion file was rejected",
                    FileFailure = error,
                };
                candidateSource = choice.Source;
                staged = TryStageRuntime(candidate, activeFactor, out xml, out animations, out error);
            }
            if (!staged)
            {
                AddDebugInfo(DEBUG_TYPE.warning, "Configured pet rejected: " + error);
                // The BUILT-IN is what runs now, so it is keyed and scaled as the built-in (F305): the
                // rejected pet's id used to stay on PetTypeId, so its per-pet size, mute and speech routing
                // applied to a sheep, and its XML was then re-persisted under that id. The rejected XML is
                // left in settings untouched instead, so a host that later accepts it brings it back, which
                // is the promise the persist-failure warning (ActiveCompanionSource.Commit) makes for a pet
                // that is not its companion file.
                string reason = choice.FileFailure == null ? error
                    : "Companion file: " + choice.FileFailure + " Saved copy: " + error;
                if (choice.Kind == ActiveCompanionSource.Kind.LocalXmlArgument)
                {
                    // The localxml= file failed, not the selected pet, which this launch never tried
                    // (N-petload-localxml-notice-01): the notice names the file, and no cause is recorded, so the
                    // selected pet's own record of delivered notices is neither added to nor cleared. The file is
                    // asked for again on every launch that passes it, so its failure is said on every such launch.
                    notice = "Running the built-in " + CompanionCatalog.BuiltInPetId + ": the localxml= file " +
                             LocalXmlFileLabel(Program.InitialXmlOverridePath) + " could not run. " + reason;
                    noticeCause = null;
                }
                else
                {
                    notice = "Running the built-in " + CompanionCatalog.BuiltInPetId + " for '" + activeId + "'. " + reason;
                    noticeCause = "builtin:" + reason;
                }
                fellBackToBuiltIn = true;
                activeId = CompanionCatalog.BuiltInPetId;
                activeFactor = Program.MyData.GetEffectivePetScaleFactorD(activeId);
                candidate = Properties.Resources.animations;
                if (!TryStageRuntime(candidate, activeFactor, out xml, out animations, out error))
                    throw new InvalidDataException("The built-in pet failed validation: " + error);
            }
            else if (choice.FileFailure != null)
            {
                noticeCause = "saved:" + choice.FileFailure;
                notice = "Running the saved copy of '" + activeId + "'. Companion file: " + choice.FileFailure;
            }
            animations.PetTypeId = activeId;
            animations.Activate();
            activeSlotIsCustom = !fellBackToBuiltIn && ActiveCompanionSource.IsCustomMarker(candidateSource);
            // The launch's write, then its one line naming where the default companion came from. Commit keeps a copy
            // replaced on its header name alone in a side file in the data folder BEFORE it saves the replacement, and
            // saves nothing if that side file cannot be written, so a user's own XML is never lost to the name rule. The
            // line comes AFTER the write and says a copy was replaced only when the write succeeded: logged before it,
            // a failed write left a line claiming a replacement that the next launch would announce again. The write
            // makes the copy current, so the next launch does not say it again. A failed write is warned by Commit's
            // own sentence, which says what the next launch will really run.
            bool persisted = false;
            string keptAt = null;
            // The commit's warning names an unreadable settings file when its save met one (N-settings-unreadable-refusal-01).
            int commitAttemptsBefore = Program.MyData != null ? Program.MyData.SaveAttempts : 0;
            if (!fellBackToBuiltIn && persistCandidate)
            {
                string persistWarning;
                persisted = ActiveCompanionSource.Commit(choice, activeId, Program.MyData.SetXml, AppPaths.DataRoot,
                                                         out keptAt, out persistWarning);
                if (!persisted) AddDebugInfo(DEBUG_TYPE.warning, Program.MyData.DescribeSaveFailureSince(persistWarning, commitAttemptsBefore));
            }
            AddDebugInfo(DEBUG_TYPE.info, fellBackToBuiltIn
                ? "[companions] the default companion runs as the built-in " + CompanionCatalog.BuiltInPetId +
                  " because what was configured could not run"
                : ActiveCompanionSource.Describe(choice, activeId, persisted, keptAt));
            if (notice == null)
            {
                Program.MyData.ClearStartupNotices();
                return;
            }
            if (noticeCause == null)
            {
                notify(notice, null);
                return;
            }
            Action submitted = Program.MyData.PrepareStartupNotice(selectedId, ActiveCompanionSource.HashOf(noticeCause));
            if (submitted != null) notify(notice, submitted);
        }

        /// <summary>The localxml= file as the start-up notice names it: its file name, quoted and bounded, or "(unnamed)".</summary>
        internal static string LocalXmlFileLabel(string path)
        {
            string name = string.IsNullOrEmpty(path) ? "" : System.IO.Path.GetFileName(path);
            return string.IsNullOrEmpty(name) ? "(unnamed)" : "'" + CatalogText.Echo(name, 80) + "'";
        }

        internal static bool TryStageRuntime(
            string source,
            double scaleFactor,
            out Xml stagedXml,
            out Animations stagedAnimations,
            out string error)
        {
            stagedXml = new Xml(scaleFactor);
            stagedAnimations = null;
            error = null;
            try
            {
                if (!stagedXml.TryReadXml(source, out error))
                    throw new InvalidDataException(error);

                stagedAnimations = new Animations(stagedXml);
                if (ShimejiFormatValidator.IsTickMode(stagedXml.AnimationXML))
                {
                    // A tick-clock companion runs on the Shimeji runtime (src/dotNet/Shimeji), not the classic engine:
                    // its Animations stays empty, because its windows still take one, and its compiled type is kept
                    // beside the Xml, where AddSheepCore finds it and hands the companion to the tick host.
                    if (!Shimeji.TickStaging.TryStage(stagedXml, out error))
                        throw new InvalidDataException(error);
                    if (stagedXml.SizeLoweredForBudgetFrom > 0)
                        TickSizeNoticeSink(TickSizeLoweredLine(stagedXml));
                    return true;
                }
                stagedXml.LoadAnimations(stagedAnimations);
                if (stagedAnimations.SheepAnimations.Count == 0 ||
                    stagedAnimations.SheepSpawn.Count == 0)
                    throw new InvalidDataException(
                        "Pet XML did not produce a runnable animation and spawn set.");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (stagedAnimations != null) stagedAnimations.Dispose();
                stagedXml.Dispose();
                stagedAnimations = null;
                stagedXml = null;
                return false;
            }
        }

        private void ApplyTrayIcon(Xml source)
        {
            if (source == null ||
                source.AnimationXML == null ||
                source.bitmapIcon == null)
            {
                pi.EnsureDefaultIcon();
                return;
            }
            using (var iconCopy =
                new MemoryStream(source.bitmapIcon.ToArray(), false))
            {
                pi.SetIcon(
                    iconCopy,
                    source.AnimationXML.Header.Petname,
                    source.AnimationXML.Header.Author,
                    source.AnimationXML.Header.Title,
                    source.AnimationXML.Header.Version,
                    source.AnimationXML.Header.Info);
            }
        }

        /// <summary>
        /// Remove the notification-area icon right now, for a session end.
        ///
        /// Restart Manager force-terminates an app that does not exit inside its deadline, and a
        /// terminated process never sends NIM_DELETE, so the shell is left holding a slot for a dead
        /// owner. Disposing the icon here is the one thing that MUST happen before the process goes, and
        /// it is the same first action KillSheeps takes -- without the second of death animations that
        /// would blow the deadline.
        /// </summary>
        internal void RemoveTrayIconForSessionEnd()
        {
            if (pi != null) pi.Dispose();
        }

        internal bool RefreshTrayIconForResourceChurn()
        {
            if (!Program.ResourceChurnSelfTestActive ||
                disposed ||
                xml == null)
                return false;
            ApplyTrayIcon(xml);
            return true;
        }



        /// <summary>
        /// True when a "synchronise" request would visibly do something: more than one pet is out, and
        /// at least one of them can play a `sync` animation. Asked per pet because `sync` is declared
        /// per TYPE and several types coexist on screen, so a global answer would be wrong either way.
        /// </summary>
        internal bool AnyCompanionCanSync
        {
            get
            {
                if (iSheeps < 2) return false;
                for (int i = 0; i < iSheeps; i++)
                    if (sheeps[i] != null && sheeps[i].CanSync) return true;
                return false;
            }
        }

        /// <summary>
        /// Every pet plays its type's `sync` animation at once, where its type declares one.
        ///
        /// This used to hang off the About box's Cancel button, which went away when that dialog was
        /// rebuilt with a plain Close (see AboutWindow.cs) -- and it left the whole feature with no way
        /// in, while the converter kept synthesising a `sync` node for every pet it emits
        /// (PetEmitter.BuildSync) and AnimationReachability kept counting it as an entry point. It is a
        /// tray item now, so those two are telling the truth again.
        /// </summary>
        public void SyncSheeps()
        {
            AddDebugInfo(DEBUG_TYPE.info, "synchronize sheeps");
            for (int i = 0; i < iSheeps; i++)
            {
                if (sheeps[i] != null) sheeps[i].Sync();
            }
        }

        /// <summary>
        /// Dispose class -> used to dispose xml class
        /// </summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            // Shut modules down first (unsubscribe + unload their load contexts) before the host tears down.
            Animations.SoundSink = null;   // stop routing engine sounds before the output goes away
            // Every open question ends Cancelled BEFORE the modules shut down (app 1.6.0): a module's Shutdown then
            // finds nothing of its own still queued, the card is gone, and no continuation is left holding a module
            // whose load context is about to unload.
            DisposeQuestions();
            if (Host != null) Host.RaiseShutdown();
            if (moduleHost != null) { moduleHost.Dispose(); moduleHost = null; }
            // AFTER the modules, so a module's Shutdown can still stop or flush what it was playing. It used
            // to be disposed first, which meant a module calling StopSound during teardown was talking to a
            // disposed, then nulled, output. Safe in this order only because PlaySound takes a byte[] the host
            // decodes into its OWN buffer: no module-owned ISampleProvider is ever in the mixer, so unloading
            // a load context cannot pull code out from under the audio thread.
            if (audioOutput != null) { audioOutput.Dispose(); audioOutput = null; }   // B1 host-owned output

            timer1.Stop();
            timer1.Tick -= Timer1_Tick;
            if (dropTimer != null)
            {
                dropTimer.Stop();
                if (dropTimerHandler != null)
                    dropTimer.Tick -= dropTimerHandler;
                dropTimer.Dispose();
                dropTimer = null;
                dropTimerHandler = null;
            }
            if (landTimer != null)
            {
                landTimer.Stop();
                landTimer.Tick -= LandTimer_Tick;
                landTimer.Dispose();
                landTimer = null;
            }
            if (moduleUpdateTimer != null)
            {
                moduleUpdateTimer.Stop();
                if (moduleUpdateTimerHandler != null)
                    moduleUpdateTimer.Tick -= moduleUpdateTimerHandler;
                moduleUpdateTimer.Dispose();
                moduleUpdateTimer = null;
                moduleUpdateTimerHandler = null;
            }

            // The tick clock stops before the windows go, so no step runs against a closing window; its own windows close
            // through RetireTickPet, which takes them out of the pet list first.
            if (tickHost != null) { tickHost.Dispose(); tickHost = null; }
            CloseAllPetsImmediate();
            registry.DisposeAll();   // the disposed pets have already released their extra types
            if (animations != null) { animations.Dispose(); animations = null; }
            if (xml != null) { xml.Dispose(); xml = null; }
            FormDebug debugWindow;
            lock (debugLock)
            {
                debugWindow = debug;
                debug = null;
            }
            if (debugWindow != null && !debugWindow.IsDisposed)
            {
                try { debugWindow.Close(); } catch { }
            }
            timer1.Dispose();
            pi.Dispose();
        }

        
            /// <summary>
            /// Calling this function will add another sheep on the desktop, if MAX_SHEEP was not reached.
            /// </summary>
        public void AddSheep()
        {
            AddSheepCore(xml, animations, null);
        }

        /// <summary>
        /// Add a pet of a specific type by id, alongside any pets already on screen. A null/empty id
        /// (or the active pet) spawns the active/default type; a folder id loads that pet type on demand
        /// (reference-counted, disposed when its last pet closes). Returns false if the type could not
        /// be loaded or the max-pets cap was reached.
        /// </summary>
        public bool AddSheep(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return AddSheepCore(xml, animations, null) != null;
            }

            CompanionTypeRegistry.Entry entry = ResolveExtraType(id);
            if (entry == null) return false;

            FormCompanion spawned = AddSheepCore(entry.Xml, entry.Animations, entry);
            if (spawned == null)
            {
                registry.DropIfUnused(entry);   // slot was full: don't leak an unspawned type
                return false;
            }
            return true;
        }

        // Shared spawn: create+show a pet of the given (Xml, Animations). When entry != null the pet is
        // an "extra" type, so its use is reference-counted and released on disposal. Returns the new
        // pet, or null when the max-pets cap is reached.
        //
        // A TRANSIENT (preview) pet is not announced through CompanionSpawned. Modules react to that event with
        // user-visible behavior -- Fortunes speaks a welcome, the AI brain resets its tracked pet -- and an
        // author re-previewing their XML twenty times should not fire twenty welcomes. A preview belongs to
        // the module that asked for it, which already holds the handle it needs.
        private FormCompanion AddSheepCore(Xml petXml, Animations petAnimations, CompanionTypeRegistry.Entry entry)
        {
            if (shuttingDown)
            {
                AddDebugInfo(DEBUG_TYPE.warning, "spawn refused: the app is shutting down");
                return null;
            }
            // Births a tick companion has queued for the next step count already: they are about to take windows.
            if (iSheeps >= MAX_SHEEPS - PendingTickBirths)
            {
                AddDebugInfo(DEBUG_TYPE.warning, "max PETs reached");
                return null;
            }

            Shimeji.TickType tickType = Shimeji.TickStaging.Of(petXml);
            FormCompanion newSheep = tickType != null
                ? SpawnTickPet(petXml, petAnimations, tickType, entry)
                : CreateAndInitializeOwnedPet(
                    delegate { return new FormCompanion(petAnimations, petXml); },
                    delegate(FormCompanion pet)
                    {
                        pet.Show(petXml.spriteWidth, petXml.spriteHeight);
                        pet.Play();
                    });
            if (newSheep == null)
            {
                AddDebugInfo(DEBUG_TYPE.warning, "a tick companion could not start: its first behaviour could not be built");
                return null;
            }
            AdmitPet(newSheep, entry);

            AddDebugInfo(DEBUG_TYPE.info, "new pet...");
            AddDebugInfo(DEBUG_TYPE.info, petXml.SpriteCount.ToString() + " shared frames ready");
            // Also suppressed during a RELOAD. A reload closes and respawns the pets of one type, and every
            // module reacts to CompanionSpawned with something the user sees -- Fortunes speaks a welcome, the AI
            // brain resets its tracked pet -- so updating a skin with four copies on screen would fire four
            // welcomes for pets that never went away as far as the user is concerned.
            if (Host != null && (entry == null || !entry.IsTransient) && !reloadInProgress)
                Host.RaiseCompanionSpawned(newSheep);
            return newSheep;
        }

        // ---- tick-clock companions (the Shimeji runtime, src/dotNet/Shimeji)

        /// <summary>One 40 ms clock for every tick-clock companion, created with the first one. Its windows are ordinary
        /// pets in <see cref="sheeps"/>: counted toward the cap, removable, spoken through.</summary>
        private Shimeji.TickHost tickHost;

        /// <summary>The registry entry behind each tick type, by type name (null for the default type, which the registry
        /// does not hold), so a born companion keeps its type's shared pair alive as a spawned one does.</summary>
        private readonly Dictionary<string, CompanionTypeRegistry.Entry> tickEntries =
            new Dictionary<string, CompanionTypeRegistry.Entry>(StringComparer.Ordinal);

        /// <summary>Companions born this session (Breed). Session-only, as in the source: never in the saved mix, so they
        /// are not back at the next launch, and not announced to modules as arrivals (an egg clutch would otherwise
        /// fire a welcome per hatchling).</summary>
        private readonly HashSet<FormCompanion> bornPets = new HashSet<FormCompanion>();

        /// <summary>Births queued for the tick host's next step: each is about to take a window, so the cap counts them.</summary>
        private int PendingTickBirths { get { return tickHost != null ? tickHost.PendingBirths : 0; } }

        private Shimeji.TickHost EnsureTickHost()
        {
            if (tickHost != null) return tickHost;
            tickHost = new Shimeji.TickHost(OpenBornTickPet, RetireTickPet,
                message => AddDebugInfo(DEBUG_TYPE.warning, "[tick] " + message));
            // One cap for both engines (policy:birth-cap): tick companions, active and pending, get what the classic
            // pets leave of MAX_SHEEPS.
            tickHost.CompanionBudget = () => MAX_SHEEPS - ClassicPetCount();
            // Pose sounds play through the app's output, under the fullscreen hold and the user's volume (the switches are
            // the engine's Sounds setting).
            tickHost.Audio = new Shimeji.AppTickAudio(() => audioOutput, SoundHeldForFullscreen);
            AttachTickPacks(tickHost);
            return tickHost;
        }

        /// <summary>The tick host, or null before the first tick companion: what the tray's "Put windows back" asks.</summary>
        internal Shimeji.TickHost TickHostOrNull { get { return tickHost; } }

        /// <summary>The tray's "Put windows back": every window a companion moved or minimised this session goes back,
        /// and a notification says how many did.</summary>
        internal void PutWindowsBackFromTray()
        {
            string said = Shimeji.TickWindowsTray.PutBack(tickHost);
            AddDebugInfo(DEBUG_TYPE.info, "[tick] " + said);
            if (pi != null) pi.ShowBalloon("Put windows back", said, null);
        }

        private int ClassicPetCount()
        {
            int n = 0;
            for (int i = 0; i < iSheeps; i++)
                if (sheeps[i] != null && sheeps[i].TickHost == null) n++;
            return n;
        }

        /// <summary>A spawned tick companion: its window is made here, still transparent, and handed to the tick host,
        /// which places the companion as the source places a new one (off screen, then dropped in by its first step)
        /// and draws it from the next step on.</summary>
        private FormCompanion SpawnTickPet(Xml petXml, Animations petAnimations, Shimeji.TickType type,
            CompanionTypeRegistry.Entry entry)
        {
            Shimeji.TickHost host = EnsureTickHost();
            // The type's name is its pet id, the host's unique key; a pack member is referred to by its member key
            // inside its pack (StartUp.Packs.cs, Shimeji/TickPacks.cs).
            if (string.IsNullOrEmpty(type.Name))
                type.Name = string.IsNullOrEmpty(petAnimations.PetTypeId) ? "default" : petAnimations.PetTypeId;
            ScopeTickType(type, entry);
            host.AddType(new Shimeji.TickHostType(petAnimations.PetTypeId ?? "", type, petXml, petAnimations) { Owner = entry });
            tickEntries[type.Name] = entry;
            // A pack's main member starts as its startup member (an egg, unless the user turned that off).
            string startBehaviour;
            string startType = PlanTickStart(type, petAnimations.PetTypeId, out startBehaviour);
            Shimeji.TickMascot spawned = null;
            FormCompanion form = CreateAndInitializeOwnedPet(
                delegate { return new FormCompanion(petAnimations, petXml); },
                delegate (FormCompanion pet)
                {
                    // Hidden until its first frame (N-shimeji-host-05): the host places it, RenderTick shows it.
                    pet.OpenHiddenForTick(petXml.spriteWidth, petXml.spriteHeight);
                    spawned = host.SpawnLikeSource(startType, startBehaviour, pet);
                });
            if (spawned != null) return form;
            // Its first behaviour could not be built (the tick host logged why), as the source's createMascot reports and
            // disposes such a mascot: the window it was given goes, and the spawn is declined.
            try { form.Close(); form.Dispose(); } catch { }
            return null;
        }

        /// <summary>A window for a companion born at this step (the tick host asks). Null when there is no room or the
        /// type's shared pair is gone (its last window closed while the birth was queued); the host then removes the
        /// companion rather than run it unseen.</summary>
        private FormCompanion OpenBornTickPet(Shimeji.TickHostType type)
        {
            if (disposed || shuttingDown || iSheeps >= MAX_SHEEPS) return null;
            CompanionTypeRegistry.Entry entry = EntryForBirth(tickEntries, type.Type.Name, type.Owner);
            if (entry != null && entry.Animations == null) return null;
            if (RefusePreviewBirth(entry, PreviewCapRefusal())) return null;
            // A birth of a whole-pack preview whose handle was removed while the birth was queued: no window, so the host
            // removes it, and removing the handle really does remove every companion the preview produced.
            if (!previewPacks.MayOpenWindow(entry)) return null;
            if (type.Animations == null || type.Sprites == null) return null;
            FormCompanion pet = CreateAndInitializeOwnedPet(
                delegate { return new FormCompanion(type.Animations, type.Sprites); },
                delegate (FormCompanion p) { p.OpenHiddenForTick(type.Sprites.spriteWidth, type.Sprites.spriteHeight); });
            bornPets.Add(pet);
            AdmitPet(pet, entry);
            return pet;
        }

        private void AdmitPet(FormCompanion pet, CompanionTypeRegistry.Entry entry)
        {
            sheeps[iSheeps++] = pet;
            if (entry != null)
            {
                petEntries.Add(pet, entry);
                registry.Increment(entry);
            }
            // A never-shown form can be disposed by Close without raising FormClosed.
            // The form clears borrowed frames before disposal releases the last registry owner.
            pet.Disposed += RosterPetDisposed;
        }

        private bool DetachPet(FormCompanion pet)
        {
            for (int i = 0; i < iSheeps; i++)
            {
                if (!ReferenceEquals(sheeps[i], pet)) continue;
                for (int j = i; j < iSheeps - 1; j++) sheeps[j] = sheeps[j + 1];
                sheeps[--iSheeps] = null;
                return true;
            }
            return false;
        }

        /// <summary>A tick companion the engine removed (SelfDestruct, a fault, no window): its window leaves the pet list
        /// and closes. The saved mix is NOT rewritten, so a companion that destroyed itself is back at the next launch:
        /// the user's choice of companions is not something a skin can change.</summary>
        private void RetireTickPet(FormCompanion pet)
        {
            if (pet == null) return;
            DetachPet(pet);
            try { if (!pet.IsDisposed) pet.Close(); } catch { }
        }

        /// <summary>The number of preview pets currently on screen, capped so a module that forgets to
        /// remove them cannot starve the 16 real slots.</summary>
        private const int MAX_PREVIEW_PETS = 4;

        /// <summary>Only a transient child's window is subject to the preview cap. Installed and default
        /// types still use the global pet limit checked by OpenBornTickPet.</summary>
        internal static bool RefusePreviewBirth(CompanionTypeRegistry.Entry entry, string capRefusal)
        {
            return entry != null && entry.IsTransient && capRefusal != null;
        }

        /// <summary>Why no preview may spawn now (the pet cap, or the preview cap), or null. The ONE statement of both caps,
        /// shared by a single preview and a whole-pack preview (1.10.0), so the two cannot drift apart.</summary>
        private string PreviewCapRefusal()
        {
            int previews = 0;
            for (int i = 0; i < iSheeps; i++)
                if (IsTransientPet(sheeps[i])) previews++;
            return PreviewCapRefusal(iSheeps, previews);
        }

        /// <summary>Shared admission limits for preview windows, including those opened by Breed.</summary>
        internal static string PreviewCapRefusal(int petCount, int previews)
        {
            if (petCount >= MAX_SHEEPS) return "The maximum number of pets is already on screen.";
            if (previews >= MAX_PREVIEW_PETS)
                return "Too many preview pets are already on screen (" + MAX_PREVIEW_PETS + ").";
            return null;
        }

        /// <summary>The scale of the active pet, so a preview looks the way the pet would once installed. Every member of a
        /// whole-pack preview is staged at it too.</summary>
        private static double PreviewScaleFactor()
        {
            return Program.MyData != null ? Program.MyData.GetEffectivePetScaleFactorD("") : 1.0;
        }

        /// <summary>
        /// Spawn a TRANSIENT preview pet from an arbitrary animations.xml string, for an authoring module
        /// that wants to show the user their pet running on the real desktop before installing it. Returns
        /// the new pet, or null with a reason.
        ///
        /// This is deliberately NOT <see cref="LoadNewXMLFromString"/>. That verb is "use this pet": it
        /// writes the XML into settings.json, kills every pet on screen, wipes the type registry and
        /// re-persists the mix. Using it for a preview would permanently replace the user's pet with a
        /// draft. Here nothing is persisted and nothing existing is disturbed: the XML goes through the
        /// same validation as an installed pet (TryStageRuntime -> CompanionXmlValidator, so a preview is not a
        /// hole in the pet-XML defences), gets registered under a synthetic transient id, and stays out of
        /// the on-screen mix -- which is what keeps it out of settings.json and out of the tray.
        ///
        /// Animations.Activate() is deliberately not called: only the active/default type owns that static.
        /// </summary>
        internal FormCompanion SpawnPreviewPet(string animationsXml, out string error)
        {
            error = null;
            if (disposed) { error = "The pet runtime is shutting down."; return null; }
            if (string.IsNullOrWhiteSpace(animationsXml)) { error = "No pet XML was supplied."; return null; }
            error = PreviewCapRefusal();
            if (error != null) return null;

            Xml stagedXml;
            Animations stagedAnimations;
            double factor = PreviewScaleFactor();
            if (!TryStageRuntime(animationsXml, factor, out stagedXml, out stagedAnimations, out error))
                return null;

            // A guid id per spawn: unique, so it can never collide with (or displace) an installed type, and
            // it carries a ':' which AppSettingsDocument.IsAcceptablePetId rejects -- a second line of
            // defence if one of these ever leaked toward the persisted mix.
            string previewId = "preview:" + Guid.NewGuid().ToString("N");
            stagedAnimations.PetTypeId = previewId;
            CompanionTypeRegistry.Entry entry = registry.Add(previewId, stagedXml, stagedAnimations, true);

            FormCompanion spawned;
            // The registry entry goes on BOTH failure paths (F307): the null return was handled, a throw out
            // of the spawn was not, and left a guid-keyed pair (Xml, sprite frames, Animations) in the
            // registry that nothing would ever release. CompanionHost.SpawnPreview turns the rethrow into
            // the error string the module sees; DisposePair is idempotent, so the form's own disposal
            // having already run is not a double free.
            try { spawned = AddSheepCore(entry.Xml, entry.Animations, entry); }
            catch { registry.DropIfUnused(entry); throw; }
            if (spawned == null)
            {
                registry.DropIfUnused(entry);
                error = shuttingDown ? "The app is shutting down." : "The pet could not be shown.";
                return null;
            }
            AddDebugInfo(DEBUG_TYPE.info, "preview pet spawned (" + previewId + ")");
            return spawned;
        }

        /// <summary>What <see cref="ReloadPetType"/> did, so the caller can say something accurate.</summary>
        internal enum CompanionReloadOutcome
        {
            /// <summary>No pets of that type were on screen. The next spawn will read the new file.</summary>
            NothingOnScreen,
            /// <summary>The pets were closed and respawned on the new definition.</summary>
            Reloaded,
            /// <summary>This is the DEFAULT companion's file. The default is staged once, at launch (from this file
            /// since 1.5.1, ActiveCompanionSource) or on Use, and is not swapped in place, so the next launch shows
            /// the change. Copies added by id were swapped already, and <c>reloaded</c> counts them.</summary>
            NeedsRestart,
            /// <summary>Someone is dragging a pet, or the new file did not stage. Nothing was touched.</summary>
            Deferred,
        }

        /// <summary>
        /// Swap the pets of one type onto a freshly-read definition, because its animations.xml just changed
        /// on disk.
        ///
        /// The obvious implementation is what the tray already does -- RemoveOnePet then AddSheep -- and it
        /// silently does nothing. KillSheep frees the sheeps[] slot immediately but registry.Decrement only
        /// runs on disposal after the kill animation, so an immediate re-add still finds
        /// RefCount > 0, ResolveExtraType hits the CACHED parse, and the old skin comes back. The fix is one
        /// call: CompanionTypeRegistry.Add displaces the cached entry without freeing a pair that live pets are
        /// still borrowing, which is exactly the case it was written for.
        ///
        /// The ACTIVE pet cannot be done this way at all. Its live definition is the StartUp.xml/animations
        /// pair staged at launch, not a registry entry, so removing and re-adding re-uses the in-memory copy
        /// and changes nothing. The only in-process path that re-stages it is LoadNewXMLFromString, which
        /// also closes every pet of every type, wipes the registry and resets the mix to autostart copies --
        /// a whole-desktop teardown to refresh one skin, racing the autostart timer it re-arms. Restarting is
        /// the same visible outcome with none of that, and the app already asks users to restart for a module
        /// update.
        ///
        /// Until 1.5.1 that restart changed nothing either, which this comment and the pane both promised it
        /// would: a launch built the default from a copy saved in settings.json and never read this file
        /// (BACKLOG N-stale-pet-xml-01). A launch now builds it from the file when the copy is a copy of it
        /// (ActiveCompanionSource), so the promise holds. A default running a companion XML the user loaded
        /// by hand is not this file's, and is not answered as if it were (activeSlotIsCustom).
        ///
        /// Order is kill-then-spawn so a reload at MAX_SHEEPS cannot fail half way and drop a pet.
        /// </summary>
        /// <param name="id">Pet type id. "" means the active/default pet.</param>
        /// <param name="reloaded">How many pets were swapped.</param>
        internal CompanionReloadOutcome ReloadPetType(string id, out int reloaded, out string error)
        {
            reloaded = 0;
            error = null;
            // Both exits in the FIRST line (RA-264). The shuttingDown test used to sit after TryStageRuntime and
            // registry.Add, where it was unreachable from every in-repo path (KillSheeps zeroes iSheeps in the
            // same call that raises the flag, so the live count below is 0 and the method has already returned)
            // and where a reachable version would have parsed a file and displaced the cached parse before it
            // declined. F312's invariant pins it here, ahead of the staging.
            if (disposed || shuttingDown)
            {
                error = disposed ? "The pet runtime is shutting down." : "The app is shutting down.";
                return CompanionReloadOutcome.Deferred;
            }

            string target = id ?? "";
            if (target.Length == 0) return CompanionReloadOutcome.NeedsRestart;

            // Whether this file is the DEFAULT companion's, which only the next launch picks up. Decided once, here,
            // and answered on both paths below: before 1.5.1 a default that also had copies added by id on screen
            // reloaded those, answered Reloaded, and the pane said "The one on screen was reloaded." while the
            // default itself kept the old definition.
            bool targetIsDefault = !activeSlotIsCustom &&
                string.Equals(ActivePetId, target, StringComparison.OrdinalIgnoreCase);

            // How many of this type are up, counted the same way RemoveOneChosenPet finds them: the pets the user
            // CHOSE. A companion born this session (bornPets, Breed) is counted apart and never respawned here
            // (N-audit-1106-028): counted with the chosen ones, it was removed, respawned as a chosen pet, and written
            // into the saved mix by the PersistMix below, so a hatchling came back at every launch. It keeps running on
            // the old pair, which stays alive while the tick host holds it for a companion running that type
            // (TickHost.Packs.cs Hold), until it ends itself; a born companion is session-only either way.
            int live = 0;
            int born = 0;
            for (int i = 0; i < iSheeps; i++)
            {
                FormCompanion pet = sheeps[i];
                if (pet == null) continue;
                CompanionTypeRegistry.Entry held;
                string petId = petEntries.TryGetValue(pet, out held) ? (held.Id ?? "") : "";
                if (!string.Equals(petId, target, StringComparison.OrdinalIgnoreCase)) continue;
                if (bornPets.Contains(pet)) born++;
                else live++;
            }

            // The active pet also appears in the mix keyed "", so a pet whose id matches nothing on screen
            // may still BE the active one under a different key.
            if (live == 0)
            {
                if (targetIsDefault)
                    return CompanionReloadOutcome.NeedsRestart;

                // Nothing borrowing it: drop any staged copy so the next spawn re-reads from disk. Born companions
                // still borrowing it would keep the drop from taking it, and the next spawn would get the old parse,
                // so then the new file is staged below to displace it, and nothing on screen is touched.
                if (born == 0)
                {
                    CompanionTypeRegistry.Entry staged;
                    if (registry.TryGet(target, out staged)) registry.DropIfUnused(staged);
                    return CompanionReloadOutcome.NothingOnScreen;
                }
            }

            // Never yank a window out from under the mouse. RemoveOnePet does not consult this, so a reload
            // has to.
            if (AnyPetBusy())
            {
                error = "A pet is being dragged right now.";
                return CompanionReloadOutcome.Deferred;
            }

            // Stage BEFORE touching anything, so a bad file leaves the pets exactly as they were. Same
            // discipline as LoadNewXMLFromString: every fallible step completes before anything closes.
            string xmlText, readError;
            if (!CompanionCatalog.TryReadPetXml(target, out xmlText, out readError))
            {
                error = readError;
                return CompanionReloadOutcome.Deferred;
            }
            Xml stagedXml;
            Animations stagedAnimations;
            double factor = Program.MyData != null ? Program.MyData.GetEffectivePetScaleFactorD(target) : 1.0;
            if (!TryStageRuntime(xmlText, factor, out stagedXml, out stagedAnimations, out error))
                return CompanionReloadOutcome.Deferred;
            stagedAnimations.PetTypeId = target;

            // Displace the cached parse. The pets still on screen keep borrowing the OLD pair until their
            // Disposal releases it. DisposeEntry removes by identity, so that release cannot evict this one.
            CompanionTypeRegistry.Entry fresh = registry.Add(target, stagedXml, stagedAnimations);
            if (live == 0)
            {
                // Only born companions were up: the cached parse is displaced, they keep the old pair, and no chosen pet
                // is removed, respawned or persisted.
                AddDebugInfo(DEBUG_TYPE.info,
                    "[pets] staged the updated definition of '" + target + "', and " + born +
                    " born companion(s) keep the old one until they end");
                return CompanionReloadOutcome.NothingOnScreen;
            }

            reloadInProgress = true;
            try
            {
                for (int i = 0; i < live; i++) RemoveOneChosenPet(target);
                for (int i = 0; i < live; i++)
                {
                    if (AddSheepCore(fresh.Xml, fresh.Animations, fresh) != null) reloaded++;
                }
            }
            finally { reloadInProgress = false; }

            PersistMix();
            AddDebugInfo(DEBUG_TYPE.info,
                "[pets] reloaded " + reloaded + " pet(s) of type '" + target + "' onto the updated definition" +
                (targetIsDefault ? "; the default companion takes it at the next launch" : ""));
            // The added copies are on the new definition now; the default itself is not until the next launch, so
            // this is still a restart, with `reloaded` telling the pane how many it did swap.
            return targetIsDefault ? CompanionReloadOutcome.NeedsRestart : CompanionReloadOutcome.Reloaded;
        }

        /// <summary>Remove one specific pet instance (the preview path; the tray removes BY TYPE instead).
        /// Safe to call twice and safe on a pet that already closed.</summary>
        internal bool RemovePetInstance(FormCompanion pet)
        {
            if (pet == null || disposed) return false;
            for (int i = 0; i < iSheeps; i++)
                if (ReferenceEquals(sheeps[i], pet))
                    return KillSheep(pet);
            return false;
        }

        // The one fullscreen scan, shared by every companion and by the module-facing predicate.
        //
        // The z-order walk is the expensive half and it used to be run PER COMPANION: the 300ms throttle
        // lived in FormCompanion, so at MAX_SHEEPS the desktop was walked 16 times per cycle for one
        // answer that does not depend on which companion asked. What one walk costs depends on the
        // desktop. Counted on this box on 2026-11-08 with tests/fullscreen-standdown-probe (its walk and
        // walk-uncovered modes, a read-only replica of FullscreenScan.BlockedMonitors that counts each
        // user32/dwmapi call): 150 calls when the early exit fired after 99 of 678 top-level windows, and
        // 796 over all 670 when it cannot -- which is any monitor showing bare desktop, a common state,
        // not a corner case. (The 37 and 781 given here first were counted before the walk read each
        // window's extended style and maximized frame.) 53 walks/s became 3.3.
        //
        // WHAT IS CACHED IS THE WHOLE PER-MONITOR ARRAY, not the collapsed "any monitor" bool. That
        // distinction is the reason this is safe: the companion stand-down must stay per-monitor -- a
        // companion on monitor 2 is not hidden because monitor 1 has a game -- and a cache that could
        // only answer "somewhere" would have re-shipped a bug that already reached users. Companions
        // read `_fullscreenBlocked`; modules read the collapse of it.
        //
        // The coalescing window is the SAME 300ms the per-companion throttle used, so the answer a
        // companion acts on is no older than it was before. What moved is only who walks.
        private bool[] _fullscreenBlocked;
        private bool _fullscreenActive;
        private DateTime _fullscreenSeenUtc = DateTime.MinValue;
        private DateTime _fullscreenScanUtc = DateTime.MinValue;
        // The UI thread's identity and context, captured in the constructor (which runs there, after the tray
        // icon's controls have installed the WinForms context), so a scan that happens on another thread can
        // hand its FullscreenChanged raise back. Null in the headless self-tests, where nothing pumps.
        private readonly SynchronizationContext uiContext;
        private readonly int uiThreadId;
        private static readonly TimeSpan FullscreenCacheLife = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan FullscreenScanInterval = TimeSpan.FromMilliseconds(300);

        /// <summary>
        /// Record the result of a fullscreen scan, and raise <c>FullscreenChanged</c> when the collapsed
        /// answer flips. Every scan lands here, wherever it came from -- the shared cycle below, or the
        /// deliberately un-cached spawn-time check in <c>FormCompanion.MonitorIsBlockedNow</c> -- so a
        /// companion appearing refreshes the picture for everybody, including the next cycle.
        ///
        /// The raise lands ON THE UI THREAD whichever thread scanned. <see cref="IsFullscreenActive"/> can
        /// run a scan from a module's worker thread (a contract violation its own comment tolerates for the
        /// bool[] handoff), and the EVENT was inheriting that thread: every other module's FullscreenChanged
        /// handler, written to the ABI's "events fire on the UI thread", then ran on a pool thread (F309,
        /// F331). Posted back through the context captured in the constructor when the caller is elsewhere;
        /// inline otherwise, so the companions' own 300 ms cycle keeps its ordering and the headless
        /// self-tests (no context) are unchanged. The posted delegate re-checks disposal, because a post can
        /// land after teardown.
        /// </summary>
        internal void NoteFullscreenScan(bool[] blocked)
        {
            if (blocked == null) return;
            bool any = false;
            foreach (bool b in blocked) if (b) { any = true; break; }
            NudgeQuestionsOnScan(blocked);
            _fullscreenBlocked = blocked;
            _fullscreenSeenUtc = DateTime.UtcNow;
            _fullscreenScanUtc = _fullscreenSeenUtc;
            if (any == _fullscreenActive) return;
            _fullscreenActive = any;
            if (Host == null) return;
            // On the UI thread whichever thread scanned; see the summary (F309, F331).
            if (uiContext != null && Thread.CurrentThread.ManagedThreadId != uiThreadId)
            {
                bool posted = any;
                uiContext.Post(delegate { if (!disposed && Host != null) Host.RaiseFullscreenChanged(posted); }, null);
                return;
            }
            Host.RaiseFullscreenChanged(any);
        }

        /// <summary>
        /// Per-monitor blocked flags for the companion stand-down: true at index i when a fullscreen
        /// window occupies <c>Screen.AllScreens[i]</c>. One walk per cycle for the whole desktop,
        /// however many companions ask.
        ///
        /// Returns whatever the current cycle already established, which on a first call or after the
        /// window expires means walking. May return <c>null</c> (no scan has ever succeeded) or an array
        /// of the wrong length (a display was plugged in mid-cycle); the caller reports both as a
        /// skipped stand-down rather than guessing, and the next cycle re-walks.
        ///
        /// The ATTEMPT is stamped before the walk, separately from <c>_fullscreenSeenUtc</c>, which
        /// still records only a SUCCESS. Without that a scan that throws would be retried on every
        /// animation tick of every companion; with it, a failing scan is retried once per cycle and a
        /// module still gets the on-demand refresh it is entitled to below.
        ///
        /// Called on the UI thread by the companions. <c>IsFullscreenActive</c> used to reach
        /// <c>NoteFullscreenScan</c> from a module's worker thread (it answers such a caller from the cache
        /// since RA-242), and a reader still takes one snapshot of the field rather than indexing it twice --
        /// the same unsynchronised-but-atomic handoff the collapsed flag has always used.
        /// </summary>
        internal bool[] BlockedMonitorsForStandDown()
        {
            if (DateTime.UtcNow - _fullscreenScanUtc < FullscreenScanInterval) return _fullscreenBlocked;
            _fullscreenScanUtc = DateTime.UtcNow;
            bool[] fresh = FullscreenScan.BlockedMonitors(SheepHandles());
            NoteFullscreenScan(fresh);
            return fresh;
        }

        /// <summary>
        /// Whether a fullscreen window exists on any monitor. Answers from the shared scan while that is
        /// fresh, and scans on demand when it is not -- otherwise a module asking with no pets on screen (or
        /// during startup, before the first scan) would get a stale "no". The attempt is stamped before the
        /// walk, as <see cref="BlockedMonitorsForStandDown"/> stamps its own, so a scan that throws is not
        /// retried on the very next read (F310): inert today, since BlockedMonitors swallows its own
        /// failures, and kept symmetric so the two entry points to the one scan stay one design.
        ///
        /// OFF THE UI THREAD it answers from the cache and never scans (RA-242). The ABI says this service is
        /// UI-thread, and the code used to tolerate a worker caller by scanning on its thread; but the scan
        /// reads <see cref="SheepHandles"/>, which walks sheeps[] and every pet's child list with
        /// List.ToArray, and a List is not a snapshot a concurrent UI-thread Add survives (an ArgumentException
        /// swallowed here, a torn copy at best). The cached answer is at most FullscreenCacheLife old, which
        /// is the staleness the ABI's own comment on this property already allows; marshalling the scan with
        /// uiContext.Send was declined because a worker the UI thread is itself waiting on would deadlock.
        /// </summary>
        internal bool IsFullscreenActive
        {
            get
            {
                if (DateTime.UtcNow - _fullscreenSeenUtc <= FullscreenCacheLife) return _fullscreenActive;
                if (uiContext != null && Thread.CurrentThread.ManagedThreadId != uiThreadId) return _fullscreenActive;   // RA-242
                _fullscreenScanUtc = DateTime.UtcNow;   // the ATTEMPT (F310)
                try { NoteFullscreenScan(FullscreenScan.BlockedMonitors(SheepHandles())); }
                catch { }
                return _fullscreenActive;
            }
        }

        internal const string DebugWindowEnvironmentVariable = "DESKTOP_AI_COMPANION_DEBUG_WINDOW";

        /// <summary>True when DESKTOP_AI_COMPANION_DEBUG_WINDOW is exactly "1": the debug window opens as if SHIFT were held.</summary>
        internal static bool DebugWindowRequestedByEnvironment()
        {
            try { return string.Equals(Environment.GetEnvironmentVariable(DebugWindowEnvironmentVariable), "1", StringComparison.Ordinal); }
            catch { return false; }
        }

        /// <summary>
        /// Called by NoteFullscreenScan BEFORE it stores the new scan (app 1.6.0). A question card holds for a fullscreen
        /// window on the TRAY's monitor, which can change while the collapsed "anything fullscreen" answer does not; so
        /// when the per-monitor picture moved and a question is pending, the queue re-decides -- posted, so a card is never
        /// shown from inside a companion's tick. Kept out of NoteFullscreenScan's body, which an invariant keeps short.
        /// </summary>
        private void NudgeQuestionsOnScan(bool[] blocked)
        {
            if (SameFlags(blocked, _fullscreenBlocked)) return;
            if (Questions == null || Questions.PendingCount == 0 || uiContext == null) return;
            uiContext.Post(delegate { if (!disposed && Questions != null) Questions.Reevaluate(); }, null);
        }

        private static bool SameFlags(bool[] a, bool[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // ---- questions by the clock (app 1.6.0, lane feature/tray-questions) ----
        // The host half of ITrayQuestions: the queue (TrayQuestionArbiter), the card (Wpf.TrayQuestionCard) and a 1 s
        // timer that runs only while a question is pending. CompanionHost.AskAsync hands accepted questions here.

        /// <summary>The question queue, or null before construction finished and after Dispose.</summary>
        internal TrayQuestionArbiter Questions { get; private set; }
        private System.Windows.Forms.Timer questionTimer;
        private DesktopAICompanion.Wpf.TrayQuestionCard questionCard;

        private void CreateQuestions()
        {
            try
            {
                questionCard = new DesktopAICompanion.Wpf.TrayQuestionCard();
                questionTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                questionTimer.Tick += QuestionTimer_Tick;
                Questions = new TrayQuestionArbiter(
                    () => DateTimeOffset.UtcNow,
                    () => UserPresence.Current(this),
                    questionCard,
                    ModuleDisplayName,
                    IsModuleKnown,
                    (id, line) => { if (Host != null) Host.Log(id, line); },
                    OnQuestionFirstShown,
                    run => { if (questionTimer != null) questionTimer.Enabled = run; },
                    PostToUi);
                Questions.StateChanged += OnQuestionsChanged;
            }
            catch (Exception ex)
            {
                // A host with no question queue answers every ask Refused("not-available"); the pet itself is unaffected.
                Questions = null;
                AddDebugInfo(DEBUG_TYPE.warning, "[question] the question queue could not be created: " + ex.GetType().Name);
            }
        }

        private void DisposeQuestions()
        {
            TrayQuestionArbiter questions = Questions;
            Questions = null;
            if (questions != null)
            {
                try { questions.StateChanged -= OnQuestionsChanged; } catch { }
                try { questions.CancelAll(); } catch { }
            }
            if (questionTimer != null)
            {
                questionTimer.Stop();
                questionTimer.Tick -= QuestionTimer_Tick;
                questionTimer.Dispose();
                questionTimer = null;
            }
            try { if (questionCard != null) questionCard.Hide(); } catch { }
            questionCard = null;
        }

        private void QuestionTimer_Tick(object sender, EventArgs e)
        {
            TrayQuestionArbiter questions = Questions;
            if (questions != null && !disposed) questions.Tick();
        }

        private void OnQuestionsChanged()
        {
            TrayQuestionArbiter questions = Questions;
            try { if (pi != null) pi.SetQuestionWaiting(questions != null && questions.PendingCount > 0); } catch { }
        }

        /// <summary>A withdraw can be cancelled from any thread; the queue only ever runs on this one.</summary>
        private void PostToUi(Action action)
        {
            if (action == null) return;
            if (uiContext != null && Thread.CurrentThread.ManagedThreadId != uiThreadId)
                uiContext.Post(delegate { if (!disposed) action(); }, null);
            else
                action();
        }

        /// <summary>The name the card shows for a module, from the HOST's record of it: a module cannot choose how its
        /// question is attributed.</summary>
        private string ModuleDisplayName(string moduleId)
        {
            if (string.Equals(moduleId, FormDebug.QuestionTestModuleId, StringComparison.OrdinalIgnoreCase)) return "Debug window";
            foreach (DesktopAICompanion.Modules.IModule m in LoadedModules)
            {
                try
                {
                    if (m != null && m.Info != null && string.Equals(m.Info.Id, moduleId, StringComparison.OrdinalIgnoreCase))
                        return string.IsNullOrWhiteSpace(m.Info.Name) ? moduleId : m.Info.Name;
                }
                catch { }
            }
            return moduleId;
        }

        /// <summary>A loaded module, or the one whose Init is running now (a question asked from Init).</summary>
        private bool IsModuleKnown(string moduleId)
        {
            if (string.IsNullOrEmpty(moduleId)) return false;
            if (Host != null && string.Equals(Host.InitialisingModuleId, moduleId, StringComparison.OrdinalIgnoreCase)) return true;
            // The debug window's test questions, and only while that window is open.
            if (string.Equals(moduleId, FormDebug.QuestionTestModuleId, StringComparison.OrdinalIgnoreCase))
                lock (debugLock) return debug != null && !debug.IsDisposed;
            foreach (DesktopAICompanion.Modules.IModule m in LoadedModules)
            {
                try { if (m != null && m.Info != null && string.Equals(m.Info.Id, moduleId, StringComparison.OrdinalIgnoreCase)) return true; }
                catch { }
            }
            return false;
        }

        /// <summary>
        /// The optional heads-up (Preferences, off by default; owner, 2026-10-15): when a question is first SHOWN -- not when
        /// it is posted, which could be mid-presentation -- a companion the user can see says so, in plain words that carry
        /// no part of the question. Through the speech chain like any host line, so a voice module may speak it instead.
        /// </summary>
        private void OnQuestionFirstShown(QuestionEntry question)
        {
            if (question == null || Program.MyData == null || !Program.MyData.GetQuestionHeadsUp()) return;
            FormCompanion speaker = HeadsUpSpeaker();
            if (speaker == null || Host == null) return;
            Host.SayHostLine(speaker, question.ModuleName + " has a question for you, by the clock.");
        }

        /// <summary>The default speaking companion if the user can see it, else the first companion in view, else none.</summary>
        internal FormCompanion HeadsUpSpeaker()
        {
            FormCompanion chosen = DefaultSpeaker();
            if (chosen != null && !chosen.IsDisposed && chosen.Visible && !chosen.IsStoodDownForFullscreen) return chosen;
            foreach (FormCompanion pet in PersistentPets())
                if (!pet.IsDisposed && pet.Visible && !pet.IsStoodDownForFullscreen) return pet;
            return null;
        }

        /// <summary>
        /// The id of the type that is RUNNING as the default (RA-227): <c>animations.PetTypeId</c>, which the
        /// constructor keys to the built-in when the configured pet is rejected (F305). Distinct from the
        /// persisted active id, which on that branch deliberately still names the rejected pet so a later
        /// host that accepts it brings it back; readers that want "what did the user choose" keep reading
        /// <c>GetActivePetId()</c>, readers that want "what is on screen as the default" read this. The tray's
        /// "" speech entry and <see cref="PetTypeIdOf"/> read this; CompanionHost.SpeechRoutingKey reads the
        /// same value through the pet in hand.
        /// </summary>
        internal string DefaultTypeId
        {
            get { return animations != null ? (animations.PetTypeId ?? "") : ""; }
        }

        /// <summary>
        /// The pet TYPE id of a live pet, using the same convention as the on-screen mix: a pet with no
        /// registry entry is one of the ACTIVE/default type (the registry does not hold that one), so it
        /// reports the running default's id rather than "". Resolving it here is what lets a stored type
        /// choice match a pet of the default type, which would otherwise never compare equal to anything.
        /// The pet's OWN PetTypeId comes first (RA-265): it is what FormCompanion.PetTypeId, ICompanion.TypeId
        /// and CompanionHost.SpeechRoutingKey already answer, so one companion no longer has two ids depending
        /// on which API asks, and DefaultSpeaker matches a "Default speaking companion" choice for the built-in
        /// running in a rejected pet's place.
        /// </summary>
        internal string PetTypeIdOf(FormCompanion pet)
        {
            if (pet != null && !string.IsNullOrEmpty(pet.PetTypeId)) return pet.PetTypeId;
            CompanionTypeRegistry.Entry entry;
            if (pet != null && petEntries.TryGetValue(pet, out entry) && entry != null && !string.IsNullOrEmpty(entry.Id))
                return entry.Id;
            return DefaultTypeId;
        }

        /// <summary>True when this pet is a transient preview rather than a real, persisted pet.</summary>
        internal bool IsTransientPet(FormCompanion pet)
        {
            CompanionTypeRegistry.Entry entry;
            return pet != null && petEntries.TryGetValue(pet, out entry) && entry != null && entry.IsTransient;
        }

        /// <summary>
        /// Every live pet that is not a preview, in spawn order.
        ///
        /// The ONE place the preview filter is stated. It used to be re-derived at each call site, which is
        /// exactly how such an invariant rots: SayAll and PlayAnimationOnAll both walked sheeps[] directly and
        /// so happily spoke and animated through an authoring preview, contradicting the documented
        /// "previews are invisible to modules" rule. Anything that needs "the user's pets" reads this.
        /// </summary>
        internal System.Collections.Generic.IEnumerable<FormCompanion> PersistentPets()
        {
            for (int i = 0; i < iSheeps; i++)
                if (sheeps[i] != null && !IsTransientPet(sheeps[i])) yield return sheeps[i];
        }

        /// <summary>True when this pet is still on screen (and not a preview). Backs IHost.IsCompanionAlive, which a
        /// module needs because it can hold an ICompanion across a slow await and there is no CompanionRemoved event.</summary>
        internal bool IsLivePet(FormCompanion pet)
        {
            if (pet == null || pet.IsDisposed) return false;
            foreach (FormCompanion live in PersistentPets()) if (ReferenceEquals(live, pet)) return true;
            return false;
        }

        /// <summary>Whether any persistent companion is on screen and not stood down for a fullscreen window: one the user
        /// can actually see. A preview does not count; it is not one of the user's companions.</summary>
        internal bool AnyCompanionInView()
        {
            foreach (FormCompanion pet in PersistentPets())
                if (IsInView(pet)) return true;
            return false;
        }

        /// <summary>One companion's half of <see cref="AnyCompanionInView"/>: on screen and not stood down for a
        /// fullscreen window. The ONE statement of "in view", which the speaker and the drop subject prefer too.</summary>
        private static bool IsInView(FormCompanion pet)
        {
            return pet != null && !pet.IsDisposed && pet.Visible && !pet.IsStoodDownForFullscreen;
        }

        /// <summary>
        /// The companions in view, in their order, when there is at least one; otherwise all of them, unchanged
        /// (N-fullscreen-per-monitor-01). Pure, so --fullscreen-selftest pins it with described companions.
        /// <see cref="DefaultSpeaker"/> and <see cref="PickDropSubject"/> both choose from this, so a line goes to
        /// a companion the user can see while one is out, and a companion pinned behind a game, or one between its
        /// stand-down and its move, is chosen only when none is in view, which is today's choice and still the
        /// right one there: its speech is held until the screen clears rather than lost.
        /// </summary>
        internal static List<T> InViewOrAll<T>(IEnumerable<T> companions, Func<T, bool> inView)
        {
            var all = new List<T>();
            var shown = new List<T>();
            if (companions == null) return all;
            foreach (T companion in companions)
            {
                all.Add(companion);
                if (inView != null && inView(companion)) shown.Add(companion);
            }
            return shown.Count > 0 ? shown : all;
        }

        /// <summary>
        /// The speaker <see cref="DefaultSpeaker"/> picks from <paramref name="companions"/>: of the ones in view
        /// (<see cref="InViewOrAll"/>), the first of the chosen type, else the first; when none is in view, the same
        /// rule over all of them, which is the whole of the choice it made before. Null only for no companions.
        /// Pure, like InViewOrAll, so the whole rule is pinned in --fullscreen-selftest.
        /// </summary>
        internal static T ChooseSpeaker<T>(IEnumerable<T> companions, Func<T, bool> inView, Func<T, bool> isChosenType)
            where T : class
        {
            List<T> pool = InViewOrAll(companions, inView);
            if (isChosenType != null)
                foreach (T companion in pool)
                    if (isChosenType(companion)) return companion;
            return pool.Count > 0 ? pool[0] : null;
        }

        private bool _soundHoldLogged;

        /// <summary>
        /// The sound rule (lane feature/fullscreen-per-monitor, app 1.5.0): while a fullscreen window is up and NO
        /// companion is in view, the app makes no sound. Asked first by every path that plays one on its own initiative:
        /// a companion's animation sound (Animations.SoundSink), a module's sound (PlayModuleSound) and a module's
        /// notification chime (PlayNotificationSound). Not by the two the user presses for (Preferences' Test sound and
        /// the sound preview), which answer the press.
        ///
        /// It follows the companions rather than the monitors, which is the owner's rule of 2026-10-07: a companion on a
        /// monitor with a fullscreen app stands down, one on a free monitor carries on. So with a game on one screen and
        /// the companion in view on another, a chime still plays, with the bubble it belongs to; with one screen, the
        /// companion hides and every sound waits with it. Before 1.5.0 the bubble was held (SayWithDwell) and the sound
        /// was not: a single-monitor game heard AgentFlow's chime and the sheep's own animation sounds while the sheep
        /// itself was hidden and still ticking (CheckFullScreen: "a hidden pet KEEPS TICKING").
        ///
        /// A held sound is dropped, not replayed: a chime minutes late belongs to nothing, while the line it came with is
        /// kept by the companion's own hold and said when the screen clears. The start of a hold is logged once, so a
        /// quiet app is never a silent mystery; the next sound that plays re-arms it.
        /// </summary>
        internal bool SoundHeldForFullscreen()
        {
            bool held;
            try { held = IsFullscreenActive && !AnyCompanionInView(); }
            catch { held = false; }   // a racing window must never cost the user a sound they would otherwise hear
            if (!held)
            {
                _soundHoldLogged = false;
                return false;
            }
            if (!_soundHoldLogged)
            {
                _soundHoldLogged = true;
                AddDebugInfo(DEBUG_TYPE.info,
                    "sounds held: a fullscreen window is up and no companion is in view; they play again once one is");
            }
            return true;
        }

        /// <summary>
        /// Which pet an UNPROMPTED remark belongs to. A poke inherits the clicked pet; a drop has none, so the
        /// host has to choose, and choosing badly is visible: uniform random lands on the same pet several
        /// times in a row often enough to read as "still broken". Round-robin over the eligible pets instead,
        /// with the cursor seeded randomly so a fresh session does not always start on pet #1.
        /// </summary>
        private int dropSubjectCursor = -1;
        private FormCompanion PickDropSubject()
        {
            var eligible = new System.Collections.Generic.List<FormCompanion>();
            // Busy is re-checked per pet even though DropTimer_Tick already vetoes the whole tick when ANY pet
            // is busy, so this stays correct if that global gate is ever relaxed.
            foreach (FormCompanion pet in PersistentPets())
                if (!pet.IsBusy) eligible.Add(pet);
            // In view first (N-fullscreen-per-monitor-01): the round-robin runs over the eligible companions the
            // user can see while there is one, and over all of them when none is.
            eligible = InViewOrAll(eligible, IsInView);
            if (eligible.Count == 0) return null;
            if (dropSubjectCursor < 0) dropSubjectCursor = aiRand.Next(eligible.Count);
            dropSubjectCursor = (dropSubjectCursor + 1) % eligible.Count;
            return eligible[dropSubjectCursor];
        }

        /// <summary>
        /// The first pet that is not a preview, or null when only previews (or no pets) are on screen.
        /// Used wherever the host picks "the pet" to represent the user's pets to modules, so an authoring
        /// preview never becomes the subject of a poke or land event that another module reacts to.
        /// </summary>
        private FormCompanion FirstPersistentPet()
        {
            foreach (FormCompanion pet in PersistentPets()) return pet;
            return null;
        }

        // Load (or reuse) an extra pet type by id. Reuses the validated staging path so an untrusted
        // pet XML is never run without validation; does NOT call Animations.Activate() (only the active
        // type owns the Animations.Xml "current type" static). Returns null on any failure (logged).
        private CompanionTypeRegistry.Entry ResolveExtraType(string id)
        {
            return StageExtraType(registry, id, CompanionCatalog.TryReadPetXml, Program.MyData,
                line => AddDebugInfo(DEBUG_TYPE.warning, line));
        }

        /// <summary>
        /// The body of <see cref="ResolveExtraType"/> over what it is handed: the registry, a reader of a companion's file
        /// by id (the catalog's in the app) and the settings that hold each type's size. Static so
        /// --shimeji-window-selftest stages pack members through THIS path, at their own size, rather than through a copy
        /// of it (N-audit-1106-304): its pack checks had staged a test copy at a fixed 1.0, so a stager that sized a member
        /// by anything but that member's own setting passed them.
        /// </summary>
        internal static CompanionTypeRegistry.Entry StageExtraType(CompanionTypeRegistry registry, string id,
            ActiveCompanionSource.PackReader read, LocalData sizes, Action<string> warn)
        {
            CompanionTypeRegistry.Entry existing;
            if (registry.TryGet(id, out existing)) return existing;

            string xmlText, error;
            if (!read(id, out xmlText, out error))
            {
                warn("Pet '" + id + "' could not be loaded: " + error);
                return null;
            }

            Xml stagedXml;
            Animations stagedAnimations;
            // The type's OWN size (its per-pet percent, else the global one): a pack member staged on demand is the size
            // the user set for that member, exactly as a companion added by id is, never the active pet's.
            double factor = sizes.GetEffectivePetScaleFactorD(id);
            if (!TryStageRuntime(xmlText, factor, out stagedXml, out stagedAnimations, out error))
            {
                warn("Pet '" + id + "' failed validation: " + error);
                return null;
            }
            stagedAnimations.PetTypeId = id;   // extra type -> keyed by its folder id (per-pet settings)
            return registry.Add(id, stagedXml, stagedAnimations);
        }

        // A skin fault closes the pet without changing the mix the user saved for next launch.
        private void RosterPetDisposed(object sender, EventArgs e)
        {
            var pet = (FormCompanion)sender;
            pet.Disposed -= RosterPetDisposed;
            DetachPet(pet);
            bornPets.Remove(pet);
            retiringPets.Remove(pet);
            CompanionTypeRegistry.Entry entry;
            if (petEntries.TryGetValue(pet, out entry))
            {
                petEntries.Remove(pet);
                registry.Decrement(entry);
            }
        }

        // Flatten the persisted pet mix into a one-id-per-pet spawn plan (total capped at MAX_SHEEPS).
        // "" = the active/default pet. When there is no persisted mix (fresh install or after a reset),
        // fall back to the classic behaviour: GetAutoStartPets() copies of the active pet.
        private List<string> BuildStartupSpawnPlan()
        {
            var plan = new List<string>();
            List<CompanionCountEntry> mix = Program.MyData.GetPetMix();
            if (mix != null)
            {
                foreach (CompanionCountEntry entry in mix)
                {
                    if (entry == null) continue;
                    for (int i = 0; i < entry.Count && plan.Count < MAX_SHEEPS; i++)
                        plan.Add(entry.Id ?? "");
                }
            }
            if (plan.Count == 0)
            {
                int count = Math.Min(MAX_SHEEPS, Math.Max(1, Program.MyData.GetAutoStartPets()));
                for (int i = 0; i < count; i++) plan.Add("");
            }
            return plan;
        }

        /// <summary>True when the max-pets cap is reached (no more can be added).</summary>
        public bool IsAtMaxPets { get { return iSheeps >= MAX_SHEEPS - PendingTickBirths; } }

        /// <summary>The active pet's ID, normalised by LocalData (absent or unsafe becomes the built-in).
        /// Replaced ActivePetXml, whose only consumer compared whole documents to answer this.</summary>
        public string ActivePetId { get { return Program.MyData != null ? (Program.MyData.GetActivePetId() ?? "") : ""; } }

        /// <summary>
        /// The current on-screen pet mix: each live root pet counted under its type id ("" = the
        /// active/default pet), in first-appearance order. Used by the tray Remove submenu and to
        /// persist the mix for next launch.
        /// </summary>
        internal List<CompanionCountEntry> OnScreenMix()
        {
            var types = new List<CompanionTypeRegistry.Entry>(iSheeps);
            for (int i = 0; i < iSheeps; i++)
            {
                FormCompanion pet = sheeps[i];
                // A born companion is session-only: it is on screen but not part of what the user chose.
                if (pet == null || bornPets.Contains(pet)) continue;
                CompanionTypeRegistry.Entry entry;
                types.Add(petEntries.TryGetValue(pet, out entry) ? entry : null);
            }
            return DeriveOnScreenMix(types);
        }

        /// <summary>
        /// Count pets by type id, in first-appearance order, from one registry entry per live pet (null =
        /// a pet of the active/default type, which the registry does not hold). Split out as a static so
        /// the rule is directly testable, because it is load-bearing twice over: this list is both what
        /// gets PERSISTED as the startup mix and what the tray's "Remove a pet" submenu renders.
        ///
        /// TRANSIENT entries are skipped. That single omission is the whole safety story for preview pets:
        /// a preview cannot reach settings.json, cannot survive a restart, cannot corrupt the startup spawn
        /// plan, and cannot appear as a tray row that would both mislabel itself and remove a real pet when
        /// clicked. Anything that must ignore previews should read this, not walk the pet array itself.
        /// </summary>
        internal static List<CompanionCountEntry> DeriveOnScreenMix(IEnumerable<CompanionTypeRegistry.Entry> petTypes)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            if (petTypes != null)
            {
                foreach (CompanionTypeRegistry.Entry entry in petTypes)
                {
                    if (entry != null && entry.IsTransient) continue;
                    string id = entry != null ? (entry.Id ?? "") : "";
                    if (!counts.ContainsKey(id)) { counts[id] = 0; order.Add(id); }
                    counts[id]++;
                }
            }
            var mix = new List<CompanionCountEntry>();
            foreach (string id in order)
                mix.Add(new CompanionCountEntry { Id = id, Count = counts[id] });
            return mix;
        }

        /// <summary>Spawn one pet of the given type from the tray and remember the new on-screen mix.</summary>
        public bool AddPetFromTray(string id)
        {
            bool added = AddSheep(id);
            if (added) PersistMix();
            return added;
        }

        /// <summary>
        /// Remove one on-screen pet of a given type the user CHOSE (the most recently added), routing through KillSheep
        /// so the kill animation + reference release + persistence all run. False when none is present.
        ///
        /// A companion born this session is passed over (N-audit-1106-246, N-bd-w2-host-1-01). Every caller offers this
        /// for a count read from OnScreenMix, which leaves born companions out: the tray's Remove row, the Companions
        /// pane's Remove button, and the ABI's RemoveOne beside its OnScreenMix (the pane's Uninstall takes every pet of
        /// the type through RemoveEveryPetOfType instead, N-bd-w10-host-1-01). Walking every pet newest-first took the
        /// hatchling a chosen pet had just bred, so a born companion vanished while the chosen pet and the count shown
        /// for it stayed the same. A type with only born companions up has no row, no button and no count, and answers
        /// false here.
        /// </summary>
        public bool RemoveOnePet(string id)
        {
            return RemoveOneChosenPet(id);   // KillSheep persists the reduced mix
        }

        /// <summary>
        /// The removal behind <see cref="RemoveOnePet"/>, over the pets the user chose only: a companion born this session
        /// is passed over. ReloadPetType's removals call it directly, since they must match the chosen pets it counted and
        /// respawns (N-audit-1106-028).
        /// </summary>
        private bool RemoveOneChosenPet(string id)
        {
            string target = id ?? "";
            for (int i = iSheeps - 1; i >= 0; i--)
            {
                FormCompanion pet = sheeps[i];
                if (pet == null || bornPets.Contains(pet)) continue;
                CompanionTypeRegistry.Entry entry;
                string petId = petEntries.TryGetValue(pet, out entry) ? (entry.Id ?? "") : "";
                if (string.Equals(petId, target, StringComparison.OrdinalIgnoreCase))
                    return KillSheep(pet);
            }
            return false;
        }

        /// <summary>
        /// Remove EVERY live companion of an installed type, the ones the user chose and the ones born this session alike,
        /// because the type's library folder is about to be deleted: the Companions pane's Uninstall (N-bd-w10-host-1-01).
        /// The pane used to call RemoveOnePet once per pet its card counted. That count is OnScreenMix's, which leaves born
        /// companions out, and RemoveOnePet passes them over, so every companion of the type born this session kept running
        /// from a folder that no longer existed until the app exited. Selected first and removed after, as RemovePackPreview
        /// does, because KillSheep compacts the array the walk would read. KillSheep persists the reduced mix; a born
        /// companion was never in it, so its removal leaves the observed mix unchanged. The count removed
        /// is of windows; a birth dropped before it had one is not counted.
        ///
        /// A birth of the type still queued for the tick host's next step goes first (N-bd-w11-options-ui-1-01). It has no
        /// window yet, so the walk below cannot find it, and its pending hold kept the type's registry entry alive: at the
        /// next step it activated and OpenBornTickPet opened a window for it from the type whose folder had just been
        /// deleted. Dropping it at the source was preferred to refusing its window in OpenBornTickPet, which would have needed
        /// a record of uninstalled ids that a reinstall under the same id must then clear.
        ///
        /// The type's registry entry leaves its id last (N-bd-w13-review-05, ForgetInstalledEntry).
        /// </summary>
        internal int RemoveEveryPetOfType(string id)
        {
            RemovePendingBirthsOfInstalledType(tickHost, tickEntries, id);
            int removed = 0;
            foreach (FormCompanion pet in PetsOfInstalledType(sheeps, iSheeps, petEntries, id))
                if (RemovePetInstance(pet)) removed++;
            ForgetInstalledEntry(registry, id);
            return removed;
        }

        /// <summary>
        /// Take the installed type <paramref name="typeId"/>'s registry entry off its id (N-bd-w13-review-05):
        /// RemoveEveryPetOfType's last step. A companion can still hold the entry after the uninstall, one in a kept window
        /// that had transformed into the type, or one whose hold the next step's UpdateHolds has not released yet, and
        /// StageExtraType answered every later stage of the id with that live entry. When the deleted copy was a library copy
        /// that shadowed a bundled one with the same id, the id is still installed, so a Breed or an Add of it drew the
        /// deleted copy's sprites, not the bundled one's. Off its id, the entry stays alive for whatever still holds it
        /// (CompanionTypeRegistry.Forget) and the next stage reads the file the id names now. Static, for
        /// --shimeji-window-selftest.
        /// </summary>
        internal static void ForgetInstalledEntry(CompanionTypeRegistry registry, string typeId)
        {
            CompanionTypeRegistry.Entry entry;
            if (registry != null && registry.TryGet(typeId, out entry) && IsOfInstalledType(entry, typeId))
                registry.Forget(entry);
        }

        /// <summary>
        /// The windows an uninstall of <paramref name="typeId"/> takes: every window whose registry entry is that installed
        /// type's, chosen or born (a born window holds its type's entry too, OpenBornTickPet), so whether a window was born is
        /// deliberately not asked. Keyed as OnScreenMix keys them, by the window's entry: a companion that transformed keeps
        /// the entry of the window it had. Never a preview (its entry is transient) and never one of the default type's pets,
        /// which hold no entry; an empty id takes nothing. Case-insensitive, as RemoveOneChosenPet matches. Pure over the
        /// arrays given, for --shimeji-window-selftest.
        /// </summary>
        internal static List<FormCompanion> PetsOfInstalledType(FormCompanion[] pets, int count,
            IDictionary<FormCompanion, CompanionTypeRegistry.Entry> entries, string typeId)
        {
            var taken = new List<FormCompanion>();
            if (pets == null || entries == null || string.IsNullOrEmpty(typeId)) return taken;
            for (int i = 0; i < count && i < pets.Length; i++)
            {
                FormCompanion pet = pets[i];
                CompanionTypeRegistry.Entry entry;
                if (pet != null && entries.TryGetValue(pet, out entry) && IsOfInstalledType(entry, typeId))
                    taken.Add(pet);
            }
            return taken;
        }

        /// <summary>
        /// Whether a registry entry is the installed type <paramref name="typeId"/>'s: never a preview's (transient) and never
        /// none (the default type's pets hold none); case-insensitive, as RemoveOneChosenPet matches. The ONE statement of
        /// what an uninstall takes, for the windows (PetsOfInstalledType) and the births still queued
        /// (RemovePendingBirthsOfInstalledType) alike, so the two cannot disagree about which companions are the type's.
        /// </summary>
        internal static bool IsOfInstalledType(CompanionTypeRegistry.Entry entry, string typeId)
        {
            return entry != null && !entry.IsTransient && !string.IsNullOrEmpty(typeId)
                && string.Equals(entry.Id, typeId, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// F-A30: what the registry's disposal of an entry releases. The entry leaves the tick-entry table by identity (a
        /// name now mapped to a newer entry keeps it), and its preview's record is offered for release
        /// (TickPreviewPacks.EntryDisposed). Codex B's review of 0af340b2: the table kept one disposed entry per preview
        /// member ever staged (StartUp.Packs.cs records a staged member, SpawnTickPet a spawned type) for the life of the
        /// process. Static and shared, so --pettyperegistry-selftest drives this wiring and not a copy of it.
        /// </summary>
        internal static void WirePreviewRecords(CompanionTypeRegistry registry, Shimeji.TickPreviewPacks previews,
            IDictionary<string, CompanionTypeRegistry.Entry> entries)
        {
            previews.LiveEntryIds = delegate { return registry.Ids; };
            registry.EntryDisposed = delegate (CompanionTypeRegistry.Entry gone)
            {
                ForgetTickEntries(entries, gone);
                previews.EntryDisposed(gone);
            };
        }

        /// <summary>Remove every name the table maps to <paramref name="gone"/> itself. The count removed.</summary>
        internal static int ForgetTickEntries(IDictionary<string, CompanionTypeRegistry.Entry> entries, CompanionTypeRegistry.Entry gone)
        {
            if (entries == null || gone == null) return 0;
            var names = new List<string>();
            foreach (KeyValuePair<string, CompanionTypeRegistry.Entry> mapping in entries)
                if (ReferenceEquals(mapping.Value, gone)) names.Add(mapping.Key);
            foreach (string name in names) entries.Remove(name);
            return names.Count;
        }

        /// <summary>The registry entry a born companion's window would hold: the table's, or, once the table let it go, the
        /// entry its tick type was staged from (TickHostType.Owner). A birth queued for a preview whose entries were disposed
        /// then still finds a disposed entry (Animations null) and OpenBornTickPet refuses it, where a missing mapping used
        /// to skip that refusal.</summary>
        internal static CompanionTypeRegistry.Entry EntryForBirth(IDictionary<string, CompanionTypeRegistry.Entry> entries,
            string typeName, object owner)
        {
            CompanionTypeRegistry.Entry entry;
            if (entries != null && typeName != null && entries.TryGetValue(typeName, out entry)) return entry;
            return owner as CompanionTypeRegistry.Entry;
        }

        /// <summary>
        /// Drop every birth of the installed type <paramref name="typeId"/> still queued in <paramref name="host"/>
        /// (N-bd-w11-options-ui-1-01): RemoveEveryPetOfType's first step. A birth's type is looked up in
        /// <paramref name="entries"/> by its type name, exactly as OpenBornTickPet looks up the entry its window would hold,
        /// so a birth is dropped exactly when the window it would get is one the uninstall takes. Null host (no tick
        /// companion yet this session) drops nothing. Static, for --shimeji-window-selftest. The count dropped.
        ///
        /// The same types then leave the world's lookups (N-bd-w12-review-01, TickHost.RetireTypes), by the same
        /// selection: a kept companion of another type whose Breed named this one at the next step still resolved it from
        /// the world's reference index, and its birth opened a window for the uninstalled type one step later.
        /// </summary>
        internal static int RemovePendingBirthsOfInstalledType(Shimeji.TickHost host,
            IDictionary<string, CompanionTypeRegistry.Entry> entries, string typeId)
        {
            if (host == null || entries == null || string.IsNullOrEmpty(typeId)) return 0;
            Func<Shimeji.TickHostType, bool> ofType = delegate (Shimeji.TickHostType type)
            {
                CompanionTypeRegistry.Entry entry;
                return entries.TryGetValue(type.Type.Name, out entry) && IsOfInstalledType(entry, typeId);
            };
            int dropped = host.RemovePendingBirths(ofType);
            host.RetireTypes(ofType);
            return dropped;
        }

        /// <summary>
        /// Set a pet type's size PERCENT override (25..400, or 0 to follow the global size) and persist it.
        /// The size is baked in when the type is staged, so it takes effect the next time this pet is added
        /// (or on the next launch); pets of this type already on screen keep their current size until then.
        /// A staged-but-unspawned copy is dropped here so a fresh add re-stages at the new factor
        /// immediately. Returns true if the stored value changed. id "" is the active/default pet.
        ///
        /// A LEVEL setter (1/2/3) used to sit beside this one and nothing ever called it. The two were
        /// destructive of each other -- each did RemoveAll over the same list and then added back an entry
        /// carrying only its own dimension -- so the percent path is now the single writer.
        /// </summary>
        public bool SetPetScalePercent(string id, int percent)
        {
            bool changed = Program.MyData.SetPetScalePercent(id ?? "", percent);
            CompanionTypeRegistry.Entry entry;
            if (!string.IsNullOrEmpty(id) && registry.TryGet(id, out entry))
                registry.DropIfUnused(entry);
            return changed;
        }

        /// <summary>The effective size PERCENT (25..400) for a pet, for the slider UI. id "" = active pet.</summary>
        public int GetPetScalePercent(string id)
        {
            return Program.MyData != null ? Program.MyData.GetEffectivePetScalePercent(id ?? "") : 100;
        }

        /// <summary>Route host audio to the given output device GUID ("" = default). Applied live so a
        /// Preferences change takes effect immediately (B1.5).</summary>
        public void ApplyAudioDevice(string deviceId)
        {
            AudioOutput a = audioOutput;
            if (a != null) a.SetDevice(deviceId);
        }

        /// <summary>Play a short test tone through the current output device (the Preferences "Test sound" button).</summary>
        public void PlayTestSound()
        {
            AudioOutput a = audioOutput;
            if (a != null) a.PlayTestTone();
        }

        /// <summary>Mute/unmute a pet type's animation sound (per-pet sound toggle, B3). Persists only; the
        /// sink checks it at play time so it takes effect on the next sound, no restage. id "" = active pet.</summary>
        public bool SetPetSound(string id, bool enabled)
        {
            return Program.MyData != null && Program.MyData.SetPetSoundEnabled(id, enabled);
        }

        // Persist the current on-screen mix so the same set is restored next launch. Called after
        // lifecycle changes (tray add/remove, reload and replace-all), outside the startup restore.
        private void PersistMix()
        {
            // Not while shutting down (F312): the pets are dying in their kill animations, and the mix
            // they leave behind is not the desktop the user wants back next launch.
            if (disposed || shuttingDown) return;
            try
            {
                int attemptsBefore = Program.MyData.SaveAttempts;
                if (!Program.MyData.PersistObservedPetMix(OnScreenMix()))
                    AddDebugInfo(DEBUG_TYPE.error, MixSaveFailureText(Program.MyData, attemptsBefore));
            }
            catch (Exception ex) { AddDebugInfo(DEBUG_TYPE.error, "Could not save the on-screen companion mix: " + ex.Message); }
        }

        internal const string MixSaveFailure = "Could not save the on-screen companion mix for the next launch.";

        /// <summary>PersistMix's debug-window line for a refused save, naming an unreadable settings file when this thread's
        /// write since <paramref name="attemptsBefore"/> met one (N-settings-unreadable-refusal-01).</summary>
        internal static string MixSaveFailureText(LocalData data, int attemptsBefore)
        {
            return data != null ? data.DescribeSaveFailureSince(MixSaveFailure, attemptsBefore) : MixSaveFailure;
        }

        internal const string StagedPetSaveFailure = "The staged pet could not be saved atomically.";

        /// <summary>The staged-pet write's refusal, which the debug window shows after "Could not activate the staged pet: ",
        /// naming an unreadable settings file when the write met one (N-settings-unreadable-refusal-01).</summary>
        internal static string StagedPetSaveFailureText(LocalData data, int attemptsBefore)
        {
            return data != null ? data.DescribeSaveFailureSince(StagedPetSaveFailure, attemptsBefore) : StagedPetSaveFailure;
        }

        /// <summary>
        /// The resource soak's question step (app 1.6.0): show the real question card and close it. A card is a new WPF
        /// window per question, with its theme resources, its interop hook and its automation peer, so a leak there grows
        /// with every question asked, which is what runtime-resource-soak.ps1's settled counters are for. Churn mode only.
        /// </summary>
        internal bool RunResourceChurnQuestionCycle(int cycle)
        {
            if (!Program.ResourceChurnSelfTestActive || disposed || questionCard == null) return false;
            var entry = new QuestionEntry
            {
                Seq = -1, ModuleId = "resourcechurn", ModuleName = "Resource churn", Key = "resourcechurn",
                Text = "Resource churn question " + cycle.ToString(System.Globalization.CultureInfo.InvariantCulture) + ". Keep it?",
                Choices = new System.Collections.Generic.List<DesktopAICompanion.Modules.TrayChoice>
                {
                    new DesktopAICompanion.Modules.TrayChoice("keep", "Keep"),
                    new DesktopAICompanion.Modules.TrayChoice("drop", "Drop"),
                },
                TimeoutChoiceId = "drop", Timeout = TimeSpan.FromMinutes(1), Remaining = TimeSpan.FromMinutes(1),
            };
            questionCard.Show(entry, cycle % 3, delegate { });
            Application.DoEvents();
            questionCard.Hide();
            Application.DoEvents();
            return true;
        }

        internal bool RunResourceChurnPetCycle(string speech)
        {
            if (!Program.ResourceChurnSelfTestActive ||
                disposed ||
                animations == null ||
                xml == null)
                return false;

            FormCompanion pet = null;
            try
            {
                pet = CreateAndInitializeOwnedPet(
                    delegate { return new FormCompanion(animations, xml); },
                    delegate(FormCompanion candidate)
                    {
                        candidate.ShowInTaskbar = false;
                        candidate.Opacity = 0d;
                        candidate.Show(xml.spriteWidth, xml.spriteHeight);
                        candidate.Play();
                    });
                pet.Say(speech);
                Application.DoEvents();
                bool speechPainted =
                    pet.PaintSpeechForResourceChurn();
                using (var rendered = new Bitmap(
                    Math.Max(1, pet.Width),
                    Math.Max(1, pet.Height)))
                {
                    pet.DrawToBitmap(
                        rendered,
                        new Rectangle(Point.Empty, rendered.Size));
                }
                return speechPainted;
            }
            finally
            {
                if (pet != null)
                {
                    try { pet.Close(); } catch { }
                    try { pet.Dispose(); } catch { }
                    Application.DoEvents();
                }
            }
        }

            /// <summary>
            /// Close all sheeps on the desktop and eventually closes the application.
            /// </summary>
            /// <remarks>
            /// There was a `bool exit` parameter. Both call sites passed true -- ProcessIcon.cs:339 and
            /// ContextMenus.cs:609 -- so the false path was unreachable, and it was worth removing rather
            /// than leaving: with false this method still ran pi.Dispose() above, leaving the app alive
            /// with no tray icon and no timer armed. That is the "running but unreachable" state BUG-001
            /// is about, reachable only by adding an argument nobody had reason to add.
            /// </remarks>
        public void KillSheeps()
        {
            AddDebugInfo(DEBUG_TYPE.info, "Killing all sheeps");
            // FIRST, before anything is torn down (F312). The exit is two steps -- kill animations, then a
            // timer1 tick that calls Application.Exit -- and during that 1.1 s window a "use this pet" or a
            // tray Add could still arrive: LoadNewXMLFromString stopped timer1 and then threw from
            // ApplyTrayIcon on the disposed tray icon, so the pending exit was abandoned and the process
            // sat alive with no icon to reach it by; an Add persisted a mix of pets that were dying.
            // Every entry point that spawns, restages or persists checks this flag and declines.
            shuttingDown = true;
            DesktopAICompanion.Wpf.OptionsShell.CloseOpenWindow();   // a modal cannot outlive the exit request
            timer1.Tag = "0";
            pi.Dispose();

                // Leave open application to show some kill animations. 
                // Only if there is a pet on the desktop.
            if (iSheeps > 0)
            {
                RetireAllPets();

                timer1.Interval = 1100;
                timer1.Enabled = true;
            }
            else
            {
                timer1.Interval = 100;
                timer1.Enabled = true;
            }
        }


        /// <summary>
        /// Handles of every live sheep window, so the fullscreen scan can ignore the pets themselves
        /// (a sheep sitting on top of a borderless game must not be mistaken for the top window there).
        /// EVERY window a pet owns, not just the root: children and speech bubbles are separate TopMost
        /// windows and were deciding monitors as clear whenever one covered the centre pixel (F278).
        /// </summary>
        public HashSet<IntPtr> SheepHandles()
        {
            var handles = new HashSet<IntPtr>();
            for (int i = 0; i < iSheeps; i++)
            {
                FormCompanion sheep = sheeps[i];
                if (sheep != null && !sheep.IsDisposed) sheep.CollectOwnedHandles(handles);
            }
            return handles;
        }

        /// <summary>
        /// Bring every sheep to top most again
        /// </summary>
        public void TopMostSheeps()
        {
            AddDebugInfo(DEBUG_TYPE.info, "Top most all sheeps");

            // GUARDED LIKE ITS NEIGHBOURS. This was the only `TopMost = true` in the companion code
            // that consulted neither the fullscreen stand-down state nor a null slot; every other one
            // does (FormCompanion.cs:680, :871, :1933, :2133). Reached by a left-click on the tray
            // icon, so a click while a fullscreen app owns a pet's monitor re-asserted top-most on a
            // pet CheckFullScreen had just stood down -- a flicker over a game until the next tick
            // re-cleared it.
            //
            // The null test is parity rather than a known crash: the slots are compacted on kill and
            // zeroed on mass-kill, so no null inside [0, iSheeps) could be constructed. Both guards
            // are cheap and the asymmetry was the kind that outlives the reason for it.
            for (int i = 0; i < iSheeps; i++)
            {
                FormCompanion pet = sheeps[i];
                if (pet == null || pet.IsDisposed) continue;
                if (pet.IsFullscreenBlocked) continue;
                // A raise to the top of the topmost band that does not activate the pet (N-followups-01): through the
                // TopMost setter each pet took the focus in turn from the click that brought it here.
                pet.ApplyTopMost(true);
            }
        }

        /// <summary>
        /// Close a single sheep on the desktop.
        /// </summary>
        /// <param name="sheep">The sheep-form to close.</param>
        public bool KillSheep(FormCompanion sheep)
        {
            // Read before the pet leaves petEntries: removing a preview must not rewrite the persisted mix.
            // DeriveOnScreenMix already omits transients, so persisting here would be harmless in content --
            // but it would still be a settings.json WRITE caused by a module's preview, which is not the
            // host's business.
            bool wasTransient = IsTransientPet(sheep);

            AddDebugInfo(DEBUG_TYPE.info, "Kill one sheep");

            bool bSheepRemoved = DetachPet(sheep);
            if (bSheepRemoved) BeginFarewell(sheep);

            // Remember the reduced on-screen mix for next launch -- except mid-RELOAD (F308). ReloadPetType
            // closes N pets and respawns N, then persists once; each close persisting a shrinking
            // transient mix was N extra full-document writes (~130 ms each) for one reload, all of them
            // describing a desktop the user never saw.
            if (bSheepRemoved && !wasTransient && !reloadInProgress) PersistMix();

            /*
             * This will close application if all Sheeps are removed. But Maybe the user want see the try icon to add a sheep later.
             * Maybe in future you can choose 0 to 10 sheeps at startup, so this is commented out for the moment.
            if (iSheeps <= 0)
            {
                timer1.Tag = "0";
                pi.Dispose();

                timer1.Interval = 1100;
                timer1.Enabled = true;
            }
            */

            return bSheepRemoved;
        }

            /// <summary>
            /// Timer used to init and close the application.
            /// </summary>
            /// <param name="sender">Caller as object.</param>
            /// <param name="e">Timer event values.</param>
        private void Timer1_Tick(object sender, EventArgs e)
        {
            if (disposed) return;
            string state = timer1.Tag as string;
                // "A" when application starts. Add a sheep.
            if (state == "A")
            {
                if (spawnPlan == null)
                {
                    spawnPlan = BuildStartupSpawnPlan();
                    spawnPlanIndex = 0;
                }

                if (spawnPlanIndex < spawnPlan.Count && iSheeps < MAX_SHEEPS)
                {
                    if (iSheeps == 0)
                        AddDebugInfo(DEBUG_TYPE.info, "init application...");
                    // "" spawns the active/default pet; a folder id spawns that type alongside.
                    AddSheep(spawnPlan[spawnPlanIndex]);
                    spawnPlanIndex++;
                }
                else
                {
                    timer1.Enabled = false;
                    timer1.Tag = "B";
                    spawnPlan = null;
                    spawnPlanIndex = 0;
                }
            }
                // "0" when application should be stopped.
            else if (state == "0")
            {
                timer1.Tag = "1";
            }
            else
            {
                Application.Exit();
            }
        }
        
            /// <summary>
            /// Load new XML (from XML string): "use this companion". UI thread only, like the rest of this
            /// class; both callers (the pet form's drag-drop and the Companions pane's Use button) are UI
            /// events. Until 2026-09-30 an InvokeRequired block here marshalled through the first pet window:
            /// it could never fire (both callers are UI-thread), it returned true before the pet had been
            /// accepted (defeating the pane's put-the-old-id-back logic), and with no pet on screen it fell
            /// straight through to the timer, tray and registry mutations, so it guarded nothing (F311).
            /// </summary>
            /// <param name="strXml">A string with the xml content.</param>
            /// <param name="fromPack">True when <paramref name="strXml"/> is the now-active companion's own file, read
            /// verbatim (the Companions pane's Use); false for an XML the user supplied directly (a drop). DECLARED by
            /// the caller and saved beside the xml (ActiveCompanionSource), because the next launch must tell a copy of a
            /// file, which that file replaces once it moves on, from a hand-loaded XML, which nothing may replace, and the
            /// text alone cannot say which it is.</param>
        public bool LoadNewXMLFromString(string strXml, bool fromPack)
        {
            AddDebugInfo(DEBUG_TYPE.info, "load new XML string");
            if (disposed || shuttingDown) return false;   // shuttingDown: see KillSheeps (F312)

            Xml stagedXml;
            Animations stagedAnimations;
            string error;
            // "Use this pet" -> the pet becomes the active/default type; callers persist activePetId first,
            // so key it by that real id (per-pet size/sound follow the pet).
            string useId = Program.MyData != null ? Program.MyData.GetActivePetId() : CompanionCatalog.BuiltInPetId;
            if (!TryStageRuntime(
                    strXml,
                    Program.MyData.GetEffectivePetScaleFactorD(useId),
                    out stagedXml,
                    out stagedAnimations,
                    out error))
            {
                AddDebugInfo(DEBUG_TYPE.warning, "New pet rejected: " + error);
                return false;
            }
            stagedAnimations.PetTypeId = useId;

            // The spawn timer's state, put back as it was if the swap fails before any pet is closed
            // (N-audit-1106-029). The catch used to re-arm "A" whatever had happened: with the old pets still on
            // screen, "A" built a fresh startup plan and spawned every pet of the saved mix again on top of them. "A"
            // is re-armed only once CloseAllPetsImmediate has run, when the desktop really is empty.
            object oldTimerTag = timer1.Tag;
            int oldTimerInterval = timer1.Interval;
            bool oldTimerEnabled = timer1.Enabled;
            bool petsClosed = false;
            timer1.Stop();
            Xml oldXml = xml;
            Animations oldAnimations = animations;
            string oldPersistedXml = Program.MyData.GetXml();
            string oldPersistedImages = Program.MyData.GetImages();
            string oldPersistedIcon = Program.MyData.GetIcon();
            string oldPersistedSource = Program.MyData.GetXmlSource();
            bool oldSlotIsCustom = activeSlotIsCustom;
            bool persisted = false;
            try
            {
                // Complete every fallible activation/commit step before closing the current pets.
                stagedAnimations.Activate();
                ApplyTrayIcon(stagedXml);
                string newSource = fromPack
                    ? ActiveCompanionSource.PackMarker(strXml)
                    : ActiveCompanionSource.CustomMarker(strXml);
                int stagedAttemptsBefore = Program.MyData.SaveAttempts;
                if (!Program.MyData.TrySetPetAssets(strXml, "", "", newSource))
                    throw new IOException(StagedPetSaveFailureText(Program.MyData, stagedAttemptsBefore));
                persisted = true;
                activeSlotIsCustom = !fromPack;

                CloseAllPetsImmediate();
                petsClosed = true;
                // "Use this pet" resets the desktop to a single active type: drop every extra type
                // (the disposed pets have released their types, and this clears any stragglers). Never
                // touches the staged or old active pair -- neither is in the registry.
                registry.DisposeAll();
                petEntries.Clear();
                xml = stagedXml;
                animations = stagedAnimations;
                // Reset the persisted mix to "just the active pet": all pets are closed here (iSheeps==0
                // -> empty mix), so the re-armed autostart below respawns GetAutoStartPets() copies of
                // the new active pet, and next launch restores the same.
                spawnPlan = null;
                spawnPlanIndex = 0;
                PersistMix();
                timer1.Tag = "A";
                timer1.Interval = 1000;
                timer1.Start();
            }
            catch (Exception ex)
            {
                AddDebugInfo(DEBUG_TYPE.error, "Could not activate the staged pet: " + ex.Message);
                if (persisted)
                    Program.MyData.TrySetPetAssets(
                        oldPersistedXml,
                        oldPersistedImages,
                        oldPersistedIcon,
                        oldPersistedSource);
                activeSlotIsCustom = oldSlotIsCustom;
                animations = oldAnimations;
                xml = oldXml;
                if (animations != null) animations.Activate();
                ApplyTrayIcon(xml);
                stagedAnimations.Dispose();
                stagedXml.Dispose();
                if (petsClosed)
                {
                    // Every pet is gone: the old mix comes back from a fresh plan, as at launch.
                    spawnPlan = null;
                    spawnPlanIndex = 0;
                    timer1.Tag = "A";
                    timer1.Interval = 1000;
                    timer1.Start();
                }
                else
                {
                    // Nothing was closed: a finished startup stays finished, one still spawning carries on.
                    timer1.Tag = oldTimerTag;
                    timer1.Interval = oldTimerInterval;
                    timer1.Enabled = oldTimerEnabled;
                }
                return false;
            }

            if (oldAnimations != null) oldAnimations.Dispose();
            if (oldXml != null) oldXml.Dispose();
            return true;
        }

        private void CloseAllPetsImmediate()
        {
            var ownedPets = new HashSet<FormCompanion>();
            for (int i = 0; i < sheeps.Length; i++)
            {
                FormCompanion pet = sheeps[i];
                sheeps[i] = null;
                if (pet != null) ownedPets.Add(pet);
            }
            iSheeps = 0;
            foreach (FormCompanion pet in retiringPets.Drain())
            {
                if (pet == null) continue;
                ownedPets.Add(pet);
            }
            foreach (FormCompanion pet in ownedPets)
            {
                if (pet.IsDisposed) continue;
                try { pet.Close(); } catch { }
                try { pet.Dispose(); } catch { }
            }
        }

        private void RetireAllPets()
        {
            while (iSheeps > 0)
            {
                FormCompanion pet = sheeps[0];
                DetachPet(pet);
                BeginFarewell(pet);
            }
        }

        private void BeginFarewell(FormCompanion pet)
        {
            retiringPets.Add(pet);
            pet.Kill();
        }

        /// <summary>
        /// The debug window only, with no file write. Used by the one caller that has already logged with a
        /// module id of its own -- CompanionHost.Log -- so a module's line is recorded once, tagged with the
        /// id, rather than twice with the second copy losing the tag and dodging the per-module filter.
        /// </summary>
        public static void AddDebugInfoWindowOnly(DEBUG_TYPE type, string text)
        {
            ShowInDebugWindow(type, text);
        }

            /// <summary>
            /// Record a line: to the diagnostic log unconditionally, and to the debug window when the application
            /// was started with the SHIFT key pressed (warnings and errors are reported on that window).
            /// </summary>
            /// <param name="type">See <see cref="StartUp.DEBUG_TYPE"/> for the possible values. </param>
            /// <param name="text">Text to record and to show in the dialog window.</param>
        public static void AddDebugInfo(DEBUG_TYPE type, string text)
        {
            // To the FILE first and UNCONDITIONALLY, then to the window. The window half returns early when
            // nobody held SHIFT at launch, which used to be the whole method -- so every one of these calls
            // was discarded on an ordinary run and a fault that needed explaining left no trace at all. The
            // window is the live view; the log is the record. Nothing may return between here and the write.
            DiagnosticLog.Write(DiagnosticLog.Infer(text), type.ToString(), null, text);
            Action<DEBUG_TYPE, string> sink = DebugLineSinkForSelfTest;
            if (sink != null) sink(type, text);
            ShowInDebugWindow(type, text);
        }

        /// <summary>A self-test's view of the lines this thread hands the log and the debug window, taken where every
        /// caller's line passes (N-settings-unreadable-refusal-01, codexg's round-3 delta review: what a real caller
        /// delivered, not a text the test rebuilt). Null outside a self-test.</summary>
        [ThreadStatic] internal static Action<DEBUG_TYPE, string> DebugLineSinkForSelfTest;

        private static void ShowInDebugWindow(DEBUG_TYPE type, string text)
        {
            FormDebug target;
            lock (debugLock) target = debug;
            if (target == null || target.IsDisposed || target.Disposing) return;
            try
            {
                MethodInvoker append = delegate
                {
                    if (!target.IsDisposed && !target.Disposing)
                        target.AddDebugInfo(type, text);
                };
                if (target.InvokeRequired)
                {
                    if (target.IsHandleCreated) target.BeginInvoke(append);
                }
                else
                {
                    append();
                }
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

            /// <summary>
            /// If the application is started with the SHIFT key pressed, some extra features are activated.
            /// </summary>
            /// <returns>true if the application is running with debug window.</returns>
        public static bool IsDebugActive()
        {
            lock (debugLock)
                return debug != null && !debug.IsDisposed && !debug.Disposing;
        }

        /// <summary>
        /// Show a speech bubble above every REAL pet (never a preview).
        /// Does nothing when speech bubbles are disabled in Options.
        ///
        /// The back-to-back repeat guard used to live here, as one global "last broadcast line". It moved into
        /// <see cref="FormCompanion.Say"/> so it is per pet and cannot be bypassed by IHost.Say(pet, text) -- see the
        /// comment there. This method now only decides WHO hears the line.
        /// </summary>
        public void SayAll(string text)
        {
            // Offer the utterance to the speech responders first: a voice module may speak it instead of
            // showing bubbles. Nothing registered => this returns immediately and behaviour is unchanged.
            if (Host != null && Host.RaiseSpeechRequest(null, text)) return;
            ShowBubbleOnAll(text, 0);
        }

        /// <summary>As <see cref="SayAll(string)"/>, with a per-message speech style the bubble renders.</summary>
        public void SayAll(string text, DesktopAICompanion.Modules.SpeechStyle style)
        {
            // The style travels with the offer (N-host-shell-01, the broadcast half of RA-275): a voice module
            // that claims the line and re-shows it through SpeechRequest.ShowBubble used to get the plain bubble.
            if (Host != null && Host.RaiseSpeechRequest(null, text, style)) return;
            ShowBubbleOnAll(text, 0, style);
        }

        /// <summary>
        /// Draw a bubble for a message addressed to nobody in particular, WITHOUT re-offering the speech chain
        /// (extracted so SayAll and the host-supplied ShowBubble fallback share one implementation and neither
        /// can recurse into the responders).
        ///
        /// ONE pet speaks it, not all of them. Every pet drawing the same line at the same instant read as a
        /// bug -- the ABI comment on SayAll said so in as many words -- because these messages are announcements
        /// to the USER (a reminder, a fortune, the tray's speech test), and a room of pets chanting in unison is
        /// not how one voice reaches a person. A message that genuinely belongs to a pet already goes through
        /// Say(pet, ...); this is the other case.
        /// </summary>
        internal void ShowBubbleOnAll(string text, int dwellSeconds, DesktopAICompanion.Modules.SpeechStyle style = null)
        {
            FormCompanion speaker = DefaultSpeaker();
            if (speaker != null) speaker.SayWithDwell(text, dwellSeconds, style);
        }

        /// <summary>
        /// The pet that speaks for the app: of the pets IN VIEW, the user's chosen type if one of that type is
        /// out, else the oldest; when no pet is in view, the same rule over every pet. Null only when no pet is
        /// out at all. The rule is <see cref="ChooseSpeaker"/>'s, pinned in --fullscreen-selftest.
        ///
        /// In view first (N-fullscreen-per-monitor-01): with several companions, the chosen one pinned to a
        /// game's monitor used to be handed every SayAll line (AgentFlow's prompts, Reminder's agenda) while
        /// another stood in view saying nothing, and the line then waited for the game to end. Preferring a
        /// visible companion over the chosen TYPE is deliberate: the user picked a voice, and a line nobody can
        /// see is not that voice speaking.
        ///
        /// Falling back rather than going silent is deliberate too: the choice names a pet TYPE, and a type can
        /// be removed from the mix long after it was chosen. A reminder the user asked for must not be swallowed
        /// because the pet they picked is not currently on screen.
        /// </summary>
        internal FormCompanion DefaultSpeaker()
        {
            string chosen = Program.MyData != null ? Program.MyData.GetDefaultSpeakingPet() : "";
            return ChooseSpeaker(PersistentPets(), IsInView, pet =>
                !string.IsNullOrEmpty(chosen) &&
                string.Equals(PetTypeIdOf(pet), chosen, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Play the user's chosen notification sound. False when it did not play, for any reason, and the
        /// module is never told which -- the contract on IHost.PlayNotificationSound.
        ///
        /// A two-line adapter on purpose. Every layer, the order they are checked in, and the never-throw
        /// live in <see cref="NotificationSound.Play"/>, which is the only form of them that can be
        /// asserted on a box with no audio device (--audio-selftest); a copy of that reasoning here would
        /// be a copy nothing tests. Owner is the MODULE id, matching PlayModuleSound, so the existing
        /// "notification sounds off cuts what is mid-play" path in the Preferences Save reaches this sound
        /// too, and so a module's own StopSound can cut the chime it just asked for.
        /// </summary>
        internal bool PlayNotificationSound(string moduleId)
        {
            // The fullscreen sound rule first (app 1.5.0): false is the contract's "nothing will be heard", which is what
            // lets a module fall back to its bubble, and the companion's own hold keeps that bubble for later.
            if (SoundHeldForFullscreen()) return false;
            // deferCustomRead: true. This arrives on a module's tick, which is the UI timer, and a
            // custom pick is an up-to-8-MiB read plus a decode into mixer format. The preview
            // below deliberately does NOT defer, because it reports which layer stopped the sound.
            return NotificationSound.Play(Program.MyData, audioOutput, moduleId ?? "", true)
                == NotificationOutcome.Played;
        }

        /// <summary>
        /// The Preferences "Test sound" button: the same sound through the same three layers a module's
        /// notification passes, reporting WHICH layer stopped it so the pane can say so rather than
        /// leaving the user to guess between a muted slider and a dead output.
        ///
        /// Owned by the engine rather than by a module id: nothing can cut a preview the user explicitly
        /// asked for, and there is no module in the story to attribute it to.
        /// </summary>
        internal NotificationOutcome PreviewNotificationSound()
        {
            return NotificationSound.Play(Program.MyData, audioOutput, AudioOutput.EngineOwner);
        }

        internal bool PlayModuleSound(string owner, byte[] audio, double volume)
        {
            // Global "notification sounds" master switch: off => PlaySound is a no-op and the module falls
            // back to a silent bubble.
            if (Program.MyData != null && !Program.MyData.GetNotificationSoundsEnabled()) return false;
            // The fullscreen sound rule (app 1.5.0), refused the same way: see SoundHeldForFullscreen.
            if (SoundHeldForFullscreen()) return false;
            AudioOutput a = audioOutput;
            return a != null && a.PlayOwned(owner, audio, volume);
        }

        internal bool StopModuleSound(string owner)
        {
            // A module's stop: never the engine's own sounds or a companion's clips (AudioOutput.StopModuleOwned).
            AudioOutput a = audioOutput;
            return a != null && a.StopModuleOwned(owner);
        }

        /// <summary>Cut every module's audio (not the pet's own SFX). Called when the user switches speech
        /// off: there is no settings-changed event on IHost, so a module cannot notice on its own and would
        /// otherwise keep talking for the rest of the current utterance.</summary>
        public bool StopAllModuleSound()
        {
            AudioOutput a = audioOutput;
            return a != null && a.StopAllExcept(AudioOutput.EngineOwner);
        }

        /// <summary>Real content = at least one letter or digit; "…"/punctuation-only cues are transient.</summary>
        internal static bool HasSpeechContent(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s) if (char.IsLetterOrDigit(c)) return true;
            return false;
        }



        /// <summary>
        /// (Re)arm the random-drop timer from the current settings. Idempotent: safe at launch and on
        /// every settings change. A stale timer is retired via the ReferenceEquals guard below.
        /// </summary>
        private void ApplyRandomDrop()
        {
            if (dropTimer != null)
            {
                dropTimer.Stop();
                if (dropTimerHandler != null) dropTimer.Tick -= dropTimerHandler;
                dropTimer.Dispose();
                dropTimer = null;
                dropTimerHandler = null;
            }
            if (disposed || Program.MyData == null || !Program.MyData.GetRandomDropEnabled()) return;

            var timer = new System.Windows.Forms.Timer();
            EventHandler handler = null;
            handler = delegate { DropTimer_Tick(timer); };
            timer.Tick += handler;
            dropTimer = timer;
            dropTimerHandler = handler;
            ScheduleDrop(timer);
        }

        /// <summary>
        /// Ask once, in the background, which installed pets the catalog has a newer copy of, and write the
        /// answer down so the Pets pane can show it the moment it opens.
        ///
        /// Not awaited, and not on the UI thread: hashing every installed catalog pet is real file I/O, and
        /// the pane used to pay that cost synchronously behind a button press.
        /// </summary>
        private void ArmPetUpdateCheck()
        {
            try
            {
                LocalData data = Program.MyData;
                if (data == null || !data.GetPetUpdateCheck()) return;
                if (!AppUpdateCheck.ShouldCheck(true, data.GetPetUpdateLastCheckUtc(),
                        DateTimeOffset.UtcNow, AppUpdateCheck.ContentInterval)) return;
                _ = RunPetUpdateCheckAsync();
            }
            catch { }
        }

        /// <summary>The weekly companion check's balloon for <paramref name="newer"/> installed companions with a newer
        /// version in the catalog: { title, text }, or null when there are none (N-bd-w6-docs-1-04). Pure, for
        /// --hardening-selftest.</summary>
        internal static string[] PetUpdateBalloon(int newer)
        {
            if (newer <= 0) return null;
            return new[]
            {
                "Companion update available",
                newer + (newer == 1 ? " companion has" : " companions have") +
                    " a newer version — click here to open Settings, Companions.",
            };
        }

        /// <summary>
        /// The weekly pet check's log line (marathon 2026-12-01, F-A44). A check that refused a companion entry is not
        /// complete, so it never opens "every installed pet is current": it says no newer version was found among the
        /// entries that could be read, then why it was not stamped. Pure, for --hardening-selftest.
        /// </summary>
        internal static string PetCheckLine(int stale, int refused)
        {
            string verdict = stale > 0
                ? "[pets] update check: " + stale + " pet(s) have a newer version"
                : refused == 0
                    ? "[pets] update check: every installed pet is current"
                    : "[pets] update check: no newer version among the companion entries that could be read";
            return verdict + (refused == 0 ? "" : "; not stamped, because " + refused +
                " companion entr" + (refused == 1 ? "y was" : "ies were") + " refused, so the next launch checks again");
        }

        /// <summary>
        /// Why the weekly module check is NOT stamped, or null when it is complete and may be (F-A38 rework). Incomplete
        /// means a module entry the catalog refused or a loaded module whose metadata getter threw: either may be the
        /// update the check is for, so the next tick checks again. Pure, for --hardening-selftest.
        /// </summary>
        internal static string ModuleCheckNotStampedLine(int refused, int unreadable)
        {
            if (refused == 0 && unreadable == 0) return null;
            var reasons = new System.Collections.Generic.List<string>();
            if (refused > 0) reasons.Add(refused + " module entr" + (refused == 1 ? "y was" : "ies were") + " refused");
            if (unreadable > 0) reasons.Add(unreadable + " loaded module" + (unreadable == 1 ? "" : "s") + " could not say what " +
                (unreadable == 1 ? "it is" : "they are"));
            return "[module] update check: not stamped, because " + string.Join(" and ", reasons.ToArray()) +
                "; the next tick checks again";
        }

        /// <summary>
        /// The weekly module check's line when it found nothing to announce, or null when the "too old" line already said
        /// what there is (F-A44). "everything is current" only for a complete check: with a refused module entry, which
        /// the "not stamped" line has already counted, the refused entry may be the very update the check is for. Since
        /// the F-A38 rework the caller passes refused entries and unreadable modules together.
        /// </summary>
        internal static string ModuleCheckQuietLine(int needsNewerApp, int refused)
        {
            if (needsNewerApp > 0) return null;
            if (refused > 0) return "[module] update check: no update among the module entries that could be read";
            return "[module] update check: everything is current";
        }

        private async System.Threading.Tasks.Task RunPetUpdateCheckAsync()
        {
            try
            {
                // The SHARED copy (F286): the app version check, this and the module scan all fire within
                // seconds of launch when due, and each downloaded catalog.json for itself.
                RemoteCatalog catalog = await RemoteCatalogClient
                    .FetchSharedAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
                if (disposed) return;
                // Hash off the UI thread. StaleInstalledIds reads and digests every installed catalog pet.
                List<string> stale = await System.Threading.Tasks.Task
                    .Run(delegate { return CompanionProvenance.StaleInstalledIds(catalog); }).ConfigureAwait(false);
                if (disposed) return;
                LocalData data = Program.MyData;
                if (data == null) return;
                // NOT STAMPED while a companion entry was refused (feature/catalog-insight). The parse now keeps
                // the rest of a catalog with a bad entry in it, where it used to throw into the catch below; a
                // stamp here would call the week's check complete with a companion it could not see, and that
                // pet's update would wait for next week after the catalog was fixed. Left alone, the next launch
                // checks again, as it does after a catalog that could not be read at all.
                int refusedPets = catalog.RefusedCount(CatalogRejection.Companion);
                if (refusedPets == 0) data.SetPetUpdateResult(DateTimeOffset.UtcNow);
                AddDebugInfo(DEBUG_TYPE.info, PetCheckLine(stale.Count, refusedPets));
                // THE USER IS TOLD (N-bd-w6-docs-1-04, owner decision). The switch says "tells you; never installs on its own",
                // and the answer reached only the diagnostics log, so this was an unprompted request whose result nobody saw.
                // One balloon per check that found newer versions, with the count, as the module check announces its offers;
                // nothing when every companion is current. On the UI thread: this continuation runs on a pool thread.
                string[] balloon = PetUpdateBalloon(stale.Count);
                if (balloon != null)
                    PostToUi(delegate
                    {
                        if (pi != null)
                            pi.ShowBalloon(balloon[0], balloon[1], delegate { DesktopAICompanion.Wpf.OptionsShell.Open("Companions"); });
                    });
            }
            catch (Exception ex)
            {
                // Offline or catalog unreachable: leave the stamp alone so the next launch retries.
                AddDebugInfo(DEBUG_TYPE.info, "[pets] update check deferred: " + CatalogText.ForLog(ex));
            }
        }

        /// <summary>
        /// Arm the module-update check. The first evaluation is deliberately late (two minutes) so nothing
        /// about launch waits on it, then it settles to a slow heartbeat purely so a pet left running for
        /// weeks still notices the week rolling over — the timer cadence is NOT how often it hits the
        /// network. Whether a fetch actually happens is decided by AppUpdateCheck.ShouldCheck against the
        /// weekly interval, and never at all if the user turned it off.
        /// </summary>
        private void ArmModuleUpdateCheck()
        {
            if (disposed || moduleUpdateTimer != null) return;
            var timer = new System.Windows.Forms.Timer { Interval = ModuleUpdateFirstPassMilliseconds };
            EventHandler handler = null;
            handler = delegate
            {
                // After the first pass, drop to the slow cadence (the first interval only defers launch impact).
                if (timer.Interval != ModuleUpdateCadenceMilliseconds)
                    timer.Interval = ModuleUpdateCadenceMilliseconds;
                EvaluateModuleUpdateCheck();
            };
            timer.Tick += handler;
            moduleUpdateTimer = timer;
            moduleUpdateTimerHandler = handler;
            timer.Start();
        }

        /// <summary>
        /// Look for module updates on the shared weekly cadence and ANNOUNCE the ones this host can run, in a
        /// balloon whose click opens Settings, Modules. It never downloads or applies anything: consent stays
        /// with the user, who sees the module's permissions before an install and clicks Update themselves.
        /// (The settings getter is still named GetMonthlyModuleUpdateCheck after the retired monthly cadence;
        /// its persisted key keeps the name.)
        ///
        /// What it writes down is WHEN it checked (LocalData.SetModuleUpdateResult), which is what keeps it on
        /// the weekly schedule, and nothing about what it found (N-modules-update-all-04). This summary used to
        /// say the findings were persisted so the pane could show an update the instant it opened; the offers
        /// key that did so had no reader and went on 2026-09-17 (LocalData records why), and the Modules pane
        /// fetches the catalog itself when it opens (RefreshCatalogOnOpen). Showing the last answer with no
        /// network is a feature filed in docs/IDEAS.md, not something this check does.
        ///
        /// The stamp is written only after a check actually HAPPENS. The previous version seeded it on a
        /// fresh install without checking, so a new install could not learn about a module update until the
        /// next calendar month -- the same "stamp on a negative answer and go blind" bug documented in
        /// AppUpdateCheck, at thirty times the interval.
        /// </summary>
        private async void EvaluateModuleUpdateCheck()
        {
            if (disposed || moduleUpdateCheckRunning) return;
            LocalData data = Program.MyData;
            if (data == null || !data.GetMonthlyModuleUpdateCheck()) return;
            if (!AppUpdateCheck.ShouldCheck(true, data.GetModuleUpdateLastCheckUtc(),
                    DateTimeOffset.UtcNow, AppUpdateCheck.ContentInterval)) return;

            System.Collections.Generic.IReadOnlyList<DesktopAICompanion.Modules.IModule> modules = LoadedModules;
            if (modules == null || modules.Count == 0)
            {
                // Nothing installed to compare. Stamp anyway: the answer "no updates" is correct and
                // re-asking every tick would be pointless traffic.
                data.SetModuleUpdateResult(DateTimeOffset.UtcNow);
                return;
            }

            moduleUpdateCheckRunning = true;
            try
            {
                // RemoteCatalogClient bounds its own deadline, so this cannot hang the timer indefinitely.
                // The shared copy, for the same reason as the pet check above (F286).
                RemoteCatalog catalog = await RemoteCatalogClient.FetchSharedAsync(System.Threading.CancellationToken.None)
                    .ConfigureAwait(true);
                if (disposed) return;
                // Only what this host can run is announced (N-modules-update-all-01): the pane shows the rest as
                // "needs a newer app", and a balloon pointing at that row would ask for a click with nothing to press.
                var needsNewerApp = new System.Collections.Generic.List<string>();
                int unreadableModules;
                // Nor what is already staged (N-audit-1201-F-C08): its row says it applies at the next restart and offers no
                // button, so a balloon about it led to nothing to press. Asked by the FOLDER the module loaded from, as the
                // pane marks and asks IsStaged.
                var offers = DesktopAICompanion.Plugins.ModuleUpdateScan.FindUpdates(
                    catalog, modules, Application.ProductVersion, needsNewerApp, out unreadableModules,
                    DesktopAICompanion.Plugins.PendingModuleUpdates.IsStaged, DesktopAICompanion.Wpf.ModulesPaneControl.LoadedFolderOf);
                if (needsNewerApp.Count > 0)
                    AddDebugInfo(DEBUG_TYPE.info, "[module] update check: not announced, this app is too old for " +
                        string.Join("; ", needsNewerApp.ToArray()));
                // NOT STAMPED while a module entry was refused, for the reason the pet check gives: the refused
                // entry may be exactly the update this check exists to announce (it was, on 2026-10-06: agentflow
                // 1.5.0, BUG-014). The offers it did find are still announced; the next tick checks again.
                // A module whose metadata getter threw makes the scan incomplete in the same way (F-A38 rework): its update
                // may be the one this check exists to announce, so the week is not stamped and the next tick asks again.
                int refusedModules = catalog.RefusedCount(CatalogRejection.Module);
                string notStamped = ModuleCheckNotStampedLine(refusedModules, unreadableModules);
                if (notStamped == null) data.SetModuleUpdateResult(DateTimeOffset.UtcNow);
                else AddDebugInfo(DEBUG_TYPE.info, notStamped);
                if (offers.Count == 0)
                {
                    string quiet = ModuleCheckQuietLine(needsNewerApp.Count, refusedModules + unreadableModules);
                    if (quiet != null) AddDebugInfo(DEBUG_TYPE.info, quiet);
                    return;
                }
                string summary = DesktopAICompanion.Plugins.ModuleUpdateScan.Describe(offers);
                AddDebugInfo(DEBUG_TYPE.info, "[module] update check: " + summary + " available");
                if (pi != null)
                    pi.ShowBalloon(
                        "Module update available",
                        summary + " — click here to open Settings, Modules.",
                        delegate { DesktopAICompanion.Wpf.OptionsShell.Open("Modules"); });
            }
            catch (Exception ex)
            {
                // Offline, DNS down, catalog unreachable or refused: leave the stamp alone and retry on a later tick.
                AddDebugInfo(DEBUG_TYPE.info, "[module] update check deferred: " + CatalogText.ForLog(ex));
            }
            finally { moduleUpdateCheckRunning = false; }
        }

        /// <summary>Arm the drop timer for a fresh random interval of center ± jitter minutes.</summary>
        private void ScheduleDrop(System.Windows.Forms.Timer timer)
        {
            if (timer == null || disposed || Program.MyData == null ||
                !ReferenceEquals(dropTimer, timer))
                return;
            int center = Math.Min(9999, Math.Max(1, Program.MyData.GetRandomDropMinutes()));
            int jitter = Math.Min(center - 1, Math.Max(0, Program.MyData.GetRandomDropJitterMinutes()));
            int minutes = aiRand.Next(center - jitter, center + jitter + 1);
            timer.Interval = Math.Max(60000, minutes * 60000);   // at least one minute
            timer.Start();
        }

        /// <summary>
        /// Random-drop tick: when a pet is present, speech is on, and no pet is busy, speak an AI
        /// insight if the brain is enabled, otherwise a fortune. Then reschedule a fresh interval.
        /// </summary>
        private void DropTimer_Tick(System.Windows.Forms.Timer timer)
        {
            if (!ReferenceEquals(dropTimer, timer)) return;
            timer.Stop();
            try
            {
                if (iSheeps > 0 && Program.MyData.GetSpeechEnabled() && !AnyPetBusy())
                {
                    // Always raise the arbitrated drop tick: the AI-brain module's drop responder takes it as
                    // an AI insight when its brain is enabled, otherwise the Fortunes module speaks. The base
                    // no longer drives the AI brain itself (S4b) — that moved to the AiBrain module.
                    // The drop now belongs to ONE pet, chosen round-robin, so it honours that pet's speech
                    // source instead of every pet reciting the same line at once.
                    FormCompanion subject = PickDropSubject();
                    if (subject != null && Host != null) Host.RaiseDropTick(subject);
                }
            }
            catch { /* a single missed drop must never crash the pet */ }
            ScheduleDrop(timer);
        }


        /// <summary>
        /// The pet was right-clicked ("poked"), and the caller says WHICH pet. Timing-based escalation: a
        /// pause resets it; rapid pokes climb from a rich reaction -> being ignored -> verbal sass -> a
        /// bathtub escape. Poke 1 of a session offers the arbitrated poke-responder chain (an AI quip / a
        /// fortune / nothing, per the user's "Trigger Speech" preference), rate-limited by its own cooldown.
        ///
        /// There used to be a no-arg overload that forwarded null. Only FormCompanion can say which pet was
        /// clicked, it always does, and nothing else ever called the overload -- so the host's fallback of
        /// recovering "a" pet with <see cref="FirstPersistentPet"/> (which reported a poke on pet #5 as a
        /// poke on pet #1) had no remaining way in, and went with it.
        /// </summary>
        /// <param name="poked">The pet the user clicked, or null when the caller cannot say.</param>
        public void OnPetPoked(FormCompanion poked)
        {
            if (iSheeps == 0 || !Program.MyData.GetSpeechEnabled()) return;

            // Attribute the poke to the pet the user actually clicked, falling back to the first persistent pet
            // only when the caller could not say. Never a preview: modules react to CompanionPoked with user-visible
            // behavior, and an authoring preview is not one of the user's pets. With only previews on screen
            // no module hears the poke at all, which is the correct reading of "no pet was poked".
            FormCompanion subject = (poked != null && !IsTransientPet(poked)) ? poked : FirstPersistentPet();
            if (subject == null) return;

            DateTime now = DateTime.UtcNow;
            PokeState state = pokeStates.GetValue(subject, _ => new PokeState());
            if ((now - state.LastPokeUtc).TotalSeconds > PokeResetSeconds) state.Count = 0;
            state.LastPokeUtc = now;
            state.Count++;
            if (Host != null) Host.RaiseCompanionPoked(subject, state.Count);

            if (state.Count >= PokeEscapeAt)        // 12: the finale
            {
                state.Count = 0;                    // reset after escaping
                // Deliberately global: every pet fleeing to the bath at once IS the joke, unlike the sass and
                // the turn-away below, which are answers to "you poked ME". Kept as a decision, not an
                // oversight. The consolation fortune belongs to the poked pet, though.
                if (!EscapeAllToBath() && Host != null) Host.RaiseDropTick(subject);
                return;
            }
            if (state.Count >= PokeSassFrom)        // 5-11: verbal sass
            {
                string s = PokeReactions.RandomSass();
                // Offered to the speech responders first, exactly as SayAll does. Until 2026-09-17
                // this called FormCompanion.Say directly, which draws a bubble and raises nothing --
                // so a voice module would have spoken fortunes, reminders and AI answers and then
                // gone SILENT on the sass, while a bubble appeared anyway. RegisterSpeechResponder's
                // own ABI comment promises it is "offered every utterance BEFORE any bubble is
                // drawn", and this was the one user-facing line in the base that broke that promise.
                // Nothing registered => RaiseSpeechRequest returns false immediately and behaviour is
                // unchanged, which is why no existing module notices.
                if (!string.IsNullOrWhiteSpace(s))
                {
                    if (Host == null || !Host.RaiseSpeechRequest(subject, s)) subject.Say(s);
                }
                return;
            }
            if (state.Count >= PokeIgnoreFrom)      // 3-4: ignore — turn away, no bubble
            {
                PlayFirstAnimationOn(subject, "rotate1a", "look_down", "sleep1a");
                return;
            }
            if (state.Count == 1) TryPokeReaction(subject, state, now);
            // 2: nothing — one rich reaction per session, then straight into the escalation ladder.
        }

        /// <summary>
        /// Offer poke 1 to the arbitrated poke-responder chain on behalf of the pet that was clicked, honoring
        /// that pet's own cooldown. The cooldown only advances when something actually spoke, so a silent
        /// attempt (no modules installed, or all declined) doesn't burn the window and leave the next poke
        /// mysteriously mute.
        ///
        /// The "Trigger Speech" choice is no longer read here: CompanionHost resolves it from the subject, so the
        /// poke and drop chains cannot disagree about what this pet's speech source is. Reading it here also
        /// hard-coded the "" key, which is the ALL-PETS entry, so a per-pet choice could never have applied.
        /// </summary>
        private void TryPokeReaction(FormCompanion subject, PokeState state, DateTime now)
        {
            if (Host == null || subject == null || state == null) return;
            if ((now - state.LastReactionUtc).TotalSeconds < PokeReactionCooldownSeconds) return;
            if (Host.RaisePokeReaction(subject)) state.LastReactionUtc = now;
        }

        /// <summary>Flee via the bathtub spawn on every pet. True if at least one could.</summary>
        private bool EscapeAllToBath()
        {
            bool any = false;
            for (int i = 0; i < iSheeps; i++)
                if (sheeps[i] != null && sheeps[i].EscapeToBath()) any = true;
            return any;
        }

        /// <summary>Play the first of the named animations that this pet actually defines. Used for the
        /// turn-away tier of the poke ladder, which belongs to the pet that was poked -- it used to turn EVERY
        /// pet away from a click on one of them.</summary>
        private static void PlayFirstAnimationOn(FormCompanion pet, params string[] names)
        {
            if (pet == null) return;
            foreach (string n in names)
                if (pet.TryPlayAnimation(n)) break;
        }

        /// <summary>
        /// Land greeting: wait for the spawned pet to stop falling, then speak a fortune. The pet is
        /// descending only while its Y grows, so once Y stops increasing for a couple of polls it has
        /// landed (or is walking/climbing). Fires after ~0.5s of no descent, with a ~10s safety cap.
        /// </summary>
        private void LandTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                landTicks++;
                // A real pet, never a preview: the land fortune is a greeting for the user's pet arriving,
                // not for an authoring preview being tried out.
                FormCompanion pet = FirstPersistentPet();
                if (pet == null)
                {
                    if (landTicks > 40 && landTimer != null) landTimer.Stop();   // no pet after ~10s: give up
                    return;
                }

                int y = pet.Top;
                if (landPrevY != int.MinValue && y <= landPrevY) landStable++; else landStable = 0;
                landPrevY = y;

                if ((landStable >= 2 && landTicks >= 3) || landTicks >= 40)
                {
                    if (landTimer != null) landTimer.Stop();
                    if (Host != null) Host.RaiseCompanionLanded(pet);   // the Fortunes module speaks the land fortune
                }
            }
            // Never let a fortune/speech throw escape a WinForms timer tick as an unhandled UI exception.
            catch { try { if (landTimer != null) landTimer.Stop(); } catch { } }
        }

        /// <summary>
        /// Play a prioritized set of candidate animations on every live pet: for each pet, the first
        /// candidate its XML actually defines is played (<see cref="FormCompanion.TryPlayAnimation"/>). The
        /// caller owns any emotion->candidate-names mapping. This backs the plugin host's
        /// <c>PlayAnimationAll</c> service, so a module (the AI brain) can emote every pet without
        /// owning the live-pet list — the same reason <see cref="SayAll"/> is a host service. Must run
        /// on the UI thread. Never throws — the pet physics engine must never be disturbed.
        /// </summary>
        internal void PlayAnimationOnAll(System.Collections.Generic.IReadOnlyList<string> candidates)
        {
            if (candidates == null || candidates.Count == 0) return;
            try
            {
                // PersistentPets, not sheeps[]: an authoring preview must not emote on a module's behalf, for
                // the same reason it must not speak. This walked the raw array before and did exactly that.
                foreach (FormCompanion pet in PersistentPets())
                {
                    foreach (string name in candidates)
                        if (pet.TryPlayAnimation(name)) break;   // first defined candidate wins
                }
            }
            catch { }
        }

        /// <summary>
        /// Launch-time setup for the drop + land-greeting timers: arm the shared random-drop timer
        /// (the Fortunes module speaks the drop; cadence lives in settings.json) and start the
        /// land-greeting poll. Any failure here is non-fatal — the pet still runs.
        /// </summary>
        private void InitDropTriggers()
        {
            try
            {
                // Fortunes moved to the Fortunes module (S3d); the base only arms the shared random-drop
                // timer here (the module's fortune drop responder speaks it). Cadence lives in settings.json.
                ApplyRandomDrop();

                // Land greeting: poll the pet's fall and speak a fortune only once it has settled,
                // so the first bubble never appears mid-air.
                landTimer = new System.Windows.Forms.Timer();
                landTimer.Interval = 250;
                landTimer.Tick += LandTimer_Tick;
                landTimer.Start();
            }
            catch (Exception ex)
            {
                AddDebugInfo(DEBUG_TYPE.warning, "drop triggers init failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Re-apply live settings while the pet is running — called by the options shell when it
        /// closes. Resyncs the random-drop timer from settings.json. UI thread; never throws.
        /// </summary>
        public void ReloadAiSettings()
        {
            try
            {
                ApplyRandomDrop();   // fortunes moved to the module (S3d); resync the drop timer (settings.json owns the cadence)
            }
            catch (Exception ex)
            {
                AddDebugInfo(DEBUG_TYPE.warning, "settings reload failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Keeps ownership local until a newly constructed form is fully initialized. If showing or
        /// starting the form fails, no array slot owns it, so close and dispose it before rethrowing.
        /// </summary>
        internal static FormCompanion CreateAndInitializeOwnedPet(
            Func<FormCompanion> create,
            Action<FormCompanion> initialize)
        {
            if (create == null) throw new ArgumentNullException("create");
            if (initialize == null) throw new ArgumentNullException("initialize");

            FormCompanion pet = null;
            try
            {
                pet = create();
                if (pet == null)
                    throw new InvalidOperationException(
                        "The pet form factory returned no form.");
                initialize(pet);
                return pet;
            }
            catch
            {
                if (pet != null)
                {
                    try { pet.Close(); } catch { }
                    try { pet.Dispose(); } catch { }
                }
                throw;
            }
        }


        /// <summary>True if any pet is currently being handled by the user (drop gate).</summary>
        private bool AnyPetBusy()
        {
            for (int i = 0; i < iSheeps; i++)
                if (sheeps[i] != null && sheeps[i].IsBusy) return true;
            return false;
        }

    }
}
