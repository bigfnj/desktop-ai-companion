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

        // This child never calls Display. Messages go only to its own private watcher window.
        internal static bool StartupExitSelfTest()
        {
            var report = new StringBuilder();
            using (var hasher = System.Security.Cryptography.SHA256.Create())
            using (var stream = File.OpenRead(typeof(ProcessIcon).Assembly.Location))
                report.AppendLine("STARTUP_HOST_SHA256=" + BitConverter.ToString(hasher.ComputeHash(stream)).Replace("-", "").ToLowerInvariant());
            bool ok = true;
            ok &= ExitCase(report, "C31 delivered orderly exit skips startup actions and loop", () => EarlyWatcherExit(false));
            ok &= ExitCase(report, "C31 delivered session end skips startup actions and loop", () => EarlyWatcherExit(true));
            ok &= ExitCase(report, "C31 exit during final setup skips Run", ExitDuringFinalSetup);
            ok &= ExitCase(report, "C31 normal startup enters its hidden main loop", NormalStartup);
            ok &= ExitCase(report, "C24 tray session end closes Settings before exit", () => SessionEndClosesWindow(false, report));
            ok &= ExitCase(report, "C24 SystemEvents closes About on its UI thread before exit", () => SessionEndClosesWindow(true, report));
            report.AppendLine("RESULT=" + (ok ? "PASS" : "FAIL"));
            Console.Write(report.ToString());
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-startup-exit-selftest.txt"), report.ToString());
            return ok;
        }

        // Application.Exit posts to the current thread's queue. Each scenario owns a fresh STA
        // so a previous scenario's quit message cannot stop the next one's first message pump.
        private static bool ExitCase(StringBuilder report, string label, Func<bool> run)
        {
            bool passed = false;
            Exception error = null;
            var thread = new Thread(delegate()
            {
                try
                {
                    using (var ui = new WindowsFormsSynchronizationContext())
                    {
                        SynchronizationContext.SetSynchronizationContext(ui);
                        passed = run();
                    }
                }
                catch (Exception ex) { error = ex; }
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            bool joined = thread.Join(5000);
            if (error != null) report.AppendLine("INFO: " + label + ": " + error);
            if (!joined) throw new TimeoutException(label);
            return TrayAssert(report, label, passed && error == null);
        }

        private static bool EarlyWatcherExit(bool sessionEnd)
        {
            int initializes = 0, preparations = 0, loops = 0;
            bool acknowledged = false, delivered = false;
            using (var icon = new ProcessIcon())
            using (var watcher = new TaskbarWatcher(null, icon.RequestOrderlyExit, icon.RequestSessionEndExit))
            {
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
                        hidden = lifetime.IsHandleCreated && !lifetime.Visible;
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
                        var window = new Wpf.OptionsWindow(new Wpf.ShellPane[0]);
                        FieldInfo field = typeof(Wpf.OptionsShell).GetField("_openWindow",
                            BindingFlags.NonPublic | BindingFlags.Static);
                        if (field == null || field.GetValue(null) != null) throw new InvalidOperationException("Settings already open");
                        field.SetValue(null, window);
                        try { passed = MeasureSessionEnd(icon, lifetime, window, false, report); }
                        finally { field.SetValue(null, null); }
                    }
                });
                return passed;
            }
        }

        private static bool MeasureSessionEnd(ProcessIcon icon, AppLifetime lifetime,
            System.Windows.Window window, bool systemEvent, StringBuilder report)
        {
            var watch = new Stopwatch();
            int uiThread = Thread.CurrentThread.ManagedThreadId, closedOn = 0;
            bool timedOut = false, windowWasHidden = !window.IsVisible;
            Exception workerError = null;
            Thread worker = null;
            window.Closed += delegate { closedOn = Thread.CurrentThread.ManagedThreadId; };
            new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            using (var guard = new System.Windows.Forms.Timer { Interval = 1900 })
            {
                guard.Tick += delegate { timedOut = true; Application.ExitThread(); };
                lifetime.BeginInvoke((MethodInvoker)delegate
                {
                    watch.Start();
                    guard.Start();
                    if (!systemEvent)
                    {
                        icon.RequestSessionEndExit();
                        return;
                    }
                    worker = new Thread(delegate()
                    {
                        try { lifetime.OnSessionEnding(null, new Microsoft.Win32.SessionEndingEventArgs(Microsoft.Win32.SessionEndReasons.Logoff)); }
                        catch (Exception ex) { workerError = ex; }
                    });
                    worker.IsBackground = true;
                    worker.Start();
                });
                Application.Run(lifetime);
            }
            watch.Stop();
            bool joined = worker == null || worker.Join(500);
            bool result = windowWasHidden && !window.IsVisible && !timedOut && joined && workerError == null
                && closedOn == uiThread && watch.ElapsedMilliseconds < 2000;
            report.AppendLine("INFO: " + (systemEvent ? "SystemEvents/About" : "tray/Settings")
                + " hidden window, session-end to loop return " + watch.ElapsedMilliseconds + " ms, closed on UI thread: "
                + (closedOn == uiThread) + ", deadline expired: " + timedOut);
            if (closedOn == 0) window.Close();
            return result;
        }
    }
}
