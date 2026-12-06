using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace DesktopAICompanion
{
    /// <summary>
    /// The last-chance handler for an exception no catch took (N-bd-host-policy-1-07). Nothing under src handled one: an
    /// exception that escaped a command such as --shimeji-parity-run ended the process with exit 0xE0434352 and the
    /// runtime's own message, and nothing reached the diagnostic log, so every such escape so far was closed one site at a
    /// time after someone happened to see it. Now the process says what ended it, on standard error and in the diagnostic
    /// log, and exits with <see cref="ExitCode"/>. It never swallows: the process ends either way, and this only names why.
    ///
    /// UI-thread exceptions are routed here too (<see cref="UnhandledExceptionMode.ThrowException"/>): WinForms' own
    /// "Continue" dialog let the app run on after an exception its code did not expect, which is the swallowing this
    /// must not do. Installed first thing in Main, before any window exists, as SetUnhandledExceptionMode requires.
    /// </summary>
    internal static class LastChance
    {
        /// <summary>The exit code of a process ended here: EX_SOFTWARE, never one a command uses for its own answers.</summary>
        internal const int ExitCode = 70;

        /// <summary>The probe --hardening-selftest launches: it throws on a worker thread, through the installed handler.</summary>
        internal const string SelfTestFlag = "--last-chance-selftest";

        internal const string ProbeMessage = "last-chance probe";

        private static int _handling;
        private static Action exitStep;

        internal static void RegisterExitStep(Action action)
        {
            Interlocked.Exchange(ref exitStep, action);
        }

        internal static void RunExitStep()
        {
            Action action = Interlocked.Exchange(ref exitStep, null);
            try { if (action != null) action(); }
            catch (Exception failure) { ReportExitFailure(failure); }
        }

        internal static void ReportExitFailure(Exception failure)
        {
            string line = "Fatal shutdown: exit step failed";
            try { line = "Fatal shutdown: " + failure.Message; } catch { }
            try { Console.Error.WriteLine(line); } catch { }
            try { DiagnosticLog.Write(LogCategory.App, "error", null, line); } catch { }
        }

        // Main installs the domain handler before initializing WinForms. If a handle already exists,
        // WinForms can refuse the mode change; the domain subscription above that call still applies.
        internal static void Install()
        {
            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException); } catch (InvalidOperationException) { }
        }

        internal static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
        {
            Handle(e == null ? null : e.ExceptionObject as Exception, Console.Error,
                delegate (string line) { DiagnosticLog.Write(LogCategory.App, "error", null, line); }, Environment.Exit);
        }

        /// <summary>Say what ended the process and end it. A second exception while the first is being handled waits for
        /// that exit rather than racing it. OnUnhandled supplies the production outputs and process exit; tests can substitute them.</summary>
        internal static void Handle(Exception ex, TextWriter error, Action<string> log, Action<int> exit)
        {
            if (Interlocked.Exchange(ref _handling, 1) != 0)
            {
                Thread.Sleep(Timeout.Infinite);
                return;
            }
            string line = Describe(ex);
            try { if (error != null) { error.WriteLine(line); error.Flush(); } } catch { }
            try { if (log != null) log(line + (ex == null ? "" : Environment.NewLine + ex)); } catch { }
            RunExitStep();
            exit(ExitCode);
        }

        /// <summary>The line: what was thrown and that the app ended. Pure.</summary>
        internal static string Describe(Exception ex)
        {
            return "DesktopAICompanion ended on an unhandled " +
                   (ex == null ? "error" : ex.GetType().Name + ": " + ex.Message) + " (exit " + ExitCode + ")";
        }

        /// <summary>The probe: an exception on a worker thread that nothing catches.</summary>
        internal static void ThrowForSelfTest()
        {
            var thread = new Thread(delegate () { throw new InvalidOperationException(ProbeMessage); });
            thread.IsBackground = false;
            thread.Start();
            thread.Join();
        }
    }
}
