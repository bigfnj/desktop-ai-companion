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
                CheckFatalTray(check);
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

        private const string TrayNotice = "private fatal tray notice";

        // H4 (cross-family review of 2105ea92): a queued startup notice against fatal tray removal. Every case uses the
        // headless tray constructor the gallery fixture uses, so no shell icon or balloon exists, and each failing label
        // names one guard in ProcessIcon (see its trayGate comment for the ordering these cases pin).
        private static void CheckFatalTray(Action<string, bool> check)
        {
            int sends, acks, observations;
            // Controls: queued while waiting, delivered and acknowledged once when ready; nothing at all after Dispose.
            check("C25_H4_HEALTHY_CONTROL", QueueThenReady(null, out sends, out acks, out observations) && sends == 1 && acks == 1);
            check("C25_H4_DISPOSE_CONTROL", QueueThenReady(icon => icon.Dispose(), out sends, out acks, out observations) && sends == 0 && acks == 0);
            // The reviewer's order, through the real fatal exit step: waiting, fatal removal, ready, two flushes. Submit's
            // pre-send check would also stop this send, so the flush's own entry check is graded by readiness never being
            // read after the step: in production that read is a shell query, which an exiting process does not make.
            check("C25_H4_FATAL_FLUSH", QueueThenReady(delegate(ProcessIcon icon)
            {
                Program.RegisterFatalExit(icon.RemoveForFatalExit, delegate { });
                LastChance.RunExitStep();
            }, out sends, out acks, out observations) && sends == 0 && acks == 0 && observations == 0);
            check("C25_H4_FATAL_REQUEST", RequestAfterFatal());
            check("C25_H4_FATAL_ASSIGN", AssignAfterFatal());
            bool bounded, unacknowledged;
            InFlightSend(out bounded, out unacknowledged);
            check("C25_H4_FATAL_BOUNDED", bounded);
            check("C25_H4_INFLIGHT_NO_ACK", unacknowledged);
            check("C25_H4_MARK_BEFORE_GATE", MarkBeforeGate());
            check("C25_H4_REENTRANT_GATE", ReentrantGate());
            // Codex re-review of b5f5d88b: the whole fatal step completes while a flush or a fresh request is inside its
            // readiness observation, holding the gate; readiness then answers Ready. Nothing may be sent or acknowledged.
            check("C25_H4_READINESS_FLUSH", FatalDuringReadiness(true));
            check("C25_H4_READINESS_REQUEST", FatalDuringReadiness(false));
        }

        // Queue a startup notice while the tray waits for its icon, run the step, then report Ready and flush twice.
        // True when the notice started queued and unsent. observations counts the readiness reads after the step.
        private static bool QueueThenReady(Action<ProcessIcon> step, out int sends, out int acks, out int observations)
        {
            var state = ProcessIcon.BalloonAvailability.WaitingForIcon;
            int sent = 0, acknowledged = 0, observed = 0, observedBeforeFlush;
            bool queued;
            using (var icon = new ProcessIcon(() => { observed++; return state; }, (title, text, click) => { sent++; return true; }))
            {
                icon.ShowStartupBalloon(TrayNotice, () => acknowledged++);
                queued = sent == 0 && acknowledged == 0;
                if (step != null) step(icon);
                observedBeforeFlush = observed;
                state = ProcessIcon.BalloonAvailability.Ready;
                icon.FlushPendingBalloon();
                icon.FlushPendingBalloon();
            }
            sends = sent;
            acks = acknowledged;
            observations = observed - observedBeforeFlush;
            return queued;
        }

        // After fatal removal a request is neither sent on a ready tray nor queued on a waiting one for a later flush, and
        // neither the requests nor the flush read readiness: Submit's pre-send check would stop the sends on its own, so
        // the request's entry check is graded by the shell never being consulted.
        private static bool RequestAfterFatal()
        {
            var state = ProcessIcon.BalloonAvailability.Ready;
            int sent = 0, acknowledged = 0, observed = 0;
            using (var icon = new ProcessIcon(() => { observed++; return state; }, (title, text, click) => { sent++; return true; }))
            {
                icon.RemoveForFatalExit();
                icon.ShowStartupBalloon(TrayNotice, () => acknowledged++);
                icon.ShowBalloon("private", TrayNotice, null);
                state = ProcessIcon.BalloonAvailability.WaitingForIcon;
                icon.ShowStartupBalloon(TrayNotice, () => acknowledged++);
                state = ProcessIcon.BalloonAvailability.Ready;
                icon.FlushPendingBalloon();
            }
            return sent == 0 && acknowledged == 0 && observed == 0;
        }

        // The readiness barrier. The injected readiness observer, called with the gate held, runs the real fatal step on a
        // worker and waits for it to return before it answers Ready. The worker cannot take the held gate, so its bounded
        // wait runs out and it deletes and returns first; only then does readiness answer. pendingFlush picks the path: a
        // notice queued while waiting and then flushed, or a fresh startup request on a ready tray.
        private static bool FatalDuringReadiness(bool pendingFlush)
        {
            var state = ProcessIcon.BalloonAvailability.WaitingForIcon;
            int sent = 0, acknowledged = 0;
            bool armed = false, workerReturned = false, taken = true;
            ProcessIcon tray = null;
            Func<ProcessIcon.BalloonAvailability> observe = delegate
            {
                if (!armed) return state;
                armed = false;
                var worker = new Thread(delegate() { taken = tray.RemoveForFatalExitWithin(ProcessIcon.FatalGateWaitMilliseconds); })
                    { IsBackground = true };
                worker.Start();
                workerReturned = worker.Join(5000);
                return ProcessIcon.BalloonAvailability.Ready;
            };
            using (var icon = new ProcessIcon(observe, (title, text, click) => { Interlocked.Increment(ref sent); return true; }))
            {
                tray = icon;
                if (pendingFlush)
                {
                    icon.ShowStartupBalloon(TrayNotice, () => Interlocked.Increment(ref acknowledged));
                    armed = true;
                    icon.FlushPendingBalloon();
                }
                else
                {
                    armed = true;
                    icon.ShowStartupBalloon(TrayNotice, () => Interlocked.Increment(ref acknowledged));
                }
                icon.FlushPendingBalloon();
            }
            return !armed && workerReturned && !Volatile.Read(ref taken) &&
                Volatile.Read(ref sent) == 0 && Volatile.Read(ref acknowledged) == 0;
        }

        // After fatal removal the icon assignment (the shell ADD) does not run, so it cannot flush the queued notice either.
        private static bool AssignAfterFatal()
        {
            var state = ProcessIcon.BalloonAvailability.WaitingForIcon;
            int sent = 0, acknowledged = 0, assigned = 0;
            using (var icon = new ProcessIcon(() => state, (title, text, click) => { sent++; return true; }))
            {
                icon.ShowStartupBalloon(TrayNotice, () => acknowledged++);
                icon.RemoveForFatalExit();
                icon.AssignTrayIcon(() => { assigned++; state = ProcessIcon.BalloonAvailability.Ready; });
            }
            return assigned == 0 && sent == 0 && acknowledged == 0;
        }

        // A send in progress when the fatal step starts: a stand-in UI thread holds the gate inside sendBalloon. The fatal
        // step returns within its bound without the gate, and the send that completes afterwards is not acknowledged.
        private static void InFlightSend(out bool bounded, out bool unacknowledged)
        {
            var state = ProcessIcon.BalloonAvailability.WaitingForIcon;
            int sent = 0, acknowledged = 0;
            long elapsed = -1;
            using (var entered = new ManualResetEventSlim(false))
            using (var release = new ManualResetEventSlim(false))
            using (var icon = new ProcessIcon(() => state, (title, text, click) =>
            {
                Interlocked.Increment(ref sent);
                entered.Set();
                release.Wait(10000);
                return true;
            }))
            {
                icon.ShowStartupBalloon(TrayNotice, () => Interlocked.Increment(ref acknowledged));
                state = ProcessIcon.BalloonAvailability.Ready;
                var ui = new Thread(delegate() { icon.FlushPendingBalloon(); }) { IsBackground = true };
                ui.Start();
                bool sending = entered.Wait(5000);
                var fatal = new Thread(delegate()
                {
                    Stopwatch watch = Stopwatch.StartNew();
                    icon.RemoveForFatalExit();
                    Interlocked.Exchange(ref elapsed, watch.ElapsedMilliseconds);
                }) { IsBackground = true };
                fatal.Start();
                bool fatalReturned = fatal.Join(5000);
                release.Set();
                bool uiDone = ui.Join(10000);
                bool fatalDone = fatal.Join(10000);
                long took = Interlocked.Read(ref elapsed);
                bounded = sending && fatalReturned && took >= 0 && took < 2000;
                unacknowledged = sending && uiDone && fatalDone &&
                    Volatile.Read(ref sent) == 1 && Volatile.Read(ref acknowledged) == 0;
            }
        }

        // The mark is set before the fatal step waits for the gate. An in-flight send that waits to see it can return and
        // release the gate while the fatal step, given a long bound here, is still waiting; the step then takes the gate.
        private static bool MarkBeforeGate()
        {
            var state = ProcessIcon.BalloonAvailability.WaitingForIcon;
            bool sawMark = false, taken = false;
            ProcessIcon tray = null;
            using (var entered = new ManualResetEventSlim(false))
            using (var icon = new ProcessIcon(() => state, (title, text, click) =>
            {
                entered.Set();
                Stopwatch watch = Stopwatch.StartNew();
                while (!tray.FatalRemovalStarted && watch.ElapsedMilliseconds < 5000) Thread.Sleep(1);
                sawMark = tray.FatalRemovalStarted;
                return true;
            }))
            {
                tray = icon;
                icon.ShowStartupBalloon(TrayNotice, () => { });
                state = ProcessIcon.BalloonAvailability.Ready;
                var ui = new Thread(delegate() { icon.FlushPendingBalloon(); }) { IsBackground = true };
                ui.Start();
                bool sending = entered.Wait(5000);
                var fatal = new Thread(delegate() { taken = icon.RemoveForFatalExitWithin(10000); }) { IsBackground = true };
                fatal.Start();
                bool uiDone = ui.Join(8000);
                bool fatalDone = fatal.Join(12000);
                return sending && uiDone && fatalDone && Volatile.Read(ref sawMark) && Volatile.Read(ref taken);
            }
        }

        // A fatal exception raised on the UI thread inside the gate reaches the fatal step on that same thread. Monitor
        // is reentrant, so the step takes the gate at once instead of waiting out its bound.
        private static bool ReentrantGate()
        {
            var state = ProcessIcon.BalloonAvailability.Ready;
            bool taken = false, sent = false;
            long elapsed = -1;
            ProcessIcon tray = null;
            using (var icon = new ProcessIcon(() => state, (title, text, click) =>
            {
                Stopwatch watch = Stopwatch.StartNew();
                taken = tray.RemoveForFatalExitWithin(ProcessIcon.FatalGateWaitMilliseconds);
                elapsed = watch.ElapsedMilliseconds;
                sent = true;
                return true;
            }))
            {
                tray = icon;
                icon.ShowStartupBalloon(TrayNotice, () => { });
            }
            return sent && taken && elapsed >= 0 && elapsed < ProcessIcon.FatalGateWaitMilliseconds;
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
