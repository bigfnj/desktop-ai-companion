using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using MethodInvoker = System.Windows.Forms.MethodInvoker;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DesktopAICompanion
{
    public sealed partial class ProcessIcon
    {
        internal const string StartupExitTestFlag = "--startup-exit-selftest";

        // The watcher accepts direct messages on HWND_MESSAGE. The fixture never displays a tray icon.
        internal static bool StartupExitSelfTest()
        {
            var report = new StringBuilder();
            using (var hasher = System.Security.Cryptography.SHA256.Create())
            using (var stream = File.OpenRead(typeof(ProcessIcon).Assembly.Location))
                report.AppendLine("STARTUP_HOST_SHA256=" + BitConverter.ToString(hasher.ComputeHash(stream)).Replace("-", "").ToLowerInvariant());
            bool ok = true;
            ok &= ExitCase(report, "C31 delivered orderly exit skips startup actions and loop", details => EarlyWatcherExit(false));
            ok &= ExitCase(report, "C31 delivered session end skips startup actions and loop", details => EarlyWatcherExit(true));
            ok &= ExitCase(report, "C31 exit during final setup skips Run", details => ExitDuringFinalSetup());
            ok &= ExitCase(report, "C31 normal startup enters its hidden main loop", details => NormalStartup());
            ok &= ExitCase(report, "C24 tray session end closes Settings before exit", details => SessionEndClosesWindow(false, details));
            ok &= ExitCase(report, "C24 SystemEvents closes About on its UI thread before exit", details => SessionEndClosesWindow(true, details));
            // N-startup-early-session-end-balloon-01, and its control: the same queued notice made ready the same way sends once.
            ok &= ExitCase(report, "C31 session end inside a pumping constructor sends no queued startup notice", details => EarlySessionEndBalloon(true, details));
            ok &= ExitCase(report, "C31 WITNESS a queued startup notice made ready inside the constructor sends once", details => EarlySessionEndBalloon(false, details));
            // N-startup-early-close-balloon-01 (setstart-1208): the same, for an installer's WM_CLOSE, with Settings open.
            ok &= ExitCase(report, "C31 WM_CLOSE inside a pumping constructor sends no queued startup notice", details => EarlyCloseBalloon(details));
            // N-hostrt-b-guard-followups-01 F11(c): both session-end sources, in each order. The case's own label holds the run
            // (no exception from either source or the driver, the loop returned without its guard timer firing); the Settings close counted
            // before the fixture's cleanup and each source's deliveries are labels of their own, folded in below. What the fake
            // icon cannot show (a native tray removal) is in the INFO line, as a limit. F11(d): an observation, recorded as INFO.
            var watcherFirstCounts = new bool[1];
            ok &= ExitCase(report, "F11c watcher first: both sources driven under the main loop, no exception escaped, the loop returned without its guard timer firing",
                details => BothSessionEndSources(true, details, watcherFirstCounts));
            ok &= watcherFirstCounts[0];
            var systemEventsFirstCounts = new bool[1];
            ok &= ExitCase(report, "F11c SystemEvents first: both sources driven under the main loop, no exception escaped, the loop returned without its guard timer firing",
                details => BothSessionEndSources(false, details, systemEventsFirstCounts));
            ok &= systemEventsFirstCounts[0];
            ok &= ExitCase(report, "F11d an exit still posted after construction is delivered by the main loop", details => PendingExitAfterConstruction(details));
            WriteStartupExitMarker(report, ok);
            Console.Write(report.ToString());
            return ok;
        }

        private static void WriteStartupExitMarker(StringBuilder report, bool ok)
        {
            report.AppendLine("RESULT=" + (ok ? "PASS" : "FAIL"));
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-startup-exit-selftest.txt"), report.ToString());
        }

        private static void CancelExitCase()
        {
            try { Wpf.OptionsShell.CloseOpenWindow(); }
            finally { Application.ExitThread(); }
        }

        // Application.Exit posts to the current thread's queue. Each scenario owns a fresh STA
        // so a previous scenario's quit message cannot stop the next one's first message pump.
        private static bool ExitCase(StringBuilder report, string label, Func<StringBuilder, bool> run)
        {
            bool passed = false;
            Exception error = null;
            SynchronizationContext owner = null;
            int cancellationRequested = 0;
            var details = new StringBuilder();
            var thread = new Thread(delegate()
            {
                try
                {
                    using (var ui = new WindowsFormsSynchronizationContext())
                    using (var deadline = new System.Windows.Forms.Timer { Interval = 3500 })
                    {
                        SynchronizationContext.SetSynchronizationContext(ui);
                        bool expired = false;
                        deadline.Tick += delegate
                        {
                            expired = true;
                            deadline.Stop();
                            CancelExitCase();
                        };
                        deadline.Start();
                        Volatile.Write(ref owner, ui);
                        try
                        {
                            if (Volatile.Read(ref cancellationRequested) == 0) passed = run(details);
                        }
                        finally { Volatile.Write(ref owner, null); }
                        if (expired) throw new TimeoutException(label);
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            bool late = !thread.Join(5000);
            if (late)
            {
                Interlocked.Exchange(ref cancellationRequested, 1);
                var context = Volatile.Read(ref owner);
                if (context != null)
                    ThreadPool.QueueUserWorkItem(delegate(object unused)
                    {
                        // Keep the controller bounded even if posting to a blocked UI is itself delayed.
                        try { context.Post(state => CancelExitCase(), null); }
                        catch (InvalidOperationException) { } // The STA finished unwinding.
                    });
                report.AppendLine("INFO: " + label + ": owner STA exceeded its deadline");
                if (!thread.Join(1500))
                {
                    // This selector owns its process. A wedged thread cannot run its finally blocks.
                    try
                    {
                        report.AppendLine("INFO: owner STA did not finish cancellation; terminating the fixture process");
                        TrayAssert(report, label, false);
                        WriteStartupExitMarker(report, false);
                    }
                    finally { Environment.Exit(1); }
                    return false;
                }
            }
            report.Append(details.ToString());
            if (error != null) report.AppendLine("INFO: " + label + ": " + error);
            return TrayAssert(report, label, !late && passed && error == null);
        }

        private static bool EarlyWatcherExit(bool sessionEnd)
        {
            int initializes = 0, preparations = 0, loops = 0;
            bool acknowledged = false, delivered = false;
            using (var icon = new ProcessIcon())
            using (var watcher = TaskbarWatcher.CreateMessageOnlyForSelfTest(icon.RequestOrderlyExit, icon.RequestSessionEndExit))
            {
                if ((NativeGetWindowLong(watcher.Handle, -16) & 0x10000000) != 0) return false;
                Program.RunHostStartup(icon, delegate
                {
                    initializes++;
                    IntPtr reply = NativeSendMessage(watcher.Handle, sessionEnd ? 0x0011 : WmCloseForTest,
                        IntPtr.Zero, IntPtr.Zero);
                    acknowledged = sessionEnd ? reply == (IntPtr)1 && !icon.ExitRequested : icon.ExitRequested;
                    Application.DoEvents();
                    delivered = icon.ExitRequested;
                }, delegate { preparations++; }, delegate { loops++; });
            }
            return initializes == 1 && acknowledged && delivered && preparations == 0 && loops == 0;
        }

        private static bool ExitDuringFinalSetup()
        {
            int preparations = 0, loops = 0;
            using (var icon = new ProcessIcon())
            {
                Program.RunHostStartup(icon, delegate { }, delegate
                {
                    preparations++;
                    // The route tests above establish the latch. Isolate its final consumer here.
                    icon.ExitRequested = true;
                }, delegate { loops++; });
                return preparations == 1 && loops == 0;
            }
        }

        private static bool NormalStartup()
        {
            int initialized = 0, prepared = 0, loops = 0;
            bool hidden = false;
            using (var icon = new ProcessIcon())
            {
                Program.RunHostStartup(icon, delegate { initialized++; }, delegate { prepared++; },
                    delegate(AppLifetime lifetime)
                    {
                        hidden = lifetime.IsHandleCreated && !lifetime.Visible && !lifetime.ShowInTaskbar;
                        lifetime.BeginInvoke((MethodInvoker)delegate { loops++; Application.ExitThread(); });
                        Application.Run(lifetime);
                    });
            }
            return initialized == 1 && prepared == 1 && loops == 1 && hidden;
        }

        // N-startup-early-session-end-balloon-01. LoadActivePet queues its notice while the shell has no icon yet; a module
        // that pumps messages lets a session end in; then the shell has the icon and the flush the presence timer makes runs,
        // all before the constructor returns. With sessionEnd false the same queued notice is the healthy control.
        private static bool EarlySessionEndBalloon(bool sessionEnd, StringBuilder report)
        {
            var state = BalloonAvailability.WaitingForIcon;
            int sends = 0, acknowledgments = 0, deliveries = 0, initializes = 0, preparations = 0, loops = 0;
            string sent = null;
            bool queued = false, latched = false;
            using (var icon = new ProcessIcon(() => state, (title, text, action) => { sends++; sent = title + "|" + text; return true; }))
            using (var watcher = TaskbarWatcher.CreateMessageOnlyForSelfTest(icon.RequestOrderlyExit,
                       delegate { deliveries++; icon.RequestSessionEndExit(); }))
            {
                Program.RunHostStartup(icon, delegate
                {
                    initializes++;
                    // testres-1209: the acknowledgment the startup notice records once it was sent is counted, not dropped.
                    icon.ShowStartupBalloon("queued at startup", delegate { acknowledgments++; });
                    queued = sends == 0;
                    if (sessionEnd)
                    {
                        NativeSendMessage(watcher.Handle, 0x0011, IntPtr.Zero, IntPtr.Zero);
                        Application.DoEvents();
                        latched = icon.ExitRequested;
                    }
                    state = BalloonAvailability.Ready;
                    icon.FlushPendingBalloon();
                }, delegate { preparations++; }, delegate { loops++; });
            }
            report.AppendLine("INFO: " + (sessionEnd ? "session end inside" : "healthy") + " construction: " + deliveries +
                " session end(s) delivered, " + sends + " startup notice(s) sent, " + acknowledgments +
                " acknowledgment(s), exit latched: " + latched);
            if (initializes != 1 || !queued) return false;
            // Only the delivery, the sends and the acknowledgments: that the latch skips the startup actions and loop is C31's
            // own case above.
            return sessionEnd
                ? deliveries == 1 && sends == 0 && acknowledgments == 0
                : deliveries == 0 && sends == 1 && acknowledgments == 1 && sent == "Companion at startup|queued at startup" &&
                    preparations == 1 && loops == 1;
        }

        // N-startup-early-close-balloon-01. As EarlySessionEndBalloon, but the message is WM_CLOSE (an installer), which takes
        // the orderly route, and a Settings window a tray handler opened before Mainthread exists is up when it arrives. The
        // icon's own state is read inside the constructor, before the fixture's using disposes it, so only the close can have
        // made it true; the notice is then made ready and flushed exactly as the healthy witness does.
        private static bool EarlyCloseBalloon(StringBuilder report)
        {
            var state = BalloonAvailability.WaitingForIcon;
            int sends = 0, acknowledgments = 0, closes = 0, initializes = 0, preparations = 0, loops = 0;
            bool queued = false, latched = false, disposedByClose = false, noticeDropped = false, settingsClosed = false, closedByClose = false;
            FieldInfo slot = typeof(Wpf.OptionsShell).GetField("_openWindow", BindingFlags.NonPublic | BindingFlags.Static);
            if (slot == null || slot.GetValue(null) != null) throw new InvalidOperationException("Settings already open");
            var window = new Wpf.OptionsWindow(new Wpf.ShellPane[0]) { ShowInTaskbar = false, ShowActivated = false };
            window.Closed += delegate { settingsClosed = true; };
            try
            {
                using (var icon = new ProcessIcon(() => state, (title, text, action) => { sends++; return true; }))
                using (var watcher = TaskbarWatcher.CreateMessageOnlyForSelfTest(delegate { closes++; icon.RequestOrderlyExit(); },
                           icon.RequestSessionEndExit))
                {
                    Program.RunHostStartup(icon, delegate
                    {
                        initializes++;
                        // testres-1209: counted, so the case sees an acknowledgment as well as a send (N-startup-early-close-balloon-01).
                        icon.ShowStartupBalloon("queued at startup", delegate { acknowledgments++; });
                        queued = sends == 0 && icon.pendingBalloon != null;
                        slot.SetValue(null, window);
                        new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                        NativeSendMessage(watcher.Handle, WmCloseForTest, IntPtr.Zero, IntPtr.Zero);
                        Application.DoEvents();
                        latched = icon.ExitRequested;
                        disposedByClose = icon.disposed;
                        noticeDropped = icon.pendingBalloon == null;
                        closedByClose = settingsClosed;
                        state = BalloonAvailability.Ready;
                        icon.FlushPendingBalloon();
                    }, delegate { preparations++; }, delegate { loops++; });
                }
            }
            finally
            {
                try { if (!settingsClosed) window.Close(); }
                finally { if (ReferenceEquals(slot.GetValue(null), window)) slot.SetValue(null, null); }
            }
            // The latch and the skipped startup actions and loop are recorded, not asserted: they are the orderly C31 case's
            // own ("C31 delivered orderly exit skips startup actions and loop"), and asserting them here too made that case's
            // row fail this one beside it (setstart-1208 A10). This case owns the notice, the icon and Settings.
            report.AppendLine("INFO: WM_CLOSE inside construction: " + closes + " close(s) delivered, " + sends +
                " startup notice(s) sent, " + acknowledgments + " acknowledgment(s), icon disposed by the close: " + disposedByClose +
                ", queued notice dropped: " + noticeDropped +
                ", Settings closed by the close: " + closedByClose + "; recorded only: exit latched " + latched + ", " + preparations +
                " startup action(s), " + loops + " loop(s)");
            return initializes == 1 && queued && closes == 1 && disposedByClose && noticeDropped && closedByClose && sends == 0 &&
                acknowledgments == 0;
        }

        // F11(c): TaskbarWatcher (WM_QUERYENDSESSION, posted to the UI thread) and AppLifetime (SystemEvents' SessionEnding,
        // raised here on its owner thread) each deliver a session end. Driven in both orders under the main loop with Settings
        // open. Each source is driven once and its deliveries are counted on their own. The Settings close is counted when the
        // loop returns, BEFORE the finally below can close the window itself: that fallback close only releases the fixture and
        // is never counted. Limits, stated in the INFO line: the fake icon has no NotifyIcon, so no native tray removal
        // (NIM_DELETE) is observed, only the managed Dispose the session end makes; a removal exception RequestSessionEndExit
        // catches and logs is not counted; and this watcher is the fixture's own, so it outlives the icon's Dispose, which in
        // the app destroys the icon's watcher with it (SystemEvents first, its later delivery is a fixture effect).
        // counted[0] receives the two counted labels' verdict; the return value is the run's.
        private static bool BothSessionEndSources(bool watcherFirst, StringBuilder report, bool[] counted)
        {
            string order = watcherFirst ? "F11c watcher first: " : "F11c SystemEvents first: ";
            FieldInfo field = typeof(Wpf.OptionsShell).GetField("_openWindow", BindingFlags.NonPublic | BindingFlags.Static);
            if (field == null || field.GetValue(null) != null) throw new InvalidOperationException("Settings already open");
            int watcherDeliveries = 0, systemEventsDeliveries = 0, sends = 0, closes = 0;
            int closesAfterFirst = -1, closesBeforeCleanup = -1;
            bool disposedAfterFirst = false, disposedBeforeCleanup = false, loopReturned = false, timedOut = false;
            string firstSource = "none";
            Exception watcherThrown = null, systemEventsThrown = null, driverThrown = null;
            using (var icon = new ProcessIcon(() => BalloonAvailability.Ready, (title, text, action) => { sends++; return true; }))
            {
                using (var watcher = TaskbarWatcher.CreateMessageOnlyForSelfTest(icon.RequestOrderlyExit, delegate
                {
                    watcherDeliveries++;
                    if (firstSource == "none") firstSource = "watcher";
                    try { icon.RequestSessionEndExit(); }
                    catch (Exception ex) { watcherThrown = ex; }
                }))
                using (var lifetime = new AppLifetime(delegate
                {
                    systemEventsDeliveries++;
                    if (firstSource == "none") firstSource = "SystemEvents";
                    try { icon.RequestSessionEndExit(); }
                    catch (Exception ex) { systemEventsThrown = ex; }
                }))
                {
                    var window = new Wpf.OptionsWindow(new Wpf.ShellPane[0]) { ShowInTaskbar = false, ShowActivated = false };
                    window.Closed += delegate { closes++; };
                    try
                    {
                        field.SetValue(null, window);
                        new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                        using (var guard = new System.Windows.Forms.Timer { Interval = 1900 })
                        {
                            guard.Tick += delegate { timedOut = true; Application.ExitThread(); };
                            guard.Start();
                            lifetime.BeginInvoke((MethodInvoker)delegate
                            {
                                try
                                {
                                    var ending = new Microsoft.Win32.SessionEndingEventArgs(Microsoft.Win32.SessionEndReasons.Logoff);
                                    if (watcherFirst)
                                    {
                                        NativeSendMessage(watcher.Handle, 0x0011, IntPtr.Zero, IntPtr.Zero);
                                        Application.DoEvents();
                                        closesAfterFirst = closes;
                                        disposedAfterFirst = icon.disposed;
                                        lifetime.OnSessionEnding(null, ending);
                                    }
                                    else
                                    {
                                        lifetime.OnSessionEnding(null, ending);
                                        closesAfterFirst = closes;
                                        disposedAfterFirst = icon.disposed;
                                        NativeSendMessage(watcher.Handle, 0x0011, IntPtr.Zero, IntPtr.Zero);
                                        Application.DoEvents();
                                    }
                                }
                                catch (Exception ex) { driverThrown = ex; Application.ExitThread(); }
                            });
                            Application.Run(lifetime);
                            loopReturned = true;
                        }
                        // Counted here, before the finally below can close Settings on the fixture's behalf.
                        closesBeforeCleanup = closes;
                        disposedBeforeCleanup = icon.disposed;
                        icon.ShowBalloon("after", "session end", null);
                    }
                    finally
                    {
                        // The fixture's own release, never counted as a session-end close.
                        if (closes == 0) window.Close();
                        if (ReferenceEquals(field.GetValue(null), window)) field.SetValue(null, null);
                    }
                }
            }
            report.AppendLine("INFO: " + order + "the watcher was queried once and delivered " + watcherDeliveries
                + " time(s); SystemEvents was raised once and delivered " + systemEventsDeliveries + " time(s); first delivered by "
                + firstSource + (watcherFirst ? "; SystemEvents' later delivery suppressed: " + (systemEventsDeliveries == 0)
                    : "; the fixture's own watcher delivered after it: " + (watcherDeliveries > 0))
                + "; Settings closes after the first source " + closesAfterFirst + ", before cleanup " + closesBeforeCleanup
                + "; icon disposed after the first source " + disposedAfterFirst + ", before cleanup " + disposedBeforeCleanup
                + " (managed Dispose only: the fake icon has no NotifyIcon, so no native tray removal is observed)"
                + "; notices after exit " + sends + "; exceptions: watcher " + ExceptionName(watcherThrown) + ", SystemEvents "
                + ExceptionName(systemEventsThrown) + ", driver " + ExceptionName(driverThrown) + "; loop returned " + loopReturned
                + ", deadline expired " + timedOut);
            bool closedOnce = TrayAssert(report, order + "Settings closed exactly once by the session end, counted before the fixture's cleanup",
                closesBeforeCleanup == 1);
            bool sources = watcherFirst
                ? TrayAssert(report, order + "the watcher delivered once and SystemEvents' later delivery was suppressed (AppLifetime's window was gone)",
                    firstSource == "watcher" && watcherDeliveries == 1 && systemEventsDeliveries == 0)
                : TrayAssert(report, order + "SystemEvents delivered first and exactly once",
                    firstSource == "SystemEvents" && systemEventsDeliveries == 1);
            counted[0] = closedOnce && sources;
            // The notices after exit and the icon's Dispose are recorded, not asserted: the early-stop cases above own the tray's
            // refusal and the Dispose a session end makes before Mainthread.
            return loopReturned && !timedOut && watcherThrown == null && systemEventsThrown == null && driverThrown == null;
        }

        private static string ExceptionName(Exception error) { return error == null ? "none" : error.GetType().Name; }

        // F11(d): RunHostStartup checks ExitRequested before and after it constructs AppLifetime. A session end the watcher has
        // POSTED during construction, which nothing has pumped, is latched at neither check: prepare runs, and the main loop
        // delivers the exit and ends at once.
        private static bool PendingExitAfterConstruction(StringBuilder report)
        {
            int preparations = 0, loops = 0;
            bool latchedAtPrepare = true, timedOut = false;
            using (var icon = new ProcessIcon(() => BalloonAvailability.Hidden, (title, text, action) => true))
            using (var watcher = TaskbarWatcher.CreateMessageOnlyForSelfTest(icon.RequestOrderlyExit, icon.RequestSessionEndExit))
            {
                Program.RunHostStartup(icon, delegate
                {
                    // Sent, so the watcher answers at once and posts the exit; nothing pumps before construction ends.
                    NativeSendMessage(watcher.Handle, 0x0011, IntPtr.Zero, IntPtr.Zero);
                }, delegate { preparations++; latchedAtPrepare = icon.ExitRequested; }, delegate (AppLifetime lifetime)
                {
                    loops++;
                    using (var guard = new System.Windows.Forms.Timer { Interval = 1900 })
                    {
                        guard.Tick += delegate { timedOut = true; Application.ExitThread(); };
                        guard.Start();
                        Application.Run(lifetime);
                    }
                });
                report.AppendLine("INFO: F11d an exit posted during construction: prepare ran " + preparations +
                    " time(s), latched at prepare " + latchedAtPrepare + ", main loop entered " + loops +
                    " time(s), delivered by the loop " + icon.ExitRequested + ", deadline expired: " + timedOut);
                // The latch the loop's delivery sets is recorded, not asserted: C31's session-end case owns the latch.
                return preparations == 1 && !latchedAtPrepare && loops == 1 && !timedOut;
            }
        }

        private static bool SessionEndClosesWindow(bool systemEvent, StringBuilder report)
        {
            using (var icon = new ProcessIcon())
            {
                bool passed = false;
                Program.RunHostStartup(icon, delegate { }, delegate { }, delegate(AppLifetime lifetime)
                {
                    if (systemEvent)
                    {
                        var previous = Wpf.OptionsShell.ShowAboutForSelfTest;
                        try
                        {
                            Wpf.OptionsShell.ShowAboutForSelfTest = delegate(System.Windows.Window window)
                            {
                                passed = MeasureSessionEnd(icon, lifetime, window, true, report);
                                return null;
                            };
                            Wpf.OptionsShell.OpenAbout("Fixture", "Private test pet", "1.0", "");
                        }
                        finally { Wpf.OptionsShell.ShowAboutForSelfTest = previous; }
                    }
                    else
                    {
                        FieldInfo field = typeof(Wpf.OptionsShell).GetField("_openWindow",
                            BindingFlags.NonPublic | BindingFlags.Static);
                        if (field == null || field.GetValue(null) != null) throw new InvalidOperationException("Settings already open");
                        passed = MeasureSessionEnd(icon, lifetime, new Wpf.OptionsWindow(new Wpf.ShellPane[0]),
                            false, report, field);
                    }
                });
                return passed;
            }
        }

        private static bool MeasureSessionEnd(ProcessIcon icon, AppLifetime lifetime,
            System.Windows.Window window, bool systemEvent, StringBuilder report, FieldInfo settingsSlot = null)
        {
            int closedOn = 0;
            try
            {
                window.Closed += delegate { closedOn = Thread.CurrentThread.ManagedThreadId; };
                window.ShowInTaskbar = false;
                window.ShowActivated = false;
                if (settingsSlot != null) settingsSlot.SetValue(null, window);
                new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
                bool windowWasHidden = !window.IsVisible;
                int uiThread = Thread.CurrentThread.ManagedThreadId;
                var watch = new Stopwatch();
                Exception dispatchError = null;
                Thread worker = null;
                bool timedOut = false;
                using (var guard = new System.Windows.Forms.Timer { Interval = 1900 })
                {
                    guard.Tick += delegate { timedOut = true; Application.ExitThread(); };
                    guard.Start();
                    lifetime.BeginInvoke((MethodInvoker)delegate
                    {
                        watch.Start();
                        try
                        {
                            if (!systemEvent) { icon.RequestSessionEndExit(); return; }
                            worker = new Thread(delegate()
                            {
                                try { lifetime.OnSessionEnding(null, new Microsoft.Win32.SessionEndingEventArgs(Microsoft.Win32.SessionEndReasons.Logoff)); }
                                catch (Exception ex) { dispatchError = ex; }
                            });
                            worker.IsBackground = true;
                            worker.Start();
                        }
                        catch (Exception ex) { dispatchError = ex; Application.ExitThread(); }
                    });
                    Application.Run(lifetime);
                }
                watch.Stop();
                bool joined = worker == null || worker.Join(500);
                bool result = windowWasHidden && !window.IsVisible && !timedOut && joined && dispatchError == null
                    && closedOn == uiThread && watch.ElapsedMilliseconds < 2000;
                report.AppendLine("INFO: " + (systemEvent ? "SystemEvents/About" : "tray/Settings")
                    + " hidden window, session-end to loop return " + watch.ElapsedMilliseconds + " ms, closed on UI thread: "
                    + (closedOn == uiThread) + ", deadline expired: " + timedOut);
                return result;
            }
            finally
            {
                // Do not count this fallback close as session-end delivery; it only releases the fixture.
                try { if (closedOn == 0) window.Close(); }
                finally
                {
                    if (settingsSlot != null && ReferenceEquals(settingsSlot.GetValue(null), window))
                        settingsSlot.SetValue(null, null);
                }
            }
        }
    }
}
