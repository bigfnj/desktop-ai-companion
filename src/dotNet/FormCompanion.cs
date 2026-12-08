using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;

namespace DesktopAICompanion
{
        /// <summary>
        /// Form2 is the main class (form) of the pet. <br />
        /// Frames are borrowed from the Xml-owned shared sprite store and a Timer moves the pet.<br />
        /// The animations of this form is loaded from an XML.<br />
        /// </summary>
    public partial class FormCompanion : Form
    {
            /// <summary>
            /// Current step in the animation-frames list.
            /// </summary>
            /// <remarks>
            /// Every animation has a defined quantity of steps. They are calculated from:<br />
            /// - Quantity of frames<br />
            /// - Repeat count and repeat from<br />
            /// If an animation has 10 different frames and frame 5 to 9 are repeated 8 times, the total of steps is 10 + 5 * 8 = 50 steps.<br />
            /// Once the last step was reached, the next animation will be started. If now animation is set, the SPAWN will be executed.<br />
            /// </remarks>
        int AnimationStep;
            /// <summary>
            /// Structure with all informations about the current animation.
            /// </summary>
        TAnimation CurrentAnimation;
            /// <summary>
            /// Handle to the current window. If this value is 0, the sheep is NOT walking on a window.
            /// </summary>
        IntPtr _hwndWindow = (IntPtr)0;
        IntPtr hwndWindow
        {
            get { return _hwndWindow; }
            set
            {
                _hwndWindow = value;
                // A grip is meaningless without the window it grips. Nine places drop this handle for their
                // own reasons (spawn, relocate, drag, walked off the edge, window covered by another), and
                // any one of them forgetting would leave the pet pinned to a rectangle nothing re-reads. A
                // property is the only version of this that cannot go stale as sites are added.
                if (value == (IntPtr)0)
                {
                    windowGrip = WindowGrip.None;
                    _gripLastWindowTop = int.MinValue;
                }
            }
        }
            /// <summary>
            /// Handle to the full screen window. If this value is 0, there is no full screen window.
            /// </summary>
        IntPtr hwndFullscreenWindow = (IntPtr)0;

        /// <summary>
        /// True while this pet's monitor is claimed by a fullscreen window, i.e. while the pet has
        /// been stood down. Exposed so StartUp.TopMostSheeps can ask the same question every
        /// `ApplyTopMost(true)` site inside this class already asks -- it was the only one that did not,
        /// and it is reached by a left-click on the tray icon.
        /// </summary>
        internal bool IsFullscreenBlocked { get { return hwndFullscreenWindow != IntPtr.Zero; } }
        NativeMethods.RECT currentWindowSize;

            /// <summary>Which side of <see cref="hwndWindow"/> the pet is gripping, if any.</summary>
        internal enum WindowGrip
        {
            /// <summary>Not gripping. hwndWindow, if set, means the pet is standing on the window's TOP.</summary>
            None = 0,
            Left,
            Right,
            /// <summary>Hanging from the window's UNDERSIDE. The transpose of Left/Right: the pet's Y is
            /// pinned and it travels horizontally, rather than the other way round.</summary>
            Bottom,
        }
            /// <summary>
            /// The pet is hanging on the LEFT or RIGHT side of <see cref="hwndWindow"/> rather than standing on
            /// its top.
            ///
            /// A separate field rather than a new meaning for hwndWindow, because everything already reading
            /// hwndWindow assumes "standing on the top edge" and means it geometrically: CheckTopWindow's
            /// coverage test compares a candidate window against rctO.TOP, and FollowWindow re-pins the pet to
            /// the top when the window moves. Overloading the handle would have made both of those quietly
            /// wrong instead of loudly absent.
            /// </summary>
        WindowGrip windowGrip = WindowGrip.None;
            /// <summary>Where the gripped window's top edge was last tick, so a window dragged vertically
            /// carries the pet with it. int.MinValue = no reading yet (the first tick of a grip).</summary>
        int _gripLastWindowTop = int.MinValue;

            /// <summary>Forces the next <see cref="Play"/> onto a specific display (relocation); -1 = none.</summary>
        int _forcedDisplayIndex = -1;
        // No per-instance scan timestamp: the fullscreen scan is throttled once for the whole desktop in
        // StartUp.BlockedMonitorsForStandDown, and the ENFORCEMENT here is deliberately un-throttled.
        // See CheckFullScreen.
        DateTime _lastRelocateUtc = DateTime.MinValue;
        bool _fullscreenHidden = false;   // hidden because every monitor is blocked (no free screen)

            /// <summary>
            /// If sheep is walking to left  (default).
            /// </summary>
            /// <remarks>
            /// The original eSheep was a Japanese application. So it was normal to see something from right to left.<br />
            /// To leave the same characteristic, moveLeft is set to true. But it doesn't matter, because the sprite and movements gives the direction...<br />
            /// </remarks>
        bool IsMovingLeft = true;
            /// <summary>
            /// Animations class. The entire animation and its values are described here.
            /// </summary>
        readonly Animations Animations;
            /// <summary>
            /// Which pet TYPE this instance is: a folder/catalog id, "" for the active/default pet, or a
            /// synthetic "preview:..." id for a transient preview. Stable for the pet's lifetime. Backs the
            /// plugin ABI's ICompanion.TypeId, which is the only join a module has between the events it receives
            /// (bare pet handles) and the type-keyed pet-manager verbs.
            /// </summary>
        internal string PetTypeId { get { return Animations != null ? (Animations.PetTypeId ?? "") : ""; } }
            /// <summary>
            /// Xml class. Xml parser and functionality are stored here.
            /// </summary>
        readonly Xml Xml;
            /// <summary>
            /// If the pet is in dragging mode (user is holding the pet with the mouse)
            /// </summary>
        bool IsDragging = false;

            /// <summary>
            /// True while the user is actively handling the pet. The AI idle loop reads this
            /// to avoid interrupting an interaction (backlog 3.5). Read-only, additive.
            /// </summary>
        public bool IsBusy { get { return IsDragging; } }

        /// <summary>
        /// Title of the window the pet is currently standing on (its title bar), or "" when it is
        /// roaming the desktop / taskbar. Used by the AI layer for screen-zone awareness (backlog 5.6).
        /// </summary>
        public string WindowUnderCompanion
        {
            get
            {
                try
                {
                    if (hwndWindow == IntPtr.Zero) return "";
                    StringBuilder sb = new StringBuilder(256);
                    NativeMethods.GetWindowText(hwndWindow, sb, sb.Capacity);
                    return sb.ToString().Trim();
                }
                catch { return ""; }
            }
        }
            /// <summary>
            /// If the pet is leaving the screen
            /// </summary>
        bool IsLeaving = false;
            /// <summary>
            /// Offset Y - Sprite size is taken and not the single image. So, over the taskbar or over the windows, the pet could be 1-2 pixels over the border if you didn't drawn it on the bottom of the sprite frame.<br />
            /// With this offset, you can re-place the pet or you can give them an offset so that it is positioned over the window (for example if you want to show a girl sitting over the taskbar, you need this function)
            /// </summary>
        double OffsetY = 0.0;
            /// <summary>
            /// Current X position of the form. Because an offset can be used, this is the origin of the sprite (not like Form2.Left) before an offset was interpolated with the form position.
            /// </summary>
        double PositionX = 0.0;
            /// <summary>
            /// Current Y position of the form. Because an offset can be used, this is the origin of the sprite (not like Form2.Top) before an offset was interpolated with the form position.
            /// </summary>
        double PositionY = 0.0;

            /// <summary>
            /// If multi screens are available, the pet can be set on a defined screen
            /// </summary>
        int DisplayIndex = 0;

        private readonly List<FormCompanion> childs = new List<FormCompanion>(4);
        private const int MaximumChildDepth = 5;
        private const int MaximumActiveChildrenPerRoot = 32;
        private const int MaximumActiveChildrenProcess = 64;
        private readonly FormCompanion parentPet;
        private readonly int childDepth;
        private readonly ChildBudget childBudget;
        private readonly Point parentPosition;
        private readonly bool parentWasFlipped;
        private bool childOwnershipReleased;

        // Speech bubble — one per pet instance, lazy-created
        private FormSpeech _speech;

        /// <summary>
        /// Form constructor with no pet behind it. Reached only by reflection, from RuntimeHardeningSelfTest
        /// (Activator.CreateInstance on this type) to host the child-prune and child-budget checks; no production
        /// path calls it. If it is ever removed, that self-test moves to the two-argument constructor first.<br />
        /// FormCompanion(Animations animations, Xml xml) -> Called when a new sheep is generated<br />
        /// The private eight-argument constructor -> Called when a Child is generated<br />
        /// </summary>
        public FormCompanion()
        {
            InitializeComponent();
        }

            /// <summary>
            /// Form constructor.  Called when a new sheep is generated. 
            /// </summary>
            /// <param name="animations">Animation class, with all values.</param>
            /// <param name="xml">Xml class, with xml functions</param>
        public FormCompanion(Animations animations, Xml xml)
        {
            Animations = animations;
            Xml = xml;
            childBudget = new ChildBudget();
            childDepth = 0;
            parentPosition = new Point(-1, -1);
            InitializeComponent();
            ConfigureTransparencyMode();
            Visible = false;            // Is invisible at beginning (we don't know where this sprite should be positioned)
            SetPetOpacity(0.0);
            for (var s = 0; s < Screen.AllScreens.Length; s++)
            {
                if (Screen.AllScreens[s].Primary)
                {
                    DisplayIndex = s;
                    break;
                }
            }
        }

            /// <summary>
            /// Form constructor. Called when a Child is generated. 
            /// </summary>
            /// <param name="animations">Animation class, with all values.</param>
            /// <param name="xml">Xml class, with xml functions</param>
            /// <param name="parentPos">Position of the parent - used to detect where the child should be positioned</param>
            /// <param name="parentFlipped">If parent is flipped. If true, the child image will also be flipped</param>
            /// <param name="parentDisplay">Display Index of the parent. Put the child on same screen</param>
        private FormCompanion(
            Animations animations,
            Xml xml,
            FormCompanion parent,
            Point parentPos,
            bool parentFlipped,
            int parentDisplay,
            int depth,
            ChildBudget budget)
        {
            Animations = animations;
            Xml = xml;
            parentPet = parent;
            parentPosition = parentPos;
            parentWasFlipped = parentFlipped;
            childDepth = depth;
            childBudget = budget;
            DisplayIndex = parentDisplay;
			IsMovingLeft = !parentFlipped;
            InitializeComponent();
            ConfigureTransparencyMode();
            Visible = false;            // Is invisible at beginning (we don't know where this sprite should be positioned)
            SetPetOpacity(0.0);
        }

            /// <summary>
            /// With this overridden function, it is possible to remove the application from the ALT-TAB list.
            /// This, because it is not nice to see 10 times the same sheep when you press ALT-TAB (with 10 sheeps walking on your screen).
            /// If this form is a child, remove the possibility to interact with this form.
            /// See: https://msdn.microsoft.com/en-us/library/windows/desktop/ff700543(v=vs.85).aspx
            /// </summary>
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;

                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW             <- remove from ALT-TAB list
                // WS_EX_TOPMOST by the window's own style, never Form.TopMost (N-followups-01, see ApplyTopMost), and only
                // while the pet's topmost policy says so: a handle created (or re-created) mid-stand-down comes up below
                // the game, never above it, as the speech bubble's does.
                if (_topMost) cp.ExStyle |= FormSpeech.WsExTopMost;
                cp.ExStyle |= 0x00080000; // WS_EX_LAYERED                <- increase paint performance
                //cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT            <- Do not draw window -> unclickable
                //cp.Style |= 0x80000000; // WS_POPUP

                if (Name.IndexOf("child") == 0)
                {
                    cp.ExStyle |= 0x08000000;   //WS_EX_NOACTIVATE  <- prevent focus when created
                }
                return cp;
            }
        }

        /// <summary>
        /// With this overridden function, it is possible to prevent the form to get the focus once created.
        /// </summary>
        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        /// <summary>
        /// Once the form was created, this is the next function to call.
        /// It will set the size of the pet. Form will still be invisible because it has an opacity of 0.0.
        /// </summary>
        /// <param name="w">Single frame width</param>
        /// <param name="h">Single frame height</param>
        public void Show(int w, int h)
        {
            SizeToCell(w, h);
            Show();
        }

        /// <summary>The window and its picture box at one frame's size, at the first step.</summary>
        private void SizeToCell(int w, int h)
        {
            Width = w;
            Height = h;

            pictureBox1.Width = w;
            pictureBox1.Height = h;
            pictureBox1.Top = 0;
            pictureBox1.Left = 0;
            pictureBox1.Tag = 0;

			AnimationStep = 0;
        }

        /// <summary>
        /// A tick companion's window, sized to one frame and given its handle but NOT shown (N-shimeji-host-05): the tick
        /// host places it, and <see cref="RenderTick"/> shows it with its first frame at the place that frame belongs.
        /// Show(w, h) made it visible at the form's default place before any image, where a window poll counted a
        /// visible 64x64 window that was not the companion. The handle is still made here, before the first frame,
        /// because an alpha pet's per-pixel push needs one (PushLayeredFrame returns without it) and RenderTick pushes
        /// that frame before it shows the window.
        /// </summary>
        internal void OpenHiddenForTick(int w, int h)
        {
            SizeToCell(w, h);
            if (!IsHandleCreated) CreateHandle();
        }

        // ---- tick mode (the Shimeji runtime, src/dotNet/Shimeji): an outside clock drives this window

        /// <summary>The tick host driving this window, or null for a classic pet. While set, the window's own timer
        /// never runs and the left button's events go to the host as tick input.</summary>
        internal Shimeji.TickHost TickHost { get; private set; }

        /// <summary>Hand this window to a tick host: its own timer stops for good, and the pointer's moves are
        /// forwarded while the host may need them (a held hotspot follows the pointer).</summary>
        internal void AttachTick(Shimeji.TickHost host, Shimeji.TickMascot mascot)
        {
            TickHost = host;
            timer1.Enabled = false;
            pictureBox1.MouseMove += TickPointerMove;
        }

        /// <summary>
        /// Draw one tick frame with the window's top-left at (<paramref name="left"/>, <paramref name="top"/>), or hide
        /// the window (an image-less pose, a disposed companion). Left and Top move BEFORE the frame is pushed, because
        /// an alpha pet's push draws at the window's current position.
        /// </summary>
        internal void RenderTick(Image frame, int left, int top, int width, int height, bool visible, double opacity = 1.0, bool lookRight = false)
        {
            // The fullscreen rule (SMOKETEST's watchlist: nothing visible over a fullscreen game): a tick companion on a
            // monitor a fullscreen window owns hides and keeps running, as a classic one pinned there does. It does not
            // move to a free monitor, because where it is belongs to the engine. Its speech is held until the screen frees.
            bool blocked = TickMonitorBlocked(new Rectangle(left, top, Math.Max(1, width), Math.Max(1, height)));
            if (blocked != _fullscreenHidden)
            {
                _fullscreenHidden = blocked;
                if (_speech != null && !_speech.IsDisposed) _speech.SetFullscreenSuppressed(blocked);
                if (!blocked) ReplayDeferredSpeech();
            }
            if (!visible || frame == null || blocked)
            {
                if (Visible) Visible = false;
                return;
            }
            // ONE move (N-shimeji-host-05). Width, Height, Left and Top were four SetWindowPos calls, so between them the
            // window existed at a mixed size or at its old place: a 150 ms poll caught a 64x32 window while a 32 px egg
            // hatched into a 64 px form. SetBounds sizes and places it in one call; the picture box follows inside it.
            if (Width != width || Height != height || Left != left || Top != top)
                SetBounds(left, top, width, height);
            if (pictureBox1.Width != width || pictureBox1.Height != height)
                pictureBox1.Size = new Size(width, height);
            // The speech bubble anchors at the classic engine's position and facing (GetSpeechAnchor), which nothing on
            // the tick path set: every tick companion's bubble sat near the screen origin, and the follow below re-pinned
            // it there each tick (N-audit-1106-022). The window's top-left IS the companion's position here (no OffsetY:
            // the engine already placed the image), and the facing is the mascot's. Set before the frame is pushed, so
            // the follow reads this tick's values.
            PositionX = left;
            PositionY = top;
            OffsetY = 0.0;
            IsMovingLeft = !lookRight;
            if (petOpacity != opacity) SetPetOpacity(opacity);
            // AN ALPHA FRAME ALREADY ON THE WINDOW IS NOT PUSHED AGAIN (N-audit-1106-223). The tick host renders every
            // companion on every 40 ms tick, and a push is a GetHbitmap copy of the whole frame plus an
            // UpdateLayeredWindow, so a companion standing still paid for a full redraw 25 times a second with nothing
            // changed. The system keeps a layered window's last pushed surface, so the same frame at the same place,
            // size and opacity on the same visible window handle is already what the screen shows. A window being
            // shown again is pushed regardless: that is once per show, and it keeps this from resting on how a hidden
            // layered window keeps its surface. Colour-key pets are not touched: assigning the picture box the image
            // it already holds costs nothing. Checked here and not inside PushLayeredFrame, because the opacity
            // re-push in SetPetOpacity and the classic engine's pushes keep the behaviour they were verified with.
            if (!LayeredFrameAlreadyPushed(frame)) RenderCurrentFrame(frame);
            if (!Visible) Visible = true;
            UpdateSpeechFollow();   // a bubble stays over the companion as it moves
        }

        /// <summary>Whether <paramref name="frame"/> is the alpha frame this window last pushed, at its current place, at
        /// its current opacity and on its current, visible handle: then a push would draw exactly what the window shows.</summary>
        private bool LayeredFrameAlreadyPushed(Image frame)
        {
            return Xml != null && Xml.UsesAlpha && IsHandleCreated && Visible && frame != null &&
                   ReferenceEquals(frame, _pushedFrame) && _pushedHandle == Handle &&
                   _pushedLeft == Left && _pushedTop == Top && _pushedSize == Size && _pushedOpacity == petOpacity;
        }

        // What the last completed UpdateLayeredWindow put on this window (LayeredFrameAlreadyPushed).
        private Image _pushedFrame;
        private IntPtr _pushedHandle;
        private int _pushedLeft, _pushedTop;
        private Size _pushedSize;
        private double _pushedOpacity = -1.0;

        /// <summary>Self-test: how many per-pixel pushes this window has made (N-audit-1106-223).</summary>
        internal int LayeredPushesForSelfTest { get; private set; }

        /// <summary>The window self-test's stand-in for the fullscreen SCAN's answer, one entry per screen as
        /// StartUp.BlockedMonitorsForStandDown returns it (the scan needs the running app). Null in production.</summary>
        /// <remarks>It stands in for the scan's array and nothing else (N-audit-1106-303). It replaced the whole of
        /// <see cref="TickMonitorBlocked"/> before, so the screens count, the length check and the mapping from the
        /// window's rectangle to a monitor, which decide what a tick window does with the answer, ran under no
        /// self-test.</remarks>
        internal Func<bool[]> TickScanForSelfTest;

        /// <summary>Whether a fullscreen window owns the monitor under <paramref name="area"/>, from the app's shared scan
        /// (StartUp.BlockedMonitorsForStandDown, throttled once for the whole desktop). A failed scan reads as not blocked
        /// and is said once in the log, as <see cref="CheckFullScreen"/> says it. With no app running (a self-test) there
        /// is no scan to ask, and nothing is blocked, unless the self-test supplies the scan's answer.</summary>
        private bool TickMonitorBlocked(Rectangle area)
        {
            Func<bool[]> scan = TickScanForSelfTest;
            if (scan == null && Program.Mainthread == null) return false;
            Screen[] screens = Screen.AllScreens;
            // WinForms supplies a primary-screen fallback when monitor enumeration returns none.
            if (screens.Length == 0)
            {
                NoteFullscreenStandDown("no screens reported");
                return false;
            }
            bool[] blocked;
            try { blocked = scan != null ? scan() : Program.Mainthread.BlockedMonitorsForStandDown(); }
            catch (Exception ex)
            {
                NoteFullscreenStandDown("the monitor scan threw " + ex.GetType().Name);
                return false;
            }
            if (blocked == null || blocked.Length != screens.Length)
            {
                NoteFullscreenStandDown(blocked == null ? "the monitor scan returned nothing"
                    : "the monitor scan returned " + blocked.Length + " results for " + screens.Length + " screens");
                return false;
            }
            bool any = false;
            for (int i = 0; i < blocked.Length; i++) if (blocked[i]) { any = true; break; }
            if (!any) return false;
            string device = Screen.FromRectangle(area).DeviceName;
            for (int i = 0; i < screens.Length; i++)
                if (screens[i].DeviceName == device) return blocked[i];
            return false;
        }

        private void TickPointerMove(object sender, MouseEventArgs e)
        {
            if (TickHost != null) TickHost.Pointer(this, Shimeji.TickInputKind.Move, Cursor.Position);
        }

        /// <summary>Self-test: re-arm the classic timer the way Play or the debug menu would, fire it once, and say
        /// whether the classic engine ran (a step taken or a step that faulted) or the timer is still running
        /// afterwards. A tick-driven window must do neither. The timer alone is not enough to watch: a classic step
        /// that faults calls Play, which leaves the timer off on a tick window, so the engine can run unseen.</summary>
        internal bool ClassicTimerSurvivesForSelfTest()
        {
            int faults = _tickFaults, step = AnimationStep;
            timer1.Enabled = true;
            Timer1_Tick(timer1, EventArgs.Empty);
            return timer1.Enabled || _tickFaults != faults || AnimationStep != step;
        }

        /// <summary>Self-test (N-bd-w9-host-1-01): stand this classic pet on <paramref name="window"/>'s top at
        /// (<paramref name="x"/>, <paramref name="y"/>) in animation <paramref name="animationId"/>, at its first step, the
        /// state a landing leaves. The window's rect is read now, so a step follows only a move made after this.</summary>
        internal void StandOnWindowForSelfTest(IntPtr window, int animationId, double x, double y)
        {
            CurrentAnimation = Animations.GetAnimation(animationId);
            CurrentAnimation.UpdateValues(DisplayIndex);
            AnimationStep = 0;
            OffsetY = CurrentAnimation.Start.OffsetY;
            PositionX = x;
            PositionY = y;
            Left = AnimationRuntimeLimits.ClampFormCoordinate(PositionX);
            Top = AnimationRuntimeLimits.ClampFormCoordinate(PositionY + OffsetY);
            hwndWindow = window;
            SurfaceRect(window, out currentWindowSize);
        }

        /// <summary>Self-test: one classic step as the timer takes it, the timer left off afterwards. False when the step
        /// faulted (the tick's catch respawns the pet, which would hide what the step did); <see cref="LastTickFaultForSelfTest"/>
        /// then says what was thrown.</summary>
        internal bool StepForSelfTest()
        {
            int faults = _tickFaults;
            Timer1_Tick(timer1, EventArgs.Empty);
            timer1.Enabled = false;
            return _tickFaults == faults;
        }

        /// <summary>Self-test: the type and message of the last exception Timer1_Tick's catch took, or null. The catch logs
        /// the same words through StartUp.AddDebugInfo, which writes nothing under a self-test flag (the diagnostic log is
        /// started only on the app's path), so without this a faulted step could say only that it faulted.</summary>
        internal string LastTickFaultForSelfTest { get; private set; }

        /// <summary>Self-test: the occlusion walk a standing pet's still step makes (CheckTopWindow(true) in NextStep),
        /// answered without the drop that follows it. True when a window covers the stood-on window's top edge over the
        /// pet (or that window moved).</summary>
        internal bool CheckTopWindowForSelfTest()
        {
            return CheckTopWindow(true);
        }

        /// <summary>Self-test (N-bd-int-w3-03): the window this classic pet stands on or holds (zero for none) and the id of
        /// the animation it plays, so the ride group can read what a real step decided about a covered window.</summary>
        internal IntPtr WindowForSelfTest { get { return hwndWindow; } }
        internal int AnimationIdForSelfTest { get { return CurrentAnimation.ID; } }

        /// <summary>Self-test (N-bd-int-w3-02): FallDetect as a falling step asks it, for a pet at (<paramref name="x"/>,
        /// <paramref name="y"/>) holding no window that moves down by <paramref name="fallBy"/>. True when it lands;
        /// <paramref name="chosen"/> is then the window it took and <paramref name="top"/> the top it reported.</summary>
        internal bool FallDetectForSelfTest(double x, double y, double fallBy, out IntPtr chosen, out int top)
        {
            PositionX = x;
            PositionY = y;
            hwndWindow = IntPtr.Zero;
            WindowTopHit hit = FallDetect(fallBy);
            chosen = hwndWindow;
            top = hit.Top;
            return hit.Found;
        }

        /// <summary>Self-test (N-bd-int-w3-02): RiseDetect as an upward step asks it, for a pet at (<paramref name="x"/>,
        /// <paramref name="y"/>) holding no window that moves up by <paramref name="riseBy"/> (negative), its sprite filling
        /// the form (no insets). True when it catches an underside; <paramref name="chosen"/> is then the window and
        /// <paramref name="bottom"/> the bottom it reported.</summary>
        internal bool RiseDetectForSelfTest(double x, double y, double riseBy, out IntPtr chosen, out int bottom)
        {
            PositionX = x;
            PositionY = y;
            hwndWindow = IntPtr.Zero;
            WindowTopHit hit = RiseDetect(riseBy, new SpriteInsets { Left = 0, Right = 0, Top = 0, Width = Width, Height = Height });
            chosen = hwndWindow;
            bottom = hit.Top;
            return hit.Found;
        }

        /// <summary>Self-test: where the classic engine holds this pet (its sprite origin before the offset) and the offset
        /// it applies now.</summary>
        internal double PositionXForSelfTest { get { return PositionX; } }
        internal double PositionYForSelfTest { get { return PositionY; } }
        internal double OffsetYForSelfTest { get { return OffsetY; } }

        /// <summary>Self-test (N-audit-1106-230): the character's visible span in the frame shown now, as the cover test reads
        /// it, "left..right" in screen x.</summary>
        internal string CharacterSpanForSelfTest
        {
            get
            {
                SpriteInsets ins = GetSpriteInsets();
                return (PositionX + ins.Left).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".." +
                       (PositionX + ins.Left + ins.Width).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        /// <summary>Self-test: the frame this window shows now, as its transparency mode drew it (the alpha path's last
        /// per-pixel push, else the picture box's image).</summary>
        internal Image TickFrameForSelfTest
        {
            get { return Xml != null && Xml.UsesAlpha ? lastLayeredFrame : pictureBox1.Image; }
        }

        /// <summary>Self-test: where this window's speech bubble points, as Say and the follow compute it.</summary>
        internal SpriteSpeechAnchor SpeechAnchorForSelfTest
        {
            get { return GetSpeechAnchor(); }
        }

        /// <summary>Self-test: a left-button press through the real handler, as a click on the window delivers it.</summary>
        internal void LeftPressForSelfTest()
        {
            PictureBox1_MouseDown(pictureBox1, new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0));
        }

        private Image GetSpriteFrame(int index)
        {
            if (Xml == null)
                throw new InvalidOperationException("Pet sprite frames are unavailable.");
            return Xml.GetSpriteFrame(index, !IsMovingLeft);
        }

        /// <summary>Intended window opacity in [0,1]. For colour-key pets this mirrors Form.Opacity;
        /// for alpha pets it is folded into the per-pixel push as the source constant alpha.</summary>
        private double petOpacity = 1.0;

        /// <summary>The last frame handed to the layered (alpha) window, re-pushed when opacity
        /// changes. Owned by the shared <see cref="Xml"/> sprite store -- never disposed here.</summary>
        private Image lastLayeredFrame;

        /// <summary>
        /// Configure the transparency mode once, right after InitializeComponent. Colour-key pets keep
        /// the WinForms TransparencyKey path unchanged. Alpha pets (&lt;transparency&gt;Alpha) clear the
        /// key so WinForms never drives the layered-window attributes; FormCompanion then pushes each frame
        /// with per-pixel alpha via <see cref="PushLayeredFrame"/>. WS_EX_LAYERED is already forced in
        /// <see cref="CreateParams"/>, which is what makes UpdateLayeredWindow legal here.
        /// </summary>
        private void ConfigureTransparencyMode()
        {
            if (Xml != null && Xml.UsesAlpha)
            {
                TransparencyKey = Color.Empty;   // do not let WinForms colour-key the window
                BackColor = Color.Black;         // unused under UpdateLayeredWindow
            }
        }

        /// <summary>
        /// Set the pet's opacity through the correct path for its transparency mode. Alpha pets must
        /// never touch Form.Opacity -- doing so hands the layered window back to WinForms'
        /// SetLayeredWindowAttributes and fights UpdateLayeredWindow -- so they fold opacity into the
        /// next per-pixel push instead and re-push the current frame immediately.
        /// </summary>
        private void SetPetOpacity(double value)
        {
            double clamped = Math.Max(0.0, Math.Min(1.0, value));
            if (Xml != null && Xml.UsesAlpha)
            {
                bool changed = clamped != petOpacity;
                petOpacity = clamped;
                if (changed && lastLayeredFrame != null) PushLayeredFrame(lastLayeredFrame);
            }
            else
            {
                petOpacity = clamped;
                Opacity = clamped;
            }
        }

        /// <summary>
        /// Show the current animation frame. Colour-key pets assign it to the child PictureBox as
        /// before; alpha pets blit it to the layered window with per-pixel alpha.
        /// </summary>
        private void RenderCurrentFrame(Image frame)
        {
            if (Xml != null && Xml.UsesAlpha)
            {
                lastLayeredFrame = frame;
                PushLayeredFrame(frame);
            }
            else
            {
                pictureBox1.Image = frame;
            }
        }

        /// <summary>
        /// Push a 32-bpp premultiplied frame onto this window with per-pixel alpha (ULW_ALPHA). Alpha
        /// pets only. The surface is positioned at the window's current top-left; the current
        /// <see cref="petOpacity"/> becomes the source constant alpha. The frame bitmap is shared and
        /// owned by the sprite store, so only the temporary GDI HBITMAP/DCs are freed here.
        /// </summary>
        private void PushLayeredFrame(Image frame)
        {
            if (!IsHandleCreated) return;
            var bmp = frame as Bitmap;
            if (bmp == null) return;

            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap(Color.FromArgb(0));   // preserves the premultiplied alpha
                oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);

                var size = new NativeMethods.SIZE(bmp.Width, bmp.Height);
                var pointSource = new NativeMethods.POINT(0, 0);
                var topPos = new NativeMethods.POINT(Left, Top);
                var blend = new NativeMethods.BLENDFUNCTION
                {
                    BlendOp = 0,        // AC_SRC_OVER
                    BlendFlags = 0,
                    SourceConstantAlpha = (byte)Math.Round(petOpacity * 255.0),
                    AlphaFormat = 1     // AC_SRC_ALPHA
                };
                bool pushed = NativeMethods.UpdateLayeredWindow(
                    Handle, screenDc, ref topPos, ref size,
                    memDc, ref pointSource, 0, ref blend, 0x02 /* ULW_ALPHA */);
                LayeredPushesForSelfTest++;
                // Remembered only when the push took, so a failed one is tried again on the next tick.
                _pushedFrame = pushed ? frame : null;
                _pushedHandle = Handle;
                _pushedLeft = topPos.x;
                _pushedTop = topPos.y;
                _pushedSize = new Size(bmp.Width, bmp.Height);
                _pushedOpacity = petOpacity;
            }
            finally
            {
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
                if (hBitmap != IntPtr.Zero)
                {
                    NativeMethods.SelectObject(memDc, oldBitmap);
                    NativeMethods.DeleteObject(hBitmap);
                }
                NativeMethods.DeleteDC(memDc);
            }
        }

        private void FlipOrientation()
        {
            IsMovingLeft = !IsMovingLeft;
        }

        /// <summary>
        /// Turn to face the pointer. Sets facing outright rather than toggling, because "look at the mouse"
        /// is an absolute direction and a toggle would be wrong half the time.
        ///
        /// Compares against the CHARACTER's centre, not the window's: a converted shimeji floats inside a
        /// padded cell (Hornet's sprite sits far right of a 256px cell), so using the window centre would make
        /// the pet look the wrong way whenever the cursor sat between the two.
        /// </summary>
        private void FaceTheCursor()
        {
            try
            {
                SpriteInsets ins = GetSpriteInsets();
                double characterCentreX = PositionX + ins.Left + ins.Width / 2.0;
                // Through ShouldFaceLeft rather than inline: a copy of the comparison here would make the
                // self-test's assertions about the rule true of a function nothing calls.
                IsMovingLeft = ShouldFaceLeft(Cursor.Position.X, characterCentreX);
            }
            catch { /* a facing change must never break the animation */ }
        }

        /// <summary>Pure, so the facing rule can be asserted without a form or a mouse.</summary>
        internal static bool ShouldFaceLeft(double cursorX, double characterCentreX)
        {
            return cursorX < characterCentreX;
        }

        /// <summary>
        /// Whether an edge that declared <paramref name="chosenOnly"/> is asking the pet to GRIP the window's
        /// side, and which side.
        ///
        /// Deliberately an exact match on the discriminator rather than a bit test. An edge saying
        /// <c>only="window"</c> carries the WINDOW bit and fires here too, but it is the old wildcard, written
        /// when a window had one undifferentiated edge, and it means "do something at a window" -- not "hang
        /// off the side of it". 955 of those ship in the hand-authored pets. A bit test would have recruited
        /// every one of them into a behaviour their authors never asked for.
        ///
        /// Pure and internal so the opt-in rule can be asserted without a window on screen.
        /// </summary>
        internal static WindowGrip GripFor(TNextAnimation.TOnly chosenOnly)
        {
            if (chosenOnly == TNextAnimation.TOnly.WINDOW_LEFT) return WindowGrip.Left;
            if (chosenOnly == TNextAnimation.TOnly.WINDOW_RIGHT) return WindowGrip.Right;
            if (chosenOnly == TNextAnimation.TOnly.WINDOW_BOTTOM) return WindowGrip.Bottom;
            return WindowGrip.None;
        }

        /// <summary>The window-underside branch plays a border pick only when it hangs (GripFor gives Bottom).</summary>
        internal static readonly Func<TNextAnimation.TOnly, bool> HangsFromUnderside = only => GripFor(only) == WindowGrip.Bottom;

        /// <summary>
        /// Where a pet hanging from a window's underside sits: its visible TOP against the window's bottom
        /// edge. Pure, and the transpose of <see cref="GripPositionX"/> -- the ceiling compositor
        /// top-anchors these poses, so the sprite's own top padding is what has to be discounted.
        /// </summary>
        internal static double GripPositionY(int windowBottom, double insetTop)
        {
            return windowBottom - insetTop;
        }

        /// <summary>
        /// Where a gripping pet's window-edge x-coordinate is, given the window rect and the sprite's own
        /// padding. Pure: the arithmetic is the same two lines the screen-edge cling uses, and getting the
        /// inset on the wrong side is the mistake that puts a pet's transparent margin against the window and
        /// the character itself a hundred pixels away.
        /// </summary>
        internal static double GripPositionX(WindowGrip grip, int windowLeft, int windowRight, int formWidth, double insetLeft, double insetRight)
        {
            if (grip == WindowGrip.Right) return windowRight - formWidth + insetRight;
            return windowLeft - insetLeft;
        }

        /// <summary>
        /// Take hold of a window's side, if that is what the chosen edge asked for. Resets the vertical
        /// follow tracker: carrying a reading over from a PREVIOUS grip would jerk the pet by the difference
        /// between two unrelated windows' top edges on its first tick.
        /// </summary>
        private void BeginWindowGrip(TNextAnimation.TOnly chosenOnly)
        {
            windowGrip = GripFor(chosenOnly);
            _gripLastWindowTop = int.MinValue;
        }

        /// <summary>
        /// Must a window grip be dropped because the pet is entering this animation?
        ///
        /// Two reasons, and the second is the one that was missing.
        ///
        /// **Entering `fall` means let go.** <see cref="ReleaseWindowGrip"/> already implements letting go BY
        /// playing the fall animation, so arriving at fall from anywhere else has to mean the same thing. It
        /// did not, and a pet reaching fall through a ceiling pose's own &lt;next&gt; edge kept its grip.
        ///
        /// **An UNDERSIDE grip cannot survive an animation that moves vertically.** That branch of NextStep
        /// pins the pet's y to 0 (the pin IS the follow), and both of its release conditions test y, so with y
        /// zeroed neither can ever fire: the trap is structural rather than a missed case. A pose the pet can
        /// legitimately hang in has no vertical velocity, which the converter's own self-test asserts, so
        /// "wants to move vertically" is exactly the set that must let go. Left/Right grips are deliberately
        /// exempt: climbing DOWN a window's side is vertical motion and is the whole point of them.
        ///
        /// Pure and static so it can be asserted directly. The bug it fixes was invisible in every structural
        /// check the pet graph has, because the graph was correct and the engine did not honour it.
        /// </summary>
        internal static bool GripMustRelease(WindowGrip grip, bool enteringFall, double startY, double endY)
        {
            if (grip == WindowGrip.None) return false;
            if (enteringFall) return true;
            return grip == WindowGrip.Bottom && (startY != 0.0 || endY != 0.0);
        }

        /// <summary>
        /// Let go of a window's side and fall. One place, because a grip that is cleared without also clearing
        /// <see cref="hwndWindow"/> leaves the pet in a state nothing else in NextStep expects: still "on" a
        /// window, no longer pinned to it.
        /// </summary>
        private void ReleaseWindowGrip(bool startFalling)
        {
            windowGrip = WindowGrip.None;
            hwndWindow = (IntPtr)0;
            if (startFalling && Name.IndexOf("child") < 0) SetNewAnimation(Animations.AnimationFall);
        }

        /// <summary>
        /// Whether a gripping pet must let go of <paramref name="window"/>: it is gone, hidden, CLOAKED, or reports a
        /// degenerate rect (minimised windows do); else <paramref name="rect"/> is its visible frame. Cloaked since
        /// N-bd-int-w3-13: a suspended UWP app or a window moved to another virtual desktop stays IsWindowVisible with an
        /// unchanged rect, and the pet held on to a surface nobody could see. Internal for --hardening-selftest.
        /// </summary>
        internal static bool GripWindowLost(IntPtr window, out NativeMethods.RECT rect)
        {
            rect = default(NativeMethods.RECT);
            return window == IntPtr.Zero ||
                   !NativeMethods.IsWindowVisible(window) ||
                   DesktopWindows.IsCloaked(window) ||
                   !SurfaceRect(window, out rect) ||
                   rect.Right <= rect.Left || rect.Bottom <= rect.Top;
        }

        /// <summary>
        /// A window's VISIBLE frame as a classic pet measures it: DWM's extended frame bounds, else GetWindowRect
        /// (<see cref="DesktopWindows.VisualBounds"/>). False when neither can be read (the window is gone).
        ///
        /// GetWindowRect includes the invisible resize border Windows 10 and 11 draw round a sizable window (measured 7 px on
        /// the left, right and bottom, 0 at the top, 8 px each side maximised, 0 for borderless apps), so a classic pet
        /// hung that far below a window's visible underside and clung that far outside its sides (N-audit-1106-228; owner
        /// decision (a), 2026-11-25). The tick runtime and DesktopWindows already measured the visible frame. EVERY window
        /// read in this class goes through here, not only the grips: currentWindowSize is compared against the next read
        /// to tell a moved window from a still one, so two different measures would read as a move on every tick.
        /// </summary>
        internal static bool SurfaceRect(IntPtr window, out NativeMethods.RECT rect)
        {
            Rectangle r = DesktopWindows.VisualBounds(window);
            rect = new NativeMethods.RECT { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
            return !r.IsEmpty;
        }

        /// <summary>
        /// Whether FallDetect brings the window a pet just landed on to the front: the user's option, and never for a
        /// self-test's staged pet (<paramref name="staged"/>), whose option is not loaded and whose probe must not take focus.
        /// The option is read only when it can matter. One predicate so --hardening-selftest can assert it: the term that
        /// excludes the staged pet was guarded by nothing, and flipping it would silently disable the option (N-bd-int-w3-12).
        /// </summary>
        internal static bool RaisesLandedWindow(bool staged, Func<bool> optionOn)
        {
            return !staged && optionOn != null && optionOn();
        }

        internal Image SpriteFrameForDiagnostics(int index)
        {
            return GetSpriteFrame(index);
        }

        internal bool IsMovingLeftForDiagnostics
        {
            get { return IsMovingLeft; }
        }

        internal void FlipOrientationForDiagnostics()
        {
            FlipOrientation();
        }

        internal FormCompanion CreateUnshownChildForDiagnostics()
        {
            FormCompanion child = new FormCompanion(
                Animations,
                Xml,
                this,
                Point.Empty,
                !IsMovingLeft,
                DisplayIndex,
                childDepth + 1,
                null);
            child.Name = "child-diagnostic";
            return child;
        }

        private int ValidDisplayIndex
        {
            get
            {
                int count = Screen.AllScreens.Length;
                // AllScreens has at least its primary-screen fallback; a stale DisplayIndex is still possible.
                if (count <= 0) return 0;
                if (DisplayIndex < 0 || DisplayIndex >= count) DisplayIndex = 0;
                return DisplayIndex;
            }
        }
        private Rectangle ScreenBounds { get { return Screen.AllScreens[ValidDisplayIndex].Bounds; } }
        private Rectangle ScreenArea { get { return Screen.AllScreens[ValidDisplayIndex].WorkingArea; } }
        internal Rectangle CaptureScreenBounds
        {
            get
            {
                if (!IsDisposed && IsHandleCreated)
                    return Screen.FromRectangle(Bounds).Bounds;
                return ScreenBounds;
            }
        }

        /// <summary>
        /// Once the form was created, resized and all images was set, this is the next function to call.<br />
        /// It will initialize all variables and start the first animation (SPAWN). A `first` parameter rode
        /// along here from the eSheep days, passed at seven sites and read by none of them (RA-233); it is gone.
        /// </summary>
        /// <param name="forceSpawn">Index of the spawn to use, or -1 for a random one.</param>
        public void Play(int forceSpawn = -1)
        {
            timer1.Enabled = false;                     // Stop the timer
            // A tick-driven window has no classic spawns, and where it is belongs to the tick host: a respawn, a
            // relocation or the debug menu changes nothing here.
            if (TickHost != null) return;

			AnimationStep = 0;                         // First step
            _killFade = double.NaN;                     // a fresh life owns its own opacity again (RA-235)
            hwndWindow = (IntPtr)0;                     // It is not over a window

            // WHICH MONITOR THIS SPAWN LANDS ON.
            //
            // The order is pin, then pending relocation, then random -- and only the RANDOM arm is
            // gated by "Let companions spawn on any screen". That gate used to wrap all three, and
            // the setting defaults to false, so on default settings pinning a pet to screen 2 did
            // nothing at all: it spawned on the primary. The only half of the pin that worked was the
            // punitive one, because CheckFullScreen honours it unconditionally and refuses to
            // relocate a pinned pet off a monitor a fullscreen app has taken -- so the pet hid
            // instead of moving, and the pane's status line said so while the spawn ignored it.
            //
            // This is what PinnedDisplay's own doc has always said, and CompanionsPaneControl repeats
            // it almost word for word: "that setting only decides whether an UNPINNED pet spawns on a
            // random screen, whereas naming a monitor is an explicit instruction." The code now
            // matches the contract instead of contradicting it in two places.
            //
            // A pin to an unplugged display reads as unpinned (PinnedDisplay resolves against
            // Screen.AllScreens.Length), so this cannot select a monitor that is not there.
            int pinned = PinnedDisplay;
            if (pinned >= 0)
                DisplayIndex = pinned;
            else if (_forcedDisplayIndex >= 0 && _forcedDisplayIndex < Screen.AllScreens.Length)
                DisplayIndex = _forcedDisplayIndex;
            else if (Program.MyData.GetMultiscreen())
                DisplayIndex = new Random().Next(0, Screen.AllScreens.Length);
            _forcedDisplayIndex = -1;   // consume the relocation request (also honored above when set)

            TSpawn spawn;
            if (forceSpawn < 0) spawn = Animations.GetRandomSpawn(); // Get a random SPAWN, to setting the form properties
            else
            {
                var k = Animations.SheepSpawn.Keys.ToList();
                spawn = Animations.SheepSpawn[k[forceSpawn]];
            }
            int spawnX = spawn.Start.X.GetValue(DisplayIndex);
            int spawnY = spawn.Start.Y.GetValue(DisplayIndex);
            spawnX = IsMovingLeft
                ? AnimationRuntimeLimits.ClampLocalPosition(spawnX, ScreenBounds.Width)
                : AnimationRuntimeLimits.MirrorLocalX(
                    spawnX,
                    ScreenBounds.Width,
                    pictureBox1.Width);
            spawnY = AnimationRuntimeLimits.ClampLocalPosition(
                spawnY,
                ScreenBounds.Height);
            Point spawnPosition = DesktopGeometry.MonitorLocalToVirtual(
                new Point(spawnX, spawnY), ScreenBounds);
            Left = spawnPosition.X;
            Top = spawnPosition.Y;
            pictureBox1.Left = 0;
            pictureBox1.Top = 0;
            Width = pictureBox1.Width;
            Height = pictureBox1.Height;
			PositionX = Left;
			PositionY = Top;
			OffsetY = 0.0;
            IsLeaving = false;
            SetNewAnimation(spawn.Next);                // Set next animation
            // A respawn must not walk back onto a monitor a fullscreen app owns. Play() used to show and
            // top-most unconditionally, which is how a spawn reached the screen over a game; CheckFullScreen
            // would then correct it a tick later at best, and (before the enforcement fix above) never at
            // worst. Deciding it HERE also removes the visible flash between spawning and the next scan.
            bool spawningOntoBlockedMonitor = MonitorIsBlockedNow();
            Visible = !spawningOntoBlockedMonitor;      // Now we can show the form
            _fullscreenHidden = spawningOntoBlockedMonitor;
            if (spawningOntoBlockedMonitor) _speech?.SetFullscreenSuppressed(true);
            SetPetOpacity(0.0);                         // do not show first frame (as it is undefined)
            timer1.Enabled = true;                      // Enable the timer (interval is well known now)
            ApplyTopMost(!spawningOntoBlockedMonitor);  // new in 1.2.6; without activating (N-followups-01)
        }

			/// <summary>
			/// If this form is a child, this function is called instead of Play().
			/// It will initialize all variables and start the first animation using CHILD, not SPAWN.
			/// </summary>
			/// <param name="aniID">Animation playing by the parent (child will synchronize to this animation).</param>
			/// <param name="child">The child to play (more than 1 childs can be played at the same time).</param>
		public void PlayChild(int aniID, TChild child)
        {
            timer1.Enabled = false;                     // Stop the timer
            if (TickHost != null) return;               // as in Play: a tick-driven window is placed by its host

			AnimationStep = 0;                          // First step
            hwndWindow = (IntPtr)0;                     // It is not over a window

            using (CreateExpressionContext())
            {
                int childX = child.Position.X.GetValue(DisplayIndex);
                int childY = child.Position.Y.GetValue(DisplayIndex);
                childX = IsMovingLeft
                    ? AnimationRuntimeLimits.ClampLocalPosition(childX, ScreenBounds.Width)
                    : AnimationRuntimeLimits.MirrorLocalX(
                        childX,
                        ScreenBounds.Width,
                        pictureBox1.Width);
                childY = AnimationRuntimeLimits.ClampLocalPosition(
                    childY,
                    ScreenBounds.Height);
                Point childPosition = DesktopGeometry.MonitorLocalToVirtual(
                    new Point(childX, childY), ScreenBounds);
                Left = childPosition.X;
                Top = childPosition.Y;
			    PositionX = Left;
			    PositionY = Top;
			    OffsetY = 0.0;
                // A child (the UFO ship among them) is shown by its own code path, so it needs the same
                // question Play() asks. Without it, a parent correctly hidden for a fullscreen game could
                // still put a visible child on top of it -- the child is a separate window and inherits
                // nothing.
                bool childOntoBlockedMonitor = MonitorIsBlockedNow();
                Visible = !childOntoBlockedMonitor;     // Now we can show this child
                _fullscreenHidden = childOntoBlockedMonitor;
                SetPetOpacity(1.0);
                IsLeaving = false;
                pictureBox1.Cursor = Cursors.Default;

                SetNewAnimationCore(child.Next);        // Set next animation to play
            }

            timer1.Enabled = true;                      // Enable timer (interval is known, now)
        }

            /// <summary>
            /// If application is closed, all forms have still 1 second to show something (change animation).
            /// </summary>
            /// <remarks>
            /// Kill, Sync, Drag and Fall are "Key-names" in the XML file. If you use one of them, this program will automatically run the animation linked to this names.
            /// </remarks>
        public void Kill()
        {
            CloseChildren();
            // > 0, not > 1. Ids are positive by validator rule and -1 is the "not declared"
            // sentinel, so `> 1` excluded exactly one legal value: a `kill` animation at id 1, whose
            // death animation was then skipped without a word.
            if (Animations.AnimationKill > 0)
            {
                SetNewAnimation(Animations.AnimationKill);
            }
            else
            {
                Close();
                Dispose();
            }
        }

        // Owned so the previous one is disposed on the next open: this is rebuilt from scratch on every
        // right-click, and a ContextMenuStrip is a Component with real handles behind it.
        private ContextMenuStrip _debugMenu;

        /// <summary>Tick faults this pet has logged this session; the third removes it (see Timer1_Tick's catch).</summary>
        private int _tickFaults;
        private const int MaximumTickFaults = 3;

        /// <summary>The kill fade's remaining opacity once it has started; NaN until the kill animation has shown its
        /// last frame (RA-235). Seeded by <see cref="KillFade.Seed"/> from the opacity the pet shows at that moment.</summary>
        private double _killFade = double.NaN;

        /// <summary>
        /// True when this pet's type declares a `sync` animation, so a "synchronise" request has
        /// something to play. Per pet, not global: `sync` is a magic name in the pet XML and every
        /// type carries its own (the converter synthesises one from the hub for each pet it emits).
        /// </summary>
        internal bool CanSync
        {
            // > 0, matching the -1 sentinel. `> 1` hid the tray's "Synchronise companions" row
            // from any pet that declared `sync` at id 1.
            get { return Animations != null && Animations.AnimationSync > 0; }
        }

            /// <summary>
            /// Run this pet's SYNC-animation, if its type declares one.
            /// </summary>
            /// <remarks>
            /// Kill, Sync, Drag and Fall are "Key-names" in the XML file. If you use one of them, this program will automatically run the animation linked to this names.
            /// </remarks>
        public void Sync()
        {
            if (Animations.AnimationSync > 0)
                SetNewAnimation(Animations.AnimationSync);
        }

            /// <summary>
            /// Timer tick. The entire animation is droved through this timer. The interval is set in the XML animation file.
            /// </summary>
            /// <remarks>
            /// On each tick, the next step is called. A step that throws is logged and the pet respawns; the third
            /// fault of the session removes the pet (see the catch).
            /// </remarks>
        private void Timer1_Tick(object sender, EventArgs e)
        {
            timer1.Enabled = false;
            // A tick-driven window never runs the classic engine: whatever re-armed the timer (Play, PlayChild, the
            // debug menu, a fault respawn) stops here, and the timer stays off.
            if (TickHost != null) return;
            if (AnimationStep < 0) AnimationStep = 0;
            try
            {
                // Poll independently of motion direction. Stationary, upward-only, dragged, and
                // window-attached pets must all yield to a fullscreen foreground window.
                CheckFullScreen();
                NextStep();
                if (IsDisposed)
                {
                    timer1.Enabled = false;
                }
                else
                {
					AnimationStep++;
                    UpdateSpeechFollow();   // keep any active bubble anchored over the pet's mouth
                    timer1.Enabled = true;
                }
            }
            catch (Exception ex)
            {
                // A tick that threw used to show a modal "Fatal Error" box over the desktop, leave THIS pet's
                // timer disabled for the session (the re-enable sits inside the try) and write nothing to the
                // diagnostic log, while every other pet kept ticking behind the modal (RA-234). The campaign
                // removed the commonest thrower (ResolveMagicAnimations) and left the handler. Now the fault is
                // RECORDED first, with what the pet was doing; the pet RESPAWNS, because Play() resets the
                // animation state and re-arms the timer, so a transient fault costs one spawn; and the THIRD
                // fault of the session removes the pet, because a skin that faults three times is broken and
                // a respawn loop over it would only fill the log. Per session rather than consecutive: a fault
                // on every other tick would otherwise respawn forever. A child is closed at once, since its
                // parent's next step decides whether another is spawned. A closed pet ticking on (the "why?"
                // the old comment asked) is answered by the IsDisposed test: nothing to record or revive.
                if (IsDisposed) return;
                _tickFaults++;
                LastTickFaultForSelfTest = ex.GetType().Name + ": " + ex.Message;   // read by --hardening-selftest only
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error,
                    "tick failed: " + ex.GetType().Name + ": " + ex.Message +
                    " (animation " + CurrentAnimation.ID + " '" + CurrentAnimation.Name + "', step " + AnimationStep +
                    ", fault " + _tickFaults + " of " + MaximumTickFaults + " this session)");
                bool isChild = Name != null && Name.IndexOf("child") == 0;
                if (isChild || _tickFaults >= MaximumTickFaults)
                {
                    StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error, isChild
                        ? "removing this child after its tick failed"
                        : "removing this companion after " + MaximumTickFaults + " tick faults this session");
                    try { Close(); } catch { }
                    return;
                }
                try { RespawnAfterTickFault(); }
                catch (Exception again)
                {
                    StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.error,
                        "respawn after a tick fault failed: " + again.GetType().Name + ": " + again.Message +
                        "; removing this companion");
                    try { Close(); } catch { }
                }
            }
        }

        // Normal recovery plays a new spawn, which can show a window. The headless fixture records it.
        internal virtual void RespawnAfterTickFault() { Play(); }

            /// <summary>
            /// After an animation is over and after a new animation was selected, this function will play the selected animation.
            /// </summary>
            /// <param name="id">Animation ID to play.</param>
        private void SetNewAnimation(int id)
        {
            using (CreateExpressionContext())
                SetNewAnimationCore(id);
        }

        private void SetNewAnimationCore(int id)
        {
            if (CurrentAnimation.ID == Animations.AnimationKill) return;
            if (id < 0)  // no animation found, spawn!
            {
                Play();
            }
            else
            {
				AnimationStep = -1;
                CurrentAnimation = Animations.GetAnimation(id);
                CurrentAnimation.UpdateValues(DisplayIndex);

                // Letting go has to work in BOTH directions. ReleaseWindowGrip implements "let go" by playing
                // the fall animation, but nothing did the inverse: a graph that transitioned INTO fall by its
                // own <next> edge kept the grip, and for the UNDERSIDE grip that is a permanent trap, because
                // that branch pins y to 0 and both of its release conditions test y. A pet that took the
                // ceiling poses' 24%-weighted edge to fall then hung under the window playing the falling
                // animation for ever, going nowhere. Measured on Hornet: 99% of window-underside grabs.
                if (GripMustRelease(windowGrip, id == Animations.AnimationFall,
                        CurrentAnimation.Start.Y.Value, CurrentAnimation.End.Y.Value))
                    hwndWindow = (IntPtr)0;   // the property clears windowGrip and the follow tracker

                // faceCursor: aim at the pointer as the animation BEGINS. `flip` is applied at the sequence
                // END instead (that is how `turn` reverses after playing its frames), but a gaze pose has to
                // be aimed before it is held, not after. Deliberately once on entry rather than tracked per
                // tick: the source does the same, re-entering its look action every few seconds to re-aim,
                // so the pet glances rather than swivelling continuously.
                // Sequence is a struct, so there is no null to guard; Action is simply empty when absent.
                if (string.Equals(CurrentAnimation.Sequence.Action, "faceCursor", StringComparison.OrdinalIgnoreCase))
                    FaceTheCursor();

                // v.1.2.6, "Keep companion above the taskbar": raise the pet over the taskbar again. Through Form.TopMost this
                // also took the focus, so the tray menu disappeared; ApplyTopMost raises it to the same place without
                // activating it (N-followups-01).
                if (Program.MyData.GetStealTaskbarFocus() &&
                    hwndFullscreenWindow == IntPtr.Zero &&
                    CurrentAnimation.Start.OffsetY != 0 &&
                    CurrentAnimation.Start.X.Value != 0)
                {
                    ApplyTopMost(true); // bring to top again on each new animation
                }

                // Check if animation ID has a child. If so, the child will be created.
                if (Animations.HasAnimationChild(id))
                {
                    PruneClosedChildren();
                    if (childDepth < MaximumChildDepth)
                    {
						foreach (TChild childInfo in Animations.GetAnimationChild(id))
						{
                            if (childBudget == null || !childBudget.TryAcquire())
                            {
                                StartUp.AddDebugInfo(
                                    StartUp.DEBUG_TYPE.warning,
                                    "active child-pet limit reached");
                                break;
                            }

                            Point parentVirtual = new Point(
                                AnimationRuntimeLimits.ClampFormCoordinate(PositionX),
                                AnimationRuntimeLimits.ClampFormCoordinate(PositionY + OffsetY));
                            Point parentLocal = DesktopGeometry.VirtualToMonitorLocal(
                                parentVirtual, ScreenBounds);
                            FormCompanion child = null;
                            try
                            {
							    child = new FormCompanion(
                                    Animations,
                                    Xml,
                                    this,
                                    parentLocal,
                                    !IsMovingLeft,
                                    DisplayIndex,
                                    childDepth + 1,
                                    childBudget);
                                child.Name = "child" + (childDepth + 1).ToString();
                                childs.Add(child);
							    child.Show(
                                    Math.Max(1, pictureBox1.Width),
                                    Math.Max(1, pictureBox1.Height));
							    child.PlayChild(id, childInfo);
                            }
                            catch
                            {
                                if (child != null)
                                {
                                    childs.Remove(child);
                                    child.childOwnershipReleased = true;
                                    try { child.Close(); } catch { }
                                    try { child.Dispose(); } catch { }
                                }
                                childBudget.Release();
                                throw;
                            }
                        }
                    }
                }

                timer1.Interval = AnimationRuntimeLimits.ClampInterval(
                    CurrentAnimation.Start.Interval.Value);
            }
        }

            /// <summary>
            /// The most important function. Each movement step is managed by this function:<br />
            /// Will calculate how much and where a pet should be positioned in the next step.<br />
            /// This function is called from <see cref="Timer1_Tick(object, EventArgs)"/>.
            /// </summary>
        private void NextStep()
        {
            Rectangle monitorBounds = ScreenBounds;
            Rectangle workArea = ScreenArea;
            double workRight =
                (long)workArea.X + Math.Max(0L, (long)workArea.Width);
            double workBottom =
                (long)workArea.Y + Math.Max(0L, (long)workArea.Height);

            // A leaving animation temporarily shrinks the borderless form to the visible
            // slice of its sprite. Physics and border detection must always work from the
            // full sprite dimensions on the following tick.
            if (IsLeaving)
            {
                Width = Math.Max(1, pictureBox1.Width);
                Height = Math.Max(1, pictureBox1.Height);
                pictureBox1.Left = 0;
                pictureBox1.Top = 0;
                Left = AnimationRuntimeLimits.ClampFormCoordinate(PositionX);
                Top = AnimationRuntimeLimits.ClampFormCoordinate(PositionY + OffsetY);
            }

            int totalSteps = Math.Max(1, CurrentAnimation.Sequence.TotalSteps);
            int lastStep = AnimationRuntimeLimits.LastStepIndex(totalSteps);
            int frameStep = Math.Max(0, Math.Min(AnimationStep, lastStep));
            int interpolationSteps =
                AnimationRuntimeLimits.InterpolationSteps(totalSteps);

                // If there is no repeat, we don't need to calculate the frame index.
            int sequenceFrameIndex = AnimationRuntimeLimits.SequenceFrameIndex(
                frameStep,
                CurrentAnimation.Sequence.Frames.Count,
                CurrentAnimation.Sequence.RepeatFrom);
            // While DRAGGING, a multi-frame drag animation is a SWING ARC, not a timed loop: its frames run
            // from "body trailing far left of the cursor" to "far right", and the original picks between them
            // by where the pet has lagged to. So drive it from the hand, not the clock.
            if (IsDragging && CurrentAnimation.Sequence.Frames.Count > 1)
                sequenceFrameIndex = DragSwingFrameIndex(CurrentAnimation.Sequence.Frames.Count);
            RenderCurrentFrame(
                GetSpriteFrame(CurrentAnimation.Sequence.Frames[sequenceFrameIndex]));

                // Get interval, opacity and offset interpolated from START and END values.
            long interval = CurrentAnimation.Start.Interval.Value +
                ((long)CurrentAnimation.End.Interval.Value -
                 CurrentAnimation.Start.Interval.Value) * frameStep / interpolationSteps;
            timer1.Interval = AnimationRuntimeLimits.ClampInterval(
                interval > int.MaxValue ? int.MaxValue :
                interval < int.MinValue ? int.MinValue : (int)interval);
            // Not once the kill fade owns the opacity (RA-235): frameStep is clamped to the last frame, so
            // this wrote End.Opacity on every fade tick, and the fade block below then wrote its own value
            // on top -- two writes per tick, the first of them a re-brightening for a kill that ends at 1.0.
            if (double.IsNaN(_killFade))
                SetPetOpacity(Math.Max(
                    0.0,
                    Math.Min(
                        1.0,
                        CurrentAnimation.Start.Opacity +
                        (CurrentAnimation.End.Opacity - CurrentAnimation.Start.Opacity) *
                        frameStep / interpolationSteps)));
			OffsetY = CurrentAnimation.Start.OffsetY +
                (double)(CurrentAnimation.End.OffsetY - CurrentAnimation.Start.OffsetY) *
                frameStep / interpolationSteps;

                // If dragging is enabled, move the pet to the mouse position.
            if (IsDragging)
            {
                // Self-heal a drag whose MouseUp never arrived. PictureBox1_MouseUp is the only other thing
                // that clears IsDragging, so anything stealing mouse capture mid-drag (a delayed screenshot
                // tool, the lock screen, a UAC prompt, an RDP reconnect) welded the pet to the cursor with no
                // way to put it down. Control.MouseButtons reads GLOBAL button state and needs no capture, so
                // it still sees the release we were never told about.
                if ((Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    // Same two steps the real MouseUp takes, in the same order.
                    if (Name.IndexOf("child") < 0) SetNewAnimation(Animations.AnimationFall);
                    EndDrag();      // next tick runs normal physics on the fall animation
                    return;
                }
                TrackDragSwing();
                // Grab the CHARACTER, not the padded window. Centring on Width alone left the cursor ~77px
                // off Hornet, whose sprite sits far to the right inside its 256px cell.
                SpriteInsets grab = GetSpriteInsets();
                PositionX = Left = Cursor.Position.X - (int)Math.Round(grab.Left + grab.Width / 2);
                PositionY = Top = Cursor.Position.Y - (int)Math.Round(grab.Top) - 2;
                return;
            }
            
            double x = CurrentAnimation.Start.X.Value;
            double y = CurrentAnimation.Start.Y.Value;
            // if TotalSteps is more than 1, we have to interpolate START and END values)
            if (CurrentAnimation.Sequence.TotalSteps > 1)
            {
                x += ((CurrentAnimation.End.X.Value - CurrentAnimation.Start.X.Value) * (double)frameStep / interpolationSteps);
                y += ((CurrentAnimation.End.Y.Value - CurrentAnimation.Start.Y.Value) * (double)frameStep / interpolationSteps);
            }
                // If a new animation need to be started
            bool bNewAnimation = false;
                // If animation is leaving screen, cut the form so that it is not visibile on multiscreens
            bool bLeavingScreen = false;
                // If the pet is "flipped", mirror the movement
            if (!IsMovingLeft) x = -x;

                // Contact the border with the CHARACTER, not the sprite window. A converted shimeji floats
                // inside a padded cell (Hornet: 176px of transparent padding on the left of a 256px cell), so
                // comparing raw window edges turned her around while she was still visibly inland. Computed
                // once per tick; SpriteBounds caches per Image, so this is a dictionary hit after the first
                // time a frame is seen. Hand-authored pets fill their frame and get zero insets, i.e. the
                // previous behaviour exactly.
            SpriteInsets ins = GetSpriteInsets();

                // Gripping the SIDE of a window. The pet is pinned to a moving target, so the rect is re-read
                // every tick rather than trusted from when the grip started: a window can be dragged, resized,
                // minimised or closed underneath it, and a pet still pinned to where the window used to be is
                // the most obviously broken thing this feature could do.
            NativeMethods.RECT gripRect = default(NativeMethods.RECT);
            bool gripping = false;
            if (windowGrip != WindowGrip.None)
            {
                if (GripWindowLost(hwndWindow, out gripRect))
                {
                    // The window is gone, hidden, cloaked, or reports a degenerate rect (minimised windows do).
                    // bNewAnimation with it, as the climbed-off-the-bottom release below already does:
                    // ReleaseWindowGrip swaps CurrentAnimation to the fall but renders nothing, so without
                    // it the tick finished showing the old climbing pose for one more step, at the old
                    // interval, with the y-detectors running against the fall (F263). The velocity is zeroed
                    // beside it, as every border transition zeroes its own: x and y were computed from the
                    // climbing animation at the top of the tick and the position update below still applies
                    // them, so without this the released pet took one step of the climb before it fell (RA-236).
                    ReleaseWindowGrip(true);
                    bNewAnimation = true;
                    x = 0; y = 0;
                }
                else if (windowGrip == WindowGrip.Bottom)
                {
                    gripping = true;
                    // The UNDERSIDE is the transpose of a side grip: Y is pinned and the pet travels
                    // horizontally, so the vertical velocity is the meaningless one here. The ceiling poses
                    // it hangs with have vy=0 anyway (asserted in the converter's self-test).
                    y = 0;
                    PositionY = GripPositionY(gripRect.Bottom, ins.Top);
                    // No delta tracking: the pin IS the follow. A window dragged sideways is handled by the
                    // existing left/right border checks below, which fire at the new rect.
                }
                else
                {
                    gripping = true;
                    // Horizontal velocity is meaningless while gripping -- the pet is held against the frame.
                    // The wall animations it grips with have vx=0 anyway; zeroing it here means a skin that
                    // wired a moving animation into the grip slides along the glass instead of off it.
                    x = 0;
                    // The sprite's FULL width (the picture box keeps it), never the form's: a colour-key pet near the
                    // screen's right edge is clipped by narrowing the form (the clip branch of the move), so pinning with
                    // Width pushed it right by its own clip every tick until it was a 1-pixel, invisible form
                    // (N-audit-1106-224). The insets are of the full sprite too.
                    PositionX = GripPositionX(windowGrip, gripRect.Left, gripRect.Right, Math.Max(1, pictureBox1.Width), ins.Left, ins.Right);
                    // Ride the window vertically too. Tracked as a DELTA rather than as a fixed offset from
                    // the window top, because the pet is climbing: its offset changes every tick by design,
                    // and only the part of the change the window caused should be added back.
                    if (_gripLastWindowTop != int.MinValue)
                        PositionY += gripRect.Top - _gripLastWindowTop;
                    _gripLastWindowTop = gripRect.Top;
                }
            }

            if(x < 0)   // moving left (detect left borders)
            {
                if (hwndWindow == (IntPtr)0)
                {
                    if (PositionX + ins.Left + x < workArea.X)    // left screen border!
                    {
                        int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.VERTICAL);
                        if (iBorderAnimation >= 0)
                        {
                            PositionX = workArea.X - ins.Left;
                            x = 0;
                            SetNewAnimation(iBorderAnimation);
                            bNewAnimation = true;
                        }
                        else
                        {
                            bLeavingScreen = true;
                        }
                    }
                }
                else
                {
                    if (SurfaceRect(hwndWindow, out NativeMethods.RECT rct))
                    {
                        if (PositionX + ins.Left + x < rct.Left)    // left window border!
                        {
                            // WINDOW as well as WINDOW_LEFT: the generic bit is what keeps every pet written
                            // before the edge was distinguishable behaving exactly as it did.
                            TNextAnimation.TOnly chosenOnly;
                            int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_LEFT, out chosenOnly, absenceIsNormal: true);
                            if (iBorderAnimation >= 0)
                            {
                                PositionX = rct.Left - ins.Left;
                                x = 0;
                                SetNewAnimation(iBorderAnimation);
                                bNewAnimation = true;
                                BeginWindowGrip(chosenOnly);
                            }
                            else
                            {
                                // Not anymore on the window. A pet that was STANDING on it simply stops
                                // tracking it and gravity takes over on the next tick -- but a pet that was
                                // GRIPPING has no gravity node, so leaving it in that animation strands it
                                // hanging in mid-air where the window edge used to be. The release starts
                                // the fall animation, so the tick has to finish as a new animation (F263).
                                if (windowGrip != WindowGrip.None) { ReleaseWindowGrip(true); bNewAnimation = true; x = 0; y = 0; }
                                else hwndWindow = (IntPtr)0;
                            }
                        }
                    }
                }
            }
            else if (x > 0)   // moving right (detect right borders)
            {
                if (hwndWindow == (IntPtr)0)
                {
                    if (PositionX + x + Width - ins.Right > workRight)    // right screen border!
                    {

                        int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.VERTICAL);
                        if (iBorderAnimation >= 0)
                        {
                            PositionX = workRight - Width + ins.Right;
                            x = 0;
                            SetNewAnimation(iBorderAnimation);
                            bNewAnimation = true;
                        }
                        else
                        {
                            bLeavingScreen = true;
                        }
                    }
                }
                else
                {
                    if (SurfaceRect(hwndWindow, out NativeMethods.RECT rct))
                    {
                        if (PositionX + x + Width - ins.Right > rct.Right)    // right window border!
                        {
                            TNextAnimation.TOnly chosenOnly;
                            int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_RIGHT, out chosenOnly, absenceIsNormal: true);
                            if (iBorderAnimation >= 0)
                            {
                                PositionX = rct.Right - Width + ins.Right;
                                x = 0;
                                SetNewAnimation(iBorderAnimation);
                                bNewAnimation = true;
                                BeginWindowGrip(chosenOnly);
                            }
                            else
                            {
                                // Not anymore on the window. A pet that was STANDING on it simply stops
                                // tracking it and gravity takes over on the next tick -- but a pet that was
                                // GRIPPING has no gravity node, so leaving it in that animation strands it
                                // hanging in mid-air where the window edge used to be. The release starts
                                // the fall animation, so the tick has to finish as a new animation (F263).
                                if (windowGrip != WindowGrip.None) { ReleaseWindowGrip(true); bNewAnimation = true; x = 0; y = 0; }
                                else hwndWindow = (IntPtr)0;
                            }
                        }
                    }
                }
            }
            if(bNewAnimation || bLeavingScreen)
            {
                // don't check anymore for y movement
            }
                // A gripping pet's vertical limits are the WINDOW's, not the screen's, and they are checked
                // before the screen ones because the window is inside the screen: falling through to the
                // taskbar test would let the pet climb straight past the frame it is supposed to be holding.
            else if (gripping)
            {
                // ins.Top + ins.Height is where the CHARACTER's feet are; SpriteInsets carries no Bottom
                // because every other caller wants the visible span rather than the padding under it.
                if (y > 0 && PositionY + ins.Top + ins.Height + y > gripRect.Bottom)
                {
                    // Climbed off the bottom of the window. There is nothing below to hold, so let go.
                    // Deliberately not a border transition: a pet that turned around here would climb the
                    // same three inches of window edge forever. Velocity zeroed with the release (RA-236).
                    ReleaseWindowGrip(true);
                    bNewAnimation = true;
                    x = 0; y = 0;
                }
                else if (y < 0 && PositionY + ins.Top + y < gripRect.Top)
                {
                    // Reached the top of the window, which is a surface the pet can stand on. WINDOW_TOP is
                    // the same situation FallDetect raises when it lands there from above, so a pet needs no
                    // extra vocabulary to come over the lip.
                    PositionY = gripRect.Top - Height;
                    OffsetY = 0;
                    y = 0;
                    int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_TOP);
                    if (iBorderAnimation >= 0)
                    {
                        SetNewAnimation(iBorderAnimation);
                        windowGrip = WindowGrip.None;   // standing on the top now, still on the same window
                    }
                    else
                    {
                        // Nothing to do up here. Let go rather than hover at the corner.
                        ReleaseWindowGrip(true);
                    }
                    bNewAnimation = true;
                    // Already true here -- y was zeroed at the top of this branch and x at the side-grip
                    // setup (a bottom grip zeroes y there, so y < 0 cannot reach this branch) -- and written
                    // out so every release in NextStep carries the same visible rule (RA-236).
                    x = 0; y = 0;
                }
            }
            else if(y > 0)   // moving down (detect taskbar and windows)
            {
                double bottomY = workBottom;

                if (PositionY + y > bottomY - Height) // border detected!
                {
                    int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.TASKBAR);
                    if (iBorderAnimation >= 0)
                    {
                        PositionY = bottomY - Height;
                        OffsetY = 0;
                        y = 0;
                        SetNewAnimation(iBorderAnimation);
                        bNewAnimation = true;
                    }
                    else
                    {
                        bLeavingScreen = true;
                    }
                }
                else
                {
                    WindowTopHit windowHit = FallDetect(y);
                    if (windowHit.Found)
                    {
                        int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_TOP);
                        if (iBorderAnimation >= 0)
                        {
                            PositionY = windowHit.Top - Height;
                            OffsetY = 0;
                            y = 0;
                            SetNewAnimation(iBorderAnimation);
                            bNewAnimation = true;
                            if (CurrentAnimation.Start.Y.Value != 0)
                            {
                                hwndWindow = (IntPtr)0;
                            }
                        }
                    }
                }
            }
            else if(y < 0)  // moving up, detect upper screen border and window undersides
            {
                // The underside of a window is checked FIRST, for the same reason the window top is checked
                // before the taskbar: a window is inside the screen, so testing the screen border first would
                // let a jumping pet pass straight through one on its way to the top of the display.
                //
                // ONLY AN ANIMATION THAT CAN HANG LOOKS UP (N-audit-1106-225). RiseDetect enumerates every top-level window,
                // with a title read and a title-bar query per visible one, on every upward tick. Its hit is used only when
                // the border pick below lands on an edge whose only is exactly window-bottom (GripFor), so for an animation
                // that declares no such edge every walk was thrown away, after a border roll whose winner was discarded.
                // The motion is unchanged: a refused hit already fell through to the screen-top test with the handle given
                // back, which is where a pet with no grip now goes directly.
                WindowTopHit underside = hwndWindow == (IntPtr)0 && Animations.HasUndersideGrip(CurrentAnimation.ID)
                    ? RiseDetect(y, ins) : WindowTopHit.None;
                if (underside.Found)
                {
                    TNextAnimation.TOnly chosenOnly;
                    // HangsFromUnderside: a wildcard or unconditional pick is declined before its sound plays, since it
                    // would not start here (N-bd-w7-host-1-02); the roll and its odds are unchanged.
                    int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.WINDOW | TNextAnimation.TOnly.WINDOW_BOTTOM, out chosenOnly, absenceIsNormal: true, plays: HangsFromUnderside);
                    WindowGrip hang = GripFor(chosenOnly);
                    if (iBorderAnimation >= 0 && hang == WindowGrip.Bottom)
                    {
                        PositionY = GripPositionY(underside.Top, ins.Top);
                        OffsetY = 0;
                        y = 0;
                        SetNewAnimation(iBorderAnimation);
                        BeginWindowGrip(chosenOnly);
                        bNewAnimation = true;
                    }
                    else
                    {
                        // Nothing wants to hang there. RiseDetect claimed the handle on the way in, so give
                        // it back: leaving it set would make the pet think it is standing on a window it is
                        // merely underneath, and the gravity branch would start following that window.
                        hwndWindow = (IntPtr)0;
                    }
                }
                if (bNewAnimation)
                {
                    // grabbed the underside; the screen border is not also a thing that happened
                }
                else if (PositionY + y < workArea.Y) // border detected!
                {
                    int iBorderAnimation = Animations.SetNextBorderAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.HORIZONTAL);
                    if (iBorderAnimation >= 0)
                    {
                        PositionY = workArea.Y;
                        y = 0;
                        SetNewAnimation(iBorderAnimation);
                        bNewAnimation = true;
                    }
                    else
                    {
                        bLeavingScreen = true;
                    }
                }
            }

            if (AnimationStep >= lastStep) // the final declared frame was rendered; animation is over
            {
                if (CurrentAnimation.ID == Animations.AnimationKill)
                {
                    // The kill is tested FIRST (RA-235). Nothing replaces CurrentAnimation once the kill has
                    // played (SetNewAnimationCore returns early for it), so this block runs on every fade tick,
                    // and the flip and the next-animation roll below were computed and then discarded on each
                    // of them: ten "no next animation found" warnings per converted pet (whose kill has no
                    // <next>), ten "new animation" lines per sheep, and for a hand-authored kill whose <next>
                    // carries a <sound>, a sound rolled per tick. The fade is seeded from the opacity the pet
                    // SHOWS, not 1.0: a converted kill's own ramp ends at 0, and re-seeding at 1.0 popped it
                    // back to full for a second fade. A kill that ended at 0 closes on this tick.
                    if (double.IsNaN(_killFade)) _killFade = KillFade.Seed(petOpacity);
                    double shown;
                    bool lastFadeTick = KillFade.Advance(ref _killFade, out shown);
                    SetPetOpacity(shown);
                    if (lastFadeTick) Close();
                }
                else
                {
                    int iNextAni;
                    // In any letter case, as the validator accepts it (CompanionXmlValidator: OrdinalIgnoreCase) and as
                    // faceCursor is tested on entry. An exact "flip" let action="Flip" load and never turn the pet
                    // (N-audit-1106-226).
                    if (string.Equals(CurrentAnimation.Sequence.Action, "flip", StringComparison.OrdinalIgnoreCase))
                    {
                        // Select the shared, lazily materialized mirrored view. Never mutate the
                        // Xml-owned originals because every root and child borrows the same frames.
                        FlipOrientation();
                    }
                    if(hwndWindow != (IntPtr)0)
                    {
                        iNextAni = Animations.SetNextSequenceAnimation(CurrentAnimation.ID, TNextAnimation.TOnly.WINDOW);
                    }
                    else
                    {
                        // If the logical full sprite is outside the monitor, spawn it again.
                        // The physical form can be a one-pixel clipped anchor and must not be
                        // used for this decision.
                        double candidateX = AnimationRuntimeLimits.ClampVirtualPosition(
                            PositionX + x,
                            workArea.X,
                            workArea.Width);
                        double candidateY = AnimationRuntimeLimits.ClampVirtualPosition(
                            PositionY + y,
                            workArea.Y,
                            workArea.Height);
                        double candidateTop = AnimationRuntimeLimits.ClampVirtualPosition(
                            candidateY + OffsetY,
                            workArea.Y,
                            workArea.Height);
                        if (AnimationRuntimeLimits.IsSpriteFullyOutside(
                            candidateX,
                            candidateTop,
                            pictureBox1.Width,
                            pictureBox1.Height,
                            monitorBounds.X,
                            monitorBounds.Y,
                            monitorBounds.Width,
                            monitorBounds.Height))
                        {
                            iNextAni = -1;
                        }
                        else
                        {
                            iNextAni = Animations.SetNextSequenceAnimation(
                                CurrentAnimation.ID,
                                PositionY + pictureBox1.Height + y >= workBottom - 2
                                    ? TNextAnimation.TOnly.TASKBAR
                                    : TNextAnimation.TOnly.NONE
                            );
                        }
                    }
                    if (iNextAni >= 0)
                    {
                        SetNewAnimation(iNextAni);
                        bNewAnimation = true;
                    }
                    else
                    {
                            // Child doesn't have a spawn, they will be closed once the animation is over.
                        if(Name.IndexOf("child")==0)
                        {
                            StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.info, "removing child");
                            Close();
                        }
                        else
                        {
                            Play();
                            return;
                        }
                    }
                }
            }
                // If there is a Gravity-Next animation, check if gravity is present.
            else if(CurrentAnimation.Gravity)
            {
                if(hwndWindow == (IntPtr)0)
                {
                    if(PositionY + y < workBottom - Height)
                    {
                        if(PositionY + y + 3 >= workBottom - Height) // allow 3 pixels to move without fall
                        {
                            y = workBottom - PositionY - Height;
                        }
                        else
                        {
                            int gravityNext = Animations.SetNextGravityAnimation(
                                CurrentAnimation.ID, TNextAnimation.TOnly.NONE);
                            // RESPAWNED? THEN THIS TICK IS OVER, exactly as the sequence-end path
                            // above already does with its Play(); return;.
                            //
                            // SetNewAnimation turns a negative id into Play(), which picks a
                            // fresh position and, under multiscreen, may pick a different
                            // DisplayIndex. Everything after this point in NextStep is still working
                            // from monitorBounds and workArea captured at the TOP of the method, off
                            // the OLD monitor: the freshly spawned position gets the old animation's
                            // velocity added to it and is then clipped against the wrong work area,
                            // which for a cross-monitor respawn is a total clip. That renders as a
                            // one-pixel sliver for a tick, sets IsLeaving, and enters the new
                            // animation several frames in through
                            // AnimationStep += Math.Max(1, Frames.Count / 3).
                            //
                            // A -1 here is not exotic: it is what the pet XML validator cannot rule
                            // out, because it sums ALL transitions while the lookup filters by
                            // eligibility first -- the same gap measured as 335 occurrences in 16
                            // hours for the border case.
                            SetNewAnimation(gravityNext);
                            if (gravityNext < 0) return;
                            bNewAnimation = true;
                        }
                    }
                }
                else
                {
                    if (AnimationStep > 0 && CheckTopWindow(true))
                    {
                        // No `Start.X.Value != 0 &&` in front of FollowWindow. That gate came with the fork
                        // (upstream has since dropped it too) and it meant a pet in a STATIONARY pose --
                        // sitting, sleeping, the poses a pet spends most of its window time in -- took the
                        // else branch when its window was dragged, dropped the handle and fell from where
                        // the window used to be, while a walking pet on the same window rode along (F264).
                        // FollowWindow already answers "did the window move" on its own, and the else
                        // branch already handles "covered", so the two cases separate without it.
                        if (FollowWindow())
                        {
                            // PositionY is FollowWindow's (moved by the window's delta); see the reasoning there.
                            PositionX = Left;
                            // The window may have been dragged to another monitor, carrying the
                            // pet with it. Without this the pet stands on the new screen while
                            // its physics keep resolving against the old one; see
                            // AdoptScreenUnderPet. Cheap per tick: a Contains test per screen,
                            // and UpdateValues only runs when the index actually changes.
                            AdoptScreenUnderPet();
                            return;
                        }
                        else
                        {
                            hwndWindow = (IntPtr)0;
                            int gravityNextOnWindow = Animations.SetNextGravityAnimation(
                                CurrentAnimation.ID, TNextAnimation.TOnly.WINDOW);
                            // Same reasoning as the floor case above: a respawn ends the tick.
                            SetNewAnimation(gravityNextOnWindow);
                            if (gravityNextOnWindow < 0) return;
                            bNewAnimation = true;
                        }
                    }
                }
            }

                // If a new animation was started, set the interval and the first animation frame image.
            if(bNewAnimation)
            {
                timer1.Interval = 1;    // execute immediately the first step of the next animation.
                //x = 0;                  // don't move the pet, if a new animation must be started
                //y = 0;                  //  if falling, set the pet to the new position
                RenderCurrentFrame(GetSpriteFrame(CurrentAnimation.Sequence.Frames[0]));
            }

			// Set the new pet position (and offset) in the screen. Keep logical
            // coordinates bounded before any conversion to WinForms integer bounds.
			PositionX = AnimationRuntimeLimits.ClampVirtualPosition(
                PositionX + x,
                workArea.X,
                workArea.Width);
			PositionY = AnimationRuntimeLimits.ClampVirtualPosition(
                PositionY + y,
                workArea.Y,
                workArea.Height);
            double renderTop = AnimationRuntimeLimits.ClampVirtualPosition(
                PositionY + OffsetY,
                workArea.Y,
                workArea.Height);

            int fullWidth = Math.Max(1, pictureBox1.Width);
            int fullHeight = Math.Max(1, pictureBox1.Height);
            int leftCut = AnimationRuntimeLimits.ClipCut(
                workArea.X - PositionX,
                fullWidth);
            int rightCut = AnimationRuntimeLimits.ClipCut(
                PositionX + fullWidth - workRight,
                fullWidth);
            int topCut = AnimationRuntimeLimits.ClipCut(
                workArea.Y - renderTop,
                fullHeight);
            int bottomCut = AnimationRuntimeLimits.ClipCut(
                renderTop + fullHeight - workBottom,
                fullHeight);
            bool hasCut =
                leftCut > 0 || rightCut > 0 || topCut > 0 || bottomCut > 0;

            // Derive clipping from absolute geometry on every tick. This also covers an
            // off-screen spawn moving inward and a leaving animation whose velocity
            // becomes zero; prior clipped dimensions are never reused cumulatively.
            // Alpha pets render through UpdateLayeredWindow (no child PictureBox to offset and
            // no form to shrink), so they skip form-resize clipping and always position full-size;
            // the only cost is a possible small overhang past a shared multi-monitor edge (v1).
            if (hasCut && !Xml.UsesAlpha)
            {
                IsLeaving = true;
                bool fullyClipped = false;
                int visibleWidth = Math.Max(0, fullWidth - leftCut - rightCut);
                int visibleHeight = Math.Max(0, fullHeight - topCut - bottomCut);

                if (visibleWidth > 0)
                {
                    Width = visibleWidth;
                    Left = AnimationRuntimeLimits.ClampFormCoordinate(
                        PositionX + leftCut);
                    pictureBox1.Left = -leftCut;
                }
                else
                {
                    fullyClipped = true;
                    Width = 1;
                    if (PositionX + fullWidth <= workArea.X)
                    {
                        Left = AnimationRuntimeLimits.ClampFormCoordinate(
                            (long)workArea.X - 1L);
                        pictureBox1.Left = -fullWidth;
                    }
                    else if (PositionX >= workRight)
                    {
                        Left = AnimationRuntimeLimits.ClampFormCoordinate(workRight);
                        pictureBox1.Left = fullWidth;
                    }
                    else
                    {
                        Left = AnimationRuntimeLimits.ClampFormCoordinate(workArea.X);
                        pictureBox1.Left = -leftCut;
                    }
                }

                if (visibleHeight > 0)
                {
                    Height = visibleHeight;
                    Top = AnimationRuntimeLimits.ClampFormCoordinate(
                        renderTop + topCut);
                    pictureBox1.Top = -topCut;
                }
                else
                {
                    fullyClipped = true;
                    Height = 1;
                    if (renderTop + fullHeight <= workArea.Y)
                    {
                        Top = AnimationRuntimeLimits.ClampFormCoordinate(
                            (long)workArea.Y - 1L);
                        pictureBox1.Top = -fullHeight;
                    }
                    else if (renderTop >= workBottom)
                    {
                        Top = AnimationRuntimeLimits.ClampFormCoordinate(workBottom);
                        pictureBox1.Top = fullHeight;
                    }
                    else
                    {
                        Top = AnimationRuntimeLimits.ClampFormCoordinate(workArea.Y);
                        pictureBox1.Top = -topCut;
                    }
                }

                if (fullyClipped)
                {
                    AnimationStep += Math.Max(
                        1,
                        CurrentAnimation.Sequence.Frames.Count / 3);
                }
            }
            else
            {
                IsLeaving = false;
                pictureBox1.Top = 0;
                pictureBox1.Left = 0;
                Width = fullWidth;
                Height = fullHeight;
                Left = AnimationRuntimeLimits.ClampFormCoordinate(PositionX);
                Top = AnimationRuntimeLimits.ClampFormCoordinate(renderTop);
            }

            
        }

            /// <summary>
            /// Detect if pet is still falling or if taskbar/window was detected.
            /// </summary>
            /// <param name="y">Y moves in pixels for the next step (function will detect if window/taskbar is inside the movement).</param>
            /// <returns>An explicit hit plus the virtual-screen Y coordinate of the window top.</returns>
        private WindowTopHit FallDetect(double y)
        {
            // Handles only. The title decides membership (the "Sheep" exemption and the has-a-title test)
            // and nothing reads it afterwards; both detectors used to keep it as a dictionary value, one
            // string per visible window per tick for no reader (F266).
            List<IntPtr> windows = new List<IntPtr>();
            NativeMethods.TITLEBARINFO titleBarInfo = new NativeMethods.TITLEBARINFO();
            titleBarInfo.cbSize = Marshal.SizeOf(titleBarInfo);

                // Enumerate all windows on the desktop (or the self-test's fixed list, EnumWindowsForSelfTest).
            EnumCandidateWindows(delegate (IntPtr hWnd, int lParam)
            {
                if (hWnd == Handle) return true;    // form itself, don't parse

                    // Enumerate only visible windows, and never a CLOAKED one (N-bd-int-w3-02): a pet must not land on a
                    // surface nobody can see. IsWindowVisible is true for a suspended UWP app (the Xbox app), the Windows
                    // Input Experience surface, which spans the whole desktop, and a window on another virtual desktop,
                    // though none of them is on screen. CheckTopWindow skips cloaked windows, so a cloaked window above
                    // such a candidate no longer hides it, and this filter is the only guard. CheckTopWindow, RiseDetect,
                    // the fullscreen scan and DesktopWindows skip them with this same test.
                if (NativeMethods.IsWindowVisible(hWnd) && !DesktopWindows.IsCloaked(hWnd))
                {
                    StringBuilder sTitle = new StringBuilder(128);
                    NativeMethods.GetWindowText(hWnd, sTitle, 128);
                    string title = sTitle.ToString();   // once, for the compare and the dictionary (F265)

                    // Sheep windows doesn't have a title bar, but we want detect if another pet is present
                    if (title == "Sheep") { }
                    // If there is no title bar, continue enumerating other windows
                    else if (!NativeMethods.GetTitleBarInfo(hWnd, ref titleBarInfo)) return true;
                    // If title bar is not visible, continue enumerating other windows
                    else if ((titleBarInfo.rgstate[0] & 0x00008000) > 0) // invisible
                        return true;

                        // If window has a title, add this window to list
                    if (title.Length > 0)
                    {
                        windows.Add(hWnd);
                    }
                }
                return true;
            });

                // For each valid window found:
            foreach (IntPtr window in windows)
            {
                    // Get size and position of window: its visible frame (N-audit-1106-228, see SurfaceRect)
                if (SurfaceRect(window, out NativeMethods.RECT rct))
                {
                        // If vertical position is in the falling range and pet is over window and window is at least 20 pixels under the screen border
                    if (DesktopGeometry.CrossesDescendingBoundary(
                            PositionY + Height,
                            y,
                            rct.Top) &&
						PositionX >= rct.Left - Width / 2 && PositionX + Width <= rct.Right + Width / 2 &&
						PositionY > 20 + ScreenArea.Y)
                    {
                            // Pet need to walk over THIS window!
                        hwndWindow = window;
                        currentWindowSize = rct;
                        // (A second GetWindowText into a StringBuilder nothing read sat here; the
                        // enumerator above had already read the title for its compare. Deleted, F265.)

						// If window is not covered by other windows, set this as current window for the pet.
						if (!CheckTopWindow(false))
                        {
								// Only if the option is set (this is an invasive functionality). Never for the self-test's
								// staged pet (EnumWindowsForSelfTest set): the option lives in the app's settings, which a
								// self-test flag does not load, and raising a probe would take focus from the desktop.
								// One predicate, asserted by --hardening-selftest (N-bd-int-w3-12).
							if (RaisesLandedWindow(EnumWindowsForSelfTest != null, () => Program.MyData.GetWindowForeground()))
							{
								NativeMethods.ShowWindow(window, 5);        // show window again
								NativeMethods.SetForegroundWindow(window);  // set focus to window
							}
                            return WindowTopHit.At(rct.Top);               // return the position for the pet
                        }
                        else
                        {
                            hwndWindow = (IntPtr)0;                         // window is covered by other windows, reset handle
                        }
                    }
                }
            }
            return WindowTopHit.None;     // no windows detected.
        }

        /// <summary>
        /// The mirror of <see cref="FallDetect"/>: a RISING pet's head passing into the underside of a
        /// window. Returns the window's bottom edge, and sets <see cref="hwndWindow"/> to it, so the pet can
        /// hang there the way it can stand on a top edge.
        ///
        /// A separate walk rather than a parameter on FallDetect. The two share the enumeration but nothing
        /// else: the boundary is the opposite edge, the crossing test is the opposite direction, and the
        /// z-order question is different -- standing on a window asks "is anything covering the surface I am
        /// on", hanging under one asks nothing of the sort, because a window in front of it does not stop it
        /// being underneath.
        ///
        /// Requires the pet's whole width to be inside the window rather than FallDetect's half-width
        /// tolerance. A pet standing half off a window's edge reads as balancing; one hanging half off the
        /// corner of a window reads as broken.
        /// </summary>
        private WindowTopHit RiseDetect(double y, SpriteInsets ins)
        {
            if (y >= 0) return WindowTopHit.None;

            var windows = new List<IntPtr>();   // handles only; see FallDetect (F266)
            NativeMethods.TITLEBARINFO titleBarInfo = new NativeMethods.TITLEBARINFO();
            titleBarInfo.cbSize = Marshal.SizeOf(titleBarInfo);

            EnumCandidateWindows(delegate (IntPtr hWnd, int lParam)
            {
                if (hWnd == Handle) return true;    // form itself, don't parse
                // Nor a CLOAKED window: a pet must not hang from a surface nobody can see (N-bd-int-w3-02, see FallDetect).
                if (!NativeMethods.IsWindowVisible(hWnd) || DesktopWindows.IsCloaked(hWnd)) return true;

                StringBuilder sTitle = new StringBuilder(128);
                NativeMethods.GetWindowText(hWnd, sTitle, 128);
                string title = sTitle.ToString();   // once, for the compare and the dictionary (F265)
                // ANOTHER COMPANION IS NEVER A CEILING (N-audit-1106-227). FallDetect lets a falling pet land on another
                // pet, which is why it exempts "Sheep" from the title-bar test; copied here, the exemption let a jumping
                // pet catch the underside of another companion's mostly transparent cell and hang from it in mid-air,
                // carried along as that companion moved. Rejected: testing the other pet's visible insets instead, which
                // would still hang one pet from another's sprite, a pose no skin draws for.
                if (title == "Sheep") return true;
                if (!NativeMethods.GetTitleBarInfo(hWnd, ref titleBarInfo)) return true;
                else if ((titleBarInfo.rgstate[0] & 0x00008000) > 0) return true;   // invisible title bar

                if (title.Length > 0) windows.Add(hWnd);
                return true;
            });

            double headY = PositionY + ins.Top;
            foreach (IntPtr window in windows)
            {
                NativeMethods.RECT rct;
                if (!SurfaceRect(window, out rct)) continue;
                if (rct.Right <= rct.Left || rct.Bottom <= rct.Top) continue;   // minimised

                // A maximised window's bottom edge sits on the work area, i.e. right on top of a pet
                // standing on the taskbar, and without this it would grab the underside on the first tick
                // of every jump it ever made. The window has to be genuinely overhead.
                if (rct.Bottom >= ScreenArea.Y + ScreenArea.Height - 4) continue;

                if (!DesktopGeometry.CrossesAscendingBoundary(headY, y, rct.Bottom)) continue;
                if (PositionX + ins.Left < rct.Left) continue;
                if (PositionX + ins.Left + ins.Width > rct.Right) continue;

                hwndWindow = window;
                currentWindowSize = rct;
                return WindowTopHit.At(rct.Bottom);
            }
            return WindowTopHit.None;
        }

        /// <summary>--hardening-selftest's seam (N-bd-int-w3-02): when set, FallDetect and RiseDetect offer these windows, in
        /// this order, to their candidate filters instead of the live desktop's top-level windows, so a staged landing's
        /// verdict does not depend on what else is open, and FallDetect does not raise the window it chose. Null in
        /// production; only the self-test sets it, on its own staged pet.</summary>
        internal IntPtr[] EnumWindowsForSelfTest;

        /// <summary>The candidate enumeration FallDetect and RiseDetect share: EnumWindows over the live desktop, or the
        /// self-test's <see cref="EnumWindowsForSelfTest"/> list, each window offered to <paramref name="consider"/> until it
        /// returns false.</summary>
        private void EnumCandidateWindows(NativeMethods.EnumWindowsProc consider)
        {
            IntPtr[] list = EnumWindowsForSelfTest;
            if (list == null)
            {
                NativeMethods.EnumWindows(consider, (IntPtr)0);
                return;
            }
            foreach (IntPtr hWnd in list)
                if (!consider(hWnd, 0)) return;
        }

        // Sentinel stored in hwndFullscreenWindow while the pet's monitor is blocked. The value is
        // only ever tested against IntPtr.Zero (re-topmost gate + speech suppression), never used as
        // a real window handle, so a marker is enough.
        private static readonly IntPtr FullscreenBlockedMarker = (IntPtr)1;

        /// <summary>
        /// The monitor this pet's TYPE is pinned to, or -1 when unpinned.
        ///
        /// A pin is deliberately stronger than "Allow multiple screens": that setting only decides whether an
        /// UNPINNED pet spawns on a random screen, whereas naming a monitor is an explicit instruction. A pin
        /// to a display that has been unplugged reads as unpinned, so the pet still appears somewhere.
        /// </summary>
        private int PinnedDisplay
        {
            get
            {
                try
                {
                    if (Program.MyData == null || Program.Mainthread == null) return -1;
                    // A child follows its parent; pinning it separately would tear a UFO off its sheep.
                    if (Name != null && Name.IndexOf("child") == 0) return -1;
                    // PetTypeId, NOT the petEntries registry. AddSheepCore calls Play() inside its
                    // initialize callback and only registers the pet AFTERWARDS, so a registry lookup here
                    // missed and fell back to the ACTIVE pet's id -- which is why a pet pinned to screen 2
                    // spawned on screen 1. PetTypeId comes from Animations, which is populated before the
                    // form is even constructed, so it is correct at spawn time.
                    string typeId = PetTypeId;
                    if (string.IsNullOrEmpty(typeId)) return -1;
                    return Program.MyData.GetPetMonitor(typeId, Screen.AllScreens.Length);
                }
                catch { return -1; }
            }
        }

        /// <summary>
        /// Is a fullscreen app occupying the monitor this pet is on, right now?
        ///
        /// Asked at SPAWN time, where the 300ms scan throttle is no help: a pet that respawns onto a blocked
        /// screen and waits for the next tick has already been seen over the game. Uses the same
        /// FullscreenScan the tick uses, so there is one detector and one policy.
        ///
        /// Answers FALSE on any failure. A pet that will not appear is worse than one that appears and is
        /// corrected a tick later, and this runs during spawn where throwing is not an option.
        /// </summary>
        private bool MonitorIsBlockedNow()
        {
            try
            {
                Screen[] screens = Screen.AllScreens;
                // WinForms supplies a fallback screen; the separate scan below can still fail or change size.
                if (screens.Length == 0) return false;
                bool[] blocked = FullscreenScan.BlockedMonitors(
                    Program.Mainthread != null ? Program.Mainthread.SheepHandles() : null);
                if (blocked == null || blocked.Length != screens.Length) return false;
                // Report it to the host too: this is a real scan, and letting it feed the shared state keeps a
                // module's IsFullscreenActive fresh at exactly the moment a pet is appearing.
                if (Program.Mainthread != null) Program.Mainthread.NoteFullscreenScan(blocked);

                string device = Screen.FromRectangle(Bounds).DeviceName;
                for (int i = 0; i < screens.Length; i++)
                    if (screens[i].DeviceName == device) return blocked[i];
                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// Record that the fullscreen check gave up, at most once per reason per process.
        ///
        /// Rate-limited by reason rather than unconditional, because this sits on the animation
        /// timer -- every tick, since the throttle moved to the shared scan -- and one companion can
        /// be on screen for hours. An unconditional line would bury the log it is meant to make
        /// readable, and LogCategory's own doc warns about exactly that for per-frame categories.
        /// </summary>
        private static readonly HashSet<string> _fullscreenStandDownsNoted =
            new HashSet<string>(StringComparer.Ordinal);

        private static void NoteFullscreenStandDown(string reason)
        {
            try
            {
                lock (_fullscreenStandDownsNoted)
                {
                    if (!_fullscreenStandDownsNoted.Add(reason)) return;
                }
                DiagnosticLog.Write(LogCategory.App, "warn", null,
                    "fullscreen stand-down SKIPPED: " + reason
                    + " -- a companion may stay visible over a fullscreen application");
            }
            catch { }
        }

        /// <summary>
        /// Stand this companion down if a fullscreen window owns the monitor it is on, and undo that the
        /// moment the monitor frees up.
        ///
        /// TWO CADENCES, deliberately different, and the reason the 300ms throttle that used to open this
        /// method is gone:
        ///
        ///   * the SCAN is throttled, once per 300ms for the whole desktop, in
        ///     <c>StartUp.BlockedMonitorsForStandDown</c>. It was throttled here instead, per instance,
        ///     which multiplied one desktop-wide answer by the number of companions -- 16 z-order walks
        ///     per cycle at MAX_SHEEPS. Whenever a monitor's centre is uncovered the early exit cannot
        ///     fire, and a walk asks user32 one question of every top-level window on the desktop and up
        ///     to seven more (user32 and dwmapi) of each visible one (FullscreenScan.BlockedMonitors).
        ///     Counted on 2026-11-08 with the walk-uncovered mode of tests/fullscreen-standdown-probe, a
        ///     read-only replica of that walk which counts each call: 796 calls over 670 top-level
        ///     windows. That is one day's desktop, not a constant; the 781 this comment gave before was
        ///     counted before the walk read each window's extended style and maximized frame.
        ///
        ///   * the ENFORCEMENT is NOT throttled, and must not be. A hidden companion keeps ticking, so its
        ///     animation can reach a respawn whose Play() shows the window again; the correction has to be
        ///     able to run before the next scan, or the flag-latch bug this method's own comments describe
        ///     comes back wearing a timestamp instead of a bool. Enforcing per tick also means the
        ///     stand-down still lands within 300ms of a game appearing, exactly as it did when each
        ///     companion scanned for itself -- the latency did not move, only the walk.
        ///
        /// So the per-tick cost is a cached array read plus, only when something IS fullscreen somewhere,
        /// the monitor lookup. "Nothing fullscreen anywhere" -- the state a desktop is in essentially all
        /// of the time -- is answered from the array without asking the OS anything at all.
        /// </summary>
        private void CheckFullScreen()
        {
            Screen[] screens = Screen.AllScreens;
            // WinForms supplies a primary-screen fallback when monitor enumeration returns none.
            if (screens.Length == 0)
            {
                // Each early exit below leaves this companion VISIBLE over whatever is fullscreen and
                // said nothing about it. "Anything visible over a fullscreen game, especially the UFO"
                // is on SMOKETEST.md's regression watchlist -- a bug that reached users -- and the
                // source invariant that guards this asserts the enforcement is not latched behind a
                // flag, which is true and cannot see the enforcement being skipped wholesale.
                // A control that stands down must say so; silence is indistinguishable from working.
                NoteFullscreenStandDown("no screens reported");
                return;
            }

            // The shared scan, which is also what feeds the host's module-facing state: a module asking
            // "is a game running" means ANY monitor, not the one this particular companion stands on, so
            // the collapse happens there and the per-monitor array comes back here intact.
            bool[] blocked;
            try
            {
                blocked = Program.Mainthread != null
                    ? Program.Mainthread.BlockedMonitorsForStandDown()
                    : null;
            }
            catch (Exception ex)
            {
                NoteFullscreenStandDown("the monitor scan threw " + ex.GetType().Name);
                return;
            }
            if (blocked == null)
            {
                NoteFullscreenStandDown("the monitor scan returned nothing");
                return;
            }
            if (blocked.Length != screens.Length)
            {
                NoteFullscreenStandDown("the monitor scan returned " + blocked.Length
                                        + " results for " + screens.Length + " screens");
                return;
            }

            // Which monitor this companion is on only matters if SOME monitor is blocked. When none is,
            // blocked[current] is false whatever current turns out to be, so the answer is already in
            // hand -- and skipping the lookup keeps a MonitorFromRect/GetMonitorInfo pair (176 bytes
            // allocated, measured) off the tick in the state a desktop is in almost all of the time.
            bool anyBlocked = false;
            for (int i = 0; i < blocked.Length; i++) if (blocked[i]) { anyBlocked = true; break; }

            int current = 0;
            if (anyBlocked)
            {
                string device = Screen.FromRectangle(Bounds).DeviceName;
                for (int i = 0; i < screens.Length; i++)
                    if (screens[i].DeviceName == device) { current = i; break; }
            }

            if (!anyBlocked || !blocked[current])
            {
                // Monitor is clear again: undo any hide/suppression and resume normal top-most.
                if (_fullscreenHidden || hwndFullscreenWindow != IntPtr.Zero) ClearFullscreenStandDown();
                return;
            }

            // Pet's monitor is blocked. Stop covering the game right away, then relocate or hide. Without activating
            // the pet, and nothing at all on the ticks after the first (ApplyStandDownZOrder, N-host-fixes-02).
            hwndFullscreenWindow = FullscreenBlockedMarker;
            ApplyStandDownZOrder(true);
            if (_speech != null && !_speech.IsDisposed)
                _speech.SetFullscreenSuppressed(true);

            // Children follow their parent's animation and must not re-spawn themselves.
            bool isChild = Name != null && Name.IndexOf("child") == 0;

            var monitors = new List<Rectangle>(screens.Length);
            for (int i = 0; i < screens.Length; i++) monitors.Add(screens[i].Bounds);
            // A PINNED pet never relocates: "Hornet on monitor 2" is an instruction, not a preference to be
            // overridden the first time a game starts. It hides instead and comes back when the screen frees.
            // An UNPINNED pet keeps the old behaviour and moves to a free monitor rather than vanishing.
            int target = (isChild || PinnedDisplay >= 0)
                ? -1
                : DesktopGeometry.ChooseRelocationTarget(current, monitors, blocked);

            if (target >= 0)
            {
                DateTime now = DateTime.UtcNow;
                if ((now - _lastRelocateUtc).TotalMilliseconds < 1200) return;   // no rapid bouncing
                _lastRelocateUtc = now;
                _fullscreenHidden = false;
                if (IsHandleCreated && !IsDisposed)
                    BeginInvoke(new Action(delegate { RelocateToDisplay(target); }));
            }
            else
            {
                // No free monitor (single screen, every screen blocked, or a child): hide instead.
                //
                // ENFORCED on every scan, not latched behind `!_fullscreenHidden`. The latch was a desync
                // waiting to happen and it happened: a hidden pet KEEPS TICKING, so its animation runs on
                // invisibly and can reach a respawn (`spawn_ship` in the sheep). Play() then sets Visible and
                // TopMost unconditionally, while `_fullscreenHidden` stayed true -- so this branch believed it
                // had already hidden the pet and never hid it again. Result: a UFO flying over a fullscreen
                // borderless game, permanently, because the very flag meant to keep it away said "done".
                //
                // Asking "is it visible?" instead of "did I hide it?" cannot desync: the window's own state is
                // the truth, and anything that shows the pet behind our back is corrected within one scan.
                _fullscreenHidden = true;
                if (Visible) Visible = false;
            }
        }

        /// <summary>
        /// Undo the stand-down on the CLEAR-BRANCH exit: show the window again, allow top-most, let the bubble
        /// be top-most, and say the line that was deferred while the monitor was blocked. The other exit,
        /// RelocateToDisplay, does not call this (RA-239): it repeats the marker clear, the bubble un-suppress
        /// and the replay inline, because its TopMost and Visible have to be decided by Play() against the
        /// TARGET monitor, and running this method there would raise the pet over the game on the still
        /// blocked monitor for the interval before Play() moves it. What keeps the two exits in step is the
        /// F268 invariant in tests/runtime-hardening-selftest.ps1, which pins both bodies and the relocation's
        /// order (un-suppress before Play), not a shared body. F268 is the drift that made this explicit:
        /// relocation cleared the marker but never un-suppressed the bubble, and the clear branch that would
        /// have done so was gated on the very marker relocation had just cleared, so a pet that relocated
        /// mid-sentence kept a non-TopMost bubble behind the windows on its new monitor.
        /// </summary>
        /// <remarks>
        /// The show above still goes through WinForms, and no longer activates the pet (N-followups-01, lane
        /// feature/followups2): Form.SetVisibleCore focuses a form it shows whose Form.TopMost flag is set, and since
        /// N-host-fixes-02 that flag had stopped following the stand-down, so a pet HIDDEN by one was focused as it came
        /// back. The pet is off Form.TopMost everywhere now (ApplyTopMost), its flag is never set, and this show is
        /// SW_SHOWNOACTIVATE alone (ShowWithoutActivation). The z-order call after it is the stand-down's own.
        /// </remarks>
        private void ClearFullscreenStandDown()
        {
            if (_fullscreenHidden) { _fullscreenHidden = false; if (!Visible) Visible = true; }
            if (hwndFullscreenWindow != IntPtr.Zero)
            {
                hwndFullscreenWindow = IntPtr.Zero;
                ApplyStandDownZOrder(false);   // back to the top of the topmost band, without activating
            }
            if (_speech != null && !_speech.IsDisposed) _speech.SetFullscreenSuppressed(false);
            ReplayDeferredSpeech();
        }

        /// <summary>
        /// THE STAND-DOWN'S Z-ORDER NEVER GOES THROUGH Form.TopMost (N-host-fixes-02, lane feature/followups): the speech
        /// bubble's shape (FormSpeech.ApplyZOrder, N-cli-model-effort-16). WinForms' TopMost setter calls SetWindowPos
        /// with SWP_NOMOVE | SWP_NOSIZE and no SWP_NOACTIVATE, so each stand-down change, when a fullscreen window took
        /// this pet's monitor and when it let go, could take activation while the app owned the foreground (its tray
        /// menu, Settings). Now each change is ONE SetWindowPos with SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE, and there
        /// is none when the window already has the z-order asked for, which is every blocked tick after the first.
        ///
        /// Z-ORDER AS BEFORE. HWND_NOTOPMOST puts the pet above every non-topmost window and below the topmost band, and
        /// HWND_TOPMOST at the top of the topmost band, which is where the setter's same two calls put it: a pet that
        /// comes back from a stand-down is above other windows as it was. The activation the setter added moved nothing.
        ///
        /// "Already has it" is the WINDOW's own WS_EX_TOPMOST bit, not Form.TopMost, which the pet never sets
        /// (ApplyTopMost), and not the policy field, which the other writes set without asking: the bit is what the
        /// window has, whoever put it there. The policy follows the stand-down here too, for a window created later.
        /// </summary>
        internal void ApplyStandDownZOrder(bool standDown)
        {
            if (IsDisposed) return;
            _topMost = !standDown;
            if (!IsHandleCreated) return;   // CreateParams creates the window to match
            IntPtr insertAfter;
            if (!StandDownZOrder(standDown, (DesktopWindows.ExtendedStyle(Handle) & FormSpeech.WsExTopMost) != 0, out insertAfter)) return;
            ApplyZOrder(insertAfter);
        }

        /// <summary>
        /// THE PET'S TOPMOST WRITE, every one but the stand-down's, NEVER THROUGH Form.TopMost (N-followups-01, lane
        /// feature/followups2; the speech bubble's shape, d5115b2). Play's spawn, the per-animation raise ("Keep companion
        /// above the taskbar"), a grab and StartUp.TopMostSheeps (a left-click on the tray icon) all wrote the WinForms
        /// setter, which calls SetWindowPos with SWP_NOMOVE | SWP_NOSIZE and no SWP_NOACTIVATE, so each could take
        /// activation while the app owned the foreground: the tray menu closed, a Settings dropdown shut. And the flag it
        /// leaves set is read by WinForms twice more, both activating: Form.CreateHandle re-runs the setter for a set flag,
        /// and Form.SetVisibleCore focuses a form it shows whose flag is set, which is how a pet hidden by a stand-down
        /// was focused as it came back (ClearFullscreenStandDown), and every new pet as it first showed.
        ///
        /// Now: the window is created topmost by its own style (CreateParams, while <see cref="_topMost"/> says so; the
        /// Designer no longer sets the flag), and each write is ONE SetWindowPos with SWP_NOMOVE | SWP_NOSIZE |
        /// SWP_NOACTIVATE. Z-ORDER AS BEFORE: every call the setter made, made here with the same insert-after
        /// (HWND_TOPMOST to the top of the topmost band, HWND_NOTOPMOST to the top of the rest), and made on every call as
        /// the setter's was, because each is a RAISE as well as a state: the per-animation raise and the tray click exist
        /// to put the pet back over windows that came up since, the taskbar among them. Only the stand-down skips a call
        /// that changes nothing (<see cref="ApplyStandDownZOrder"/>), since it runs on every blocked tick. Before the
        /// window exists the policy is only recorded, and CreateParams creates it to match.
        ///
        /// Refused: WS_EX_NOACTIVATE on the root pet, as its children have. It changes more than z-order (whether a
        /// click activates the pet at all, which its grab and its debug menu run under), and its effect on a programmatic
        /// SetWindowPos is not documented, which is why the bubble refused it too.
        /// </summary>
        internal void ApplyTopMost(bool topMost)
        {
            if (IsDisposed) return;
            _topMost = topMost;
            if (!IsHandleCreated) return;   // CreateParams creates the window to match
            ApplyZOrder(topMost ? FormSpeech.HwndTopMost : FormSpeech.HwndNoTopMost);
        }

        /// <summary>The pet's topmost policy: what CreateParams creates a window with, and what the last
        /// <see cref="ApplyTopMost"/> or <see cref="ApplyStandDownZOrder"/> asked for. Never Form.TopMost.</summary>
        private bool _topMost = true;

        /// <summary>The pet's ONE z-order call, for every write above: no move, no size, NO ACTIVATION. A failure is
        /// ignored, as the WinForms setter ignored it: the next write tries again.</summary>
        private void ApplyZOrder(IntPtr insertAfter)
        {
            Func<IntPtr, IntPtr, uint, bool> seam = ZOrderForSelfTest;
            if (seam != null) { seam(Handle, insertAfter, ZOrderFlags); return; }
            NativeMethods.SetWindowPos(Handle, insertAfter, 0, 0, 0, 0, ZOrderFlags);
        }

        /// <summary>Whether a stand-down change has anything to do, and where it puts the window: standing down from
        /// topmost goes below the topmost band, coming back to it goes to its top, and a window already where the
        /// stand-down wants it is left alone. Pure, for --hardening-selftest.</summary>
        internal static bool StandDownZOrder(bool standDown, bool topMostNow, out IntPtr insertAfter)
        {
            insertAfter = standDown ? FormSpeech.HwndNoTopMost : FormSpeech.HwndTopMost;
            return standDown == topMostNow;
        }

        /// <summary>The pet's one z-order call's flags (<see cref="ApplyZOrder"/>): no move, no size, NO ACTIVATION.</summary>
        internal const uint ZOrderFlags = FormSpeech.SwpNoMove | FormSpeech.SwpNoSize | FormSpeech.SwpNoActivate;

        /// <summary>--hardening-selftest's seam: when set, receives (window, insert-after, flags) instead of SetWindowPos,
        /// so the check sees each of the pet's z-order calls and its flags. Null in production.</summary>
        internal Func<IntPtr, IntPtr, uint, bool> ZOrderForSelfTest;

        /// <summary>Move the pet to <paramref name="target"/> and re-spawn there (a natural fall-in).</summary>
        private void RelocateToDisplay(int target)
        {
            if (IsDisposed) return;
            if (target < 0 || target >= Screen.AllScreens.Length) return;
            _fullscreenHidden = false;
            hwndFullscreenWindow = IntPtr.Zero;     // the target monitor is free; allow top-most again
            // The bubble too (F268): SetFullscreenSuppressed(true) ran in the blocked branch that queued
            // this relocation, and nothing else would run the matching false now that the marker is clear.
            if (_speech != null && !_speech.IsDisposed) _speech.SetFullscreenSuppressed(false);
            DisplayIndex = target;
            _forcedDisplayIndex = target;           // keep Play() from re-randomising under multiscreen
            Play();
            // Play() re-decides against the TARGET monitor; only if it came up visible is the deferred line due.
            if (!_fullscreenHidden) ReplayDeferredSpeech();
        }

        /// <summary>
        /// Whether this companion is stood down for a fullscreen window right now: hidden because no free monitor is
        /// left (one screen, every screen blocked, a pinned companion or a child), or still on a blocked monitor with
        /// the marker set while its move to a free one is queued. False once it is in view on a free monitor.
        ///
        /// The ONE definition (lane feature/fullscreen-per-monitor, app 1.5.0). SayWithDwell holds a line on it, and
        /// CompanionHost answers a module's ICompanionStandDown.IsCompanionStoodDown from it, so "the host held this
        /// companion's line" and "a module was told this companion cannot be seen" cannot disagree. Before 1.5.0 the
        /// condition lived inline in SayWithDwell and modules had only IHost.IsFullscreenActive, the any-monitor
        /// answer, which is how AI Brain came to refuse its hotkey for a companion in plain view beside a game on
        /// another monitor. StartUp.AnyCompanionInView reads it too, for the sound rule. Not IsFullscreenBlocked, which
        /// is the marker alone and answers the TopMost question: a companion SPAWNED onto a blocked monitor is hidden
        /// with no marker set (Play: _fullscreenHidden = spawningOntoBlockedMonitor), and it cannot be seen either.
        /// </summary>
        internal bool IsStoodDownForFullscreen
        {
            get { return hwndFullscreenWindow != IntPtr.Zero || _fullscreenHidden; }
        }

        private bool FollowWindow()
        {
            if (hwndWindow != IntPtr.Zero)
            {
				// Get window size and position of the current pet
				NativeMethods.RECT rctO;
                if (!SurfaceRect(hwndWindow, out rctO) ||
                    rctO.Right <= rctO.Left ||
                    rctO.Bottom <= rctO.Top)
                    return false;

                // A `rctO.Top == 0 && rctO.Bottom == 0` guard sat here, commented "window
                // disappeared! Maybe it was closed." It was unreachable: the check above returns
                // false whenever `rctO.Bottom <= rctO.Top`, and 0 <= 0 satisfies that, so a
                // zero-height rect never reached this line. The closed-window case it describes is
                // already handled by the GetWindowRect failure and the degenerate-rect test above.

                if (currentWindowSize.Top != rctO.Top || currentWindowSize.Left != rctO.Left || currentWindowSize.Right != rctO.Right)
                {
                    // The pet's height moves by the WINDOW'S vertical delta, and the form is drawn from it at this step's
                    // offset (N-bd-w9-host-1-01). It used to be read back as PositionY = Top - OffsetY after Top was moved,
                    // but Top still held the PREVIOUS step's OffsetY while this step's had already been interpolated, so on
                    // an animation whose offset ramps (50 of the 3589 in the bundled classic companions) every moving step
                    // shifted the pet by that step's offset change: measured on a staged 0 to -20 ramp dragged 80 px down
                    // over eight steps, it ended 16 px sunk into its window (--hardening-selftest, "ride:"). With a held
                    // offset the two agree, and that ride is unchanged. Left is still read back below (no offset, so no
                    // drift); it truncates a sub-pixel X as it always has. Nothing moves until the new place is known: a
                    // resize the X scaling refuses returns false with the pet where it was.
                    // same width as before
                    if (rctO.Right - rctO.Left == currentWindowSize.Right - currentWindowSize.Left)
                    {
                        Left -= (currentWindowSize.Left - rctO.Left);
                    }
                    else // new width
                    {
                        int scaledLeft;
                        if (!DesktopGeometry.TryScaleWindowRelativeX(
                                Left,
                                currentWindowSize.Left,
                                currentWindowSize.Right,
                                rctO.Left,
                                rctO.Right,
                                out scaledLeft))
                            return false;
                        Left = scaledLeft;
                    }
                    PositionY += rctO.Top - currentWindowSize.Top;
                    Top = AnimationRuntimeLimits.ClampFormCoordinate(PositionY + OffsetY);
                    currentWindowSize = rctO;
                    return true;
                }
            }
            return false;
        }

        /// <summary>--hardening-selftest's seam: when set, CheckTopWindow walks these windows, top first, instead of the live
        /// desktop z-order, so a staged ride's verdict does not depend on what else is open (N-bd-w9-host-1-01: its hidden
        /// ridden window sits near the bottom of the live walk, measured z 668 of 686, and a z-order raise does not move
        /// it). Null in production; only the self-test sets it, on its own staged pet.</summary>
        internal IntPtr[] ZOrderWalkForSelfTest;

            /// <summary>
            /// Check if current window handler is still valid (if another window cover the visual of this window, it must not be used as window)
            /// </summary>
            /// <param name="bCheck">Check if it is still valid. Set false if window is not proofed, true if pet is already walking on a window => check if window is still valid.</param>
            /// <returns>True if window is still valid and present. False if window is not anymore there.</returns>
            /// <seealso cref="NativeMethods.GetWindow(IntPtr, int)"/>
            /// <seealso cref="NativeMethods.GetTitleBarInfo(IntPtr, ref NativeMethods.TITLEBARINFO)"/>
        private bool CheckTopWindow(bool bCheck)
        {
                // Check only if we have a valid window handler
            if (hwndWindow != IntPtr.Zero)
            {
				// Get window size and position of the current pet
				SurfaceRect(hwndWindow, out NativeMethods.RECT rctO);

				// If pet was walking on a window, check if window is still in the same position
				if (bCheck)
                {
                    if(currentWindowSize.Top != rctO.Top || currentWindowSize.Left != rctO.Left || currentWindowSize.Right != rctO.Right)
                    {
                        return true;
                    }
                    // A stood-on window that has become CLOAKED or HIDDEN is no longer a surface: a suspended UWP app, a
                    // window moved to another virtual desktop (N-bd-int-w3-13), or one hidden without closing, such as an app
                    // that hides to the tray (N-bd-d-hidden-window). Its rect does not change, and the walk below asks only
                    // what covers it, so a pet stood on a surface nobody could see. The grip release asks the same two.
                    if (DesktopWindows.IsCloaked(hwndWindow) || !NativeMethods.IsWindowVisible(hwndWindow))
                    {
                        return true;
                    }
                }

                // The CHARACTER's span in this frame, not eSheep's fixed 40 px from the frame's left edge (N-audit-1106-230):
                // for a padded pet that strip is mostly transparent padding, so a window over the character was missed and one
                // over the padding dropped it. The same span RiseDetect's whole-width rule tests. A pet with no picture yet
                // gets the whole frame (GetSpriteInsets' zero insets).
                SpriteInsets coverIns = GetSpriteInsets();
                double coverLeft = PositionX + coverIns.Left;
                double coverRight = coverLeft + coverIns.Width;

                    // Get more informations about the current window title bar
                NativeMethods.TITLEBARINFO titleBarInfo = new NativeMethods.TITLEBARINFO();
                titleBarInfo.cbSize = Marshal.SizeOf(titleBarInfo);

                IntPtr[] walk = ZOrderWalkForSelfTest;
                int walked = 0;
                IntPtr NextWindow(IntPtr previous)
                {
                    if (walk != null) return walked < walk.Length ? walk[walked++] : IntPtr.Zero;
                    return previous == IntPtr.Zero ? NativeMethods.GetTopWindow(IntPtr.Zero) : NativeMethods.GetWindow(previous, 2);
                }

                bool CoversSurface(IntPtr hwnd2)
                {
                    // A CLOAKED window is not on screen, though IsWindowVisible is true for it: a suspended UWP app (the
                    // Xbox app), the Windows Input Experience surface, a window on another virtual desktop. Counted, it
                    // knocked a pet standing on a window off it under a window nobody could see (measured: the Xbox app's
                    // CoreWindow, DWMWA_CLOAKED 2, dropped --hardening-selftest's riding pet, N-bd-w9-host-1-01). The
                    // fullscreen scan and DesktopWindows skip them with this same test.
                    if (NativeMethods.IsWindowVisible(hwnd2) && !DesktopWindows.IsCloaked(hwnd2))
                    {
                        StringBuilder sTitle = new StringBuilder(128);
                        NativeMethods.GetWindowText(hwnd2, sTitle, 128);

                        //Debug.WriteLine("--> " + sTitle);

                        // If window has a title bar
                        if (sTitle.Length > 0 && NativeMethods.GetTitleBarInfo(hwnd2, ref titleBarInfo))
                        {
                            // If window has a title name and a valid size and is not fullscreen.
                            //
                            // `Bottom >= Top`, NOT `Bottom >= 0`. TITLEBARINFO.rcTitleBar is in SCREEN
                            // coordinates, so on a monitor arranged ABOVE the primary (negative Y) every
                            // real title bar has a negative Bottom and the old test rejected every genuine
                            // occluder there: FallDetect landed pets on windows hidden behind a maximised
                            // one, and a standing pet never dropped when a window slid over its surface
                            // (F270). What the test is FOR is telling a real title bar (a non-empty rect)
                            // from none; that is a rect-shape question, not a screen-position one. A pet
                            // window reports GetTitleBarInfo TRUE with an all-zero rect, so it still passes
                            // through `0 >= 0` exactly as before and other pets keep counting as occluders.
                            // The `|| sTitle == "sheep"` clause that sat beside this test admitted nothing
                            // (companion windows are titled "Sheep", and string equality is ordinal) and the
                            // rect test admits them anyway, so it is gone (RA-240). Note the test cannot
                            // reject any rect GetTitleBarInfo returns; the occluder filter is the has-a-title
                            // test above plus the geometry below.
                            if (SurfaceRect(hwnd2, out NativeMethods.RECT rct) &&
                                titleBarInfo.rcTitleBar.Bottom >= titleBarInfo.rcTitleBar.Top)
                            {
                                //Debug.WriteLine("   -->  Pos:" + rct.Top + "," + rct.Left + " - Size:" + (rct.Right - rct.Left).ToString() + "," + (rct.Bottom - rct.Top).ToString());
                                if (rct.Top < rctO.Top && rct.Bottom > rctO.Top)
                                {
                                    if (rct.Left < coverLeft && rct.Right > coverRight)
                                    {
                                        //Debug.WriteLine("   --> Window found!");
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                    return false;
                }
                return DesktopWindows.IsSurfaceCovered(hwndWindow, NextWindow, CoversSurface);
            }
            return false;
        }
         
            /// <summary>
            /// Picture box fills the form, so mouse events are managed by this object: mouse pressed = pick pet. 
            /// </summary>
            /// <param name="sender">The caller object.</param>
            /// <param name="e">Mouse event values.</param>
        private void PictureBox1_MouseDown(object sender, MouseEventArgs e)
        {
            if (TickHost != null && e.Button == MouseButtons.Left)
            {
                TickHost.Pointer(this, Shimeji.TickInputKind.Press, Cursor.Position);
                return;
            }
            if (e.Button == MouseButtons.Left && Name.IndexOf("child") < 0)
            {
                hwndWindow = (IntPtr)0;             // Remove window handles
                // The two calls the TopMost setter made here, in the same order and to the same places, without
                // activating (N-followups-01): the click has already activated the pet, so nothing is lost.
                ApplyTopMost(false);
                // Re-assert topmost only when no fullscreen app owns this screen. Grabbing a pet must not be
                // a way to force it back over a game; CheckFullScreen sets the marker while blocked.
                ApplyTopMost(hwndFullscreenWindow == IntPtr.Zero);   // Set again the topmost
				IsDragging = true;                   // Flag it as dragging pet
                SetNewAnimation(Animations.AnimationDrag);  // Set the dragging animation (if present)
            }
            else if (e.Button == MouseButtons.Right && !RightPressOpensDebugMenu())
            {
                if (Name.IndexOf("child") >= 0) return;
                // Poking the sheep (right-click) -> a fortune. Pass THIS pet: it is the one the user clicked,
                // and the host cannot recover that afterwards (it used to fall back to the first pet on
                // screen, so poking pet #5 was reported as pet #1).
                ReportPoke(this);
            }
            else if (e.Button == MouseButtons.Right && Name.IndexOf("child") < 0)
            {
                ContextMenuStrip cm = new ContextMenuStrip();
                cm.Items.Add("ID." + CurrentAnimation.ID + " - " + CurrentAnimation.Name).Enabled = false;
                cm.Items.Add("-");
                ToolStripMenuItem menuNext = (ToolStripMenuItem)cm.Items.Add("Next");
                ToolStripMenuItem menuBorder = (ToolStripMenuItem)cm.Items.Add("Border");
                ToolStripMenuItem menuGravity = (ToolStripMenuItem)cm.Items.Add("Gravity");
                cm.Items.Add("-");
                ToolStripMenuItem menuSpawn = (ToolStripMenuItem)cm.Items.Add("Spawns");

                List<TNextAnimation> list = Animations.GetNextAnimations(CurrentAnimation.ID, true, false, false);
                foreach (TNextAnimation ani in list)
                {
                    ToolStripItem menu = menuNext.DropDownItems.Add("ID." + ani.ID + " - " + DebugMenuName(ani.ID) + "\t (Prob: " + ani.Probability + ") only:" + ani.only.ToString());
                    menu.Click += (ms, me) => { SetNewAnimation(ani.ID); };
                }
                if (list.Count == 0) menuNext.Enabled = false;

                list = Animations.GetNextAnimations(CurrentAnimation.ID, false, true, false);
                foreach (TNextAnimation ani in list)
                {
                    ToolStripItem menu = menuBorder.DropDownItems.Add("ID." + ani.ID + " - " + DebugMenuName(ani.ID) + "\t (Prob: " + ani.Probability + ") only: " + ani.only.ToString());
                    menu.Click += (ms, me) => { SetNewAnimation(ani.ID); };
                }
                if (list.Count == 0) menuBorder.Enabled = false;

                list = Animations.GetNextAnimations(CurrentAnimation.ID, false, false, true);
                foreach (TNextAnimation ani in list)
                {
                    ToolStripItem menu = menuGravity.DropDownItems.Add("ID." + ani.ID + " - " + DebugMenuName(ani.ID) + "\t (Prob: " + ani.Probability + ") only:" + ani.only.ToString());
                    menu.Click += (ms, me) =>{ SetNewAnimation(ani.ID); };
                }
                if (list.Count == 0) menuGravity.Enabled = false;

                List<TSpawn> listS = Animations.GetNextSpawns();
                foreach (TSpawn spa in listS)
                {
                    ToolStripItem menu = menuSpawn.DropDownItems.Add("ID." + spa.Next + " - " + DebugMenuName(spa.Next) + "\t (Prob: " + spa.Probability + ")");
                    menu.Click += (ms, me) => 
                    {
                        //Top = ScreenBounds.Y + spa.Start.Y.GetValue(DisplayIndex);
                        //Left = ScreenBounds.X + spa.Start.X.GetValue(DisplayIndex);
                        //PositionX = Left;
                        //PositionY = Top;
                        //OffsetY = 0.0;
                        int spawnIndex = menuSpawn.DropDownItems.IndexOf(menu);
                        Play(spawnIndex);
                    };
                }

                timer1.Enabled = false;

                cm.Closed += (ms, me) =>
                {
                    timer1.Interval = 1;
                    timer1.Enabled = true;
                };

                if (_debugMenu != null) { try { _debugMenu.Dispose(); } catch { } }
                _debugMenu = cm;
                if (DebugMenuShownForSelfTest != null) { DebugMenuShownForSelfTest(cm); return; }
                cm.Show(pictureBox1, new Point(0, this.Top > 500 ? 0 : this.Height));
            }
        }

        /// <summary>
        /// Whether a right press opens the classic debug menu (the debug window is open) rather than poking.
        ///
        /// Never for a tick-driven window (N-audit-1106-021). The menu's Next/Border/Gravity/Spawns entries drive the
        /// classic engine, which a tick window does not run, and its Animations is EMPTY by design (StartUp.TryStageRuntime
        /// stages a tick companion with no classic animations, because its windows still take one). So the menu looked up
        /// CurrentAnimation.ID 0 in that empty set and threw KeyNotFoundException out of this mouse handler. A tick
        /// companion's right press is the poke whether the debug window is open or not, which is what it already was with
        /// the window closed. A tick-aware debug menu was the other way out; it would show the engine's behaviour names
        /// and drive nothing, so it is not built.
        /// </summary>
        private bool RightPressOpensDebugMenu()
        {
            if (TickHost != null) return false;
            return DebugActiveForSelfTest != null ? DebugActiveForSelfTest() : StartUp.IsDebugActive();
        }

        /// <summary>An animation's name for the debug menu, or "(missing)" for an id the pet does not declare. The menu
        /// indexed SheepAnimations directly, so a next or spawn naming an id the set lacks threw out of the mouse handler
        /// instead of listing it (N-audit-1106-021).</summary>
        private string DebugMenuName(int id)
        {
            TAnimation animation;
            return Animations != null && Animations.SheepAnimations != null && Animations.SheepAnimations.TryGetValue(id, out animation)
                ? animation.Name : "(missing)";
        }

        // The headless mouse fixture records the same dispatch that normally reaches the running host.
        internal Action<FormCompanion> ReportPoke = ReportPokeToHost;

        private static void ReportPokeToHost(FormCompanion pet)
        {
            if (Program.Mainthread != null) Program.Mainthread.OnPetPoked(pet);
        }

        /// <summary>The window self-test's stand-in for the debug window being open (which needs the running app). Null in
        /// production.</summary>
        internal Func<bool> DebugActiveForSelfTest;

        /// <summary>The window self-test's stand-in for showing the debug menu: called with the built menu INSTEAD of
        /// showing it, so a self-test that reaches the menu puts nothing on the desktop. Null in production.</summary>
        internal Action<ContextMenuStrip> DebugMenuShownForSelfTest;

        /// <summary>Self-test: a right-button press through the real handler, as a click on the window delivers it.</summary>
        internal void RightPressForSelfTest()
        {
            PictureBox1_MouseDown(pictureBox1, new MouseEventArgs(MouseButtons.Right, 1, 0, 0, 0));
        }

            /// <summary>
            /// Mouse released the pet.
            /// </summary>
            /// <param name="sender">Caller object.</param>
            /// <param name="e">Mouse event values.</param>
        private void PictureBox1_MouseUp(object sender, MouseEventArgs e)
        {
            if (TickHost != null)
            {
                if (e.Button == MouseButtons.Left) TickHost.Pointer(this, Shimeji.TickInputKind.Release, Cursor.Position);
                return;
            }
            if (e.Button == MouseButtons.Left && Name.IndexOf("child") < 0)
            {
                SetNewAnimation(Animations.AnimationFall);
            }
            EndDrag();
        }

        /// <summary>
        /// Adopt whichever monitor the pet's centre now sits on.
        ///
        /// Shared by the two paths that carry a pet across a monitor boundary without walking it:
        /// a drag-and-drop, and a window-follow where the pet grips a title bar the user drags to
        /// another screen. THE SECOND ONE DID NOT DO THIS. That left <see cref="DisplayIndex"/>
        /// pointing at the monitor the pet came FROM while every physics decision -- the border
        /// turns, gravity, the work-area clamp -- resolved against that stale rectangle. The
        /// 8192px of slack in <see cref="Animations.ClampVirtualPosition"/> is the only reason it
        /// was not obviously broken: the pet just behaved as though the walls were elsewhere.
        /// "A companion on the wrong monitor" is one of the user-reported bugs in BACKLOG.md that
        /// the whole automated suite passed straight over.
        ///
        /// Deliberately NOT gated on GetMultiscreen(). Owner decision 2026-09-22: a drag is an
        /// explicit user action and a window-follow follows one, so neither should be refused.
        /// That setting governs spawn placement, and its label now says so rather than promising
        /// companions "stay on the one they appear on", which was never true.
        /// </summary>
        private void AdoptScreenUnderPet()
        {
            Point petCenter = new Point(Left + Width / 2, Top + Height / 2);
            for (var k = 0; k < Screen.AllScreens.Length; k++)
            {
                if (!Screen.AllScreens[k].Bounds.Contains(petCenter)) continue;
                if (DisplayIndex != k)
                {
                    DisplayIndex = k;
                    CurrentAnimation.UpdateValues(DisplayIndex);
                }
                return;
            }
        }

            /// <summary>
            /// Put the pet down: re-home it on whichever screen it was dropped on, then clear the drag flag.
            /// Shared by the real MouseUp and by NextStep's self-heal for a MouseUp that never arrived, so a
            /// recovered drag ends on exactly the same path as a normal one.
            /// </summary>
        private void EndDrag()
        {
            // Dragged somewhere else: adopt whichever monitor it was dropped on.
            if (IsDragging) AdoptScreenUnderPet();
			IsDragging = false;
            ResetDragSwing();   // next drag starts hanging straight, not mid-swing from the last one
        }
        
            /// <summary>
            /// Mouse double click on pet. From old eSheep, a double click with the right mouse will kill the sheep.
            /// </summary>
            /// <param name="sender">Caller object.</param>
            /// <param name="e">Mouse event values.</param>
        private void pictureBox1_DoubleClick(object sender, EventArgs e)
        {
            MouseEventArgs me = (MouseEventArgs)e;
            if (me.Button == MouseButtons.Right)
            {
                if(!Program.Mainthread.KillSheep(this))
                {
                    Close();
                }
            }
        }

        /// <summary>
        /// Pet allows dropping other files. If you drop a XML animation file, the mouse icon will change.
        /// </summary>
        /// <param name="sender">Caller object.</param>
        /// <param name="e">Mouse event values.</param>
        private void Form2_DragEnter(object sender, DragEventArgs e)
        {
            StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.info, "dragging file...");
            string ignored;
            e.Effect = TryGetSupportedPetDrop(e.Data, out ignored)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
        }

        internal const string DroppedPetRejected = "The dropped pet was rejected. The current pet is unchanged.";

        /// <summary>
        /// The dialog text for a drop that LoadNewXMLFromString refused. When the refusal was its save of the staged pet
        /// (TrySetPetAssets) because settings.json could not be read, the text names that file
        /// (N-settings-unreadable-refusal-01) instead of leaving "rejected" to read as a fault in the dropped file. A drop
        /// refused before any save keeps the plain text: an older refusal is never borrowed.
        /// </summary>
        internal static string DroppedPetRejectedText(LocalData data, int attemptsBefore)
        {
            return data != null && data.SaveAttempts != attemptsBefore
                ? data.DescribeSaveFailure(DroppedPetRejected)
                : DroppedPetRejected;
        }

            /// <summary>
            /// Pet allows dropping other files. If a XML file was dropped, this one will be loaded.
            /// </summary>
            /// <param name="sender">Caller object.</param>
            /// <param name="e">Dragging event values.</param>
        private void Form2_DragDrop(object sender, DragEventArgs e)
        {
            try
            {
                string file;
                if (!TryGetSupportedPetDrop(e.Data, out file)) return;

                string candidate;
                candidate = ReadBoundedPetXml(file);

                // fromPack false: a drop is the user's own XML, which no companion file replaces at a later launch
                // (ActiveCompanionSource) though the default's id stays the same, unless it is byte for byte that file.
                LocalData data = Program.MyData;
                int attemptsBefore = data != null ? data.SaveAttempts : 0;
                if (!Program.Mainthread.LoadNewXMLFromString(candidate, false))
                    MessageBox.Show(
                        DroppedPetRejectedText(data, attemptsBefore),
                        "Invalid pet",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Could not load the dropped pet: " + ex.Message,
                    "Invalid pet",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private static string ReadBoundedPetXml(string file)
        {
            int maximumBytes = CompanionXmlValidator.MaximumXmlBytes;
            CompanionXmlValidator.RetainedLocalXmlFile retained;
            string pathError;
            if (!CompanionXmlValidator.TryOpenLocalXmlFile(
                    file,
                    out retained,
                    out pathError))
                throw new InvalidDataException(pathError);
            byte[] bytes;
            int total;
            using (retained)
            using (var stream = retained.OpenRead(4096))
                total = ReadBoundedBytes(stream, maximumBytes, out bytes);

            if (total > maximumBytes)
                throw new InvalidDataException("Pet XML exceeds the " + CompanionXmlValidator.MebibytesOf(maximumBytes) + " limit.");

            return PetXmlText.Decode(bytes, total);
        }

        /// <summary>
        /// Read a stream into a buffer sized from the stream, not from the ceiling (F271): the fixed buffer
        /// was a 12 MiB allocation per drop for a pet a hundredth of that size. The sentinel stays -- the
        /// buffer never exceeds one byte more than the limit -- so a stream that is over the limit, or grows
        /// past it while it is read, still comes back with a total the caller's bound refuses instead of
        /// being cut to fit; a buffer that fills before the limit grows. Returns the bytes read.
        /// </summary>
        internal static int ReadBoundedBytes(Stream stream, int maximumBytes, out byte[] bytes)
        {
            bytes = new byte[(int)BoundedReadCapacity(stream, maximumBytes)];
            int total = 0;
            while (true)
            {
                if (total == bytes.Length)
                {
                    if (bytes.Length > maximumBytes) break;   // the sentinel byte is filled: over the limit
                    Array.Resize(ref bytes, (int)Math.Min((long)maximumBytes + 1, (long)bytes.Length * 2));
                }
                int read = stream.Read(bytes, total, bytes.Length - total);
                if (read == 0) break;
                total += read;
            }
            return total;
        }

        /// <summary>The read buffer for a bounded pet read (F271): the stream's length plus one sentinel
        /// byte, clamped to one over the limit, and never below a small floor for a stream that cannot say
        /// how long it is.</summary>
        internal static long BoundedReadCapacity(Stream stream, int maximumBytes)
        {
            long length = -1;
            try { if (stream != null && stream.CanSeek) length = stream.Length; }
            catch (IOException) { length = -1; }
            catch (NotSupportedException) { length = -1; }
            long wanted = length < 0 ? 64 * 1024 : length + 1;
            return Math.Max(4096, Math.Min((long)maximumBytes + 1, wanted));
        }

        private void Form2_FormClosed(object sender, FormClosedEventArgs e)
        {
            timer1.Stop();
            // A tick companion closed from outside (the user removed it) leaves the tick world too; one the host
            // closed itself is already unmapped, so this does nothing then.
            if (TickHost != null) TickHost.FormClosed(this);
            CloseChildren();
            pictureBox1.Image = null;
            if (_speech != null) _speech.Dispose();
            _speech = null;
            ReleaseChildOwnership();
            if(!IsDisposed) Dispose();
        }

        private static bool TryGetSupportedPetDrop(
            IDataObject data,
            out string canonicalPath)
        {
            canonicalPath = null;
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return false;
            string[] files = data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length != 1) return false;
            string error;
            return CompanionXmlValidator.TryResolveLocalXmlFile(
                files[0],
                out canonicalPath,
                out error);
        }

        /// <summary>Last line THIS pet said, for the optional back-to-back repeat guard (Preferences).</summary>
        private string _lastSaid;

        /// <summary>
        /// Display a speech bubble above this pet.
        /// Does nothing when speech bubbles are disabled in Options.
        ///
        /// The repeat guard lives HERE, per pet, rather than in StartUp.SayAll where it used to sit as a single
        /// global "last broadcast line". Two reasons. It was bypassable: IHost.Say(pet, text) goes straight to
        /// this method, so the moment modules speak to one pet instead of broadcasting, a global guard in
        /// SayAll stops seeing the lines it exists to de-duplicate and the user's "don't repeat yourself"
        /// preference silently stops working. And it was wrong for several pets: Pearl saying "X" should not
        /// silence Rick saying "X" -- different pets, different bubbles, no repetition the user can perceive --
        /// while Pearl saying "X" twice genuinely is a repeat. Per pet answers both.
        /// </summary>
        public void Say(string text) { SayWithDwell(text, 0); }

        /// <summary>
        /// As <see cref="Say(string)"/>, but with an explicit dwell in seconds (0 = the user's configured
        /// duration). Needed because FormSpeech starts its dismiss timer only once the typewriter finishes,
        /// so on-screen time is typing + dwell: a twelve-second spoken line under a six-second bubble looks
        /// broken. The host's ShowBubble callback passes a dwell through here.
        /// </summary>
        internal void SayWithDwell(string text, int dwellSeconds, DesktopAICompanion.Modules.SpeechStyle style = null)
        {
            if (!Program.MyData.GetSpeechEnabled()) return;

            // Nothing to say is nothing to show, and nothing to defer (RA-243): an empty or whitespace line
            // reached the bubble and drew a white tail-and-box with no text for the whole dwell. Ahead of the
            // stand-down guard so it is not queued either. Not HasSpeechContent: the thinking cue must still show.
            if (string.IsNullOrWhiteSpace(text)) return;

            // A companion stood down for a fullscreen window does not open a bubble NOW. The bubble is its
            // own top-level window. Entering stand-down dismisses the visible remark before the pet hides
            // or relocates. That remark has already started its dwell. Replaying it would restart the
            // text and could displace a newer line. Only a line received while stood down is deferred.
            // The LATEST line is kept and said when the monitor
            // clears (ClearFullscreenStandDown), so a reminder that fires mid-game is late rather than lost;
            // an earlier deferred line is replaced, because two stale announcements in a row read as a bug.
            // Ahead of the repeat guard on purpose: recording the line as "said" here would make its own
            // replay a duplicate. IsStoodDownForFullscreen is the condition modules are told about too (app 1.5.0).
            if (IsStoodDownForFullscreen)
            {
                _deferredSpeechText = text;
                _deferredSpeechDwell = dwellSeconds;
                _deferredSpeechStyle = style;
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.info,
                    "speech deferred: this companion is stood down for a fullscreen window");
                return;
            }

            // Only track/compare lines with real content, so a transient "…" thinking cue between two remarks
            // doesn't reset the guard (which would let quip / … / quip slip through as "not back-to-back").
            // This matters more per-pet than it did globally: the AI's cue and its answer land on the SAME pet.
            string trimmed = (text ?? "").Trim();
            if (StartUp.HasSpeechContent(trimmed))
            {
                bool dupe = string.Equals(trimmed, _lastSaid, StringComparison.OrdinalIgnoreCase);
                _lastSaid = trimmed;
                if (dupe)
                {
                    try { if (Program.MyData != null && Program.MyData.GetSuppressRepeats()) return; }
                    catch { }
                }
            }

            if (_speech == null || _speech.IsDisposed)
                _speech = new FormSpeech();
            // Constant false, and said so (RA-241): the stand-down guard above has returned whenever the marker
            // is set, so nothing that reaches here can be suppressed. The matching true lives in CheckFullScreen's
            // blocked branch and the false in both of its exits; this is the belt for a bubble constructed fresh.
            _speech.SetFullscreenSuppressed(false);

            SpriteSpeechAnchor anchor = GetSpeechAnchor();
            _speech.ShowSpeech(
                text,
                AnimationRuntimeLimits.ClampFormCoordinate(anchor.X),
                AnimationRuntimeLimits.ClampFormCoordinate(anchor.Top),
                AnimationRuntimeLimits.ClampFormCoordinate(anchor.Bottom),
                dwellSeconds > 0 ? dwellSeconds : Program.MyData.GetSpeechDuration(), IsMovingLeft, style);
        }

        // The one line held back while this companion was stood down for a fullscreen window; see SayWithDwell.
        private string _deferredSpeechText;
        private int _deferredSpeechDwell;
        private DesktopAICompanion.Modules.SpeechStyle _deferredSpeechStyle;

        private void ReplayDeferredSpeech()
        {
            string text = _deferredSpeechText;
            if (text == null) return;
            int dwell = _deferredSpeechDwell;
            DesktopAICompanion.Modules.SpeechStyle style = _deferredSpeechStyle;
            _deferredSpeechText = null;
            _deferredSpeechStyle = null;
            SayWithDwell(text, dwell, style);
        }

        internal bool PaintSpeechForResourceChurn()
        {
            if (!Program.ResourceChurnSelfTestActive ||
                _speech == null ||
                _speech.IsDisposed ||
                _speech.Width <= 0 ||
                _speech.Height <= 0)
                return false;
            using (var rendered =
                new Bitmap(_speech.Width, _speech.Height))
            {
                _speech.DrawToBitmap(
                    rendered,
                    new Rectangle(Point.Empty, rendered.Size));
            }
            return true;
        }

        /// <summary>
        /// Re-anchor an active speech bubble over the pet's mouth. Called from the pet's tick so
        /// the bubble follows the pet while it walks or falls, instead of hanging in mid-air where
        /// it first spoke. No-op when there's no bubble showing.
        /// </summary>
        private void UpdateSpeechFollow()
        {
            if (_speech == null || _speech.IsDisposed || !_speech.IsShowing) return;

            SpriteSpeechAnchor anchor = GetSpeechAnchor();
            _speech.Reposition(
                AnimationRuntimeLimits.ClampFormCoordinate(anchor.X),
                AnimationRuntimeLimits.ClampFormCoordinate(anchor.Top),
                AnimationRuntimeLimits.ClampFormCoordinate(anchor.Bottom),
                IsMovingLeft);
        }

        /// <summary>
        /// Where the CHARACTER is inside the sprite window, in on-screen pixels. The built-in pets fill their
        /// frame, but a converted shimeji floats inside a larger padded cell (Hornet's standing frame occupies
        /// x=176..233 of a 256-wide cell), so the window edges are NOT the pet's edges. Border contact, the
        /// drag grab point and the speech bubble all need this rather than the raw frame.
        /// <para>
        /// Left/Right/Top are the transparent padding on each side and Width/Height are the character's own
        /// size, all already scaled to the form so they compose directly with PositionX / Width. A frame we
        /// cannot scan falls back to zero insets and the whole window, which reproduces the pre-inset
        /// behaviour exactly.
        /// </para>
        /// </summary>
        private struct SpriteInsets
        {
            public double Left;
            public double Right;
            public double Top;
            public double Width;
            public double Height;
        }

        // ---- drag swing -----------------------------------------------------
        //
        // A converted pet's drag animation carries up to 7 poses, one per horizontal offset band between the
        // pet's body and the cursor: the pet SWINGS from your hand. Reproducing it from positional lag is not
        // possible here, because the drag branch snaps the pet's centre onto the cursor every tick, so the lag
        // is always zero. Cursor VELOCITY gives the same result and touches nothing: move the mouse right and
        // the body trails left, stop moving and it settles upright. Smoothed, or a jittery mouse would strobe
        // through the poses.
        private double _dragSwing;
        private int _dragPreviousCursorX = int.MinValue;
        private const double DragSwingFullSpeedPx = 18.0;  // cursor px per tick that reaches the extreme pose
        private const double DragSwingSmoothing = 0.35;    // 0..1; higher follows the hand more closely

        private void TrackDragSwing()
        {
            int cursorX = Cursor.Position.X;
            if (_dragPreviousCursorX == int.MinValue) _dragPreviousCursorX = cursorX;
            double delta = cursorX - _dragPreviousCursorX;
            _dragPreviousCursorX = cursorX;
            _dragSwing += (delta - _dragSwing) * DragSwingSmoothing;
        }

        private void ResetDragSwing()
        {
            _dragSwing = 0.0;
            _dragPreviousCursorX = int.MinValue;
        }

        /// <summary>
        /// Which pose of a swing arc to show. Frame 0 is the body trailing furthest LEFT of the cursor and the
        /// last frame furthest right, because Shimeji evaluates the pose conditions in ascending cursor-offset
        /// order and the converter preserves that order. Moving the cursor RIGHT therefore selects a LOW index:
        /// the body lags behind the hand.
        /// </summary>
        private int DragSwingFrameIndex(int frameCount)
        {
            return DragSwingFrameIndexFor(_dragSwing, frameCount);
        }

        /// <summary>Pure, so the mapping can be asserted without a form or a mouse.</summary>
        internal static int DragSwingFrameIndexFor(double smoothedCursorVelocity, int frameCount)
        {
            if (frameCount <= 1) return 0;
            double normalised = smoothedCursorVelocity / DragSwingFullSpeedPx;
            if (normalised > 1.0) normalised = 1.0;
            if (normalised < -1.0) normalised = -1.0;
            double t = 0.5 - normalised * 0.5;
            int index = (int)Math.Round(t * (frameCount - 1));
            if (index < 0) index = 0;
            if (index > frameCount - 1) index = frameCount - 1;
            return index;
        }

        private SpriteInsets GetSpriteInsets()
        {
            SpriteInsets r;
            r.Left = 0;
            r.Right = 0;
            r.Top = 0;
            r.Width = pictureBox1.Width;
            r.Height = pictureBox1.Height;

            Image img = pictureBox1.Image ?? lastLayeredFrame;
            if (img == null || img.Width <= 0 || img.Height <= 0) return r;

            Rectangle vis = SpriteBounds.VisibleBounds(img, TransparencyKey);
            if (vis.IsEmpty || vis.Width <= 0 || vis.Height <= 0) return r;

            double sx = (double)pictureBox1.Width / img.Width;
            double sy = (double)pictureBox1.Height / img.Height;
            r.Left = vis.Left * sx;
            r.Right = (img.Width - vis.Right) * sx;
            r.Top = vis.Top * sy;
            r.Width = vis.Width * sx;
            r.Height = vis.Height * sy;
            return r;
        }

        private SpriteSpeechAnchor GetSpeechAnchor()
        {
            // Anchor over the VISIBLE character, not the whole frame: anchoring to the frame put the bubble
            // out over empty padding (tail pointing at nothing) for every converted shimeji.
            SpriteInsets ins = GetSpriteInsets();
            return DesktopGeometry.GetSpriteSpeechAnchor(
                PositionX + ins.Left,
                (PositionY + OffsetY) + ins.Top,
                Math.Max(1, (int)Math.Round(ins.Width)),
                Math.Max(1, (int)Math.Round(ins.Height)),
                IsMovingLeft);
        }

        /// <summary>
        /// Additive AI hook (backlog 2.8 / 3.6): play the animation whose XML name matches
        /// <paramref name="name"/> (case-insensitive). Returns false and does nothing when the
        /// loaded pet defines no such animation, so callers can map an emotion to a prioritized
        /// list of candidate names and fall through gracefully on pets that lack them.
        /// Must be called on the UI thread (it drives the same private SetNewAnimation the engine
        /// and the debug menu use); it does not otherwise touch the physics engine.
        /// </summary>
        public bool TryPlayAnimation(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || Animations == null || Animations.SheepAnimations == null)
                return false;

            foreach (KeyValuePair<int, TAnimation> kv in Animations.SheepAnimations)
            {
                if (string.Equals(kv.Value.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    SetNewAnimation(kv.Key);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Flee via the pet's "bathtub" spawn (fly in from the screen edge and land in a tub) — the
        /// climax of the poke-escalation. Finds the spawn whose next animation is named "bath*" and
        /// re-runs the engine's public Play(forceSpawn) path. Returns false when the loaded pet has
        /// no such spawn, so the caller can fall back. UI thread.
        /// </summary>
        public bool EscapeToBath()
        {
            try
            {
                if (Animations == null || Animations.SheepSpawn == null || Animations.SheepAnimations == null)
                    return false;

                List<int> keys = Animations.SheepSpawn.Keys.ToList();
                for (int i = 0; i < keys.Count; i++)
                {
                    int nextId = Animations.SheepSpawn[keys[i]].Next;
                    if (Animations.SheepAnimations.ContainsKey(nextId)
                        && (Animations.SheepAnimations[nextId].Name ?? "").StartsWith("bath", StringComparison.OrdinalIgnoreCase))
                    {
                        Play(i);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private IDisposable CreateExpressionContext()
        {
            if (childDepth <= 0)
                return Xml.PushParentContext(new Point(-1, -1), false);

            Point canonicalParent = new Point(
                AnimationRuntimeLimits.CanonicalParentX(
                    parentPosition.X,
                    parentWasFlipped,
                    ScreenBounds.Width,
                    pictureBox1.Width),
                parentPosition.Y);
            return Xml.PushParentContext(
                canonicalParent,
                false);
        }

        private void PruneClosedChildren()
        {
            for (int i = childs.Count - 1; i >= 0; i--)
            {
                FormCompanion child = childs[i];
                if (child == null || child.IsDisposed)
                {
                    childs.RemoveAt(i);
                    if (child != null) child.ReleaseChildOwnership();
                }
            }
        }

        private void CloseChildren()
        {
            FormCompanion[] snapshot = childs.ToArray();
            childs.Clear();
            foreach (FormCompanion child in snapshot)
            {
                if (child == null) continue;
                if (!child.IsDisposed)
                {
                    try { child.Close(); } catch { }
                    try { child.Dispose(); } catch { }
                }
                child.ReleaseChildOwnership();
            }
        }

        /// <summary>
        /// Every window this companion owns -- itself, each live child (recursively, since a child can spawn
        /// children of its own) and its speech bubble when one exists -- for the fullscreen scan's exclusion
        /// set. StartUp.SheepHandles used to add only the ROOT pet's handle, so a TopMost child (the UFO) or a
        /// bubble that happened to contain a monitor's centre pixel was enumerated ahead of the game and
        /// decided that monitor as clear, keeping the whole family visible over it for as long as the overlap
        /// lasted (F278). FullscreenScan's class doc promised to ignore "the pet's own windows"; this is what
        /// makes that true. UI thread only (RA-242): StartUp.IsFullscreenActive answers a worker thread from
        /// its cache instead of scanning, so nothing reads the child list off the UI thread any more, which
        /// matters because List.ToArray is not a snapshot a concurrent Add survives. No pruning here all the
        /// same: a read-only walk keeps this cheap for the spawn-time check, and disposed entries are skipped.
        /// </summary>
        internal void CollectOwnedHandles(HashSet<IntPtr> into)
        {
            if (into == null) return;
            if (!IsDisposed && IsHandleCreated) into.Add(Handle);
            foreach (FormCompanion child in childs.ToArray())
                if (child != null && !child.IsDisposed) child.CollectOwnedHandles(into);
            FormSpeech bubble = _speech;
            if (bubble != null && !bubble.IsDisposed && bubble.IsHandleCreated) into.Add(bubble.Handle);
        }

        private void ReleaseChildOwnership()
        {
            if (childOwnershipReleased || childDepth <= 0) return;
            childOwnershipReleased = true;
            if (parentPet != null) parentPet.childs.Remove(this);
            if (childBudget != null) childBudget.Release();
        }

        private sealed class ChildBudget
        {
            private static readonly object GlobalSync = new object();
            private static int globalActive;
            private int active;

            public bool TryAcquire()
            {
                lock (GlobalSync)
                {
                    if (active >= MaximumActiveChildrenPerRoot ||
                        globalActive >= MaximumActiveChildrenProcess)
                        return false;
                    active++;
                    globalActive++;
                    return true;
                }
            }

            public void Release()
            {
                lock (GlobalSync)
                {
                    if (active <= 0) return;
                    active--;
                    if (globalActive > 0) globalActive--;
                }
            }
        }

		private void PictureBox1_Click(object sender, EventArgs e)
		{

		}
	}

	/// <summary>
	/// Native methods for the windows detection functionality. User32.dll is used for this.
	/// </summary>
	internal static class NativeMethods
    {
            /// <summary>
            /// Get size of a window.
            /// </summary>
            /// <param name="hWnd">Handle to window.</param>
            /// <param name="lpRect">returns the size of the window.</param>
            /// <returns>True if successfully.</returns>
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetWindowRect(HandleRef hWnd, out RECT lpRect);

            /// <summary>
            /// Get a list of all windows present on the desktop.
            /// </summary>
            /// <param name="enumFunc">Enumeration function.</param>
            /// <param name="lParam">User defined value.</param>
            /// <returns>True if successfully.</returns>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumWindows(EnumWindowsProc enumFunc, IntPtr lParam);

            /// <summary>
            /// If window is visible (is on the desktop).
            /// </summary>
            /// <param name="hWnd">Handle to the window.</param>
            /// <returns>True if successfully.</returns>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowVisible(IntPtr hWnd);

            /// <summary>
            /// Change a window's z-order: FormCompanion.ApplyZOrder's one call, the pet's every z-order write, always with SWP_NOACTIVATE.
            /// </summary>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

            /// <summary>
            /// Get the text present in the window title bar.
            /// </summary>
            /// <param name="hWnd">Handle to the window.</param>
            /// <param name="lpString">Array, where the title should be copied.</param>
            /// <param name="nMaxCount">Array size.</param>
            /// <returns>Length of the title on the title bar.</returns>
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

            /// <summary>
            /// Get the values of the title bar from the window.
            /// </summary>
            /// <param name="hWnd">Handle to the window.</param>
            /// <param name="pti">Pointer to a valid structure. Will be filled with all information.</param>
            /// <returns>True if successfully.</returns>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetTitleBarInfo(IntPtr hWnd, ref TITLEBARINFO pti);

            /// <summary>
            /// Change window modality (show, normal, hidden, maximize, ...) of a window.
            /// </summary>
            /// <param name="hWnd">Handle to the window.</param>
            /// <param name="nCmdShow">Command to change modality.</param>
            /// <returns>True if successfully</returns>
            /// <seealso cref="ShowWindow(IntPtr, int)"/>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

            /// <summary>
            /// Set the focus to the window and bring it to foreground. Used once the pet is felt over it.
            /// </summary>
            /// <param name="hWnd">Handle to the window.</param>
            /// <returns>True</returns>
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetForegroundWindow(IntPtr hWnd);

            /// <summary>
            /// Get the next window on the desktop (next to the user in Z-order, child, first window, etc.)
            /// </summary>
            /// <param name="hWnd">Handle to the current window.</param>
            /// <param name="nCmdShow">Command of the next window to get, <see cref="GetWindow(IntPtr, int)"/></param>
            /// <returns>Pointer to the next window.</returns>
        [DllImport("user32.dll")]
        internal static extern IntPtr GetWindow(IntPtr hWnd, int nCmdShow);

        /// <summary>
        /// Get the window on the top, if hWnd is NULL, the top in Z-order will be returned
        /// </summary>
        /// <param name="hWnd">Handle to the current window.</param>
        /// <returns>Pointer to the next window.</returns>
        [DllImport("user32.dll")]
        internal static extern IntPtr GetTopWindow(IntPtr hWnd);

            /// <summary>
            /// Push a per-pixel-alpha bitmap onto a WS_EX_LAYERED window (ULW_ALPHA). This is the
            /// alpha render path used only by pets whose &lt;transparency&gt; is "Alpha"; magenta pets
            /// keep the WinForms colour-key path and never call this.
            /// </summary>
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UpdateLayeredWindow(
            IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        internal static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        internal static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeleteObject(IntPtr hObject);

            /// <summary>A screen point, for UpdateLayeredWindow position/source arguments.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int x;
            public int y;
            public POINT(int x, int y) { this.x = x; this.y = y; }
        }

            /// <summary>A window size, for the UpdateLayeredWindow destination size.</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int cx;
            public int cy;
            public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; }
        }

            /// <summary>Alpha blend descriptor for UpdateLayeredWindow (AC_SRC_OVER + AC_SRC_ALPHA).</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        /// <summary>
        /// Structure with the information about the title bar of the window.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct TITLEBARINFO
        {
                /// <summary>
                /// Size (in bytes) of the current structure.
                /// </summary>
            public int cbSize;
                /// <summary>
                /// Dimension of the title bar.
                /// </summary>
            public RECT rcTitleBar;
                /// <summary>
                /// 6 bytes containing the states of the title bar.
                /// </summary>
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)]
            public int[] rgstate;
        }

            /// <summary>
            /// Dimension structure (used for the windows size).
            /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
                /// <summary>
                /// x position of upper-left corner
                /// </summary>
            public int Left;
                /// <summary>
                /// y position of upper-left corner
                /// </summary>
            public int Top;
                /// <summary>
                /// x position of lower-right corner
                /// </summary>
            public int Right;
                /// <summary>
                /// y position of lower-right corner
                /// </summary>
            public int Bottom; 
        }

            /// <summary>
            /// Procedure used to find all windows on the desktop.
            /// </summary>
            /// <param name="hWnd">Handle of the current found window.</param>
            /// <param name="lParam">User defined parameter.</param>
            /// <returns>True if successfully found another window.</returns>
        [return: MarshalAs(UnmanagedType.Bool)]
        internal delegate bool EnumWindowsProc(IntPtr hWnd, int lParam);
    }
}
