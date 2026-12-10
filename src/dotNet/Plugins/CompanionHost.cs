using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Text.Json;
using DesktopAICompanion.Ai;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    /// <summary>
    /// The live <see cref="IHost"/> that loaded modules bind to. Bridges the plugin ABI to the running
    /// app: StartUp raises the lifecycle events (Raise* below); services delegate to StartUp / FormCompanion /
    /// Program.MyData; contributions are collected here (the tray/options renderer consumes them in the
    /// WPF-shell phase). Everything runs on the UI thread; a throwing module never breaks the host.
    /// </summary>
    internal sealed partial class CompanionHost : IHost, ICompanionStandDown, ITrayQuestions, ICatalogListing, IHostCredentials, IPaneCatalogActions
    {
        private readonly StartUp _startUp;
        private readonly ConditionalWeakTable<FormCompanion, CompanionHandle> _handles = new ConditionalWeakTable<FormCompanion, CompanionHandle>();
        private int _nextPetId;
        // Both arbitrated chains, each holding BOTH registration styles in ONE list. A legacy
        // Func<bool> registration is wrapped as `pet => f()` at registration time, so priority ordering stays
        // global: a module that has migrated to the pet-aware overload and one that has not still compete
        // fairly. Keeping two parallel lists would have made "which fires first" depend on which style was
        // used, which is the kind of ordering bug nobody finds by reading.
        private readonly List<Responder> _dropResponders = new List<Responder>();
        // Poke-1 responders, each also tagged with its module id so the "Trigger Speech" preference can force
        // one specific source (or pick randomly among all of them).
        private readonly List<Responder> _pokeResponders = new List<Responder>();
        private sealed class Responder
        {
            public string ModuleId;
            public int Priority;
            // Monotonic registration order, so equal priorities keep the order they registered in. This used
            // to be recovered with IndexOf against the very list being replaced -- correct only because the
            // sort ran over a copy, O(n^2), and one refactor away from a silent ordering change in the
            // "Default & Random" pick. A counter states the intent directly.
            public int Seq;
            public Func<ICompanion, bool> OnFire;
        }
        private int _nextResponderSeq;

        // Speech responders: offered every utterance before a bubble is drawn, highest priority first.
        private readonly List<SpeechResponder> _speechResponders = new List<SpeechResponder>();
        private sealed class SpeechResponder
        {
            public string ModuleId;
            public int Priority;
            public int Seq;
            public Func<SpeechRequest, bool> OnSpeech;
        }
        // Reentrancy latch. A responder that claims a line and then says something itself -- which the
        // reminders feature does, drawing its own bubble -- would otherwise be offered its own line forever.
        private bool _raisingSpeech;
        // Bumped per utterance, so a ShowBubble callback held past its moment can tell it has been superseded
        // and quietly decline rather than drawing a stale bubble.
        private int _speechGeneration;

        /// <summary>Highest priority first, then registration order. List.Sort is not stable, so the
        /// tie-break is explicit rather than assumed.</summary>
        private static void SortResponders(List<Responder> responders)
        {
            responders.Sort((x, y) =>
            {
                int byPriority = y.Priority.CompareTo(x.Priority);
                return byPriority != 0 ? byPriority : x.Seq.CompareTo(y.Seq);
            });
        }

        /// <summary>
        /// The id to file a responder under: what the caller declared, or failing that, the module whose
        /// Init we are currently inside.
        ///
        /// THE FALLBACK IS LOAD-BEARING, not tidiness. Neither drop-responder overload takes a module id
        /// (and the ABI cannot grow one without a breaking change), so both registered as "". RaiseDropTick
        /// routes the chain through the user's "Trigger Speech" choice, and RaiseChain's filter removes
        /// every candidate whose id is not that choice -- which, against a chain where every id was "",
        /// removed ALL of them. Picking anything but "Default" therefore silenced every random-drop remark
        /// in the app, permanently and with no error, while pokes went on working because the poke pair
        /// does carry Info.Id. That asymmetry is what made it look like a half-broken feature rather than
        /// a routing bug.
        ///
        /// ModuleHost wraps module.Init in BeginModuleInit/EndModuleInit for exactly this kind of
        /// attribution and OptionsPane ownership already uses it. A responder registered OUTSIDE Init
        /// still files as "", which is the old behaviour and is correct: the host genuinely does not know
        /// who is calling then.
        /// </summary>
        private string ResponderModuleId(string declared)
        {
            string given = (declared ?? "").Trim();
            if (given.Length > 0) return given;
            return (_initialisingModuleId ?? "").Trim();
        }

        private IDisposable AddResponder(List<Responder> list, string moduleId, int priority, Func<ICompanion, bool> onFire)
        {
            if (onFire == null) return new Noop();
            var entry = new Responder
            {
                ModuleId = ResponderModuleId(moduleId),
                Priority = priority,
                Seq = _nextResponderSeq++,
                OnFire = onFire,
            };
            list.Add(entry);
            SortResponders(list);
            var remover = new Remover(() => list.Remove(entry));
            if (_initLedger != null) _initLedger.Registrations.Add(remover);   // undone if this Init throws (F344)
            return remover;
        }

        /// <summary>Offer one arbitrated chain to its responders, highest priority first, until one handles
        /// it. <paramref name="only"/> restricts the offer to a single module id (the user's explicit
        /// "Trigger Speech" choice); <paramref name="shuffle"/> is the "Default &amp; Random" pick.</summary>
        private bool RaiseChain(List<Responder> chain, FormCompanion subject, string only, bool shuffle)
        {
            var candidates = new List<Responder>(chain);
            string preferred = (only ?? "").Trim();
            if (preferred.Length > 0)
                candidates.RemoveAll(r => !string.Equals(r.ModuleId, preferred, StringComparison.OrdinalIgnoreCase));
            else if (shuffle)
                for (int i = candidates.Count - 1; i > 0; i--)
                {
                    int j = _random.Next(i + 1);
                    Responder swap = candidates[i];
                    candidates[i] = candidates[j];
                    candidates[j] = swap;
                }

            ICompanion handle = subject != null ? HandleFor(subject) : null;
            foreach (Responder r in candidates)
            {
                bool handled = false;
                Func<ICompanion, bool> fn = r.OnFire;
                // Treated as DECLINED, and RECORDED (F328). This was a bare Safe(), so a responder that threw
                // was indistinguishable from one that passed: the chain fell through to the next module
                // exactly as it should, and nothing anywhere said why the pet did not speak. RaiseEach had
                // already learned this lesson for the events; the three chains that decide whether the pet
                // speaks at all had not, although each entry carries the module id the event path lacks.
                try { handled = fn(handle); }
                catch (Exception ex)
                {
                    Log(r.ModuleId, "responder threw and was treated as declined: " + ex.GetType().Name + ": " + ex.Message);
                }
                if (handled) return true;
            }
            return false;
        }

        public readonly List<TrayItem> TrayItems = new List<TrayItem>();
        public readonly List<OptionsPane> OptionsPanes = new List<OptionsPane>();

        /// <summary>The UI thread's SynchronizationContext and id, captured at construction: StartUp builds
        /// this on the UI thread. A target-less bubble re-shown from a worker is posted through it (F333).</summary>
        private readonly SynchronizationContext _ui = SynchronizationContext.Current;
        private readonly int _uiThreadId = Thread.CurrentThread.ManagedThreadId;

        public CompanionHost(StartUp startUp) { _startUp = startUp; }

        // The pane fixture loads real modules. Record their hotkeys without opening a desktop listener.
        internal Func<string, string, Action> RecordHotkeyForSelfTest { get; private set; }
        internal static CompanionHost ForPaneAttribution(Func<string, string, Action> recordHotkey)
        {
            if (recordHotkey == null) throw new ArgumentNullException(nameof(recordHotkey));
            return new CompanionHost(null) { RecordHotkeyForSelfTest = recordHotkey };
        }

        public string HostVersion { get { return Application.ProductVersion; } }
        public bool SpeechEnabled { get { return Program.MyData != null && Program.MyData.GetSpeechEnabled(); } }
        public double Volume { get { return Program.MyData != null ? Program.MyData.GetVolume() : 0.0; } }

        // Preferred user display name, published by a module (the AI brain) and read by others (the fortunes
        // welcome). In-memory + host-owned; "" = none set (consumers fall back to their own default).
        private volatile string _ownerName = "";
        public string OwnerName { get { return _ownerName ?? ""; } }
        public void SetOwnerName(string name)
        {
            string trimmed = (name ?? "").Trim();
            if (trimmed.Length > 64) trimmed = trimmed.Substring(0, 64);   // a display name, not an essay
            _ownerName = trimmed;
        }

        // ---- lifecycle events (raised by StartUp at the existing hook points) ----
        //
        // EXPLICIT ACCESSORS over private backing fields, same ABI (F344). A subscription made inside a
        // module's Init is recorded on the Init ledger, so a module whose Init throws AFTER subscribing is
        // unsubscribed again by RollBackModuleInit instead of staying wired into a host that reports it
        // failed. Raise sites read the backing fields; the remove accessors are the plain ones.
        private Action<ICompanion> _companionSpawned;
        private Action<PokeInfo> _companionPoked;
        private Action<ICompanion> _companionLanded;
        private Action _hostShutdown;
        public event Action<ICompanion> CompanionSpawned
        {
            add { _companionSpawned += value; Ledger(delegate { _companionSpawned -= value; }); }
            remove { _companionSpawned -= value; }
        }
        public event Action<PokeInfo> CompanionPoked
        {
            add { _companionPoked += value; Ledger(delegate { _companionPoked -= value; }); }
            remove { _companionPoked -= value; }
        }
        public event Action<ICompanion> CompanionLanded
        {
            add { _companionLanded += value; Ledger(delegate { _companionLanded -= value; }); }
            remove { _companionLanded -= value; }
        }
        public event Action HostShutdown
        {
            add { _hostShutdown += value; Ledger(delegate { _hostShutdown -= value; }); }
            remove { _hostShutdown -= value; }
        }

        internal ICompanion HandleFor(FormCompanion pet)
        {
            if (pet == null) return null;
            return _handles.GetValue(pet, p => new CompanionHandle(p, ++_nextPetId));
        }
        /// <summary>
        /// Invoke every subscriber, and let one that throws cost only itself.
        ///
        /// PER HANDLER, NOT PER EVENT. These four used to wrap the whole multicast invocation in a single
        /// Safe(...), which is a bare catch: the first subscriber that threw aborted the rest of the
        /// invocation list, and the exception was swallowed with no log line. Four shipped modules
        /// subscribe to CompanionSpawned in load order, and Fortunes.OnPetSpawned calls host.SayAll with
        /// no internal guard, so anything thrown out of a bubble draw permanently cost Reminder its spawn
        /// handler -- invisibly, and looking for all the world like a Reminder bug. The class doc above
        /// promises a throwing module never breaks the host; that was true of the host and false of the
        /// other modules.
        ///
        /// The failure is LOGGED now rather than swallowed. A handler that throws on every spawn would
        /// otherwise write nothing anywhere, which is the shape this repo keeps finding: a fault that
        /// leaves a working run and a broken run looking identical.
        /// </summary>
        private void RaiseEach<T>(Delegate root, string eventName, Action<T> call) where T : class
        {
            if (root == null) return;
            foreach (Delegate d in root.GetInvocationList())
            {
                T typed = d as T;
                if (typed == null) continue;
                try { call(typed); }
                catch (Exception ex)
                {
                    try
                    {
                        string owner = d.Target != null ? d.Target.GetType().Name : "?";
                        Log(null, "a " + eventName + " handler in " + owner + " threw and was skipped: "
                                  + ex.GetType().Name + ": " + ex.Message);
                    }
                    catch { }
                }
            }
        }

        internal void RaiseCompanionSpawned(FormCompanion pet)
        {
            RaiseEach<Action<ICompanion>>(_companionSpawned, "CompanionSpawned", h => h(HandleFor(pet)));
        }
        internal void RaiseCompanionPoked(FormCompanion pet, int count)
        {
            var info = new PokeInfo { Pet = HandleFor(pet), PokeCount = count };
            RaiseEach<Action<PokeInfo>>(_companionPoked, "CompanionPoked", h => h(info));
        }
        internal void RaiseCompanionLanded(FormCompanion pet)
        {
            RaiseEach<Action<ICompanion>>(_companionLanded, "CompanionLanded", h => h(HandleFor(pet)));
        }
        internal void RaiseShutdown()
        {
            RetireCatalogActions();
            RaiseEach<Action>(_hostShutdown, "HostShutdown", h => h());
        }

        /// <summary>Every subscriber across the seven ledgered module-facing events, for the self-test that proves a
        /// rolled-back Init left none behind (F344), and its witness that a healthy Init left some. CredentialChanged
        /// (host 1.8.0) is the seventh: left out, a leaked handler on it passed the rollback check (the 2026-10-29
        /// audit, A-host-04).</summary>
        internal int LifecycleSubscriberCount
        {
            get
            {
                int n = 0;
                foreach (Delegate d in new Delegate[] { _companionSpawned, _companionPoked, _companionLanded, _hostShutdown, _fullscreenChanged, _contextChanged, _credentialChanged })
                    if (d != null) n += d.GetInvocationList().Length;
                return n;
            }
        }

        /// <summary>
        /// Offer a drop tick to responders by priority (highest first) until one handles it. The drop belongs
        /// to <paramref name="subject"/> -- the host picks it, because an unprompted remark has no clicked pet
        /// to inherit -- and honours that pet's "Trigger Speech" choice, exactly as a poke does. Routing used
        /// to apply to pokes only, so a per-pet choice was silently ignored by half the things that speak.
        /// </summary>
        internal bool RaiseDropTick(FormCompanion subject)
        {
            return RaiseChain(_dropResponders, subject, PreferredModuleFor(subject), shuffle: false);
        }

        /// <summary>
        /// Whether anything is listening for the random drop. Nothing in the base speaks on a drop tick --
        /// it exists purely to give a module the cue -- so with no responder registered the timer fires into
        /// nothing and every setting that governs it is dead UI.
        ///
        /// Deliberately a CAPABILITY question rather than "is fortunes or aibrain installed". Those two are
        /// the responders today, but the whole point of the responder chain is that the host does not know
        /// which module answers, and a hardcoded id list would silently hide the settings from a third
        /// module that registers one.
        /// </summary>
        /// Unlocked, matching how the responder lists are read everywhere else in this class: registration
        /// happens on the UI thread during module init, and so does the settings pane that asks this.
        internal bool HasDropResponder
        {
            get { return _dropResponders.Count > 0; }
        }

        /// <summary>The speech source the user chose for this pet, falling back to the all-pets choice, or ""
        /// for "default and random". Resolved host-side so the poke and drop chains cannot disagree.</summary>
        private string PreferredModuleFor(FormCompanion pet)
        {
            try
            {
                if (Program.MyData == null) return "";
                return Program.MyData.GetTriggerSpeechModule(SpeechRoutingKey(pet));
            }
            catch { return ""; }
        }

        /// <summary>
        /// The key a pet's speech preference is stored under. This is NOT the pet-mix id: the mix writes the
        /// active/default pet as "", while "" in triggerSpeech already means the ALL-PETS entry. Keying a real
        /// pet as "" would silently rewrite the global preference and still look right, because the lookup
        /// falls back to global. So the active pet resolves to its real type id, which is also what
        /// ICompanion.TypeId and the per-pet size/sound settings already use. With no pet in hand, or a pet
        /// whose PetTypeId is empty, the key is the type RUNNING as the default, StartUp.DefaultTypeId, not the
        /// persisted active id (RA-227): on F305's fallback branch the two differ (the persisted id still names
        /// the rejected pet so a later host can bring it back), and a key built from it named a pet no tray
        /// entry reads. The tray's SpeechRoutingKey(string) resolves its "" entry the same way, so the two
        /// cannot disagree about what a pet's key is.
        /// </summary>
        internal static string SpeechRoutingKey(FormCompanion pet)
        {
            string typeId = pet != null ? (pet.PetTypeId ?? "") : "";
            if (typeId.Length > 0) return typeId;
            try { return Program.Mainthread != null ? (Program.Mainthread.DefaultTypeId ?? "") : ""; }
            catch { return ""; }
        }
        private static void Safe(Action a) { try { a(); } catch { /* a bad module must not break the host */ } }

        // ---- services ----
        // Guarded on IsDisposed and wrapped in Safe, unlike before. A module holds an ICompanion for as long as it
        // likes -- both Fortunes and the AI brain keep a _lastPet field, and there is no CompanionRemoved event to
        // tell them it went away -- so a pet the user removed mid-answer is a normal case, not an exotic one.
        // Unguarded, FormCompanion.Say would build a fresh FormSpeech on a disposed form and throw out of the
        // module's call. SayAll is structurally immune because it walks the live pet list; Say was not.
        public void Say(ICompanion pet, string text)
        {
            var p = pet as CompanionHandle;
            if (p == null || p.Pet == null || p.Pet.IsDisposed) return;
            // Offer the speech chain here too: this path bypasses SayAll entirely, so a voice module would
            // silently miss every targeted line -- which, after per-pet routing, is most of them.
            if (RaiseSpeechRequest(p.Pet, text)) return;
            Safe(() => p.Pet.Say(text));
        }
        public void SayAll(string text) { if (_startUp != null) _startUp.SayAll(text); }
        public void Say(ICompanion pet, string text, SpeechStyle style)
        {
            var p = pet as CompanionHandle;
            if (p == null || p.Pet == null || p.Pet.IsDisposed) return;
            // The style travels with the offer (RA-275): a responder that claims the line and re-shows it
            // through SpeechRequest.ShowBubble used to get the plain bubble, because the request and the
            // pending bubble behind it carried no style.
            if (RaiseSpeechRequest(p.Pet, text, style)) return;
            Safe(() => p.Pet.SayWithDwell(text, 0, style));
        }
        public void SayAll(string text, SpeechStyle style) { if (_startUp != null) _startUp.SayAll(text, style); }
        public bool TryPlayAnimation(ICompanion pet, string name) { var p = pet as CompanionHandle; return p != null && p.Pet != null && p.Pet.TryPlayAnimation(name); }
        public ScreenContext CaptureScreenContext(ICompanion pet)
        {
            var p = pet as CompanionHandle;
            if (p == null || p.Pet == null) return null;
            ScreenCaptureContext ctx = ActiveWindow.CaptureContext(p.Pet.CaptureScreenBounds);
            System.Drawing.Rectangle b = ctx.MonitorBounds;

            // The window map (host 1.1.0). One bounded enumeration, reusing the filter set FullscreenScan
            // proved out -- visible, un-minimised, un-cloaked, non-shell, not one of our own companions.
            // Our own windows are excluded here for the same reason the fullscreen scan excludes them: a
            // companion is not something the user is looking at.
            System.Collections.Generic.HashSet<IntPtr> petHandles = null;
            try { if (_startUp != null) petHandles = _startUp.SheepHandles(); }
            catch { }
            if (petHandles == null) petHandles = new System.Collections.Generic.HashSet<IntPtr>();

            var windows = new System.Collections.Generic.List<ScreenWindow>();
            PixelRect foregroundBounds = default(PixelRect);
            string foregroundProcess = null;
            try
            {
                foreach (DesktopWindowInfo w in DesktopWindows.Snapshot(petHandles))
                {
                    var rect = new PixelRect(w.Bounds.X, w.Bounds.Y, w.Bounds.Width, w.Bounds.Height);
                    windows.Add(new ScreenWindow
                    {
                        Title = w.Title,
                        ProcessName = w.ProcessName,
                        Bounds = rect,
                        MonitorIndex = w.MonitorIndex,
                        IsForeground = w.IsForeground,
                        ZOrder = w.ZOrder,
                    });
                    if (w.IsForeground) { foregroundBounds = rect; foregroundProcess = w.ProcessName; }
                }
            }
            catch
            {
                // A module gets an empty list rather than an exception; the monitor path still works.
            }

            return new ScreenContext
            {
                WindowTitle = ctx.ActiveWindowTitle,
                // From the snapshot entry that IS the foreground window, which already resolved the name
                // (F329): a third GetForegroundWindow and a second Process.GetProcessById per ask could
                // disagree with the two before them. The fallback keeps the old answer for the cases the
                // snapshot filters out -- our own window, a cloaked or shell foreground, past the cap --
                // including blank for our own process.
                ProcessName = !string.IsNullOrEmpty(foregroundProcess) ? foregroundProcess : ActiveWindow.ProcessName(),
                MonitorBounds = new PixelRect(b.X, b.Y, b.Width, b.Height),
                WindowUnderCompanion = p.Pet.WindowUnderCompanion,
                ForegroundWindowBounds = foregroundBounds,
                Windows = windows,
            };
        }
        public void PlayAnimationAll(IReadOnlyList<string> animationCandidates) { if (_startUp != null) _startUp.PlayAnimationOnAll(animationCandidates); }
        public IDisposable RegisterHotkey(string combo, Action onPressed)
        {
            int win32Error;
            string refusal;
            return RegisterHotkey(combo, onPressed, out win32Error, out refusal);
        }

        /// <summary>
        /// The registrar behind <see cref="RegisterHotkey(string, Action)"/>, with what a refusal was.
        /// <paramref name="win32Error"/> is RegisterHotKey's error for a combo Windows refused (1409 when another window
        /// holds it), else 0; <paramref name="refusal"/> is the line the log got, or null when the combo registered.
        ///
        /// A refused or unparseable combo used to become the no-op handle with no line anywhere (N-audit-1106-013), so a
        /// module hotkey another application already held simply never fired and nobody could say why. The ABI still
        /// had no way to hand the refusal to the module, so the log says it, naming the combo, the reason and the module whose
        /// Init asked. Since lane bl/d (owner decision A) the handle says it too: both kinds implement IHotkeyRegistration, a
        /// refused one carrying the same line as its Reason, so a module's pane can say its hotkey is unavailable. Internal
        /// for the registrar's self-test, which tells a live registration from the no-op (<see cref="IsLiveHotkey"/>) (-024).
        /// </summary>
        internal IDisposable RegisterHotkey(string combo, Action onPressed, out int win32Error, out string refusal)
        {
            // The ABI makes global-hotkey registration a host service (it needs a UI-thread message
            // window + pump), so the host owns the registrar and a module just calls this. Wraps the
            // proven HotkeyListener; a bad/taken combo degrades to a no-op handle (the hotkey simply
            // never fires) rather than throwing into the module. Called on the UI thread.
            win32Error = 0;
            refusal = null;
            if (string.IsNullOrWhiteSpace(combo) || onPressed == null) return new RefusedHotkey(null);
            uint modifiers, key;
            if (!HotkeyListener.TryParse(combo, out modifiers, out key))
            {
                refusal = HotkeyRefused(combo, "does not parse: it needs at least one of Ctrl, Alt, Shift or Win and exactly one key");
                return new RefusedHotkey(refusal);
            }
            if (RecordHotkeyForSelfTest != null)
                return TrackHotkey(RecordHotkeyForSelfTest(_initialisingModuleId, combo));

            HotkeyListener listener = null;
            try
            {
                listener = new HotkeyListener();
                listener.Pressed += delegate { Safe(() => onPressed()); };
                if (!listener.Register(combo))
                {
                    win32Error = listener.LastError;
                    listener.Dispose();
                    refusal = HotkeyRefused(combo, win32Error == HotkeyListener.ErrorHotkeyAlreadyRegistered
                        ? "is already held by another application or another hotkey (Win32 error " + win32Error + ")"
                        : "was refused by Windows (Win32 error " + win32Error + ")");
                    return new RefusedHotkey(refusal);
                }
            }
            catch (Exception ex)
            {
                if (listener != null) { try { listener.Dispose(); } catch { } }
                refusal = HotkeyRefused(combo, "could not be registered: " + ex.GetType().Name + ": " + ex.Message);
                return new RefusedHotkey(refusal);
            }
            HotkeyListener registered = listener;
            return TrackHotkey(() => { try { registered.Dispose(); } catch { } });
        }

        private IDisposable TrackHotkey(Action release)
        {
            var remover = new LiveHotkey(release);
            if (_initLedger != null) _initLedger.Registrations.Add(remover);   // undone if this Init throws (F344)
            return remover;
        }

        /// <summary>Log a hotkey refusal under the module whose Init asked ("module" outside an Init) and return the line.</summary>
        private string HotkeyRefused(string combo, string why)
        {
            string line = "the hotkey '" + combo.Trim() + "' will never fire: it " + why;
            Log(_initialisingModuleId, line);
            return line;
        }

        /// <summary>Whether <paramref name="handle"/> is a hotkey the registrar really registered, not the no-op a refusal
        /// returns. For the registrar's self-test (N-audit-1106-024): both are non-null, which is all it could see.</summary>
        internal static bool IsLiveHotkey(IDisposable handle)
        {
            return handle is LiveHotkey;
        }

        /// <summary>A hotkey Windows accepted: disposing it unregisters it (IHotkeyRegistration, N-audit-1106-013), and from
        /// then on it says so: Registered was a constant true, so a disposed handle still claimed a hotkey that would fire
        /// (Codex review of lane bl/d, R5).</summary>
        internal const string ReleasedReason = "the hotkey was released: its handle was disposed";
        private sealed class LiveHotkey : IDisposable, IHotkeyRegistration
        {
            private volatile Action _a;
            public LiveHotkey(Action a) { _a = a; }
            public bool Registered { get { return _a != null; } }
            public string Reason { get { return _a != null ? null : ReleasedReason; } }
            public void Dispose() { Action a = _a; _a = null; if (a != null) a(); }
        }

        /// <summary>A hotkey that will never fire, and why (the line the log got), or no reason for an empty combo.</summary>
        private sealed class RefusedHotkey : IDisposable, IHotkeyRegistration
        {
            public RefusedHotkey(string reason) { Reason = reason; }
            public bool Registered { get { return false; } }
            public string Reason { get; private set; }
            public void Dispose() { }
        }
        public IModuleStorage GetStorage(string moduleId) { return new ModuleStorage(ModuleDataDir(moduleId)); }
        public IModuleSettings GetSettings(string moduleId)
        {
            // The module's own log line, through the same choke point as its IHost.Log, so a settings file that could
            // not be read is reported under the module it belongs to (N-audit-1106-234).
            return new ModuleSettings(Path.Combine(ModuleDataDir(moduleId), "settings.json"), message => Log(moduleId, message));
        }
        // The legacy pair: the pet is discarded, because these callers never learn it. Wrapped into the same
        // list as the pet-aware pair so one priority order governs both.
        public IDisposable RegisterDropResponder(int priority, Func<bool> onDrop)
        {
            if (onDrop == null) return new Noop();
            return AddResponder(_dropResponders, "", priority, pet => onDrop());
        }
        public IDisposable RegisterPokeResponder(string moduleId, int priority, Func<bool> onPoke)
        {
            if (onPoke == null) return new Noop();
            return AddResponder(_pokeResponders, moduleId, priority, pet => onPoke());
        }

        // The pet-aware pair (1.5.0+). NOT permission-gated at registration: ModuleHost calls Init BEFORE
        // adding the module to the published admissions, so ModuleDeclares would answer false for the very module
        // registering here and every module would be silently refused while holding a healthy-looking handle.
        public IDisposable RegisterCompanionDropResponder(int priority, Func<ICompanion, bool> onDrop)
        {
            return AddResponder(_dropResponders, "", priority, onDrop);
        }
        public IDisposable RegisterCompanionPokeResponder(string moduleId, int priority, Func<ICompanion, bool> onPoke)
        {
            return AddResponder(_pokeResponders, moduleId, priority, onPoke);
        }

        /// <summary>
        /// Play the sound the USER chose for notifications. Same gate and the same three
        /// layers as PlaySound -- Audio declared, master volume, the notificationSounds
        /// switch -- with the difference that the BYTES are the app's, not the module's.
        /// </summary>
        public bool PlayNotificationSound(string moduleId)
        {
            try
            {
                if (!ModuleDeclares(moduleId, ModulePermissions.Audio)) return false;
                if (_startUp == null) return false;   // host not running (self-test path)
                return _startUp.PlayNotificationSound(moduleId ?? "");
            }
            catch (Exception) { return false; }
        }

        public bool PlaySound(string moduleId, byte[] audio, double volume)
        {
            try
            {
                if (!ModuleDeclares(moduleId, ModulePermissions.Audio)) return false;
                if (_startUp == null) return false;   // host not running (self-test path)
                // The user's slider always wins: a module's volume is a fraction of it, so it can be quieter
                // than the pet but never louder, and a master of 0 really is silence.
                double effective = Math.Max(0.0, Math.Min(1.0, volume)) * Volume;
                if (effective <= 0.0) return false;
                return _startUp.PlayModuleSound(moduleId ?? "", audio, effective);
            }
            catch { return false; }
        }

        public bool StopSound(string moduleId)
        {
            // Not permission-gated: going quiet is strictly weaker than the play that made the sound. Confined to the
            // module's own owner: "" (the engine) and a companion clip's owner are refused below (StopModuleOwned).
            try { return _startUp != null && _startUp.StopModuleSound(moduleId ?? ""); }
            catch { return false; }
        }

        public IDisposable RegisterSpeechResponder(string moduleId, int priority, Func<SpeechRequest, bool> onSpeech)
        {
            if (onSpeech == null) return new Noop();
            var entry = new SpeechResponder
            {
                ModuleId = (moduleId ?? "").Trim(),
                Priority = priority,
                Seq = _nextResponderSeq++,
                OnSpeech = onSpeech,
            };
            _speechResponders.Add(entry);
            _speechResponders.Sort((x, y) =>
            {
                int byPriority = y.Priority.CompareTo(x.Priority);
                return byPriority != 0 ? byPriority : x.Seq.CompareTo(y.Seq);
            });
            var remover = new Remover(() => _speechResponders.Remove(entry));
            if (_initLedger != null) _initLedger.Registrations.Add(remover);
            return remover;
        }

        public bool IsFullscreenActive
        {
            get { return _startUp != null && _startUp.IsFullscreenActive; }
        }

        private Action<bool> _fullscreenChanged;
        public event Action<bool> FullscreenChanged
        {
            add { _fullscreenChanged += value; Ledger(delegate { _fullscreenChanged -= value; }); }
            remove { _fullscreenChanged -= value; }
        }

        /// <summary>Raise <see cref="FullscreenChanged"/>. Wrapped in Safe for the same reason every other
        /// module-facing event is: a module throwing from its handler must not take the host's scan down.</summary>
        internal void RaiseFullscreenChanged(bool active)
        {
            RaiseEach<Action<bool>>(_fullscreenChanged, "FullscreenChanged", h => h(active));
        }

        public bool IsCompanionAlive(ICompanion pet)
        {
            var p = pet as CompanionHandle;
            if (p == null || p.Pet == null || p.Pet.IsDisposed) return false;
            try { return _startUp != null && _startUp.IsLivePet(p.Pet); }
            catch { return false; }
        }

        /// <summary>
        /// <see cref="ICompanionStandDown"/> (app 1.5.0): the companion's own stand-down, the one SayWithDwell holds its
        /// speech on (FormCompanion.IsStoodDownForFullscreen), for a live persistent companion; false for anything else,
        /// a preview included, as IsCompanionAlive answers false for one.
        /// </summary>
        public bool IsCompanionStoodDown(ICompanion pet)
        {
            var p = pet as CompanionHandle;
            if (p == null || p.Pet == null || p.Pet.IsDisposed) return false;
            try { return _startUp != null && _startUp.IsLivePet(p.Pet) && p.Pet.IsStoodDownForFullscreen; }
            catch { return false; }
        }

        /// <summary>
        /// <see cref="ITrayQuestions"/> (app 1.6.0, lane feature/tray-questions). The question is validated and COPIED here,
        /// on the caller's thread, so a module that changes its object afterwards changes nothing; then the queue
        /// (StartUp.Questions) takes it on the UI thread. Never throws and never faults: a refusal is an answer like any
        /// other, completed on the UI thread with continuations run asynchronously, so module code never runs inside the
        /// host's own handlers. A refusal is logged by key and reason only -- never the text.
        /// </summary>
        public System.Threading.Tasks.Task<TrayAnswer> AskAsync(string moduleId, TrayQuestion question, CancellationToken withdraw)
        {
            var completion = TrayQuestionRules.NewAnswer();   // continuations run asynchronously; see there
            string id = (moduleId ?? "").Trim();
            try
            {
                QuestionEntry entry;
                string reason;
                if (!TrayQuestionRules.TryAccept(question, DateTimeOffset.UtcNow, out entry, out reason))
                {
                    string key = question != null && TrayQuestionRules.IsToken(question.Key, TrayQuestionRules.MaxKey) ? question.Key : "(invalid)";
                    Log(id, "[question] refused key=" + key + " reason=" + reason);
                    OnUi(() => completion.TrySetResult(new TrayAnswer { Outcome = TrayQuestionOutcome.Refused, Reason = reason }));
                    return completion.Task;
                }
                entry.ModuleId = id;
                entry.Completion = completion;
                OnUi(delegate
                {
                    TrayQuestionArbiter questions = _startUp != null ? _startUp.Questions : QuestionsForSelfTest;
                    if (questions == null)
                    {
                        completion.TrySetResult(new TrayAnswer { Outcome = TrayQuestionOutcome.Refused, Reason = "not-available" });
                        return;
                    }
                    // Asked from inside Init: if that Init then throws, the question goes with the rest of what the
                    // module contributed (F344's ledger), rather than staying on screen for a module that failed to load.
                    if (_initLedger != null && string.Equals(_initialisingModuleId, id, StringComparison.OrdinalIgnoreCase))
                        Ledger(() => questions.CancelModule(id));
                    questions.Ask(entry, withdraw);
                });
            }
            catch
            {
                completion.TrySetResult(new TrayAnswer { Outcome = TrayQuestionOutcome.Refused, Reason = "host-error" });
            }
            return completion.Task;
        }

        /// <summary>The question queue of a host built with no app, which a self-test hands it so a question asked from
        /// inside a module's Init reaches a real queue (N-audit-1106-239). Null in the app, where StartUp.Questions is
        /// the queue and this is never read.</summary>
        internal TrayQuestionArbiter QuestionsForSelfTest;

        /// <summary>Run on the UI thread: inline when already there (or when there is no context, as in the headless
        /// self-tests), posted otherwise.</summary>
        private void OnUi(Action action)
        {
            if (_ui == null || Thread.CurrentThread.ManagedThreadId == _uiThreadId) { action(); return; }
            _ui.Post(delegate { try { action(); } catch { } }, null);
        }

        /// <summary>The module whose Init is running, or null: a question asked from Init is from a module the host knows.</summary>
        internal string InitialisingModuleId { get { return _initialisingModuleId; } }

        /// <summary>A line the HOST says through one companion (the question heads-up), offered to the speech chain first
        /// exactly as a module's targeted Say is, so a voice module can speak it instead.</summary>
        internal void SayHostLine(FormCompanion pet, string text)
        {
            if (pet == null || pet.IsDisposed || string.IsNullOrEmpty(text)) return;
            if (RaiseSpeechRequest(pet, text)) return;
            Safe(() => pet.Say(text));
        }

        /// <summary>Module ids that registered a poke responder, highest priority first — the source list
        /// the "Trigger Speech" preference offers (plus the base's own "default &amp; random" entry).</summary>
        internal IReadOnlyList<string> PokeResponderModuleIds
        {
            get { return ResponderModuleIds(_pokeResponders); }
        }

        /// <summary>How many speech responders are registered. A seam for --module-host-selftest, which
        /// otherwise cannot see whether an Init rollback removed the responders it ledgered (RA-281).</summary>
        internal int SpeechResponderCountForDiagnostics { get { return _speechResponders.Count; } }


        private static IReadOnlyList<string> ResponderModuleIds(List<Responder> chain)
        {
            var ids = new List<string>(chain.Count);
            foreach (Responder r in chain)
                if (!string.IsNullOrEmpty(r.ModuleId) && !ContainsIgnoreCase(ids, r.ModuleId))
                    ids.Add(r.ModuleId);
            return ids;
        }

        private static bool ContainsIgnoreCase(List<string> ids, string candidate)
        {
            foreach (string id in ids)
                if (string.Equals(id, candidate, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// Offer the first poke of a fresh session to the poke responders, on behalf of the pet that was
        /// actually clicked. The preference is resolved HERE from that pet rather than passed in, so the poke
        /// and drop chains cannot drift apart on what "this pet's speech source" means.
        ///
        /// An empty choice is the default random pick (shuffled, so with both Fortunes and the AI brain
        /// installed either can win, and a session where none of them chooses to speak stays silent);
        /// otherwise only that module is offered the poke, and if it declines nothing else speaks -- an
        /// explicit choice is a restriction, not a preference.
        /// </summary>
        internal bool RaisePokeReaction(FormCompanion subject)
        {
            return RaisePokeReactionFor(subject, PreferredModuleFor(subject));
        }

        /// <summary>
        /// Offer one utterance to the speech responders before any bubble is drawn. Returns true when a
        /// responder claimed it AND asked for the bubble to be suppressed -- i.e. the caller should not draw.
        ///
        /// <paramref name="target"/> is the pet about to speak, or null for a broadcast. Fast-paths to false
        /// when nothing is registered, so a host with no voice module behaves exactly as it did before.
        /// </summary>
        internal bool RaiseSpeechRequest(FormCompanion target, string text)
        {
            return RaiseSpeechRequest(target, text, null);
        }

        /// <summary>As above, carrying the <see cref="SpeechStyle"/> the styled Say/SayAll overloads were
        /// handed, so a claimed line re-shown through <see cref="SpeechRequest.ShowBubble"/> keeps it
        /// (RA-275). Null for the plain overloads and the poke sass.</summary>
        internal bool RaiseSpeechRequest(FormCompanion target, string text, SpeechStyle style)
        {
            if (_speechResponders.Count == 0) return false;
            if (string.IsNullOrWhiteSpace(text)) return false;
            // The user's master speech switch covers voice too: SayAll does not check it (the gate lives in
            // FormCompanion.Say), so without this a module could voice lines the user had silenced.
            if (!SpeechEnabled) return false;
            if (_raisingSpeech) return false;

            int generation = ++_speechGeneration;
            var pending = new PendingBubble(this, target, text, generation, style);
            var request = new SpeechRequest
            {
                Text = text,
                Pet = target != null ? HandleFor(target) : null,
                ShowBubble = pending.Show,
            };

            _raisingSpeech = true;
            try
            {
                // A SNAPSHOT, as RaiseChain takes (F332): a responder that disposes its own registration from
                // inside the callback mutates _speechResponders, and List<T>'s versioned enumerator would
                // throw InvalidOperationException out of Say/SayAll on the next step -- outside the catch
                // below, which covers only the callback itself.
                foreach (SpeechResponder r in _speechResponders.ToArray())
                {
                    if (!ModuleDeclares(r.ModuleId, ModulePermissions.Voice)) continue;   // raise-time gate
                    bool claimed = false;
                    Func<SpeechRequest, bool> fn = r.OnSpeech;
                    // Declined and recorded, as in RaiseChain (F328).
                    try { claimed = fn(request); }
                    catch (Exception ex)
                    {
                        Log(r.ModuleId, "speech responder threw and was treated as declined: " + ex.GetType().Name + ": " + ex.Message);
                    }
                    if (claimed) return request.SuppressBubble;   // read only AFTER a claim
                }
            }
            finally { _raisingSpeech = false; }
            return false;
        }

        /// <summary>
        /// The host-supplied one-shot behind <see cref="SpeechRequest.ShowBubble"/>. Bypasses both the
        /// responder chain and the repeat guard, which is exactly why it has to live here: a module cannot
        /// hand a line back by calling Say/SayAll, because the guard would swallow the identical replay.
        /// </summary>
        private sealed class PendingBubble
        {
            private readonly CompanionHost _host;
            private readonly FormCompanion _target;
            private readonly string _text;
            private readonly int _generation;
            /// <summary>The style the styled Say/SayAll were handed, or null for a plain line (RA-275).</summary>
            private readonly SpeechStyle _style;
            private bool _used;

            internal PendingBubble(CompanionHost host, FormCompanion target, string text, int generation, SpeechStyle style)
            { _host = host; _target = target; _text = text; _generation = generation; _style = style; }

            internal void Show(double seconds)
            {
                if (_used) return;
                _used = true;
                // A newer utterance has already been offered, so this one is stale: drawing it now would put
                // an old line on screen after a newer one. The counter is per HOST, not per pet (RA-278,
                // recorded): a claimed line for pet A is stale once any line for another pet or a broadcast
                // has been offered. SpeechRequest.ShowBubble's contract says so.
                if (_host == null || _host._speechGeneration != _generation) return;
                int dwell = seconds > 0 ? (int)Math.Max(2, Math.Min(30, Math.Round(seconds))) : 0;
                Action draw = delegate
                {
                    // Both draws take the style (null draws the plain bubble, as the 2-arg form did).
                    if (_target != null) { if (!_target.IsDisposed) _target.SayWithDwell(_text, dwell, _style); }
                    else if (_host._startUp != null) _host._startUp.ShowBubbleOnAll(_text, dwell, _style);
                };
                // A module resuming a synthesis await will normally already be on the UI thread, but a
                // Task.Run continuation would not be, and touching a window off-thread corrupts it.
                //
                // BOTH branches are marshalled (F333). Only the targeted one was: a broadcast bubble (SayAll,
                // no target) re-shown from a worker ran draw() inline, and ShowBubbleOnAll builds a FormSpeech
                // -- a window -- on that thread. The host's UI context, captured when StartUp constructed it,
                // is the anchor a target-less bubble never had; the thread id decides, not the context
                // instance, because WinForms may hand the UI thread a fresh context object.
                try
                {
                    if (_host._ui != null && Thread.CurrentThread.ManagedThreadId != _host._uiThreadId)
                        _host._ui.Post(delegate { try { draw(); } catch (Exception ex) { _host.Log(null, "bubble draw failed: " + ex.Message); } }, null);
                    else if (_target != null && _target.InvokeRequired) _target.BeginInvoke(draw);
                    else draw();
                }
                catch (Exception ex) { _host.Log(null, "bubble draw failed: " + ex.Message); }
            }
        }

        /// <summary>Test seam: the same arbitration with the preference supplied directly, so the chain's
        /// semantics (explicit choice is a restriction, unknown id stays silent, random offers everyone) can be
        /// asserted without a live pet and a settings file. Production callers use the overload above.</summary>
        internal bool RaisePokeReactionFor(FormCompanion subject, string preferredModuleId)
        {
            return RaiseChain(_pokeResponders, subject, preferredModuleId, shuffle: true);
        }
        private readonly Random _random = new Random();
        // Both catalog verbs read RemoteCatalogClient's SHARED copy: a 90 s lifetime, the same copy the two panes
        // read and "Check for ... online" invalidates. The host used to keep a second RemoteCatalog of its own
        // with no TTL, so a pack re-published mid-session failed its hash check on every download until the module
        // happened to re-browse, and the panes' explicit check could not clear it (F334). Downloading N items
        // after a browse still fetches once: the shared copy is what the 90 s window is for.
        public async System.Threading.Tasks.Task<IReadOnlyList<CatalogItem>> FetchCatalogItemsAsync(string kind)
        {
            CatalogListing listing = await FetchCatalogListingAsync(kind).ConfigureAwait(false);
            return listing.Items;
        }

        // ICatalogListing (host 1.7.0, BACKLOG N-catalog-insight-05): the same read and the same conversion as the verb
        // above, plus the entries of the kind the parser refused, as id, position and category only (CatalogForModules
        // says why no rule text crosses). Throws where FetchCatalogItemsAsync throws, from the same shared copy.
        public System.Threading.Tasks.Task<CatalogListing> FetchCatalogListingAsync(string kind)
        {
            return ReadCatalogListingAsync(kind, false, CancellationToken.None);
        }

        private async System.Threading.Tasks.Task<CatalogListing> ReadCatalogListingAsync(string kind, bool proxySignIn, CancellationToken token)
        {
            RemoteCatalog catalog = await _readCatalog(proxySignIn, token).ConfigureAwait(false);
            return CatalogForModules.ListingFrom(catalog, kind);
        }

        // ---- IHostCredentials (host 1.8.0, BACKLOG N-cli-token-02): the one Claude Code sign-in the allowed modules share ----
        //
        // HostCredentialStore holds the gate, the transactions and the grants; this is the wiring. Its declaration predicate
        // is ModuleDeclares, so only a LOADED module declaring ModulePermissions.ClaudeCodeSignIn gets past the first check
        // (a module is published after its Init returns, so a call from Init is refused, which the modules' lazy runner
        // never makes), and the grant the Modules pane records is the second. Built on first use, over the data folder's
        // credentials directory; the self-test hands its own over a scratch directory.

        private HostCredentialStore _credentials;
        private readonly object _credentialsSync = new object();

        /// <summary>The self-test's host: a store over a scratch directory with a declaration predicate of its own.</summary>
        internal CompanionHost(StartUp startUp, HostCredentialStore credentials) : this(startUp)
        {
            _credentials = WireCredentials(credentials);
        }

        internal HostCredentialStore CredentialStore
        {
            get
            {
                lock (_credentialsSync)
                {
                    if (_credentials == null)
                        _credentials = WireCredentials(new HostCredentialStore(HostCredentialStore.DefaultDirectory,
                            delegate (string id) { return ModuleDeclares(id, ModulePermissions.ClaudeCodeSignIn); }, Log));
                    return _credentials;
                }
            }
        }

        private HostCredentialStore WireCredentials(HostCredentialStore store)
        {
            if (store != null) { store.Committed = RaiseCredentialChanged; store.Granted = RaiseCredentialGranted; }
            return store;
        }

        public HostCredentialReading ReadCredential(string moduleId, HostCredentialId credential)
        {
            return CredentialStore.Read(moduleId, credential);
        }

        public HostCredentialCommit TrySaveCredential(string moduleId, HostCredentialId credential, string value)
        {
            return CredentialStore.TrySave(moduleId, credential, value);
        }

        public HostCredentialCommit ImportCredentialIfUnset(string moduleId, HostCredentialId credential, string value)
        {
            return CredentialStore.ImportIfUnset(moduleId, credential, value);
        }

        public HostCredentialCommit RemoveCredential(string moduleId, HostCredentialId credential)
        {
            return CredentialStore.Remove(moduleId, credential);
        }

        private Action<HostCredentialId, long> _credentialChanged;
        public event Action<HostCredentialId, long> CredentialChanged
        {
            // Ledgered like FullscreenChanged, so a module whose Init throws after subscribing is not left subscribed; and its
            // module recorded, so the event reaches it only while that module is allowed the sign-in (RaiseCredentialChanged).
            // The rollback forgets the owner as the remove accessor does (N-audit-1106-232): it used to take the handler off the
            // event only, so the owner map kept the failed module's delegate, and with it its collectible load context, alive.
            add { _credentialChanged += value; Ledger(delegate { _credentialChanged -= value; ForgetCredentialHandlerOwner(value); }); NoteCredentialHandlerOwner(value); }
            remove { _credentialChanged -= value; ForgetCredentialHandlerOwner(value); }
        }

        // THE MODULE EACH CredentialChanged HANDLER BELONGS TO (BACKLOG N-audit-runner-02), recorded when the handler is added
        // inside that module's Init, as AddOptionsPane records a pane's owner. The event used to reach every subscriber, with
        // the real revision, so a module the user had not allowed, or one that does not declare the flag, learnt when the
        // sign-in changed and at which revision, which the store refuses it on every verb; the shared runner coped with that
        // for itself (N-audit-20261029-04), and no other caller of the ABI would have. The design register's audit-runner
        // entry said the host could not do this because the event does not record whose handler is whose: this is that
        // record. A handler added OUTSIDE an Init has no module the host can name, so it hears nothing, and the contract says
        // to subscribe in Init. Refused: telling a handler's module from its method's assembly, which misnames a handler a
        // shared library (ModuleKit) supplies and leaves the rule depending on how a module is built.
        private readonly Dictionary<Delegate, string> _credentialHandlerOwners = new Dictionary<Delegate, string>();
        private readonly HashSet<string> _credentialSkipsLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void NoteCredentialHandlerOwner(Action<HostCredentialId, long> handler)
        {
            string owner = _initialisingModuleId;
            if (handler == null || string.IsNullOrWhiteSpace(owner)) return;
            lock (_credentialHandlerOwners) _credentialHandlerOwners[handler] = owner.Trim();
        }

        /// <summary>How many CredentialChanged handlers have an owner recorded, for the rollback self-test: a rolled-back
        /// Init must leave none of its own in the map (N-audit-1106-232).</summary>
        internal int CredentialHandlerOwnerCount
        {
            get { lock (_credentialHandlerOwners) return _credentialHandlerOwners.Count; }
        }

        private void ForgetCredentialHandlerOwner(Action<HostCredentialId, long> handler)
        {
            if (handler == null) return;
            Action<HostCredentialId, long> still = _credentialChanged;
            if (still != null && Array.IndexOf(still.GetInvocationList(), handler) >= 0) return;   // added twice, removed once
            lock (_credentialHandlerOwners) _credentialHandlerOwners.Remove(handler);
        }

        /// <summary>The CredentialChanged handlers whose module the store allows <paramref name="credential"/> NOW (asked when
        /// the event is raised, so a grant given or revoked since the module subscribed counts), in subscription order, or
        /// null. A handler skipped is logged once per module and reason, never with the revision.</summary>
        private Delegate AllowedCredentialHandlers(HostCredentialId credential, string onlyModule = null)
        {
            Action<HostCredentialId, long> all = _credentialChanged;
            if (all == null) return null;
            HostCredentialStore store;
            lock (_credentialsSync) store = _credentials;
            var verdicts = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            Delegate allowed = null;
            foreach (Delegate handler in all.GetInvocationList())
            {
                string owner;
                lock (_credentialHandlerOwners) { if (!_credentialHandlerOwners.TryGetValue(handler, out owner)) owner = null; }
                if (onlyModule != null && !string.Equals(owner, onlyModule, StringComparison.OrdinalIgnoreCase)) continue;
                bool allows = false;
                if (owner != null && !verdicts.TryGetValue(owner, out allows))
                {
                    allows = store != null && store.Allows(owner, credential);
                    verdicts[owner] = allows;
                }
                if (allows) { allowed = Delegate.Combine(allowed, handler); continue; }
                string why = owner == null ? "it was added outside a module's Init, so its module is unknown" : "the module is not allowed the sign-in";
                bool first;
                lock (_credentialSkipsLogged) first = _credentialSkipsLogged.Add((owner ?? "") + "|" + why);
                if (first) Log(owner, "credentials: a CredentialChanged handler was not called: " + why);
            }
            return allowed;
        }

        // THE START QUESTION (SignInGrantQuestion says why it exists): asked once per module per start, through the host's
        // own question queue, for each loaded module that declares ClaudeCodeSignIn and holds no recorded answer.
        private readonly HashSet<string> _signInAsked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The self-test's stand-in for the question card: handed each question, it answers as the user would.
        /// Null in the app, where AskAsync puts the question on the card.</summary>
        internal Func<string, TrayQuestion, System.Threading.Tasks.Task<TrayAnswer>> SignInAskForDiagnostics;

        /// <summary>Ask the start question for each module in <paramref name="loaded"/> that needs it, and record what the
        /// user answers; StartUp calls it once, after the modules load. Never throws; the Task completes when every question
        /// this call asked has ended (the app does not wait on it).</summary>
        internal System.Threading.Tasks.Task AskForSignInGrantsAsync(IEnumerable<ModuleInfo> loaded)
        {
            var asks = new List<System.Threading.Tasks.Task>();
            try
            {
                string directory = CredentialStore.StoreDirectory;
                var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (loaded != null)
                    foreach (ModuleInfo info in loaded)
                        if (info != null && !string.IsNullOrWhiteSpace(info.Id) && !names.ContainsKey(info.Id.Trim()))
                            names[info.Id.Trim()] = string.IsNullOrWhiteSpace(info.Name) ? info.Id.Trim() : info.Name;
                foreach (string id in SignInGrantQuestion.ModulesToAsk(loaded, directory))
                {
                    lock (_signInAsked) { if (!_signInAsked.Add(id)) continue; }
                    string name;
                    asks.Add(AskOneSignInGrantAsync(directory, id, names.TryGetValue(id, out name) ? name : id));
                }
            }
            catch (Exception ex) { Log(null, "credentials: the start question could not be asked: " + ex.GetType().Name); }
            return System.Threading.Tasks.Task.WhenAll(asks);
        }

        private async System.Threading.Tasks.Task AskOneSignInGrantAsync(string directory, string id, string name)
        {
            TrayAnswer answer = await AskSignInQuestionAsync(id, SignInGrantQuestion.For(name, id)).ConfigureAwait(false);
            if (SignInGrantQuestion.Apply(directory, id, answer, Log) != SignInGrantQuestion.NotRecorded) return;
            // The user pressed Allow and it could not be written: said on a second card, with one try again.
            TrayAnswer retry = await AskSignInQuestionAsync(id, SignInGrantQuestion.RetryFor(name, id)).ConfigureAwait(false);
            SignInGrantQuestion.ApplyRetry(directory, id, retry, Log);
        }

        private async System.Threading.Tasks.Task<TrayAnswer> AskSignInQuestionAsync(string id, TrayQuestion question)
        {
            try
            {
                Func<string, TrayQuestion, System.Threading.Tasks.Task<TrayAnswer>> ask = SignInAskForDiagnostics;
                return await (ask != null ? ask(id, question) : AskAsync(id, question, CancellationToken.None)).ConfigureAwait(false);
            }
            catch { return null; }
        }

        /// <summary>The store's commit callback: after the commit reached the disk and its lock was released (the store calls
        /// it only then), posted to the UI thread when it came from another, and raised per handler (RaiseEach), so a handler
        /// that throws is logged and skipped and never turns a committed change into a failure. Only to the handlers of
        /// modules allowed the sign-in when it is raised (AllowedCredentialHandlers, BACKLOG N-audit-runner-02).</summary>
        private void RaiseCredentialChanged(HostCredentialId credential, long revision)
        {
            OnUi(delegate { RaiseEach<Action<HostCredentialId, long>>(AllowedCredentialHandlers(credential), "CredentialChanged", h => h(credential, revision)); });
        }

        /// <summary>The store's Granted callback (N-final-host-02): an Allow just recorded for <paramref name="moduleId"/>, from the
        /// Modules pane or the start question. A grant commits no envelope, so no CredentialChanged was raised, and the module,
        /// refused until now, never heard other modules' commits either (N-audit-runner-02): its pane kept its refused readings
        /// until it next read the store. Raised to that module's handlers alone, at the store's current revision, and only
        /// while the store allows it (a revoke in between wins).</summary>
        private void RaiseCredentialGranted(string moduleId)
        {
            HostCredentialStore store;
            lock (_credentialsSync) store = _credentials;
            if (store == null || string.IsNullOrEmpty(moduleId)) return;
            long revision = store.CurrentRevision();
            OnUi(delegate
            {
                RaiseEach<Action<HostCredentialId, long>>(AllowedCredentialHandlers(HostCredentialId.ClaudeCodeSignIn, moduleId), "CredentialChanged",
                    h => h(HostCredentialId.ClaudeCodeSignIn, revision));
            });
        }

        public async System.Threading.Tasks.Task<byte[]> DownloadCatalogItemAsync(string kind, string id)
        {
            return await ReadCatalogItemAsync(kind, id, false, CancellationToken.None).ConfigureAwait(false);
        }

        private async System.Threading.Tasks.Task<byte[]> ReadCatalogItemAsync(string kind, string id, bool proxySignIn, CancellationToken token)
        {
            if (!IsPackKind(kind) && !IsPetKind(kind))
                throw new InvalidDataException("Unknown catalog kind: " + (kind ?? ""));
            RemoteCatalog catalog = await _readCatalog(proxySignIn, token)
                .ConfigureAwait(false);

            return await DownloadFromCatalogAsync(catalog, kind, id, proxySignIn, token).ConfigureAwait(false);
        }

        private async System.Threading.Tasks.Task<byte[]> DownloadFromCatalogAsync(RemoteCatalog catalog, string kind, string id,
            bool proxySignIn, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (IsPetKind(kind))
            {
                CatalogCompanion foundPet = null;
                foreach (CatalogCompanion pet in catalog.Pets)
                    if (string.Equals(pet.Id, id, StringComparison.OrdinalIgnoreCase)) { foundPet = pet; break; }
                if (foundPet == null) throw new InvalidDataException("No catalog pet with id '" + (id ?? "") + "'.");
                // Same verified path the host's own Pets gallery uses, bounded by the pet-XML size limit.
                return await _readAsset(
                    foundPet.Url,
                    foundPet.Sha256,
                    CompanionCatalog.MaximumPetXmlBytes,
                    proxySignIn, token).ConfigureAwait(false);
            }

            CatalogPack found = null;
            foreach (CatalogPack pack in catalog.Packs)
                if (string.Equals(pack.Id, id, StringComparison.OrdinalIgnoreCase)) { found = pack; break; }
            if (found == null) throw new InvalidDataException("No catalog pack with id '" + (id ?? "") + "'.");
            // Re-validates the asset URL and enforces the recorded SHA-256 before returning any bytes.
            return await _readAsset(
                found.Url,
                found.Sha256,
                FortunePackLoadPolicy.MaximumFileBytes,
                proxySignIn, token).ConfigureAwait(false);
        }

        private static bool IsPackKind(string kind)
        {
            return CatalogForModules.IsPackKind(kind);
        }

        private static bool IsPetKind(string kind)
        {
            return CatalogForModules.IsPetKind(kind);
        }

        public bool OpenLink(string moduleId, string httpsUrl)
        {
            try
            {
                if (!ModuleDeclares(moduleId, ModulePermissions.Network)) return false;
                string normalized;
                if (!WebLinks.TryNormalizeHttpsLink(httpsUrl, out normalized)) return false;
                WebLinks.TryOpen(normalized);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// The pet inspection/authoring/placement service. Permission-gated on the module's own declared
        /// ModulePermissions.Companions: a module without it gets a refusing instance rather than an exception,
        /// the same way RegisterHotkey hands back a no-op handle. Cached per module id so a module can hold
        /// the reference it is given.
        /// </summary>
        public ICompanionManager GetCompanionManager(string moduleId)
        {
            string key = (moduleId ?? "").Trim();
            ICompanionManager cached;
            if (_petManagers.TryGetValue(key, out cached)) return cached;
            if (!ModuleDeclares(key, ModulePermissions.Companions))
            {
                // NOT CACHED. ModuleDeclares answers from _startUp.AdmittedModules, and a module
                // is added to that list AFTER its Init returns (ModuleHost.cs: Init on one line,
                // _loaded.Add on the next). So a module that touches this during Init -- building
                // an options pane, say -- is refused for a reason that stops being true moments
                // later, and caching the refusal made it permanent: the pet dropdown stayed empty
                // for the life of the process however many times it was reopened.
                //
                // Caching the GRANT is still right: it cannot become false, since permissions are
                // fixed at load.
                return new DenyingCompanionManager();
            }
            ICompanionManager manager = new CompanionManagerBridge(_startUp, this);
            _petManagers[key] = manager;
            return manager;
        }
        private readonly Dictionary<string, ICompanionManager> _petManagers =
            new Dictionary<string, ICompanionManager>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The app's effective theme, resolving the user's light/dark/system preference exactly as the
        /// host's own WPF windows do — so a module-owned window agrees with them instead of second-guessing the
        /// OS. Defaults to light if the preference cannot be read; a wrong-but-readable window beats a throw.</summary>
        public bool IsDarkTheme
        {
            get
            {
                try
                {
                    string mode = Program.MyData != null ? Program.MyData.GetThemeMode() : "system";
                    return DesktopAICompanion.Wpf.WpfTheme.EffectiveDark(mode);
                }
                catch { return false; }
            }
        }

        /// <summary>Tag a module's line and drop it in the app's diagnostic log. Best-effort by contract: a
        /// module calling this must never be punished for the log being unavailable.</summary>
        public void Log(string moduleId, string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            try
            {
                string id = string.IsNullOrWhiteSpace(moduleId) ? "module" : moduleId.Trim();
                // Log with the module id EXPLICIT rather than letting the file re-parse it out of the
                // "[id] " prefix. This is the single choke point every module's IHost.Log passes through,
                // so it is the one place that knows the id for certain -- which is what makes "log only the
                // module I am working on" exact instead of a guess at a prefix.
                DiagnosticLog.Write(LogCategory.Modules, "info", id, "[" + id + "] " + message);
                StartUp.AddDebugInfoWindowOnly(StartUp.DEBUG_TYPE.info, "[" + id + "] " + message);
            }
            catch { }
        }

        // ---- shared context (host 1.9.0+): a key/value channel between modules that can't reference each other ----
        private readonly Dictionary<string, string> _context = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly object _contextSync = new object();
        private Action<string> _contextChanged;
        public event Action<string> ContextChanged
        {
            add { _contextChanged += value; Ledger(delegate { _contextChanged -= value; }); }
            remove { _contextChanged -= value; }
        }

        /// <summary>
        /// Store the value, then raise ContextChanged ON THE UI THREAD, which is what the ABI promises its
        /// subscribers (N-aibrain-standdown-01). The raise used to run synchronously on whatever thread called,
        /// and held the promise only by the convention that publishers call from a module tick, so one publisher
        /// calling from a pool continuation ran every subscriber's handler on that worker. Now a caller off the
        /// UI thread has the raise POSTED to the context captured at construction, through <see cref="OnUi"/>,
        /// the shape StartUp.NoteFullscreenScan gives FullscreenChanged (F309, F331); a caller on the UI thread,
        /// or a headless self-test with no context, is raised inline as before, so a tick's publish still reaches
        /// its subscribers before the tick goes on. The value is stored first and on the caller's thread either
        /// way, so ReadContext answers the new value at once and a posted raise reads it when it lands.
        /// </summary>
        public void PublishContext(string moduleId, string key, string valueJson)
        {
            if (string.IsNullOrEmpty(key)) return;
            lock (_contextSync) { _context[key] = valueJson ?? ""; }
            OnUi(delegate { RaiseContextChanged(key); });
        }

        /// <summary>Per SUBSCRIBER, through RaiseEach (RA-280): one try/catch around the multicast invoke kept the
        /// publisher's tick alive but let the first subscriber that threw starve every later one in the invocation
        /// list, with no log line, which is the shape RaiseEach's own comment condemns for the other five
        /// module-facing events. Called on the UI thread only (PublishContext marshals).</summary>
        private void RaiseContextChanged(string key)
        {
            RaiseEach<Action<string>>(_contextChanged, "ContextChanged", h => h(key));
        }

        public string ReadContext(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            lock (_contextSync)
            {
                string v;
                return _context.TryGetValue(key, out v) ? (v ?? "") : "";
            }
        }

        /// <summary>True when the named loaded module declared the capability in its own ModuleInfo. A
        /// module that isn't loaded (or declares nothing) gets nothing — the declaration is the gate.
        ///
        /// ANSWERED FROM THE ADMISSION, never from the module's Info getter (N-audit-1201-F-C01): the id and the permissions
        /// the loader read once, before Init (ModuleHost.Admissions). This walked the live modules and read each one's Info
        /// with no try, so one third-party getter that threw once Init was done ended the app on a speech check (a poke's
        /// sass line, Test Speech) and took Audio, Network, Companions and the shared sign-in from every module loaded after
        /// it; and a getter that later answered another module's id, or a wider set, was judged by those new values.</summary>
        private bool ModuleDeclares(string moduleId, ModulePermissions required)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) return false;
            Func<IReadOnlyList<ModuleAdmission>> seam = AdmissionsForSelfTest;
            IReadOnlyList<ModuleAdmission> admitted = seam != null ? seam() : _startUp != null ? _startUp.AdmittedModules : null;
            if (admitted == null) return false;
            string wanted = moduleId.Trim();
            foreach (ModuleAdmission a in admitted)
                if (a != null && !string.IsNullOrEmpty(a.Id) && string.Equals(a.Id, wanted, StringComparison.OrdinalIgnoreCase))
                    return (a.Permissions & required) == required;
            return false;
        }

        /// <summary>--module-host-selftest: the admissions <see cref="ModuleDeclares"/> reads in place of a running StartUp's.</summary>
        internal Func<IReadOnlyList<ModuleAdmission>> AdmissionsForSelfTest { get; set; }

        /// <summary>--module-host-selftest: <see cref="ModuleDeclares"/>'s answer, asked directly.</summary>
        internal bool DeclaresForSelfTest(string moduleId, ModulePermissions required)
        {
            return ModuleDeclares(moduleId, required);
        }

        public IReadOnlyList<string> PickFilesToOpen(string title, string fileKindLabel, IReadOnlyList<string> extensions)
        {
            try
            {
                var patterns = new List<string>();
                if (extensions != null)
                    foreach (string ext in extensions)
                    {
                        string bare = (ext ?? "").Trim().TrimStart('.', '*');
                        if (bare.Length > 0) patterns.Add("*." + bare);
                    }
                string label = string.IsNullOrWhiteSpace(fileKindLabel) ? "Files" : fileKindLabel.Trim();
                string filter = patterns.Count > 0
                    ? label + " (" + string.Join(";", patterns) + ")|" + string.Join(";", patterns) + "|All files (*.*)|*.*"
                    : "All files (*.*)|*.*";

                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = string.IsNullOrWhiteSpace(title) ? "Choose files" : title.Trim(),
                    Filter = filter,
                    Multiselect = true,
                    CheckFileExists = true,
                };
                bool? picked = dialog.ShowDialog();
                if (picked != true || dialog.FileNames == null) return new List<string>();
                return new List<string>(dialog.FileNames);
            }
            catch { return new List<string>(); }
        }

        public void AddTrayItems(IEnumerable<TrayItem> items)
        {
            if (items == null) return;
            foreach (TrayItem item in items)
            {
                TrayItems.Add(item);
                if (_initLedger != null) _initLedger.Tray.Add(item);   // undone if this Init throws (F344)
            }
        }

        // Which module contributed which pane.
        //
        // BACKLOG.md carried this as "needs a module id on OptionsPane, which is a contract change and
        // therefore a host release". It is not: AddOptionsPane is documented to be called from Init
        // ("---- contributions (register in Init) ----", PluginApi.cs), ModuleHost knows exactly which
        // module it is initialising at that moment, and so the host can record the pair on its own side
        // of the wire. OptionsPane is untouched and no module changes.
        //
        // The shape is the one this class already uses for module-supplied delegates -- see Responder and
        // SpeechResponder above, both of which pair a ModuleId with a callback.
        //
        // Reference equality on purpose: OptionsPane overrides neither Equals nor GetHashCode, and two
        // panes that happen to carry the same Title are still two panes.
        private readonly Dictionary<OptionsPane, string> _paneOwners =
            new Dictionary<OptionsPane, string>((IEqualityComparer<OptionsPane>)ReferenceEqualityComparer.Instance);
        private string _initialisingModuleId;

        /// <summary>
        /// What a module contributed inside its Init, so an Init that THROWS after contributing can be undone
        /// (F344). Without this the loader recorded the failure and unloaded the context while the tray
        /// items, panes, responders, hotkeys and event handlers the module had already registered stayed
        /// live: the Modules pane said "failed to load" and the module kept answering pokes. No in-tree
        /// module can reach it; the isolation promise at the top of ModuleHost is for the ones we do not
        /// own. Entries are removed by IDENTITY, never by count, because AddResponder re-sorts its lists.
        /// </summary>
        private sealed class InitLedger
        {
            public readonly List<TrayItem> Tray = new List<TrayItem>();
            public readonly List<OptionsPane> Panes = new List<OptionsPane>();
            public readonly List<IDisposable> Registrations = new List<IDisposable>();
            public readonly List<Action> Undo = new List<Action>();
        }
        private InitLedger _initLedger;
        private void Ledger(Action undo) { if (_initLedger != null && undo != null) _initLedger.Undo.Add(undo); }

        /// <summary>Set by ModuleHost around a module's Init so contributions made inside it can be
        /// attributed, and recorded for rollback. Null outside that window, which is the honest answer for
        /// a pane registered late.</summary>
        internal void BeginModuleInit(string moduleId) { _initialisingModuleId = moduleId; _initLedger = new InitLedger(); }
        internal void EndModuleInit() { _initialisingModuleId = null; _initLedger = null; }

        /// <summary>Undo everything the module registered inside the Init window that just threw, then close
        /// the window. ModuleHost calls this in place of EndModuleInit when Init did not return.</summary>
        internal void RollBackModuleInit()
        {
            InitLedger ledger = _initLedger;
            string id = _initialisingModuleId;
            _initLedger = null;   // nothing the rollback itself does is recorded
            if (ledger != null)
            {
                foreach (TrayItem t in ledger.Tray) TrayItems.Remove(t);
                foreach (OptionsPane p in ledger.Panes) { OptionsPanes.Remove(p); _paneOwners.Remove(p); }
                foreach (IDisposable r in ledger.Registrations) { try { r.Dispose(); } catch { } }
                foreach (Action undo in ledger.Undo) { try { undo(); } catch { } }
                int undone = ledger.Tray.Count + ledger.Panes.Count + ledger.Registrations.Count + ledger.Undo.Count;
                if (undone > 0)
                    Log(id, "Init threw after contributing; " + undone + " contribution(s) were rolled back so the failed module holds nothing");
            }
            EndModuleInit();
        }

        /// <summary>The id of the module that contributed <paramref name="pane"/>, or null for a pane the
        /// HOST built (Preferences) or one registered outside Init. Callers must treat null as "no
        /// narrowing available" rather than as an error.</summary>
        internal string ModuleOwningPane(OptionsPane pane)
        {
            string id;
            if (pane != null && _paneOwners.TryGetValue(pane, out id)) return id;
            return null;
        }

        public void AddOptionsPane(OptionsPane pane)
        {
            if (pane == null) return;
            OptionsPanes.Add(pane);
            if (!string.IsNullOrEmpty(_initialisingModuleId)) _paneOwners[pane] = _initialisingModuleId;
            if (_initLedger != null) _initLedger.Panes.Add(pane);   // undone if this Init throws (F344)
        }

        // ModuleDataDirectory(string), the public mkdir wrapper over ModuleDataDir, sat here until 2026-09-30
        // (RA-282). Its one caller was PendingModuleRemovals, which F352 moved onto the path-only form below
        // precisely because a removal must not create the folder it is about to delete; nothing else in the
        // tree, tests included, read it, and its summary still described the caller it had lost.

        /// <summary>Where a module's data directory WOULD be, without creating it. ModuleDataDir has a
        /// mkdir side effect, which is wrong for a containment test: asking "is this path inside module
        /// X's folder?" must not bring that folder into existence, least of all while refusing.</summary>
        internal static string ModuleDataDirectoryPath(string moduleId)
        {
            return Path.Combine(AppPaths.DataRoot, "modules", SafeId(moduleId));
        }

        private static string ModuleDataDir(string moduleId)
        {
            string dir = Path.Combine(AppPaths.DataRoot, "modules", SafeId(moduleId));
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
        /// <summary>The folder-name form of a module id, shared with PendingModuleRemovals so a removal deletes
        /// exactly the data directory GetStorage handed out. An id of letters, digits, '-' and '_' is its own folder name, as
        /// it always was (all eight published modules). Any other id gets the old mapped name plus a short hash of the id
        /// itself (N-audit-1106-233, owner decision (a), revised 2026-11-28): the mapping alone sent 'com.example.x' and
        /// 'com_example.x' to one folder, so two modules shared storage and uninstalling one deleted the other's data. The
        /// hash follows a '.', which is outside the plain alphabet, so a hashed name can never be any plain id's own folder.
        /// Nothing is moved: the old shared folder stays where it is (ModuleHost.NoteLegacyDataFolders logs it).</summary>
        internal static string SafeId(string id)
        {
            string legacy = LegacySafeId(id);
            if (string.IsNullOrWhiteSpace(id) || string.Equals(legacy, id, StringComparison.Ordinal)) return legacy;
            byte[] hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                hash = sha.ComputeHash(Encoding.UTF8.GetBytes(id.Trim().ToLowerInvariant()));
            return legacy + "." + BitConverter.ToString(hash, 0, 4).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>The folder name every id got before N-audit-1106-233: each character outside letters, digits, '-' and '_'
        /// as '_'. Distinct ids could share it.</summary>
        internal static string LegacySafeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "_";
            var sb = new StringBuilder();
            foreach (char c in id) sb.Append((char.IsLetterOrDigit(c) || c == '-' || c == '_') ? c : '_');
            return sb.ToString();
        }

        private sealed class Noop : IDisposable { public void Dispose() { } }
        private sealed class Remover : IDisposable
        {
            private Action _a;
            public Remover(Action a) { _a = a; }
            public void Dispose() { Action a = _a; _a = null; if (a != null) a(); }
        }
        private sealed class ModuleStorage : IModuleStorage
        {
            public ModuleStorage(string dir) { DataDirectory = dir; }
            public string DataDirectory { get; private set; }
        }
        /// <summary>
        /// A module's settings.json. Since the AgentBroker 1.10.5 marathon (lane H, N-audit-1106-234) a save goes through
        /// AtomicFile and a damaged file is kept. Save used File.WriteAllText, which truncates the file in place, so a failed
        /// or interrupted save left it half-written; and Load swallowed a read failure and returned an empty dictionary, so the
        /// next Save overwrote the damaged file and every setting of the module was gone, with no line in any log. Now a file
        /// that exists but does not parse is moved aside to settings.json.corrupt-&lt;utc&gt; (and logged) before the first save
        /// writes a new one; a file that cannot be opened is left where it is and the save refused (H-6); a handle whose load
        /// failed merges only the keys it Set over a file that reads as
        /// healthy again at save time (H-10), and logs that once; and a save lands whole or not at all. Two handles are still
        /// two dictionaries: outside that repair, the last Save wins. Internal for --module-host-selftest.
        ///
        /// Round 2 (X1's audit H-r1 and the lead's review): every handle for one path takes the same in-process lock across
        /// Load and the whole of Save, so two handles cannot interleave a check with another's move or write (H-2); a file
        /// counts as absent only when the read says not found, so a file this account cannot open is a failed load, not an
        /// empty one (H-3); a file that cannot be opened at save time is left alone instead of being moved aside as damaged
        /// (H-6); and the failed-load guard is lifted only by a write that landed (H-1). Writers in OTHER processes (a second
        /// companion, an installer) are not serialized by this lock: the atomic replacement still keeps each write whole.
        ///
        /// A file that exists and could not be loaded is also said once per file per session in the module's own log (the
        /// burn-down's N-audit-1106-234 fix, ported at the master merge), because this class sets it aside only at the next
        /// save.
        /// </summary>
        internal sealed class ModuleSettings : IModuleSettings
        {
            /// <summary>One lock object per canonical full path (OrdinalIgnoreCase), shared by every handle for that path. One
            /// entry per module settings file this process ever opened, so it stays as small as the module list.</summary>
            private static readonly Dictionary<string, object> PathLocks = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            /// <summary>Test seam for --module-host-selftest: called inside Save, under the path's lock, after the file's state
            /// has been read and before anything is moved or written. Null outside the self-test.</summary>
            internal static Action<string> BetweenCheckAndWriteForSelfTest;
            /// <summary>Test seams for --module-host-selftest (N-bd-int-w3-14): called inside Save immediately before it asks for
            /// the path's lock, and as the first statement once it holds it. Nothing between the two but the lock itself can
            /// wait, so the serialization check tells a save that asked and is blocked from one that got the lock, instead of
            /// timing a window. Null outside the self-test.</summary>
            internal static Action<string> BeforeLockForSelfTest;
            internal static Action<string> InsideLockForSelfTest;
            /// <summary>Test seam for --module-host-selftest: stands in for the atomic write. Null outside the self-test.</summary>
            internal static Func<string, string, bool> WriteForSelfTest;
            /// <summary>Files already reported this session, so a module that asks for its settings on every use
            /// writes one line, not one per call.</summary>
            private static readonly HashSet<string> ReportedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            private readonly string _path;
            private readonly object _lock;
            private readonly Dictionary<string, string> _d;
            /// <summary>The file existed at Load and could not be read, opened or parsed.</summary>
            private bool _loadFailed;
            /// <summary>Every key this handle has Set since it was made: what a merge over a file that reads healthy again
            /// applies (H-10), and nothing else.</summary>
            private readonly HashSet<string> _setKeys = new HashSet<string>(StringComparer.Ordinal);
            /// <summary>Whether the failed-load guard is still on, for --module-host-selftest (H-9).</summary>
            internal bool LoadFailedForSelfTest { get { lock (_lock) return _loadFailed; } }
            public ModuleSettings(string path) : this(path, null) { }
            internal ModuleSettings(string path, Action<string> log)
            {
                _path = path;
                _lock = LockFor(path);
                bool damaged;
                lock (_lock) _d = Load(path, out _loadFailed, out damaged);
                if (_loadFailed && log != null && FirstReport(path))
                    Report(log, damaged
                        ? "settings.json is damaged and could not be read, so this module starts from its default settings; if it is still damaged at the module's next save it is kept beside it as settings.json.corrupt-<utc>."
                        : "settings.json could not be read (locked or denied), so this module starts from its default settings this time; the file is left as it is.");
            }
            public string Get(string key, string fallback) { string v; return _d.TryGetValue(key, out v) ? v : fallback; }
            // Parsed with the invariant culture (F-A18, host 1.14.0), as ModuleKit's MemoryModuleSettings and FakeModuleSettings
            // do. The in-tree writers store integers in it: the options pane for every Int field (PaneView.ClampIfBounded,
            // from 1.14.0; before that it stored some typed text raw, sv-SE's own U+2212 minus in a field with no range, and
            // an ASCII hyphen the current culture rejected in ar-*, he, fa, ur, ckb, ks, lrc and mzn), ModuleKit's
            // SpeechStyleSettings and AgentBroker's BrokerSettings. A module may write its own integers in any form; the two
            // parses differ only in their sign symbols. The current culture rejected the ASCII "-7" in ar-EG, fa-IR and he-IL.
            // --hardening-selftest reads one back under five cultures.
            public int GetInt(string key, int fallback)
            {
                string v; int n;
                return (_d.TryGetValue(key, out v) && int.TryParse(v, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out n)) ? n : fallback;
            }
            public bool GetBool(string key, bool fallback) { string v; bool b; return (_d.TryGetValue(key, out v) && bool.TryParse(v, out b)) ? b : fallback; }
            public void Set(string key, string value) { _d[key] = value ?? ""; _setKeys.Add(key); }
            public bool Save()
            {
                try
                {
                    Action<string> asking = BeforeLockForSelfTest;
                    if (asking != null) asking(_path);
                    lock (_lock)
                    {
                        Action<string> inside = InsideLockForSelfTest;
                        if (inside != null) inside(_path);
                        if (_loadFailed)
                        {
                            // Decided by the file as it is NOW, not as Load found it (the lead's ruling Q4, revised by H-10):
                            // absent -> write; damaged now -> move it aside (a failed move writes nothing), then write; cannot be
                            // opened -> refuse and write nothing (H-6); readable again -> merge this handle's own changes over
                            // it (below). "Readable again" is a load that failed transiently, and it is the second of two
                            // handles that loaded the same damaged file, after the first one's save.
                            FileState now;
                            Dictionary<string, string> onDisk = Read(_path, out now);
                            if (now == FileState.CannotTell) return false;
                            Action<string> seam = BetweenCheckAndWriteForSelfTest;
                            if (seam != null) seam(_path);
                            if (now == FileState.Healthy)
                            {
                                // Readable again (H-10, which supersedes Q4's refusal): what is on disk now is kept and only the
                                // keys this handle Set are applied over it. Refusing forever lost the user's edits silently at
                                // the next launch for every module that ignores Save's bool, and writing this handle's own
                                // dictionary would drop every key it never loaded.
                                foreach (string key in _setKeys) onDisk[key] = _d[key];
                                if (!Write(_path, JsonSerializer.Serialize(onDisk))) return false;
                                _d.Clear();
                                foreach (KeyValuePair<string, string> kv in onDisk) _d[kv.Key] = kv.Value;
                                _loadFailed = false;
                                try
                                {
                                    DiagnosticLog.Write(LogCategory.Modules, "warning", null, "module settings could not be read when this handle " +
                                        "opened them and read healthy again at save time; " + _setKeys.Count + " changed key(s) were merged into the file: " + _path);
                                }
                                catch { }
                                return true;
                            }
                            if (now == FileState.Damaged && !SetAside(_path)) return false;
                        }
                        bool written = Write(_path, JsonSerializer.Serialize(_d));
                        // Only a write that landed lifts the guard (H-1): after a set-aside whose write failed, a healthy file
                        // restored in the meantime is merged over by the next save (H-10), never replaced by this handle's values.
                        if (written) _loadFailed = false;
                        return written;
                    }
                }
                catch { return false; }
            }
            private static object LockFor(string path)
            {
                string key;
                try { key = Path.GetFullPath(path); } catch { key = path ?? ""; }
                lock (PathLocks)
                {
                    object gate;
                    if (!PathLocks.TryGetValue(key, out gate)) PathLocks[key] = gate = new object();
                    return gate;
                }
            }
            private static bool Write(string path, string json)
            {
                Func<string, string, bool> seam = WriteForSelfTest;
                return seam != null ? seam(path, json) : DesktopAICompanion.ModuleKit.AtomicFile.TryWriteAllText(path, json, null);
            }
            private static Dictionary<string, string> Load(string path, out bool failed, out bool damaged)
            {
                damaged = false;
                FileState state;
                Dictionary<string, string> values = Read(path, out state);
                failed = state != FileState.Absent && state != FileState.Healthy;
                damaged = state == FileState.Damaged;
                return values ?? new Dictionary<string, string>();
            }
            private enum FileState { Absent, Healthy, Damaged, CannotTell }
            /// <summary>
            /// The file as it is now. The read itself is the probe (H-3): File.Exists answers false for a file this account may
            /// not read the attributes of, so only a not-found answer counts as absent. A read that fails any other way is
            /// CannotTell, never Damaged (H-6): only content that does not parse is damaged, and only damage is moved aside.
            /// </summary>
            private static Dictionary<string, string> Read(string path, out FileState state)
            {
                string json;
                try { json = File.ReadAllText(path); }
                catch (FileNotFoundException) { state = FileState.Absent; return null; }
                catch (DirectoryNotFoundException) { state = FileState.Absent; return null; }
                catch (IOException) { state = FileState.CannotTell; return null; }
                catch (UnauthorizedAccessException) { state = FileState.CannotTell; return null; }
                catch { state = FileState.CannotTell; return null; }
                try { var parsed = Parse(json); state = FileState.Healthy; return parsed; }
                // The lead's ruling R2-Q1: only content the JSON reader rejects is damaged. Any other exception while parsing (a
                // resource or serializer failure) says nothing about the content, so it is CannotTell: refuse, move nothing.
                catch (JsonException) { state = FileState.Damaged; return null; }
                catch { state = FileState.CannotTell; return null; }
            }
            private static Dictionary<string, string> Parse(string json)
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();
            }
            /// <summary>Move a settings file whose content does not parse to settings.json.corrupt-&lt;utc&gt;, with a -N suffix on a
            /// same-millisecond collision. False when it could not be moved, so the caller leaves it in place and writes nothing.</summary>
            private static bool SetAside(string path)
            {
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
                for (int n = 0; n < 16; n++)
                {
                    string target = path + ".corrupt-" + stamp + (n == 0 ? "" : "-" + n);
                    if (File.Exists(target)) continue;
                    try { File.Move(path, target); }
                    catch { if (File.Exists(target)) continue; return false; }
                    try
                    {
                        DiagnosticLog.Write(LogCategory.Modules, "warning", null,
                            "module settings could not be parsed and were kept as " + Path.GetFileName(target) + "; a replacement will be attempted: " + path);
                    }
                    catch { }
                    return true;
                }
                return false;
            }
            private static bool FirstReport(string path)
            {
                lock (ReportedPaths) return ReportedPaths.Add(path ?? "");
            }
            private static void Report(Action<string> log, string message)
            {
                if (log == null) return;
                try { log(message); } catch { }
            }
        }
    }

    /// <summary>Opaque per-pet handle over a FormCompanion, as seen by modules.</summary>
    internal sealed class CompanionHandle : ICompanion
    {
        private readonly FormCompanion _pet;
        public CompanionHandle(FormCompanion pet, int id) { _pet = pet; Id = id; }
        public int Id { get; private set; }
        public bool IsBusy { get { return _pet != null && _pet.IsBusy; } }
        public string TypeId { get { return _pet != null ? _pet.PetTypeId : ""; } }
        internal FormCompanion Pet { get { return _pet; } }
    }

    /// <summary>
    /// ICompanionManager over StartUp's pet orchestration plus the on-disk pet library. The host keeps owning the
    /// persisted mix, the per-pet preferences, the active-pet id and the MAX_SHEEPS cap; this bridge only
    /// exposes the verbs, so the Pets capability can live in a module. Every call is best-effort and never
    /// throws into a module.
    /// </summary>
    internal sealed class CompanionManagerBridge : ICompanionManager, ICompanionPackPreview, ICompanionInstallNew, ICompanionAuthoringInstall
    {
        private readonly StartUp _startUp;
        private readonly CompanionHost _host;
        internal CompanionManagerBridge(StartUp startUp, CompanionHost host) { _startUp = startUp; _host = host; }

        public int MaxCompanions { get { return StartUp.MAX_SHEEPS; } }
        public bool IsAtMax { get { return _startUp != null && _startUp.IsAtMaxPets; } }

        public string CompanionsDirectory
        {
            get { try { return AppPaths.LibraryPetsDirectory ?? ""; } catch { return ""; } }
        }

        public IReadOnlyList<CompanionTypeInfo> InstalledTypes()
        {
            // Best effort, as this frozen member always was: what could be read, never null. A module that must know the list
            // is whole asks TryInstalledTypes (ICompanionInstallNew).
            string error;
            return ListTypesFrom(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory, out error);
        }

        public bool TryInstalledTypes(out IReadOnlyList<CompanionTypeInfo> types, out string error)
        {
            types = InstalledTypesFrom(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory, out error);
            return types != null;
        }

        /// <summary>
        /// The installed types over two given roots (the window self-test's scratch corpus), or null when a root that exists
        /// could not be listed or the walk failed: a failure, never a shorter list (Codex's third look at N-audit-1106-309,
        /// P1 3, which found a partial list read as proof that an id was free). Each type carries its own pack facts
        /// (1.10.0), read where staging would read its file (CompanionCatalog.InstalledPackFacts: library first), through
        /// the same cached header read the pack index uses, so the answer cannot drift from what the index holds. The
        /// built-in default declares no pack.
        /// </summary>
        internal static IReadOnlyList<CompanionTypeInfo> InstalledTypesFrom(string bundledRoot, string libraryRoot)
        {
            string error;
            return InstalledTypesFrom(bundledRoot, libraryRoot, out error);
        }

        /// <summary><see cref="InstalledTypesFrom(string, string)"/> with the reason for a null.</summary>
        internal static IReadOnlyList<CompanionTypeInfo> InstalledTypesFrom(string bundledRoot, string libraryRoot, out string error)
        {
            List<CompanionTypeInfo> list = ListTypesFrom(bundledRoot, libraryRoot, out error);
            return error == null ? list : null;
        }

        /// <summary>The walk: every type it could read, and in <paramref name="error"/> why the list is not whole (null when
        /// it is). No path in the reason: a module may log it.</summary>
        private static List<CompanionTypeInfo> ListTypesFrom(string bundledRoot, string libraryRoot, out string error)
        {
            var list = new List<CompanionTypeInfo>();
            error = null;
            try
            {
                string unlisted;
                foreach (CompanionCatalog.CompanionInfo p in CompanionCatalog.EnumerateFrom(bundledRoot, libraryRoot, true, out unlisted))
                {
                    PackHeaderFacts facts = p.IsBuiltIn ? null : CompanionCatalog.InstalledPackFacts(p.Id, libraryRoot, bundledRoot);
                    list.Add(new CompanionTypeInfo
                    {
                        TypeId = p.IsBuiltIn ? CompanionCatalog.BuiltInPetId : (p.Id ?? ""),
                        DisplayName = p.DisplayName,
                        IsBuiltIn = p.IsBuiltIn,
                        PackId = facts != null ? facts.PackId : null,
                        PackMember = facts != null ? facts.Member : null,
                        PackRole = facts != null ? facts.Role : null,
                        PackHidden = facts != null && facts.Hidden,
                    });
                }
                if (unlisted != null)
                    error = "The " + (unlisted == "bundled" ? "companions folder beside the app" : "companion library") + " could not be listed.";
            }
            catch (Exception ex) { error = "The installed companions could not be listed: " + ex.Message; }
            return list;
        }

        public bool TryReadTypeXml(string typeId, out string animationsXml, out string error)
        {
            animationsXml = null;
            error = null;
            // The base resolver owns the id safety check and the library -> bundled -> built-in lookup, so the
            // module never touches the host's folder layout (and cannot reach the bundled/beside-exe root).
            try { return CompanionCatalog.TryReadPetXml(typeId, out animationsXml, out error); }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public IReadOnlyList<CompanionCount> OnScreenMix()
        {
            var list = new List<CompanionCount>();
            try
            {
                if (_startUp != null)
                    foreach (CompanionCountEntry e in _startUp.OnScreenMix())
                        list.Add(new CompanionCount { TypeId = e.Id ?? "", Count = e.Count });
            }
            catch { }
            return list;
        }

        public bool SpawnOne(string typeId)
        {
            try { return _startUp != null && _startUp.AddPetFromTray(typeId ?? ""); }
            catch { return false; }
        }

        public bool RemoveOne(string typeId)
        {
            try { return _startUp != null && _startUp.RemoveOnePet(typeId ?? ""); }
            catch { return false; }
        }

        public bool ValidateXml(string animationsXml, out string error)
        {
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(animationsXml)) { error = "No pet XML was supplied."; return false; }
                XmlData.RootNode parsed;
                return CompanionXmlValidator.TryParse(animationsXml, out parsed, out error);
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public ICompanionPreview SpawnPreview(string animationsXml, out string error)
        {
            error = null;
            try
            {
                if (_startUp == null) { error = "No pet runtime."; return null; }
                FormCompanion pet = _startUp.SpawnPreviewPet(animationsXml, out error);
                if (pet == null) return null;
                return new PreviewHandle(_startUp, _host, pet);
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        public ICompanionPreview SpawnPackPreview(IReadOnlyDictionary<string, string> memberXmlByKey, string mainKey, out string error)
        {
            error = null;
            try
            {
                if (_startUp == null) { error = "No pet runtime."; return null; }
                string previewId;
                FormCompanion pet = _startUp.SpawnPackPreviewPet(memberXmlByKey, mainKey, out previewId, out error);
                if (pet == null) return null;
                return new PackPreviewHandle(_startUp, _host, pet, previewId);
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        public bool InstallType(string typeId, string animationsXml, out string error)
        {
            error = null;
            try
            {
                byte[] bytes = TypeBytes(typeId, animationsXml, out error);
                if (bytes == null) return false;

                string directory = CompanionProvenance.SafeLibraryDirectory(typeId);
                Directory.CreateDirectory(directory);
                SecureDownload.WriteAllBytesAtomic(Path.Combine(directory, "animations.xml"), bytes);
                // The file under this id is now a DIFFERENT pet (F249, F336): the name the tray shows and
                // the icon and counts the Companions pane shows are cached per id for the process lifetime,
                // and Companion Studio suggests the opened pet's own folder as the install id, so editing
                // an installed pet and pressing Install kept every surface on the old one. Forget reaches
                // all three caches. Then the copies on screen are swapped onto the new definition, as the
                // pane's download already does; Deferred and NeedsRestart are not failures of the install.
                CompanionCatalog.Forget(typeId);
                if (_startUp != null)
                {
                    int reloaded; string reloadError;
                    try { _startUp.ReloadPetType(typeId, out reloaded, out reloadError); } catch { }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>The id and document InstallType and InstallNewType both write: the bytes, or null with the reason.</summary>
        private static byte[] TypeBytes(string typeId, string animationsXml, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(typeId) || !SecureDownload.IsSafeId(typeId))
            { error = "Unsafe pet id."; return null; }
            if (string.IsNullOrWhiteSpace(animationsXml)) { error = "No pet data."; return null; }

            // Strip a leading BOM/whitespace so an authored string and a decoded download behave the same.
            string xml = animationsXml.TrimStart('﻿', ' ', '\t', '\r', '\n');
            byte[] bytes = new UTF8Encoding(false).GetBytes(xml);
            if (bytes.Length > CompanionXmlValidator.MaximumXmlBytes) { error = "Pet file too large."; return null; }

            // Never trust the caller: validate structure before anything lands on disk.
            XmlData.RootNode parsed;
            string validationError;
            if (!CompanionXmlValidator.TryParse(xml, out parsed, out validationError))
            { error = validationError; return null; }
            return bytes;
        }

        public bool InstallNewType(string typeId, string animationsXml, out string error)
        {
            error = null;
            try
            {
                byte[] bytes = TypeBytes(typeId, animationsXml, out error);
                if (bytes == null) return false;
                if (!CreateTypeFile(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory, typeId, bytes, out error)) return false;
                // As InstallType: Forget reaches the per-id caches, and a copy still on screen under this id (an uninstalled
                // type's copies keep running until removed) is swapped onto the new definition.
                CompanionCatalog.Forget(typeId);
                if (_startUp != null)
                {
                    int swapped; string swapError;
                    try { _startUp.ReloadPetType(typeId, out swapped, out swapError); } catch { }
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public bool InspectInstallTarget(string typeId, out string currentSha256, out string error)
        {
            currentSha256 = null;
            try
            {
                string kept;
                return StudioTypeFile(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory, typeId, null, null,
                    out currentSha256, out kept, out error);
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public bool InstallInspectedType(string typeId, string animationsXml, string expectedSha256, out string keptFile, out string error)
        {
            keptFile = null;
            try
            {
                byte[] bytes = TypeBytes(typeId, animationsXml, out error);
                if (bytes == null) return false;
                return InstallInspectedBytes(AppPaths.BundledPetsDirectory, AppPaths.LibraryPetsDirectory, typeId, bytes, expectedSha256,
                    id =>
                    {
                        if (_startUp == null) return;
                        int reloaded; string reloadError;
                        try { _startUp.ReloadPetType(id, out reloaded, out reloadError); } catch { }
                    },
                    out keptFile, out error);
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary><see cref="InstallInspectedType"/> after its XML check, over the roots and reload given: the self-test's
        /// seam onto the public route's cache and reload decisions.</summary>
        internal static bool InstallInspectedBytes(string bundledRoot, string libraryRoot, string typeId, byte[] bytes, string expectedSha256,
            Action<string> reload, out string keptFile, out string error, CatalogWriteHooks testHooks = null)
        {
            string current;
            bool draftWritten;
            bool installed = StudioTypeFile(bundledRoot, libraryRoot, typeId, bytes, expectedSha256, out current, out keptFile,
                out draftWritten, out error, testHooks);
            // Whenever this operation wrote the draft, the cached name, icon and counts are stale, a later failure included
            // (Codex F's review of 4bbf4a66): only a successful install reloads.
            if (installed || draftWritten || keptFile != null) CompanionCatalog.Forget(typeId);
            if (!installed) return false;
            if (reload != null) reload(typeId);
            return true;
        }

        // Null content inspects the destination. On the later write, ownership and the exact approved bytes
        // must still agree. The modal question runs between these calls, outside the library lease.
        internal static bool StudioTypeFile(string bundledRoot, string libraryRoot, string typeId, byte[] bytes, string expectedSha256,
            out string currentSha256, out string keptFile, out string error, CatalogWriteHooks testHooks = null)
        {
            bool draftWritten;
            return StudioTypeFile(bundledRoot, libraryRoot, typeId, bytes, expectedSha256, out currentSha256, out keptFile,
                out draftWritten, out error, testHooks);
        }

        /// <summary>As above; <paramref name="draftWritten"/> is true once the replacement wrote the draft, whatever
        /// happened after it.</summary>
        internal static bool StudioTypeFile(string bundledRoot, string libraryRoot, string typeId, byte[] bytes, string expectedSha256,
            out string currentSha256, out string keptFile, out bool draftWritten, out string error, CatalogWriteHooks testHooks)
        {
            currentSha256 = null;
            keptFile = null;
            draftWritten = false;
            error = null;
            try
            {
                if (!SecureDownload.IsSafeId(typeId))
                { error = "Unsafe companion id '" + typeId + "'."; return false; }
                if (string.IsNullOrEmpty(libraryRoot)) { error = "There is no companion library to install into."; return false; }
                using (IDisposable lease = CatalogTickInstall.AcquireLease(libraryRoot))
                {
                    if (lease == null) { error = CatalogTickInstall.BusyText; return false; }
                    if (string.Equals(typeId, CompanionCatalog.BuiltInPetId, StringComparison.OrdinalIgnoreCase))
                    { error = "'" + typeId + "' is built in. Choose another id."; return false; }
                    if (!string.IsNullOrEmpty(bundledRoot))
                    {
                        CatalogFolderOpen bundled = CatalogFiles.OpenFolder(bundledRoot, typeId);
                        using (bundled.Folder)
                        {
                            if (bundled.Folder != null) { error = "'" + typeId + "' is bundled with the app. Choose another id."; return false; }
                            if (bundled.Result != CatalogActResult.AlreadyAbsent) { error = "'" + typeId + "': " + bundled.Reason; return false; }
                        }
                    }
                    CatalogRecordRead own = CatalogTickInstall.ReadRecord(typeId, libraryRoot);
                    CatalogEntryKind catalog = CatalogTickInstall.KindOfRead(typeId, libraryRoot, own);
                    if (catalog.Kind != CatalogKind.NotCatalog)
                    {
                        if (catalog.Kind == CatalogKind.Damaged && own.Status != CatalogRecordStatus.Valid)
                        {
                            string reason = "the catalog status of its folder or pack could not be verified";
                            if (catalog.ReadableStandIn != null) reason = "its folder contains a file named " + catalog.ReadableStandIn;
                            else if (own.Damaged) reason = "its catalog record could not be verified";
                            error = "Studio cannot use '" + typeId + "' because " + reason + ". Choose another id.";
                        }
                        // N-petstudio-legacy-stamp-refusal-01 (hostfu-1209): a readable catalog stamp with no record is what
                        // refuses the id, and any readable file of that name is one, so the answer names the file; only a
                        // validated record says the folder belongs to a catalog install.
                        else if (catalog.Kind == CatalogKind.Legacy)
                            error = "Studio cannot use '" + typeId + "' because its folder contains a catalog stamp file named " +
                                CatalogTickInstall.StampFileName + ". Choose another id.";
                        else error = "'" + typeId + "' belongs to a catalog install. Choose another id.";
                        return false;
                    }
                    string changed = "'" + typeId + "' changed while you were deciding. Review it and try Install again.";
                    CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, typeId);
                    if (open.Result == CatalogActResult.AlreadyAbsent)
                    {
                        if (bytes == null) return true;
                        if (expectedSha256 != null) { error = changed; return false; }
                        return CreateTypeFile(bundledRoot, libraryRoot, typeId, bytes, out error);
                    }
                    if (open.Folder == null) { error = "'" + typeId + "': " + open.Reason; return false; }
                    using (CatalogFolder folder = open.Folder)
                    {
                        CatalogFileObservation observed = folder.Observe(CatalogTickInstall.FileName);
                        if (observed.State != CatalogFileState.Hashed)
                        { error = "The folder for '" + typeId + "' already exists, and its animations.xml is " + observed + ". Choose another id."; return false; }
                        currentSha256 = observed.Hash;
                        if (bytes == null) return true;
                        if (!string.Equals(expectedSha256, currentSha256, StringComparison.Ordinal))
                        { error = changed; return false; }
                        CatalogAct write = folder.WriteIfUnchanged(CatalogTickInstall.FileName, bytes, observed, false, testHooks);
                        keptFile = write.Kept;
                        // The target read back as the draft even when the displaced bytes then went unaccounted for (a
                        // Conflict with no kept name), so the caller's cache must still go (Codex F's review of 93a95ee9).
                        draftWritten = write.Result == CatalogActResult.Done || write.TargetWritten;
                        // A replace whose read-back found other bytes than the draft (a third version) still changed the
                        // canonical file, so the cached name is wrong whatever became of the draft. Nothing else reports it
                        // when the displaced bytes are gone too (no kept name), so it is forgotten here (Codex F's review of
                        // 1bd6e115). The install still fails and nothing reloads.
                        if (write.Result == CatalogActResult.Conflict && !write.TargetWritten) CompanionCatalog.Forget(typeId);
                        if (write.Result != CatalogActResult.Done) { error = "'" + typeId + "': " + write; return false; }
                        // An external editor can change the target after the last check and before File.Replace.
                        // Check what the replace actually displaced before reloading the companion.
                        string wrote = "Your draft was written to '" + typeId + "/" + CatalogTickInstall.FileName + "'. ";
                        if (keptFile == null)
                        { error = wrote + "The host could not locate the displaced file. Studio did not request a reload."; return false; }
                        CatalogFileObservation displaced = folder.Observe(keptFile);
                        if (!observed.SameAs(displaced))
                        {
                            error = wrote + "The displaced file was kept as '" + keptFile + "' in the same folder. "
                                + (displaced.State == CatalogFileState.Hashed ? "It differs from the version you approved."
                                      : "Its contents could not be verified (" + displaced + ").")
                                + " Studio did not request a reload. Review these files before installing again.";
                            return false;
                        }
                        // N-studio-replacement-copies-01: retention across both names. A verified replacement whose
                        // displaced bytes are still under the GUID-named backup found every numbered name taken
                        // (CatalogFiles.MaximumKept of them); the oldest numbered copy that can be proved gives up its name
                        // to them, so a type folder keeps at most MaximumKept copies, all numbered, and a successful
                        // replacement leaves no backup. A conflict above keeps everything.
                        if (!write.KeptUnverified && !keptFile.StartsWith(CatalogTickInstall.FileName + ".kept-", StringComparison.Ordinal))
                        {
                            string backup = keptFile;
                            CatalogDisplaced rotated = folder.KeepInOldestName(backup, CatalogTickInstall.FileName, observed.Hash, testHooks);
                            // A rename that lost or could not verify the displaced bytes, and an exhausted scan whose last
                            // look at them failed, are not an install: say what is known to remain and do not reload
                            // (Codex F's reviews of 57824811 and 4bbf4a66).
                            if (rotated.Missing)
                            {
                                keptFile = null;
                                error = RotationFailureText(wrote, backup, rotated);
                                return false;
                            }
                            keptFile = rotated.Name;
                            if (rotated.Unresolved)
                            {
                                error = RotationFailureText(wrote, backup, rotated);
                                return false;
                            }
                            // No numbered copy could be removed, and the bytes were proved again under the backup name: they
                            // stay there, one past the limit, and the success says so.
                            if (rotated.OverLimit)
                                error = "No kept copy could be removed to stay within " + CatalogFiles.MaximumKept
                                    + ", so the previous definition is kept as '" + keptFile + "' beyond that limit.";
                        }
                        return true;
                    }
                }
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>N-studio-replacement-copies-01: what Studio is told when the rotation after a written draft did not end as
        /// an install (<see cref="CatalogDisplaced.Missing"/> or <see cref="CatalogDisplaced.Unresolved"/>), null otherwise.
        /// Built from the outcome alone, so the self-test can check the wording of outcomes it does not induce, such as a
        /// rename whose final path then failed verification.</summary>
        internal static string RotationFailureText(string wrote, string backup, CatalogDisplaced rotated)
        {
            // The host's own action, named: earlier candidates may have been skipped, so the copy removed is not necessarily
            // the oldest (Codex F's review of 4bbf4a66), and another writer may have freed a name too, so a statement that
            // nothing was removed speaks only for the host (its review of 93a95ee9).
            string evicted = rotated.Evicted != null
                ? "To stay within " + CatalogFiles.MaximumKept + " kept copies the host removed the kept copy '" + rotated.Evicted + "'"
                : "The host removed no numbered copy";
            if (rotated.Missing)
                return wrote + evicted + ", and the previous definition could not be found under '" + backup
                    + "' (" + rotated.Reason + "). Studio did not request a reload. Review this folder before installing again.";
            if (!rotated.Unresolved) return null;
            // The name is where the bytes were last verified, not where they certainly are: a rename can complete and its
            // final path then fail verification (Codex F's review of 93a95ee9).
            return wrote + evicted + ". The previous definition was last verified as '" + rotated.Name
                + "' in the same folder, but where it is now and what it holds could not be verified (" + rotated.Reason
                + "). Studio did not request a reload. Review these files before installing again.";
        }

        /// <summary>
        /// Create <paramref name="typeId"/>'s library folder and its animations.xml, refusing (false, with the reason, nothing
        /// written) when the id is installed in any form: the built-in default's id, a folder of that name beside the exe, or
        /// a library folder of that name, with or without an animations.xml. Over two given roots, so the window self-test
        /// runs it on scratch folders (Codex's third look at N-audit-1106-309, P1 3).
        ///
        /// The folder is prepared under a private staging name beside the final one (a leading dot, which no listing takes
        /// for an id) and published by ONE directory move, which fails when the destination exists. So a success proves this
        /// call created the folder, and a folder another writer made at any point before the move, even after an absence
        /// check, is refused and left exactly as it is: never written into and never removed. On any failure only the
        /// staging folder is deleted. Until Codex's review b86f08aa this checked absence and then created the final folder
        /// and wrote into it, and Directory.CreateDirectory succeeds on a folder that already exists.
        /// </summary>
        internal static bool CreateTypeFile(string bundledRoot, string libraryRoot, string typeId, byte[] bytes, out string error)
        {
            return CreateTypeFile(bundledRoot, libraryRoot, typeId, bytes, null, out error);
        }

        /// <param name="beforePublish">The window self-test's seam: called with the final folder's path after the staging
        /// folder is ready and before the move, so another writer's folder can appear in between. Null in the product.</param>
        internal static bool CreateTypeFile(string bundledRoot, string libraryRoot, string typeId, byte[] bytes,
            Action<string> beforePublish, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(typeId) || !SecureDownload.IsSafeId(typeId)) { error = "Unsafe pet id."; return false; }
            if (string.IsNullOrEmpty(libraryRoot)) { error = "There is no companion library to install into."; return false; }
            string taken = "'" + typeId + "' is installed already, and a new install never writes over an installed companion.";
            if (string.Equals(typeId, CompanionCatalog.BuiltInPetId, StringComparison.OrdinalIgnoreCase)) { error = taken; return false; }
            string root = Path.GetFullPath(libraryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string directory = Path.GetFullPath(Path.Combine(root, typeId));
            if (!directory.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { error = "Companion path escapes the library."; return false; }
            if (!string.IsNullOrEmpty(bundledRoot) && Directory.Exists(Path.Combine(bundledRoot, typeId))) { error = taken; return false; }
            Directory.CreateDirectory(root);
            string staging = Path.Combine(root, "." + typeId + "." + Guid.NewGuid().ToString("N") + ".staging");
            bool published = false;
            try
            {
                Directory.CreateDirectory(staging);
                byte[] content = bytes ?? new byte[0];
                using (var file = new FileStream(Path.Combine(staging, "animations.xml"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(content, 0, content.Length);
                if (beforePublish != null) beforePublish(directory);
                Directory.Move(staging, directory);   // no replace: an existing destination throws, and is left as it is
                published = true;
                return true;
            }
            catch (Exception ex) { error = Directory.Exists(directory) || File.Exists(directory) ? taken : ex.Message; return false; }
            finally
            {
                if (!published) { try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { } }
            }
        }

        /// <summary>Why the module API refuses to uninstall <paramref name="typeId"/>: it was installed from the catalog
        /// (CatalogTickInstall.KindOf is anything but NotCatalog), so only the Companions pane's uninstall, which removes
        /// only the files the app can show it wrote, may remove it. Null for a Studio-created or hand-placed companion.</summary>
        internal static string CatalogRefusal(string typeId, string libraryRoot)
        {
            return CatalogRefusalForKind(typeId, CatalogTickInstall.KindOf(typeId, libraryRoot));
        }

        private static string CatalogRefusalForKind(string typeId, CatalogEntryKind kind)
        {
            if (kind.Kind == CatalogKind.NotCatalog) return null;
            return "“" + typeId + "” was installed from the catalog; uninstall it in Options, Companions, which removes only the files the app can show it wrote.";
        }

        // Self-test only: substitute a second fixture's identity when the two real handles already agree.
        // A real mismatch never consults this probe.
        internal static Func<string, string, string> AlternateInspectedIdentityForSelfTest;

        private static void DeleteConfirmedTree(CatalogFolder current)
        {
            if (current.IsDirectoryLink)
            {
                current.RemoveIfEmpty();
                return;
            }
            string unbound = current.Bind();
            if (unbound != null) throw new IOException(unbound);
            foreach (string child in Directory.GetFileSystemEntries(current.FinalPath))
            {
                if ((File.GetAttributes(child) & FileAttributes.Directory) != 0) Directory.Delete(child, true);
                else File.Delete(child);
            }
            current.RemoveIfEmpty();
        }

        /// <summary>
        /// The ONE delete of a whole companion folder (Codex B's round-two review): for a Studio-created or hand-placed
        /// companion only, decided and done under the companion library's lease (CatalogTickInstall.AcquireLease), so no
        /// install of another instance can be writing a catalog record that names the folder between the check and the
        /// delete. Null when the folder is gone (or was never there), otherwise why nothing was deleted: busy, or the folder
        /// is (now) a catalog install. The Companions pane's uninstall and the module API's UninstallType both use it.
        /// </summary>
        internal static string DeletePlainFolder(string typeId, string libraryRoot)
        {
            return DeletePlainFolder(typeId, libraryRoot, null);
        }

        /// <summary>The same, with <paramref name="beforeDelete"/> (the pane's: take the type's companions off the screen)
        /// called with the id under the lease, only once the folder is classified again and admitted, immediately before it
        /// is deleted: a busy or refused delete calls nothing (Codex B's review of d489e9b7).</summary>
        internal static string DeletePlainFolder(string typeId, string libraryRoot, Action<string> beforeDelete, string confirmedIdentity = null)
        {
            string directory = CompanionProvenance.SafeLibraryDirectory(typeId, libraryRoot);
            IDisposable lease = CatalogTickInstall.AcquireLease(libraryRoot);
            if (lease == null) return CatalogTickInstall.BusyText;
            using (lease)
            {
                if (confirmedIdentity != null)
                {
                    CatalogEntryKind kind = CatalogTickInstall.KindOfRemovalEntry(typeId, libraryRoot, CatalogFolderAccess.InspectRemoval,
                        out string inspectionFailure, out string classifiedIdentity);
                    if (inspectionFailure != null) return inspectionFailure;
                    string catalogRefusal = CatalogRefusalForKind(typeId, kind);
                    if (catalogRefusal != null) return catalogRefusal;
                    CatalogFolderOpen opened = CatalogFiles.OpenFolder(libraryRoot, typeId, CatalogFolderAccess.Remove);
                    using (CatalogFolder current = opened.Folder)
                    {
                        if (current == null) return opened.Reason;
                        if (!string.Equals(confirmedIdentity, current.Identity, StringComparison.Ordinal))
                            return CatalogFolder.IsLinkIdentity(confirmedIdentity)
                                ? "the companion link changed while you were deciding. Uninstall it again"
                                : "the companion folder changed while you were deciding. Uninstall it again";
                        var alternateIdentity = AlternateInspectedIdentityForSelfTest;
                        if (alternateIdentity != null && string.Equals(classifiedIdentity, current.Identity, StringComparison.Ordinal))
                            classifiedIdentity = alternateIdentity(typeId, classifiedIdentity) ?? classifiedIdentity;
                        if (!string.Equals(classifiedIdentity, current.Identity, StringComparison.Ordinal))
                            return "the companion folder changed while its catalog ownership was being checked. Uninstall it again";
                        beforeDelete?.Invoke(typeId);
                        DeleteConfirmedTree(current);
                        return null;
                    }
                }
                string refusal = CatalogRefusal(typeId, libraryRoot);
                if (refusal != null) return refusal;
                if (beforeDelete != null) beforeDelete(typeId);
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
                return null;
            }
        }

        public bool UninstallType(string typeId, out string error)
        {
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(typeId) || !SecureDownload.IsSafeId(typeId))
                { error = "Unsafe pet id."; return false; }
                // A catalog-installed companion (a pack member included) is uninstalled only by the proven-files rule,
                // in the Companions pane (N-shipped-shimeji-tick-01, design 2.5); this deletes Studio's and hand-placed ones,
                // through the one locked, re-classifying delete the pane's uninstall uses too.
                string refusal = DeletePlainFolder(typeId, AppPaths.LibraryPetsDirectory);
                if (refusal != null) { error = refusal; return false; }
                CompanionCatalog.Forget(typeId);   // the caches hold a pet that no longer exists (F249)
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // The library containment check is CompanionProvenance.SafeLibraryDirectory, shared with the Companions pane
        // (F337); the copy that sat here had already drifted from the pane's in its message text.
    }

    /// <summary>What a module without ModulePermissions.Companions gets: every verb refuses, nothing throws.</summary>
    internal sealed class DenyingCompanionManager : ICompanionManager, ICompanionPackPreview, ICompanionInstallNew, ICompanionAuthoringInstall
    {
        // "Companions", not "Pets": the flag was renamed by the 1.0.0 rebase and this string is the
        // `out string error` the ABI promises as the REASON, so an author who reads it greps the enum
        // for a member that does not exist. Corrected 2026-09-17.
        //
        // It names BOTH causes, because GetCompanionManager cannot tell them apart: ModuleDeclares reads
        // StartUp.AdmittedModules, and ModuleHost adds a module to that list only after its Init returns, so a
        // module that DID declare Companions and asks during its own Init is handed this instance too. The text
        // used to name only the first cause, which sent that author looking for a declaration already in place
        // (N-audit-1106-133). Refused: making the gate see the module whose Init is running, which would change
        // the answer of all four gated services (PlaySound, PlayNotificationSound, OpenLink too) at once.
        private const string Denied = "This module has not declared the Companions permission, or it asked during its own Init, before a declared permission takes effect: ask again once Init has returned.";
        public int MaxCompanions { get { return StartUp.MAX_SHEEPS; } }
        public bool IsAtMax { get { return true; } }
        public string CompanionsDirectory { get { return ""; } }
        public IReadOnlyList<CompanionTypeInfo> InstalledTypes() { return new List<CompanionTypeInfo>(); }
        public bool TryReadTypeXml(string typeId, out string animationsXml, out string error) { animationsXml = null; error = Denied; return false; }
        public IReadOnlyList<CompanionCount> OnScreenMix() { return new List<CompanionCount>(); }
        public bool SpawnOne(string typeId) { return false; }
        public bool RemoveOne(string typeId) { return false; }
        public bool ValidateXml(string animationsXml, out string error) { error = Denied; return false; }
        public ICompanionPreview SpawnPreview(string animationsXml, out string error) { error = Denied; return null; }
        // Implemented here too, so a module without the permission is refused with the reason rather than reading a null
        // cast as "this host is too old" (1.10.0).
        public ICompanionPreview SpawnPackPreview(IReadOnlyDictionary<string, string> memberXmlByKey, string mainKey, out string error) { error = Denied; return null; }
        public bool InstallType(string typeId, string animationsXml, out string error) { error = Denied; return false; }
        public bool UninstallType(string typeId, out string error) { error = Denied; return false; }
        // Implemented here too, for the reason SpawnPackPreview is (added after 1.12.0).
        public bool TryInstalledTypes(out IReadOnlyList<CompanionTypeInfo> types, out string error) { types = null; error = Denied; return false; }
        public bool InstallNewType(string typeId, string animationsXml, out string error) { error = Denied; return false; }
        public bool InspectInstallTarget(string typeId, out string currentSha256, out string error)
        { currentSha256 = null; error = Denied; return false; }
        public bool InstallInspectedType(string typeId, string animationsXml, string expectedSha256, out string keptFile, out string error)
        { keptFile = null; error = Denied; return false; }
    }

    /// <summary>
    /// A module's handle on one transient preview pet. Holds the FormCompanion directly (not an id) so Remove
    /// targets exactly the pet this module spawned — the tray's remove verb works BY TYPE and could pick a
    /// different pet. Idempotent, and it goes dead by itself if the pet closes for any other reason.
    /// </summary>
    internal sealed class PreviewHandle : ICompanionPreview
    {
        private readonly StartUp _startUp;
        private readonly CompanionHost _host;
        private FormCompanion _pet;
        /// <summary>The preview's registry id ("preview:" and a guid, its PetTypeId), kept apart from the window so Remove
        /// still finds what the preview bred after the window it was handed has gone.</summary>
        private readonly string _previewId;

        internal PreviewHandle(StartUp startUp, CompanionHost host, FormCompanion pet)
        {
            _startUp = startUp;
            _host = host;
            _pet = pet;
            _previewId = pet != null ? pet.PetTypeId : null;
        }

        public ICompanion Pet
        {
            get
            {
                FormCompanion pet = _pet;
                if (pet == null || pet.IsDisposed) return null;
                return _host != null ? _host.HandleFor(pet) : null;
            }
        }

        public bool IsAlive
        {
            get { FormCompanion pet = _pet; return pet != null && !pet.IsDisposed; }
        }

        public void Remove()
        {
            FormCompanion pet = _pet;
            _pet = null;
            if (pet == null) return;
            // By the preview's registry entry, not the one window (N-host-pack-abi-01): a tick preview that breeds gives each
            // born companion its own transient entry, and those outlived a Remove that took only the handed window.
            try { if (_startUp != null) _startUp.RemoveSinglePreview(pet, _previewId); }
            catch { }
        }

        public void Dispose() { Remove(); }
    }

    /// <summary>
    /// A module's handle on a whole-pack preview (1.10.0). Pet is the companion that arrived (an egg, and what it becomes:
    /// a Transform keeps the window); the preview may breed more, each in its own window. So the handle holds the preview's
    /// id as well, and Remove removes by namespace (StartUp.RemovePackPreview): every window whose registry entry is the
    /// preview's own or one of its members', a birth still queued included. Idempotent.
    /// </summary>
    internal sealed class PackPreviewHandle : ICompanionPreview
    {
        private readonly StartUp _startUp;
        private readonly CompanionHost _host;
        private FormCompanion _pet;
        private string _previewId;

        internal PackPreviewHandle(StartUp startUp, CompanionHost host, FormCompanion pet, string previewId)
        {
            _startUp = startUp;
            _host = host;
            _pet = pet;
            _previewId = previewId;
        }

        public ICompanion Pet
        {
            get
            {
                FormCompanion pet = _pet;
                if (pet == null || pet.IsDisposed) return null;
                return _host != null ? _host.HandleFor(pet) : null;
            }
        }

        public bool IsAlive
        {
            get
            {
                string id = _previewId;
                try { return id != null && _startUp != null && _startUp.IsPackPreviewAlive(id); }
                catch { return false; }
            }
        }

        public void Remove()
        {
            string id = _previewId;
            _previewId = null;
            _pet = null;
            if (id == null) return;
            try { if (_startUp != null) _startUp.RemovePackPreview(id); }
            catch { }
        }

        public void Dispose() { Remove(); }
    }
}
