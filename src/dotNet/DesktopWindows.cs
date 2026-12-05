using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DesktopAICompanion
{
    /// <summary>One real application window, as the desktop currently presents it.</summary>
    internal sealed class DesktopWindowInfo
    {
        public IntPtr Handle;
        public string Title;
        public string ProcessName;
        /// <summary>Visual bounds. DWM extended frame bounds where available, because
        /// <c>GetWindowRect</c> includes an invisible resize border (~7px a side on Windows 10/11) and a
        /// capture sized from it gets a band of whatever is behind the window.</summary>
        public Rectangle Bounds;
        /// <summary>Index into <see cref="Screen.AllScreens"/>, or -1 when it overlaps none.</summary>
        public int MonitorIndex;
        public bool IsForeground;
        /// <summary>0 is frontmost. <c>EnumWindows</c> yields top-down z-order, which is where this
        /// comes from; it is the whole reason a caller can say "the front app, but I know what is
        /// behind it".</summary>
        public int ZOrder;
    }

    /// <summary>
    /// A snapshot of which application windows are on which monitor, in z-order.
    ///
    /// This is a generalisation of <see cref="FullscreenScan"/>, which already walks the z-order per
    /// monitor and already carries the filters that make such a walk trustworthy. Those filters are the
    /// hard part and are not obvious: without the <c>DWMWA_CLOAKED</c> test a plain <c>EnumWindows</c>
    /// returns dozens of invisible UWP and other-virtual-desktop windows and every consumer draws the
    /// wrong conclusion. Reusing that hard-won filter set is the point of putting this next to it rather
    /// than writing a second walk.
    ///
    /// Two things it deliberately does differently:
    ///   * It never stops early. <c>BlockedMonitors</c> quits once every monitor is decided because it
    ///     only needs the topmost window per monitor; a caller asking "what is open" needs all of them.
    ///   * Monitor assignment is by LARGEST INTERSECTION, not by "the window contains the monitor's
    ///     centre". Centre-containment is right for detecting a fullscreen window and wrong for a normal
    ///     one: a 900px window sitting in a corner contains no monitor centre at all and would be
    ///     reported as being on no monitor.
    ///
    /// Cheap enough to call on demand (one <c>EnumWindows</c> pass, bounded), so it needs no cache and
    /// no timer. Never throws: a hostile or racing handle yields a shorter list, never an exception,
    /// matching <see cref="FullscreenScan"/>'s stance that the desktop is not worth crashing a companion
    /// over.
    /// </summary>
    internal static class DesktopWindows
    {
        // The window-walk plumbing BOTH z-order walks share (N-deadcode-07): the enumeration, the three
        // state reads, the rect, and the two filters below with the two imports behind them. FullscreenScan
        // carried a verbatim copy of all of it (the filters are the hard part, as the class doc says, and
        // they had to be kept equal by hand); it reads these through `using static` now, so its pinned lines
        // kept their bare names. Internal for that one reader; FormCompanion.NativeMethods still declares its
        // own GetWindowRect/IsWindowVisible/EnumWindows for the title-bar walk (F257 records that copy).
        internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern bool EnumWindows(EnumWindowsProc enumFunc, IntPtr lParam);
        [DllImport("user32.dll")]
        internal static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")]
        internal static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")]
        internal static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("user32.dll")]
        private static extern int GetWindowThreadProcessId(IntPtr hWnd, out int processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out RECT value, int size);

        private const int DWMWA_CLOAKED = 14;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const uint GW_OWNER = 4;

        /// <summary>A pathological desktop must not turn into an unbounded list or an unbounded prompt.
        /// Well past any real session; a machine with more than this open has bigger problems.</summary>
        private const int MaximumWindows = 64;

        // The standing pet examines raw handles, including invisible and untitled windows. One recorded
        // desktop had 686. A changing z-order must still yield the UI thread.
        internal const int MaximumSurfaceWalkHandles = 4096;
        private static int _surfaceWalkLimitReported;

        /// <summary>Walk from the top until a window covers the pet or its own surface is reached.
        /// An exhausted walk leaves the pet on its surface. Only windows actually examined can dislodge it.</summary>
        internal static bool IsSurfaceCovered(IntPtr surface, Func<IntPtr, IntPtr> nextWindow, Predicate<IntPtr> covers)
        {
            IntPtr window = IntPtr.Zero;
            for (int visited = 0; visited < MaximumSurfaceWalkHandles; visited++)
            {
                window = nextWindow(window);
                if (window == IntPtr.Zero || window == surface) return false;
                if (covers(window)) return true;
            }
            if (System.Threading.Interlocked.Exchange(ref _surfaceWalkLimitReported, 1) == 0)
                DiagnosticLog.Write(LogCategory.App, "warn", null,
                    "Surface scan stopped after " + MaximumSurfaceWalkHandles + " window handles. The pet will stay on its surface.");
            return false;
        }

        /// <summary>Longest title kept. Titles reach the AI and the watcher, so they are bounded here
        /// rather than at each consumer.</summary>
        private const int MaximumTitleLength = 200;

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { public int Left, Top, Right, Bottom; }

        /// <summary>A window's GWL_EXSTYLE, for FullscreenScan's click-through rule (N-fullscreen-per-monitor-02):
        /// read here, beside the one GetWindowLong import, because the scan declares no P/Invoke of its own
        /// (N-deadcode-07). 0 for a handle that has gone, which reads as an ordinary window.</summary>
        internal static int ExtendedStyle(IntPtr hWnd)
        {
            return GetWindowLong(hWnd, GWL_EXSTYLE);
        }

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hWnd);

        private const int GWL_STYLE = -16;
        private const int WS_CAPTION = 0x00C00000;      // WS_BORDER | WS_DLGFRAME: a title bar
        private const int WS_THICKFRAME = 0x00040000;   // a sizing border

        /// <summary>
        /// Whether a window is an ordinary application window MAXIMIZED: zoomed, with a title bar or a sizing border.
        /// For FullscreenScan (N-audit-1106-023), read here for the same reason as <see cref="ExtendedStyle"/>.
        ///
        /// Windows places a maximized framed window with its invisible resize border hanging past the work area, so its
        /// GetWindowRect is LARGER than the work area. On a monitor whose taskbar reserves no space (a second monitor
        /// without a taskbar, or an auto-hidden one) the work area is the whole monitor, and that rect then covers the
        /// monitor and read as fullscreen: a maximized browser stood every companion there down. DWM frame bounds were
        /// not the fix: they equal the monitor exactly in that case, which still reads as covering it. A borderless game
        /// is the opposite shape (WS_POPUP, no caption, no sizing border, whether or not it is zoomed), so the frame bits
        /// are what tell the two apart.
        /// </summary>
        internal static bool IsFramedMaximised(IntPtr hWnd)
        {
            return IsZoomed(hWnd) && IsFramedStyle(GetWindowLong(hWnd, GWL_STYLE));
        }

        /// <summary>The style half of <see cref="IsFramedMaximised"/>: the whole caption pair, or a sizing border.</summary>
        internal static bool IsFramedStyle(int style)
        {
            return (style & WS_CAPTION) == WS_CAPTION || (style & WS_THICKFRAME) != 0;
        }

        /// <summary>
        /// Every ordinary application window, frontmost first. <paramref name="petHandles"/> are
        /// excluded so a companion never reports itself as something the user is looking at, exactly as
        /// <see cref="FullscreenScan"/> excludes them.
        /// </summary>
        public static List<DesktopWindowInfo> Snapshot(ICollection<IntPtr> petHandles)
        {
            var result = new List<DesktopWindowInfo>();
            try
            {
                Screen[] screens = Screen.AllScreens;
                var monitors = new Rectangle[screens.Length];
                for (int i = 0; i < screens.Length; i++) monitors[i] = screens[i].Bounds;

                IntPtr foreground = GetForegroundWindow();
                // One process lookup per pid, not per window: a browser with eight windows would
                // otherwise open eight process handles to learn the same string.
                var processNames = new Dictionary<int, string>();
                int z = 0;

                EnumWindows(delegate (IntPtr hWnd, IntPtr lParam)
                {
                    if (result.Count >= MaximumWindows) return false;
                    if (!IsInteresting(hWnd, petHandles, foreground)) return true;

                    Rectangle bounds = VisualBounds(hWnd);
                    if (bounds.Width <= 0 || bounds.Height <= 0) return true;

                    result.Add(new DesktopWindowInfo
                    {
                        Handle = hWnd,
                        Title = Title(hWnd),
                        ProcessName = ProcessNameFor(hWnd, processNames),
                        Bounds = bounds,
                        MonitorIndex = MonitorIndexFor(bounds, monitors),
                        IsForeground = hWnd == foreground,
                        ZOrder = z++,
                    });
                    return true;
                }, IntPtr.Zero);
            }
            catch
            {
                // Same stance as FullscreenScan: report what was gathered, never throw at the caller.
            }
            return result;
        }

        /// <summary>The frontmost ordinary window, or null. Convenience over <see cref="Snapshot"/> for
        /// the common "what is the user actually looking at" question.</summary>
        public static DesktopWindowInfo Foreground(ICollection<IntPtr> petHandles)
        {
            List<DesktopWindowInfo> all = Snapshot(petHandles);
            for (int i = 0; i < all.Count; i++) if (all[i].IsForeground) return all[i];
            return all.Count > 0 ? all[0] : null;
        }

        /// <summary>
        /// Which monitor a window is "on", by largest overlapping area. Pure, so the awkward cases are
        /// testable without arranging real monitors: a window straddling two screens belongs to the one
        /// showing more of it, and a window entirely offscreen belongs to none (-1) rather than
        /// defaulting to the primary and quietly capturing the wrong display.
        /// </summary>
        public static int MonitorIndexFor(Rectangle bounds, IList<Rectangle> monitors)
        {
            if (monitors == null) return -1;
            int best = -1;
            long bestArea = 0;
            for (int i = 0; i < monitors.Count; i++)
            {
                Rectangle hit = Rectangle.Intersect(bounds, monitors[i]);
                if (hit.Width <= 0 || hit.Height <= 0) continue;
                long area = (long)hit.Width * hit.Height;
                if (area > bestArea) { bestArea = area; best = i; }
            }
            return best;
        }

        // ---- filters -------------------------------------------------------------------------------

        private static bool IsInteresting(IntPtr hWnd, ICollection<IntPtr> petHandles, IntPtr foreground)
        {
            if (petHandles != null && petHandles.Contains(hWnd)) return false;
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return false;
            if (IsCloaked(hWnd) || IsShell(hWnd)) return false;
            // A tool window is a palette or a floating strip, not something the user "has open".
            if ((GetWindowLong(hWnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return false;
            // An owned window is a dialog or popup belonging to something already in the list. Keep it
            // only while it holds focus, because then it IS what the user is looking at.
            if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero && hWnd != foreground) return false;
            // A titleless top-level window is almost always a helper surface. The foreground window is
            // exempt: a fullscreen game or video player legitimately has no title.
            if (hWnd != foreground && GetWindowTextLength(hWnd) <= 0) return false;
            return true;
        }

        internal static bool IsCloaked(IntPtr hWnd)
        {
            try
            {
                return DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
                    && cloaked != 0;
            }
            catch { return false; }
        }

        internal static bool IsShell(IntPtr hWnd)
        {
            var name = new StringBuilder(64);
            if (GetClassName(hWnd, name, name.Capacity) <= 0) return false;
            switch (name.ToString())
            {
                case "Progman":
                case "WorkerW":
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                case "SysListView32":
                    return true;
                default:
                    return false;
            }
        }

        // ---- readers -------------------------------------------------------------------------------

        /// <summary>Visual bounds, preferring DWM's extended frame over <c>GetWindowRect</c>. The
        /// difference is the invisible resize border, and it is the difference between a window capture
        /// that is just the window and one framed by a strip of the wallpaper behind it. Internal for the tick
        /// companions' interactive window (Shimeji/TickHost.cs), which stands companions on the visible frame.</summary>
        internal static Rectangle VisualBounds(IntPtr hWnd)
        {
            try
            {
                if (DwmGetWindowAttribute(
                        hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT frame, Marshal.SizeOf(typeof(RECT))) == 0)
                {
                    Rectangle dwm = Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
                    if (dwm.Width > 0 && dwm.Height > 0) return dwm;
                }
            }
            catch { }
            try
            {
                if (GetWindowRect(hWnd, out RECT r))
                    return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            }
            catch { }
            return Rectangle.Empty;
        }

        private static string Title(IntPtr hWnd)
        {
            try
            {
                int length = GetWindowTextLength(hWnd);
                if (length <= 0) return "";
                var text = new StringBuilder(length + 1);
                if (GetWindowText(hWnd, text, text.Capacity) <= 0) return "";
                string s = text.ToString();
                return s.Length > MaximumTitleLength ? s.Substring(0, MaximumTitleLength) : s;
            }
            catch { return ""; }
        }

        private static string ProcessNameFor(IntPtr hWnd, Dictionary<int, string> cache)
        {
            try
            {
                if (GetWindowThreadProcessId(hWnd, out int pid) == 0 || pid <= 0) return "";
                string cached;
                if (cache.TryGetValue(pid, out cached)) return cached;
                string name = "";
                try
                {
                    using (Process p = Process.GetProcessById(pid)) name = p.ProcessName ?? "";
                }
                catch
                {
                    // A protected or already-exited process is nameless, not fatal.
                }
                cache[pid] = name;
                return name;
            }
            catch { return ""; }
        }

        // ---- diagnostic ---------------------------------------------------------

        /// <summary>
        /// Monitor assignment is pure, so it is asserted against arranged rectangles rather than real
        /// hardware; the live walk is a SMOKE RUN and is not asserted, because what it returns depends on
        /// whatever the machine happens to have open. Same split as <see cref="FullscreenScan.SelfTest"/>.
        /// The live block used to carry five assertions, each restating a line of <see cref="Snapshot"/>
        /// (the cap, the z-order, the degenerate-rect filter, the title cap) and one that could never fire
        /// (two foreground windows: IsForeground is one handle compared, and EnumWindows yields a handle
        /// once); firing the real ones needs a desktop with 65 interesting windows or a zero-size top-level
        /// window present while the gate runs (RA-230). They are gone; the walk still runs, prints its eight
        /// rows, and fails on a throw, which is the one thing it can prove.
        /// </summary>
        public static bool SelfTest()
        {
            var sb = new StringBuilder();
            bool ok = true;

            var mons = new List<Rectangle>
            {
                new Rectangle(0, 0, 2560, 1440),
                new Rectangle(2560, 0, 1920, 1080),
            };

            ok = Expect(sb, "wholly on the primary", 0,
                MonitorIndexFor(new Rectangle(100, 100, 800, 600), mons)) && ok;
            ok = Expect(sb, "wholly on the second", 1,
                MonitorIndexFor(new Rectangle(2600, 100, 800, 600), mons)) && ok;
            // The case centre-containment gets wrong: a small window in a corner contains no monitor
            // centre at all, and must still be attributed to the monitor showing it.
            ok = Expect(sb, "small corner window still lands on a monitor", 0,
                MonitorIndexFor(new Rectangle(0, 0, 200, 120), mons)) && ok;
            // Straddling: 1560 px of it is on the primary, 400 on the second.
            ok = Expect(sb, "straddling goes to the larger share", 0,
                MonitorIndexFor(new Rectangle(1000, 100, 1960, 600), mons)) && ok;
            // ...and the reverse, so the comparison is real and not an ordering artefact.
            ok = Expect(sb, "straddling the other way goes to the second", 1,
                MonitorIndexFor(new Rectangle(2400, 100, 1500, 600), mons)) && ok;
            ok = Expect(sb, "entirely offscreen belongs to no monitor", -1,
                MonitorIndexFor(new Rectangle(-5000, -5000, 100, 100), mons)) && ok;
            ok = Expect(sb, "a degenerate rect belongs to no monitor", -1,
                MonitorIndexFor(new Rectangle(100, 100, 0, 0), mons)) && ok;
            ok = Expect(sb, "no monitors at all is handled", -1,
                MonitorIndexFor(new Rectangle(0, 0, 100, 100), new List<Rectangle>())) && ok;

            // Live walk: a smoke run, unasserted (RA-230; the summary says why). Its one failure is a throw,
            // which Snapshot's own catch should make impossible, so this line is the net for that catch going.
            try
            {
                List<DesktopWindowInfo> live = Snapshot(new HashSet<IntPtr>());
                sb.AppendLine("live windows=" + live.Count + " (smoke run; the rows below are printed, not asserted)");
                for (int i = 0; i < live.Count && i < 8; i++)
                {
                    DesktopWindowInfo w = live[i];
                    sb.AppendLine("  z=" + w.ZOrder + " mon=" + w.MonitorIndex +
                                  (w.IsForeground ? " [front]" : "        ") +
                                  " " + w.Bounds.Width + "x" + w.Bounds.Height +
                                  " " + w.ProcessName + " :: " + w.Title);
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL live walk threw: " + ex.Message);
            }

            sb.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            Console.Out.Write(sb.ToString());
            Console.Out.Flush();
            return ok;
        }

        private static bool Expect(StringBuilder sb, string what, int expected, int actual)
        {
            bool ok = expected == actual;
            sb.AppendLine((ok ? "PASS: " : "FAIL: ") + what +
                          (ok ? "" : " (expected " + expected + ", got " + actual + ")"));
            return ok;
        }
    }
}
