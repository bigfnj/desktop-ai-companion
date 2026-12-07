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
