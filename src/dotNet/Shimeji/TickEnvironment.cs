using System;
using System.Collections.Generic;

namespace DesktopAICompanion.Shimeji
{
    /// <summary>A screen point in whole pixels, as the source's java.awt.Point: every anchor sum is integer.</summary>
    internal struct TickPoint : IEquatable<TickPoint>
    {
        public readonly int X;
        public readonly int Y;

        public TickPoint(int x, int y)
        {
            X = x;
            Y = y;
        }

        public bool Equals(TickPoint other) { return X == other.X && Y == other.Y; }
        public override bool Equals(object obj) { return obj is TickPoint && Equals((TickPoint)obj); }
        public override int GetHashCode() { return unchecked(X * 397) ^ Y; }
        public override string ToString() { return "(" + X + ", " + Y + ")"; }
    }

    /// <summary>A border a companion can stand on, cling to or hang from (environment/Border.java).</summary>
    internal interface ITickBorder
    {
        bool IsOn(TickPoint location);

        /// <summary>Where a companion on this border is carried when the border moved since the last tick.</summary>
        TickPoint Move(TickPoint location);
    }

    /// <summary>No border: never on it, never moves (NotOnBorder.java). A bordered action that starts off its
    /// border gets this one, so its first step loses the ground.</summary>
    internal sealed class TickNotOnBorder : ITickBorder
    {
        public static readonly TickNotOnBorder Instance = new TickNotOnBorder();

        private TickNotOnBorder() { }

        public bool IsOn(TickPoint location) { return false; }
        public TickPoint Move(TickPoint location) { return location; }
    }

    /// <summary>
    /// A rectangle the environment reports (a screen, the work area, the active window), with the per-side change since
    /// the previous <see cref="Set"/> that carries a companion standing on a moving window (environment/Area.java).
    /// </summary>
    internal sealed class TickArea
    {
        public bool Visible = true;
        public int Left, Top, Right, Bottom;
        public int DLeft, DTop, DRight, DBottom;

        public readonly TickWall LeftBorder;
        public readonly TickFloorCeiling TopBorder;
        public readonly TickWall RightBorder;
        public readonly TickFloorCeiling BottomBorder;

        public TickArea()
        {
            LeftBorder = new TickWall(this, false);
            TopBorder = new TickFloorCeiling(this, false);
            RightBorder = new TickWall(this, true);
            BottomBorder = new TickFloorCeiling(this, true);
        }

        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }

        /// <summary>Area.set: the deltas are against the previous values, so the first Set after construction reports
        /// the whole rectangle as movement (the borders' Move then sees a zero span and leaves the companion alone).</summary>
        public void Set(int x, int y, int width, int height)
        {
            DLeft = x - Left;
            DTop = y - Top;
            DRight = x + width - Right;
            DBottom = y + height - Bottom;
            Left = x;
            Top = y;
            Right = x + width;
            Bottom = y + height;
        }

        public bool Contains(int x, int y)
        {
            return Left <= x && x <= Right && Top <= y && y <= Bottom;
        }
    }

    /// <summary>The top or bottom edge of an area (environment/FloorCeiling.java), integer arithmetic as the source.</summary>
    internal sealed class TickFloorCeiling : ITickBorder
    {
        private readonly TickArea _area;
        private readonly bool _bottom;

        public TickFloorCeiling(TickArea area, bool bottom)
        {
            _area = area;
            _bottom = bottom;
        }

        public int Y { get { return _bottom ? _area.Bottom : _area.Top; } }
        private int DY { get { return _bottom ? _area.DBottom : _area.DTop; } }

        public bool IsOn(TickPoint location)
        {
            return _area.Visible && Y == location.Y && _area.Left <= location.X && location.X <= _area.Right;
        }

        public TickPoint Move(TickPoint location)
        {
            if (!_area.Visible) return location;
            int d = _area.Right - _area.DRight - (_area.Left - _area.DLeft);
            if (d == 0) return location;
            // The source divides the span first: (x - oldLeft) * ((right - left) / d) + left.
            var moved = new TickPoint((location.X - (_area.Left - _area.DLeft)) * ((_area.Right - _area.Left) / d) + _area.Left,
                location.Y + DY);
            if (Math.Abs(moved.X - location.X) >= 80 || moved.Y - location.Y > 20 || moved.Y - location.Y < -80)
                return location;
            return moved;
        }
    }

    /// <summary>The left or right edge of an area (environment/Wall.java), integer arithmetic as the source.</summary>
    internal sealed class TickWall : ITickBorder
    {
        private readonly TickArea _area;
        private readonly bool _right;

        public TickWall(TickArea area, bool right)
        {
            _area = area;
            _right = right;
        }

        public int X { get { return _right ? _area.Right : _area.Left; } }
        private int DX { get { return _right ? _area.DRight : _area.DLeft; } }

        public bool IsOn(TickPoint location)
        {
            return _area.Visible && X == location.X && _area.Top <= location.Y && location.Y <= _area.Bottom;
        }

        public TickPoint Move(TickPoint location)
        {
            if (!_area.Visible) return location;
            int d = _area.Bottom - _area.DBottom - (_area.Top - _area.DTop);
            if (d == 0) return location;
            // Unlike the floor, the wall multiplies first: (y - oldTop) * (bottom - top) / d + top.
            var moved = new TickPoint(location.X + DX,
                (location.Y - (_area.Top - _area.DTop)) * (_area.Bottom - _area.Top) / d + _area.Top);
            if (Math.Abs(moved.X - location.X) >= 80 || Math.Abs(moved.Y - location.Y) >= 80)
                return location;
            return moved;
        }
    }

    /// <summary>
    /// What the world sees of the desktop, once per step (the source's NativeFactory environment). The real one reads
    /// Win32; the parity one applies a scenario's timeline, so a parity run never reads the real mouse or windows.
    /// </summary>
    internal interface ITickEnvironment
    {
        /// <summary>Environment.tick: refresh everything for logical tick <paramref name="tick"/> (0 at startup).</summary>
        void Tick(int tick);

        TickArea Screen { get; }
        TickArea WorkArea { get; }
        IReadOnlyList<TickArea> Screens { get; }

        /// <summary>The interactive window; not <see cref="TickArea.Visible"/> when there is none.</summary>
        TickArea ActiveWindow { get; }

        TickPoint Cursor { get; }
        TickPoint CursorDelta { get; }

        /// <summary>This tick's left-button edges and held-pointer moves, each addressed to the companion whose window
        /// receives it, in order. A parity run takes them from the scenario; the real desktop delivers window events
        /// through the window layer instead, and reports none here.</summary>
        IReadOnlyList<TickInput> Inputs { get; }

        /// <summary>Environment.moveActiveIE (WindowsEnvironment.java:307-311): the interactive window as the desktop
        /// has it NOW is moved so its top-left is <paramref name="topLeft"/>, keeping the width and height
        /// <see cref="ActiveWindow"/> reports. The area itself changes only at the next <see cref="Tick"/>, as the
        /// source's does. False when there is no window to move, or the real desktop's safety rules refused it;
        /// <paramref name="from"/> and <paramref name="to"/> are the window before and after.</summary>
        bool MoveActiveWindow(TickPoint topLeft, out TickRect from, out TickRect to);

        /// <summary>Environment.minimizeActiveIE (WindowsEnvironment.java:313-317): the interactive window found now
        /// is minimised. False when there is none, or the real desktop's safety rules refused it.</summary>
        bool MinimizeActiveWindow();
    }

    internal enum TickInputKind { Press, Release, Move }

    /// <summary>One pointer event for one companion's window, at a screen point (the window layer converts it to the
    /// window-local point the source's MouseEvent carries).</summary>
    internal struct TickInput
    {
        public TickInputKind Kind;
        public string Sid;
        public TickPoint Screen;

        public TickInput(TickInputKind kind, string sid, TickPoint screen)
        {
            Kind = kind;
            Sid = sid;
            Screen = screen;
        }
    }

    /// <summary>
    /// One companion's view of the environment (environment/MascotEnvironment.java): which work area it is in, and
    /// which border it stands on. The work area it last stood in is remembered, as the source does.
    /// </summary>
    internal sealed class TickMascotEnvironment
    {
        private readonly ITickEnvironment _impl;
        private readonly TickMascot _mascot;
        private readonly Func<bool> _multiscreen;
        private TickArea _currentWorkArea;

        public TickMascotEnvironment(ITickEnvironment impl, TickMascot mascot, Func<bool> multiscreen)
        {
            _impl = impl;
            _mascot = mascot;
            _multiscreen = multiscreen;
        }

        public ITickEnvironment Impl { get { return _impl; } }

        public TickArea GetWorkArea() { return GetWorkArea(false); }

        /// <summary>getWorkArea(ignoreSettings): ignoring the settings takes the multiscreen path in single-screen mode
        /// too, so the companion's work area follows its anchor (refreshWorkArea, which Dragged calls every tick).</summary>
        public TickArea GetWorkArea(bool ignoreSettings)
        {
            TickPoint a = _mascot.Anchor;
            if (_currentWorkArea != null)
            {
                if (ignoreSettings || _multiscreen())
                {
                    if (_currentWorkArea != _impl.WorkArea && ContainsRect(_currentWorkArea, _impl.WorkArea)
                        && _impl.WorkArea.Contains(a.X, a.Y))
                    {
                        _currentWorkArea = _impl.WorkArea;
                        return _currentWorkArea;
                    }
                    if (_currentWorkArea.Contains(a.X, a.Y)) return _currentWorkArea;
                }
                else return _currentWorkArea;
            }
            if (_impl.WorkArea.Contains(a.X, a.Y))
            {
                _currentWorkArea = _impl.WorkArea;
                return _currentWorkArea;
            }
            foreach (TickArea screen in _impl.Screens)
                if (screen.Contains(a.X, a.Y))
                {
                    _currentWorkArea = screen;
                    return _currentWorkArea;
                }
            _currentWorkArea = _impl.WorkArea;
            return _currentWorkArea;
        }

        // The source returns `new Area()` here: VISIBLE, every side 0, never Set. Its top border is "on" only at (0, 0),
        // and that is kept rather than tidied into an invisible area.
        private static readonly TickArea NoWindow = new TickArea();

        public TickArea GetActiveWindow()
        {
            TickArea active = _impl.ActiveWindow;
            // Single-screen mode swaps a window that does not even TOUCH the companion's own work area for the empty
            // area (MascotEnvironment.java:82 tests intersects, not contains: a window partly off it is kept).
            if (_currentWorkArea != null && !_multiscreen() && !IntersectsRect(_currentWorkArea, active))
                return NoWindow;
            return active;
        }

        /// <summary>refreshWorkArea: the work area looked up again with the settings ignored.</summary>
        public void RefreshWorkArea() { GetWorkArea(true); }

        public ITickBorder GetFloor() { return GetFloor(false); }

        /// <summary>getFloor(ignoreSeparator): with the separator ignored, a work-area bottom that is not exactly one
        /// screen edge (two stacked screens meet there) is no floor, so Fall passes through it.</summary>
        public ITickBorder GetFloor(bool ignoreSeparator)
        {
            TickPoint a = _mascot.Anchor;
            TickArea active = GetActiveWindow();
            if (active.TopBorder.IsOn(a)) return active.TopBorder;
            TickArea work = GetWorkArea();
            if (work.BottomBorder.IsOn(a) && (!ignoreSeparator || IsScreenTopBottom(a))) return work.BottomBorder;
            return TickNotOnBorder.Instance;
        }

        public ITickBorder GetCeiling()
        {
            TickPoint a = _mascot.Anchor;
            TickArea active = GetActiveWindow();
            if (active.BottomBorder.IsOn(a)) return active.BottomBorder;
            TickArea work = GetWorkArea();
            if (work.TopBorder.IsOn(a)) return work.TopBorder;
            return TickNotOnBorder.Instance;
        }

        public ITickBorder GetWall() { return GetWall(false); }

        /// <summary>getWall(ignoreSeparator): as <see cref="GetFloor(bool)"/>, for side-by-side screens.</summary>
        public ITickBorder GetWall(bool ignoreSeparator)
        {
            TickPoint a = _mascot.Anchor;
            TickArea active = GetActiveWindow();
            TickArea work;
            if (_mascot.LookRight)
            {
                if (active.LeftBorder.IsOn(a)) return active.LeftBorder;
                work = GetWorkArea();
                if (work.RightBorder.IsOn(a) && (!ignoreSeparator || IsScreenLeftRight(a))) return work.RightBorder;
            }
            else
            {
                if (active.RightBorder.IsOn(a)) return active.RightBorder;
                work = GetWorkArea();
                if (work.LeftBorder.IsOn(a) && (!ignoreSeparator || IsScreenLeftRight(a))) return work.LeftBorder;
            }
            return TickNotOnBorder.Instance;
        }

        // Environment.isScreenTopBottom / isScreenLeftRight: the point is on exactly one screen edge, or on none and on
        // the environment's own work area's edge (its WorkArea, not the companion's).
        private bool IsScreenTopBottom(TickPoint location)
        {
            int count = 0;
            foreach (TickArea area in _impl.Screens)
            {
                if (area.TopBorder.IsOn(location)) ++count;
                if (area.BottomBorder.IsOn(location)) ++count;
            }
            if (count == 0)
            {
                if (_impl.WorkArea.TopBorder.IsOn(location)) return true;
                if (_impl.WorkArea.BottomBorder.IsOn(location)) return true;
            }
            return count == 1;
        }

        private bool IsScreenLeftRight(TickPoint location)
        {
            int count = 0;
            foreach (TickArea area in _impl.Screens)
            {
                if (area.LeftBorder.IsOn(location)) ++count;
                if (area.RightBorder.IsOn(location)) ++count;
            }
            if (count == 0)
            {
                if (_impl.WorkArea.LeftBorder.IsOn(location)) return true;
                if (_impl.WorkArea.RightBorder.IsOn(location)) return true;
            }
            return count == 1;
        }

        /// <summary>java.awt.Rectangle.intersects, overflow cases included: an empty rectangle intersects nothing.</summary>
        private static bool IntersectsRect(TickArea a, TickArea r)
        {
            int tw = a.Width, th = a.Height, rw = r.Width, rh = r.Height;
            if (rw <= 0 || rh <= 0 || tw <= 0 || th <= 0) return false;
            int tx = a.Left, ty = a.Top, rx = r.Left, ry = r.Top;
            rw = unchecked(rw + rx);
            rh = unchecked(rh + ry);
            tw = unchecked(tw + tx);
            th = unchecked(th + ty);
            return (rw < rx || rw > tx) && (rh < ry || rh > ty) && (tw < tx || tw > rx) && (th < ty || th > ry);
        }

        private static bool ContainsRect(TickArea outer, TickArea inner)
        {
            // java.awt.Rectangle.contains(Rectangle): every corner inside, empty rectangles never contained.
            if (inner.Width <= 0 || inner.Height <= 0 || outer.Width <= 0 || outer.Height <= 0) return false;
            return inner.Left >= outer.Left && inner.Top >= outer.Top && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;
        }
    }

    /// <summary>
    /// The source's wall clock (Manager.java's thread): it wakes about every millisecond and steps once when 40 ms are due
    /// since the last step's slot, moving the slot on by 40 ms, or to now when it is more than two steps behind, so a stall
    /// is never made up in a burst. The host's timer polls every <see cref="PollMilliseconds"/> and asks <see cref="Due"/>.
    /// A WinForms timer fires on the system timer's tick (15.6 ms here unless something raised the resolution), so one set
    /// to 40 ms fires every 46.9 ms (measured 2026-11-05: 64 firings in 3001 ms) and ran every companion at 85% speed.
    /// </summary>
    internal sealed class TickPacer
    {
        public const int TickMilliseconds = 40;
        public const int PollMilliseconds = 10;

        private long _slot;

        public TickPacer(long now) { _slot = now; }

        /// <summary>The clock starts again at <paramref name="now"/>: the first step is one tick later.</summary>
        public void Restart(long now) { _slot = now; }

        /// <summary>Whether a step is due at <paramref name="now"/> (milliseconds); when it is, the slot moves on.</summary>
        public bool Due(long now)
        {
            if (now - _slot < TickMilliseconds) return false;
            if (now > _slot + TickMilliseconds * 2) _slot = now;
            else _slot += TickMilliseconds;
            return true;
        }
    }

    /// <summary>
    /// Repeated identical engine faults for the host's log (TickHost.Fault), logged a few times and then once as
    /// suppressed. A behaviour condition that is not a boolean is reported at every selection, and a Transform that cannot
    /// enter its behaviour at every attempt; logged each time, either fills the rotating diagnostic log within minutes and
    /// pushes out the launch's own record. A fault is the same when its type and message are, the runtime value a message
    /// ends with in parentheses left out (<see cref="Identity"/>); companions of one type share the count, and each type
    /// has its own distinct limit. Parity traces are not throttled: they record every fault.
    /// </summary>
    internal sealed class TickFaultThrottle
    {
        public const int Repeats = 3, DistinctLimit = 256;
        private readonly Dictionary<string, int> _counts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _distinctByType = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly HashSet<string> _distinctLimitReported = new HashSet<string>(StringComparer.Ordinal);
        private readonly string _what;

        /// <param name="what">What one line reports, as the line that stops its repeats names it: "fault", or "refusal"
        /// for <see cref="TickBirthRefusalLog"/>, which is not a fault.</param>
        public TickFaultThrottle(string what = "fault")
        {
            _what = string.IsNullOrEmpty(what) ? "fault" : what;
        }

        /// <summary>The text to log for this fault, or null to log nothing.</summary>
        public string Next(string typeName, string message)
        {
            string type = typeName ?? "";
            string key = type + "\n" + Identity(message ?? "");
            int n, distinct;
            _distinctByType.TryGetValue(type, out distinct);
            // The limit is each type's own. One shared limit let a single companion whose condition yields a changing value
            // spend every slot in seconds, after which no NEW fault of ANY tick companion reached the log until a restart.
            if (!_counts.TryGetValue(key, out n) && distinct >= DistinctLimit)
            {
                if (!_distinctLimitReported.Add(type)) return null;
                return "more than " + DistinctLimit + " different faults of this type; new ones are not logged until the app restarts";
            }
            if (n == 0) _distinctByType[type] = distinct + 1;
            // Saturated once the line that stops the repeats is out (N-audit-1201-F-C38, round 2): the count stays at
            // Repeats + 1. Counted on, a signed int wrapped after 2^31 repeats (a breeder at the cap reports every attempt),
            // the negative count passed the "first few" test below, and the repeats were logged again.
            if (n > Repeats) return null;
            _counts[key] = ++n;
            if (n <= Repeats) return message;
            // n is Repeats + 1 here and nowhere past it: the guard above leaves n at most Repeats, so the increment gives at
            // most Repeats + 1 and cannot overflow, and the line before returns for every lower value, a count the test seam
            // set below zero included (N-tick-refusal-throttle-dead-tail-01). This is the one line that stops the repeats.
            return message + " (repeated; this " + _what + " of this type is not logged again)";
        }

        /// <summary>The key <see cref="Next"/> counts a fault under, for the test seams below.</summary>
        private static string Key(string typeName, string message)
        {
            return (typeName ?? "") + "\n" + Identity(message ?? "");
        }

        /// <summary>CoreTests only: how many times this fault was counted (0 when never).</summary>
        internal int CountOf(string typeName, string message)
        {
            int n;
            _counts.TryGetValue(Key(typeName, message), out n);
            return n;
        }

        /// <summary>CoreTests only: set this fault's count, so the boundary of a signed int is reached without billions of
        /// calls.</summary>
        internal void SetCountForTest(string typeName, string message, int count)
        {
            _counts[Key(typeName, message)] = count;
        }

        /// <summary>
        /// What makes two faults the same: the message without the runtime value it ends with in parentheses. The engine's
        /// "is not a number (v)" and "is not a boolean (v)" faults, and a Transform or a birth that wraps one, end with the
        /// value that was read, so a condition that yields a different non-boolean at every selection was a new fault every
        /// time and was logged every time. The first lines logged still carry the value. A message that does not end with
        /// one is its own identity; an exception's message naming a parameter, "(Parameter 'index')", folds the same way.
        /// </summary>
        /// <remarks>
        /// The value is cut at the LAST " (", never the first (N-cxr-w1-07). Every site that appends a value appends it
        /// after the subject, and a wrapper ("Transform into X: ", "a birth failed: ") only prefixes, so the last " (" is
        /// the value's and everything before it, the subject, is kept. Cut at the first, a behaviour or action whose own
        /// name holds a parenthesis ('Walk (Slow)', 'Walk (Fast)') lost the rest of its name, both became one fault, and
        /// the first one's repeats silenced the second for good. A string value that itself holds " (" is cut inside the
        /// value instead, so its changing values stay distinct and spend the type's distinct limit: bounded, and the
        /// safer side, since a merged identity hides a different fault. Rejected: a structured identity passed beside
        /// the message, which would change ITickObserver.Fault for every observer (the parity trace's included) and
        /// would have to ride inside the exceptions the Transform and birth wrappers report.
        /// </remarks>
        internal static string Identity(string message)
        {
            if (!message.EndsWith(")", StringComparison.Ordinal)) return message;
            int open = message.LastIndexOf(" (", StringComparison.Ordinal);
            return open < 0 ? message : message.Substring(0, open) + " (...)";
        }
    }

    /// <summary>
    /// The host's log of refused births (N-audit-1201-F-C38): TickHost's ITickObserver.BirthRefused, through a
    /// <see cref="TickFaultThrottle"/> of its own. Sitting at the companion cap is a breeder's normal state, and Breed
    /// reports every attempt the cap turns away: a BreedMove or BreedJump at the default BornInterval of 1 tries on every
    /// 40 ms tick, and one Breed tries BornCount times, which nothing bounds above. Each refusal went straight to the
    /// diagnostic log, a file write on the UI thread, so a breeding pack at the cap filled the rotating log and pushed
    /// out the launch's own record, and a large BornCount stalled the companions for seconds. A refusal is the same when
    /// its type and reason are: the reason is named outside parentheses, so the throttle's identity keeps it, and a cap
    /// refusal never silences a failed birth. Parity traces are not throttled: they observe every attempt themselves.
    /// TickHost derives from this class, so the method the app runs is the one CoreTests drives (TickHost, with its
    /// windows and timer, is compiled into the app alone).
    /// </summary>
    internal abstract class TickBirthRefusalLog
    {
        private readonly Action<string> _refusalLog;
        private readonly TickFaultThrottle _refusals = new TickFaultThrottle("refusal");

        /// <param name="log">The diagnostic log (the app's AddDebugInfo); null logs nothing.</param>
        protected TickBirthRefusalLog(Action<string> log)
        {
            _refusalLog = log ?? delegate { };
        }

        /// <summary>CoreTests only: the throttle the refusals go through, so a test can set a count near its limit.</summary>
        internal TickFaultThrottle RefusalThrottle { get { return _refusals; } }

        public void BirthRefused(TickMascot parent, int attempt, string reason)
        {
            string line = _refusals.Next(parent.Type.Name, "a birth was refused: " + reason);
            if (line != null) _refusalLog("tick companion " + parent.Sid + " (" + parent.Type.Name + "): " + line);
        }
    }
}
