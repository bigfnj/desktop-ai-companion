using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace DesktopAICompanion
{
    internal static class FatalExitSelfTest
    {
        internal const string Flag = "--fatal-exit-selftest";
        private const string Probe = "private fatal exit probe \u96EA";
        private const string DataRoot = "DESKTOP_AI_COMPANION_DATA_ROOT";
        private const string StepFailureProbe = "private exit step diagnostic";

        internal static int Run(string[] args)
        {
            Guid id;
            if (args.Length == 3 && args[0] == Flag && args[1] == "worker" &&
                Guid.TryParseExact(args[2], "N", out id))
                return RunWorker(id);
            string dll = typeof(FatalExitSelfTest).Assembly.Location;
            if (args.Length == 2 && args[0] == Flag && args[1] == "lifecycle")
            {
                int failures = 0;
                Console.WriteLine(HostIdentity(dll));
                SecuritySelfTest.CheckRestartRequests(ref failures, Console.Out);
                return failures == 0 ? 0 : 1;
            }
            if (args.Length != 1 || args[0] != Flag) return 2;

            var report = new List<string>();
            bool passed = true;
            Action<string, bool> check = delegate(string label, bool ok)
            {
                report.Add((ok ? "PASS: " : "FAIL: ") + label);
                passed &= ok;
            };
            try
            {
                report.Add(HostIdentity(dll));
                bool loggedStepFailure;
                check("C25_FATAL_AFTER_LOG", CheckWorker(dll, report, out loggedStepFailure));

                int tray = 0;
                Program.RegisterFatalExit(delegate { tray++; }, delegate { });
                LastChance.RunExitStep();
                LastChance.RunExitStep();
                check("C25_TRAY_ONCE", tray == 1);

                check("C25_RESTART_ONCE", CheckRestart());
                check("C25_RESTART_HANDOFF", CheckRestartHandoff());
                check("C25_FATAL_STEP_DIAGNOSTIC", loggedStepFailure);
            }
            catch (Exception ex)
            {
                report.Add("EXC: " + ex);
                passed = false;
            }
            report.Add(passed ? "RESULT=PASS" : "RESULT=FAIL");
            File.WriteAllLines(Path.Combine(Path.GetTempPath(), "dp-fatal-exit-selftest.txt"), report);
            return passed ? 0 : 1;
        }

        private static string HostIdentity(string dll)
        {
            using (var file = File.OpenRead(dll))
            using (var hash = SHA256.Create())
                return "FATAL_HOST_SHA256=" + BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        private static string Folder(Guid id)
        {
            return Path.Combine(Path.GetTempPath(), "dp-fatal-exit-" + id.ToString("N"));
        }

        private static bool CheckRestart()
        {
            int launches = 0;
            Action<string> launch = delegate { launches++; throw new IOException("recording launch refused"); };
            TextWriter previous = Console.Error;
            using (var error = new StringWriter())
            {
                try
                {
                    Console.SetError(error);
                    Program.RegisterFatalExit(delegate { }, launch);
                    LastChance.RunExitStep();
                    bool skipped = launches == 0;
                    Program.RequestRestart("Modules");
                    Program.RegisterFatalExit(delegate { throw new IOException("recording tray refused"); }, launch);
                    LastChance.RunExitStep();
                    Program.RegisterFatalExit(delegate { }, launch);
                    LastChance.RunExitStep();
                    string written = error.ToString();
                    return skipped && launches == 1 && written.Contains("recording launch refused");
                }
                finally { Console.SetError(previous); }
            }
        }

        private sealed class RecordingLease : IDisposable
        {
            internal bool Released;
            public void Dispose() { Released = true; }
        }

        private static bool CheckRestartHandoff()
        {
            var lease = new RecordingLease();
            var launches = new List<string>();
            Program.RequestRestart("first");
            Program.RegisterFatalExit(delegate { }, delegate(string pane) { launches.Add("duplicate " + pane); });
            Program.CompleteInstanceLifecycle(lease, delegate(string claimed)
            {
                // The orderly thread owns the first request but has not yet started its replacement.
                LastChance.RunExitStep();
                Program.RequestRestart("later");
                launches.Add((lease.Released ? "normal " : "before release ") + claimed);
            });
            Program.RegisterFatalExit(delegate { }, delegate(string pane) { launches.Add("fatal " + pane); });
            LastChance.RunExitStep();
            Program.RequestRestart();
            Program.RegisterFatalExit(delegate { }, delegate(string pane) { launches.Add(pane == null ? "plain" : pane); });
            LastChance.RunExitStep();
            return launches.Count == 3 && launches[0] == "normal first" && launches[1] == "fatal later" && launches[2] == "plain";
        }

        private static bool CheckWorker(string dll, List<string> report, out bool loggedStepFailure)
        {
            loggedStepFailure = false;
            Guid id = Guid.NewGuid();
            string dir = Folder(id);
            Directory.CreateDirectory(dir);
            Process child = null;
            try
            {
                var info = new ProcessStartInfo(Path.ChangeExtension(dll, ".exe"), Flag + " worker " + id.ToString("N"))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                    StandardErrorEncoding = System.Text.Encoding.UTF8,
                    WorkingDirectory = dir
                };
                info.EnvironmentVariables[DataRoot] = dir;
                info.EnvironmentVariables["DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"] = "1";
                child = Process.Start(info);
                var error = child.StandardError.ReadToEndAsync();
                if (!child.WaitForExit(15000))
                {
                    report.Add("worker timed out");
                    return false;
                }
                if (!error.Wait(5000)) return false;
                string events = Path.Combine(dir, "events.txt");
                string seen = File.Exists(events) ? File.ReadAllText(events) : "";
                string diagnostic = Path.Combine(dir, "diagnostics.log");
                if (File.Exists(diagnostic))
                    loggedStepFailure = Array.Exists(File.ReadAllLines(diagnostic), IsStepFailureRecord);
                string stderr = error.Result;
                report.Add("worker exit=" + child.ExitCode + " events=" + seen.TrimEnd() + " stderr=" + stderr.TrimEnd());
                return child.ExitCode == 70 && seen == "after-log\n" &&
                    stderr.Contains("ended on an unhandled InvalidOperationException: " + Probe + " (exit 70)");
            }
            finally
            {
                if (child != null)
                {
                    using (child)
                    {
                        try
                        {
                            if (!child.HasExited)
                            {
                                try { child.Kill(); }
                                catch (Exception) when (child.HasExited) { } // The worker ended during Kill.
                            }
                            if (!child.WaitForExit(5000))
                                throw new TimeoutException("The fatal-exit worker did not stop within five seconds.");
                        }
                        catch (Exception ex)
                        {
                            throw new IOException("Could not confirm the fatal-exit worker stopped. Kept " + dir, ex);
                        }
                    }
                }
                File.Delete(Path.Combine(dir, "events.txt"));
                File.Delete(Path.Combine(dir, "diagnostics.log"));
                Directory.Delete(dir, false);
            }
        }

        private static bool IsStepFailureRecord(string line)
        {
            string[] parts = line.Split(new[] { ' ' }, 4, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length == 4 && parts[1] == "error" && parts[2] == "App" &&
                parts[3] == "Fatal shutdown: " + StepFailureProbe;
        }

        private static int RunWorker(Guid id)
        {
            string dir = Folder(id);
            if (!Directory.Exists(dir) || !string.Equals(Environment.GetEnvironmentVariable(DataRoot),
                dir, StringComparison.OrdinalIgnoreCase)) return 2;
            string events = Path.Combine(dir, "events.txt");
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            var worker = new Thread(delegate()
            {
                try
                {
                    DiagnosticLog.Start(1);
                    // A WinExe may have no usable stderr. A failure there must leave the file sink usable.
                    TextWriter previous = Console.Error;
                    using (var closed = new StringWriter())
                    {
                        closed.Close();
                        Console.SetError(closed);
                        try { LastChance.ReportExitFailure(new IOException(StepFailureProbe)); }
                        finally { Console.SetError(previous); }
                    }
                    LastChance.RegisterExitStep(delegate
                    {
                        string text = File.ReadAllText(DiagnosticLog.CurrentPath);
                        File.AppendAllText(events, text.Contains(Probe) ? "after-log\n" : "before-log\n");
                    });
                    try { throw new InvalidOperationException(Probe); }
                    catch (InvalidOperationException ex)
                    {
                        // Enter the subscribed handler explicitly so even a broken test never opens a crash dialog.
                        LastChance.OnUnhandled(null, new UnhandledExceptionEventArgs(ex, true));
                    }
                    finally { File.AppendAllText(events, "unwound\n"); }
                }
                catch (Exception ex) { Console.Error.WriteLine("fault fixture: " + ex); }
            });
            worker.Start();
            worker.Join();
            return 3;
        }
    }
}
