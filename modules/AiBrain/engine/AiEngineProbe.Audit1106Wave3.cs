using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.Ai;
using DesktopAICompanion.ModuleKit.Testing;   // RecordingHost, TempModuleStorage

namespace DesktopAICompanion.AiBrainModule
{
    /// <summary>
    /// Burn-down lane w3-aibrain-1 (aibrain 1.7.1, wave 3): the OCR scratch images a timed-out Tesseract run left are swept
    /// at every start, whatever the engine (N-audit-1106-126); the cloud-with-local-fallback composite sends a remark
    /// straight to the local model while the cloud's last probe got no answer (-128); the auto-start tells `ollama serve`
    /// to listen on the configured endpoint (-129). No server, no model, no screen: the sweep runs on a folder of the
    /// check's own, the composite over recording doubles, the auto-start as the start info it would launch.
    /// </summary>
    public static partial class AiEngineProbe
    {
        private static bool CheckAudit1106Wave3Lane(StringBuilder sb)
        {
            bool ok = true;
            ok &= GuardedCheck(sb, "CheckAudit1106OcrScratch", CheckAudit1106OcrScratch);
            ok &= GuardedCheck(sb, "CheckAudit1106PrimaryDown", CheckAudit1106PrimaryDown);
            ok &= GuardedCheck(sb, "CheckAudit1106ServeHost", CheckAudit1106ServeHost);
            // Marathon-1201 lane fa (codexA F-A3): the composite's record of its cloud leg's probe, under overlap.
            ok &= GuardedCheck(sb, "CheckPrimaryProbeOverlap", CheckPrimaryProbeOverlap);
            ok &= GuardedCheck(sb, "CheckPrimaryProbeEntryNumbering", CheckPrimaryProbeEntryNumbering);
            ok &= GuardedCheck(sb, "CheckPrimaryProbeEntryOrder", CheckPrimaryProbeEntryOrder);
            return ok;
        }

        /// <summary>codexA F-A3, the entry-order leaf on its own (Codex A's separated schedule, fa-review\fa3-entry-later-completion.cs):
        /// call A starts its cloud probe and is held inside its LOCAL leg; call B starts with its cloud probe still pending;
        /// A's cloud answers, A is let go, and A's answer is seen first; then B's cloud answers. B started later, so B's answer
        /// must stand. This schedule tells the two defects apart: with no generation test at all, B's answer lands last and
        /// stands anyway, so it passes and only the completion-order check above fails; numbered when the answer is RECORDED,
        /// A takes the higher number and B's later answer is dropped, so only this check fails. All eight combinations of the
        /// two entry points and the two directions, as one check.</summary>
        private static bool CheckPrimaryProbeEntryNumbering(StringBuilder sb)
        {
            var wrong = new List<string>();
            foreach (bool earlierEnsure in new[] { false, true })
                foreach (bool laterEnsure in new[] { false, true })
                    foreach (bool earlierUp in new[] { false, true })
                    {
                        string problem = PrimaryProbeEntryNumbering(earlierEnsure, laterEnsure, earlierUp);
                        if (problem != null) wrong.Add(problem);
                    }
            return Check(sb, "aibrain 1201-fa: a cloud probe is numbered when its call starts: an older call held in its local leg, answering first, does not outrank a newer call that answers after it"
                             + (wrong.Count == 0 ? "" : " -- " + string.Join("; ", wrong)),
                wrong.Count == 0);
        }

        /// <summary>One separated entry order: null when the later call's answer stood, else what happened.</summary>
        private static string PrimaryProbeEntryNumbering(bool earlierEnsure, bool laterEnsure, bool earlierUp)
        {
            bool laterUp = !earlierUp;
            string order = (earlierEnsure ? "EnsureServer" : "IsAvailable") + " then " + (laterEnsure ? "EnsureServer" : "IsAvailable") +
                           ", older " + (earlierUp ? "up" : "down");
            var messages = new List<ChatMessage> { ChatMessage.User("hi", null) };
            var olderCloud = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newerCloud = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var atLocal = new ManualResetEventSlim())
            using (var releaseLocal = new ManualResetEventSlim())
            {
                int cloudProbes = 0, localProbes = 0;
                var cloud = new EntryOrderLeg(delegate
                {
                    return Interlocked.Increment(ref cloudProbes) == 1 ? olderCloud.Task : newerCloud.Task;
                });
                var local = new EntryOrderLeg(delegate
                {
                    if (Interlocked.Increment(ref localProbes) == 1)
                    {
                        atLocal.Set();
                        if (!releaseLocal.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("the older call was never released");
                    }
                    return Task.FromResult(true);
                });
                using (var composite = new FallbackBackend(cloud, local, "cloud-vision", "local-text", "local-vision"))
                {
                    Func<bool, Task<bool>> probe = delegate(bool ensure)
                    {
                        return ensure ? composite.EnsureServerAsync(CancellationToken.None) : composite.IsAvailableAsync(CancellationToken.None);
                    };
                    Task<bool> older = Task.Run(delegate { return probe(earlierEnsure); });
                    if (!atLocal.Wait(TimeSpan.FromSeconds(8))) { releaseLocal.Set(); return order + ": the older call never reached its local leg"; }
                    Task<bool> newer;
                    Task newerRecorded;
                    try
                    {
                        newer = probe(laterEnsure);
                        newerRecorded = composite.PrimaryProbeRecordedForDiagnostics;
                        olderCloud.SetResult(earlierUp);
                    }
                    finally { releaseLocal.Set(); }
                    if (!older.Wait(TimeSpan.FromSeconds(5)) || !composite.PrimaryProbeRecordedForDiagnostics.Wait(TimeSpan.FromSeconds(5)))
                        return order + ": the older call's answer did not settle within 5 s";
                    bool olderSeen = (composite.ListModelsAsync(CancellationToken.None).GetAwaiter().GetResult() != null) == earlierUp;
                    if (!olderSeen) return order + ": WITNESS the older call's answer was not visible before the newer one landed";
                    newerCloud.SetResult(laterUp);
                    if (!newer.Wait(TimeSpan.FromSeconds(5)) || !newerRecorded.Wait(TimeSpan.FromSeconds(5)))
                        return order + ": the newer call's answer did not settle within 5 s";
                    bool listed = composite.ListModelsAsync(CancellationToken.None).GetAwaiter().GetResult() != null;
                    composite.ChatAsync("cloud-text", messages, true, CancellationToken.None).GetAwaiter().GetResult();
                    bool toCloud = cloud.ChatCalls == 1 && local.ChatCalls == 0;
                    return listed == laterUp && toCloud == laterUp ? null
                        : order + ": listing " + (listed ? "present" : "null") + ", remark to " + (toCloud ? "the cloud" : "the local model");
                }
            }
        }

        /// <summary>codexA F-A3, the reviewer's first entry-order cases (fa-review\fallback-entry.cs), kept as extra coverage:
        /// call A starts its cloud probe and is held inside its LOCAL leg; call B starts, records its answer and lists; A's
        /// cloud answer lands, A is let go and records. B started later, so B's answer must stand. Both defects break this
        /// schedule (A's answer lands last, and numbered at record time A also takes the higher number), so it fails beside
        /// whichever leaf above is the defect's own. All eight combinations, as one check.</summary>
        private static bool CheckPrimaryProbeEntryOrder(StringBuilder sb)
        {
            var wrong = new List<string>();
            foreach (bool earlierEnsure in new[] { false, true })
                foreach (bool laterEnsure in new[] { false, true })
                    foreach (bool earlierUp in new[] { false, true })
                    {
                        string problem = PrimaryProbeEntryOrder(earlierEnsure, laterEnsure, earlierUp);
                        if (problem != null) wrong.Add(problem);
                    }
            return Check(sb, "aibrain 1201-fa: an older call held in its local leg, whose answer lands after a newer call has recorded, cannot overwrite that answer"
                             + (wrong.Count == 0 ? "" : " -- " + string.Join("; ", wrong)),
                wrong.Count == 0);
        }

        /// <summary>One entry order: null when the later call's answer stood, else what happened.</summary>
        private static string PrimaryProbeEntryOrder(bool earlierEnsure, bool laterEnsure, bool earlierUp)
        {
            bool laterUp = !earlierUp;
            string order = (earlierEnsure ? "EnsureServer" : "IsAvailable") + " then " + (laterEnsure ? "EnsureServer" : "IsAvailable") +
                           ", older " + (earlierUp ? "up" : "down");
            var messages = new List<ChatMessage> { ChatMessage.User("hi", null) };
            var olderCloud = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var atLocal = new ManualResetEventSlim())
            using (var releaseLocal = new ManualResetEventSlim())
            {
                int cloudProbes = 0, localProbes = 0;
                var cloud = new EntryOrderLeg(delegate
                {
                    return Interlocked.Increment(ref cloudProbes) == 1 ? olderCloud.Task : Task.FromResult(laterUp);
                });
                var local = new EntryOrderLeg(delegate
                {
                    if (Interlocked.Increment(ref localProbes) == 1)
                    {
                        atLocal.Set();
                        if (!releaseLocal.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("the older call was never released");
                    }
                    return Task.FromResult(true);
                });
                using (var composite = new FallbackBackend(cloud, local, "cloud-vision", "local-text", "local-vision"))
                {
                    Func<bool, Task<bool>> probe = delegate(bool ensure)
                    {
                        return ensure ? composite.EnsureServerAsync(CancellationToken.None) : composite.IsAvailableAsync(CancellationToken.None);
                    };
                    Task<bool> older = Task.Run(delegate { return probe(earlierEnsure); });
                    if (!atLocal.Wait(TimeSpan.FromSeconds(8))) { releaseLocal.Set(); return order + ": the older call never reached its local leg"; }
                    bool newerStood;
                    try
                    {
                        probe(laterEnsure).GetAwaiter().GetResult();
                        composite.PrimaryProbeRecordedForDiagnostics.Wait(TimeSpan.FromSeconds(5));
                        newerStood = (composite.ListModelsAsync(CancellationToken.None).GetAwaiter().GetResult() != null) == laterUp;
                        olderCloud.SetResult(earlierUp);
                    }
                    finally { releaseLocal.Set(); }
                    if (!newerStood) return order + ": WITNESS the newer call's answer was not recorded before the older one landed";
                    if (!older.Wait(TimeSpan.FromSeconds(5))) return order + ": the older call did not finish within 5 s";
                    if (!composite.PrimaryProbeRecordedForDiagnostics.Wait(TimeSpan.FromSeconds(5))) return order + ": the older answer was not recorded within 5 s";
                    bool listed = composite.ListModelsAsync(CancellationToken.None).GetAwaiter().GetResult() != null;
                    composite.ChatAsync("cloud-text", messages, true, CancellationToken.None).GetAwaiter().GetResult();
                    bool toCloud = cloud.ChatCalls == 1 && local.ChatCalls == 0;
                    return listed == laterUp && toCloud == laterUp ? null
                        : order + ": listing " + (listed ? "present" : "null") + ", remark to " + (toCloud ? "the cloud" : "the local model");
                }
            }
        }

        /// <summary>A leg whose probes (IsAvailableAsync and EnsureServerAsync alike) answer through a delegate the check
        /// supplies, so it can hold one call inside the leg or leave a probe pending. It lists one model and counts chats.</summary>
        private sealed class EntryOrderLeg : ICompanionBrainBackend, IModelLister
        {
            private readonly Func<Task<bool>> _probe;
            private int _chatCalls;
            internal EntryOrderLeg(Func<Task<bool>> probe) { _probe = probe; }
            internal int ChatCalls { get { return Volatile.Read(ref _chatCalls); } }
            public Task<string> ChatAsync(string model, IList<ChatMessage> messages, bool jsonFormat, CancellationToken ct)
            {
                Interlocked.Increment(ref _chatCalls);
                return Task.FromResult("{\"text\":\"answered\",\"emotion\":\"happy\"}");
            }
            public Task<bool> IsAvailableAsync(CancellationToken ct) { return _probe(); }
            public Task<bool> EnsureServerAsync(CancellationToken ct) { return _probe(); }
            public Task WarmUpAsync(string model, CancellationToken ct) { return Task.CompletedTask; }
            public Task UnloadAsync(string model, CancellationToken ct) { return Task.CompletedTask; }
            public Task<IReadOnlyList<ModelListing>> ListModelsAsync(CancellationToken ct)
            {
                return Task.FromResult<IReadOnlyList<ModelListing>>(new List<ModelListing> { new ModelListing("cloud-text", true) });
            }
            public void Dispose() { }
        }

        /// <summary>codexA F-A3: two probes overlap and the OLDER one's cloud answer lands last. The newer probe's answer must
        /// stand, for the next remark's routing and for the listing, in both directions (a late "down" over a newer "up",
        /// and a late "up" over a newer "down") and from both entry points that record it (IsAvailableAsync and
        /// EnsureServerAsync). One check for the four orders, so a mutant fails exactly it. The cloud leg is a double whose
        /// probes the check completes by hand; nothing reaches a network or a model.</summary>
        private static bool CheckPrimaryProbeOverlap(StringBuilder sb)
        {
            var wrong = new List<string>();
            foreach (bool olderViaEnsure in new[] { false, true })
                foreach (bool newerUp in new[] { true, false })
                {
                    string problem = PrimaryProbeOverlap(olderViaEnsure, newerUp);
                    if (problem != null) wrong.Add(problem);
                }
            return Check(sb, "aibrain 1201-fa: the newest-started cloud probe's answer stands when an older one lands after it, for routing and listing"
                             + (wrong.Count == 0 ? "" : " -- " + string.Join("; ", wrong)),
                wrong.Count == 0);
        }

        /// <summary>One overlap order: null when the newer probe's answer stood, else what happened.</summary>
        private static string PrimaryProbeOverlap(bool olderViaEnsure, bool newerUp)
        {
            var messages = new List<ChatMessage> { ChatMessage.User("hi", null) };
            var cloud = new HandCompletedPrimary();
            var local = new RecordingBackend("{\"text\":\"from local\",\"emotion\":\"happy\"}", true);
            string order = (olderViaEnsure ? "EnsureServer" : "IsAvailable") + " older, newer " + (newerUp ? "up" : "down");
            using (var composite = new FallbackBackend(cloud, local, "cloud-vision", "local-text", "local-vision"))
            {
                Task<bool> older = olderViaEnsure
                    ? composite.EnsureServerAsync(CancellationToken.None)
                    : composite.IsAvailableAsync(CancellationToken.None);
                Task olderRecorded = composite.PrimaryProbeRecordedForDiagnostics;
                Task<bool> newer = composite.IsAvailableAsync(CancellationToken.None);
                Task newerRecorded = composite.PrimaryProbeRecordedForDiagnostics;
                TaskCompletionSource<bool> olderProbe, newerProbe;
                lock (cloud.Probes)
                {
                    if (cloud.Probes.Count != 2) return order + ": " + cloud.Probes.Count + " cloud probe(s) started, not 2";
                    olderProbe = cloud.Probes[0];
                    newerProbe = cloud.Probes[1];
                }
                newerProbe.SetResult(newerUp);
                bool newerLanded = newerRecorded.Wait(TimeSpan.FromSeconds(5));
                olderProbe.SetResult(!newerUp);
                bool settled = newerLanded && Task.WaitAll(new Task[] { older, newer, olderRecorded }, TimeSpan.FromSeconds(5));
                if (!settled) return order + ": the probes did not settle within 5 s";
                IReadOnlyList<ModelListing> listed = composite.ListModelsAsync(CancellationToken.None).GetAwaiter().GetResult();
                composite.ChatAsync("cloud-text", messages, true, CancellationToken.None).GetAwaiter().GetResult();
                bool toCloud = cloud.ChatCalls == 1 && local.ChatCalls == 0;
                bool right = newerUp ? listed != null && toCloud : listed == null && !toCloud;
                return right ? null : order + ": listing " + (listed == null ? "null" : listed.Count + " model(s)") +
                                      ", remark to " + (toCloud ? "the cloud" : "the local model");
            }
        }

        /// <summary>A cloud leg whose probes (IsAvailableAsync and EnsureServerAsync alike) stay pending until the check
        /// completes them, in whatever order it chooses. It lists one model and answers a chat, and counts the chats.</summary>
        private sealed class HandCompletedPrimary : ICompanionBrainBackend, IModelLister
        {
            internal readonly List<TaskCompletionSource<bool>> Probes = new List<TaskCompletionSource<bool>>();
            private int _chatCalls;
            internal int ChatCalls { get { return Volatile.Read(ref _chatCalls); } }
            public Task<string> ChatAsync(string model, IList<ChatMessage> messages, bool jsonFormat, CancellationToken ct)
            {
                Interlocked.Increment(ref _chatCalls);
                return Task.FromResult("{\"text\":\"from the cloud\",\"emotion\":\"happy\"}");
            }
            public Task<bool> IsAvailableAsync(CancellationToken ct) { return Next(); }
            public Task<bool> EnsureServerAsync(CancellationToken ct) { return Next(); }
            private Task<bool> Next()
            {
                var probe = new TaskCompletionSource<bool>();
                lock (Probes) Probes.Add(probe);
                return probe.Task;
            }
            public Task WarmUpAsync(string model, CancellationToken ct) { return Task.CompletedTask; }
            public Task UnloadAsync(string model, CancellationToken ct) { return Task.CompletedTask; }
            public Task<IReadOnlyList<ModelListing>> ListModelsAsync(CancellationToken ct)
            {
                return Task.FromResult<IReadOnlyList<ModelListing>>(new List<ModelListing> { new ModelListing("cloud-text", true) });
            }
            public void Dispose() { }
        }

        /// <summary>N-audit-1106-126: Init sweeps an OCR scratch image older than an hour with the brain off and no OCR run
        /// at all; the sweep keeps a younger one (another instance's, in flight) and a file it did not write (the WITNESS).
        /// Each check stands alone, so a mutant fails exactly one of them.</summary>
        private static bool CheckAudit1106OcrScratch(StringBuilder sb)
        {
            bool ok = true;
            Action<string> previousSink = AiBrain.LogSink;
            string previousRoot = AiPaths.CurrentRootForDiagnostics;
            string folder = Path.Combine(Path.GetTempPath(), "aibrain-selftest-ocr-scratch-" + Guid.NewGuid().ToString("N"));
            AiBrainModule module = null;
            TempModuleStorage storage = null;
            try
            {
                Directory.CreateDirectory(folder);
                string stale = Path.Combine(folder, "pet_ocr_" + Guid.NewGuid().ToString("N") + ".png");
                string fresh = Path.Combine(folder, "pet_ocr_" + Guid.NewGuid().ToString("N") + ".png");
                string unrelated = Path.Combine(folder, "selftest_" + Guid.NewGuid().ToString("N") + ".png");
                foreach (string file in new[] { stale, fresh, unrelated })
                    File.WriteAllBytes(file, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
                DateTime hoursAgo = DateTime.UtcNow - TimeSpan.FromHours(3);
                File.SetLastWriteTimeUtc(stale, hoursAgo);
                File.SetLastWriteTimeUtc(unrelated, hoursAgo);

                // The brain OFF, so no engine runs and no OCR either: the sweep must depend on neither. The port pin of the
                // shared seed all the same (RA-072), so nothing here could reach a real server.
                storage = new TempModuleStorage("aibrain-audit1106-ocr-scratch");
                File.WriteAllText(
                    Path.Combine(storage.DataDirectory, "ai-settings.json"),
                    "{ \"SchemaVersion\": " + AiSettings.CurrentSchemaVersion + ", \"AiBrainEnabled\": false, " +
                    "\"AutoStartServer\": false, \"LocalBackendKind\": \"openai-compat\", \"Endpoint\": \"http://127.0.0.1:9\" }",
                    new UTF8Encoding(false));
                var host = new RecordingHost();
                host.UseStorage("aibrain", storage);
                module = new AiBrainModule();
                host.Declared = module.Info.Permissions;
                module.OcrScratchDirectoryForDiagnostics = folder;
                module.Init(host);

                Task<int> sweep = module.OcrScratchSweepForDiagnostics;
                bool finished = sweep != null && sweep.Wait(TimeSpan.FromSeconds(10));
                ok &= Check(sb, "aibrain audit-1106 w3: Init sweeps an OCR scratch image older than an hour, with the brain off and no OCR run (N-audit-1106-126): " +
                                (finished ? sweep.Result + " removed" : "no sweep finished"),
                    finished && !File.Exists(stale));
                ok &= Check(sb, "WITNESS aibrain audit-1106 w3: the sweep keeps an image younger than an hour and a file it did not write",
                    File.Exists(fresh) && File.Exists(unrelated));
            }
            finally
            {
                try { if (module != null) module.Shutdown(); } catch { }
                AiBrain.LogSink = previousSink;
                AiPaths.SwapRoot(previousRoot);
                if (storage != null) storage.Dispose();
                try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch { }
            }
            return ok;
        }

        /// <summary>N-audit-1106-128: while the cloud's last probe got no answer, a remark goes straight to the local model and
        /// the log says the cloud was passed over; with a stand-down holding the local leg back the cloud is still tried, and
        /// the first probe the cloud answers puts the remarks back on it (the WITNESSES, each judged on its own step's counts,
        /// so a mutant fails exactly one check).</summary>
        private static bool CheckAudit1106PrimaryDown(StringBuilder sb)
        {
            bool ok = true;
            var messages = new List<ChatMessage> { ChatMessage.User("hi", null) };
            Action<string> previousSink = AiBrain.LogSink;
            var lines = new List<string>();
            try
            {
                AiBrain.LogSink = delegate(string line) { lock (lines) lines.Add(line); };
                var cloud = new RecordingBackend("{\"text\":\"from the cloud\",\"emotion\":\"happy\"}", false);
                var local = new RecordingBackend("{\"text\":\"from local\",\"emotion\":\"happy\"}", true);
                bool held = false;
                using (var composite = new FallbackBackend(cloud, local, "cloud-vision", "local-text", "local-vision")
                {
                    LocalFallbackHold = delegate { return held ? "a test hold" : null; },
                })
                {
                    bool up = composite.IsAvailableAsync(CancellationToken.None).GetAwaiter().GetResult();
                    bool recorded = composite.PrimaryProbeRecordedForDiagnostics.Wait(TimeSpan.FromSeconds(5));
                    string reply = composite.ChatAsync("cloud-text", messages, true, CancellationToken.None).GetAwaiter().GetResult();
                    bool logged;
                    lock (lines) logged = lines.Exists(delegate(string l) { return l.IndexOf("fallback: the cloud did not answer its last probe", StringComparison.Ordinal) >= 0; });
                    ok &= Check(sb, "aibrain audit-1106 w3: while the cloud's last probe got no answer a remark goes straight to the local model, and the log says so (N-audit-1106-128): cloud asked " +
                                    cloud.ChatCalls + ", local " + local.ChatCalls,
                        up && recorded && cloud.ChatCalls == 0 && local.ChatCalls == 1 && local.LastModel == "local-text" &&
                        reply != null && reply.Contains("from local") && composite.LastServedModel() == "local-text" && logged);

                    int cloudBefore = cloud.ChatCalls, localBefore = local.ChatCalls;
                    held = true;
                    string heldReply = composite.ChatAsync("cloud-text", messages, true, CancellationToken.None).GetAwaiter().GetResult();
                    held = false;
                    ok &= Check(sb, "WITNESS aibrain audit-1106 w3: with a stand-down holding the local leg back the cloud is still tried",
                        cloud.ChatCalls == cloudBefore + 1 && local.ChatCalls == localBefore && heldReply != null && heldReply.Contains("from the cloud"));

                    cloudBefore = cloud.ChatCalls;
                    localBefore = local.ChatCalls;
                    cloud.Available = true;
                    composite.IsAvailableAsync(CancellationToken.None).GetAwaiter().GetResult();
                    bool recordedAgain = composite.PrimaryProbeRecordedForDiagnostics.Wait(TimeSpan.FromSeconds(5));
                    string back = composite.ChatAsync("cloud-text", messages, true, CancellationToken.None).GetAwaiter().GetResult();
                    ok &= Check(sb, "WITNESS aibrain audit-1106 w3: the first probe the cloud answers puts the remarks back on it",
                        recordedAgain && cloud.ChatCalls == cloudBefore + 1 && local.ChatCalls == localBefore &&
                        back != null && back.Contains("from the cloud") && composite.LastServedModel() == "cloud-text");
                }
            }
            finally { AiBrain.LogSink = previousSink; }
            return ok;
        }

        /// <summary>N-audit-1106-129: the auto-start's `ollama serve` carries OLLAMA_HOST set to the configured endpoint's host
        /// and port, and replaces an inherited value that listens elsewhere; an inherited value that already listens on every
        /// interface on that port is kept, so a user who exposed Ollama on purpose keeps it exposed (the WITNESS). Nothing is
        /// launched: the check reads the start info the auto-start would launch.</summary>
        private static bool CheckAudit1106ServeHost(StringBuilder sb)
        {
            bool ok = true;
            ProcessStartInfo psi = OllamaClient.BuildServeStartInfo(@"C:\selftest-ollama\ollama.exe", "http://127.0.0.1:11500", null);
            string told;
            if (!psi.Environment.TryGetValue("OLLAMA_HOST", out told)) told = null;
            ok &= Check(sb, "aibrain audit-1106 w3: auto-start tells ollama serve to listen on the endpoint's own host and port (N-audit-1106-129): OLLAMA_HOST=" +
                            (told ?? "(unset)"),
                told == "127.0.0.1:11500" && psi.Arguments == "serve");

            string defaultOverOther = OllamaClient.ServeHostFor("http://localhost:11434", "127.0.0.1:12000");
            string ipv6 = OllamaClient.ServeHostFor("http://[::1]:11500", null);
            string wildcardOtherPort = OllamaClient.ServeHostFor("http://127.0.0.1:11500", "0.0.0.0");
            string schemeNoPort = OllamaClient.ServeHostFor("http://127.0.0.1:11434", "http://0.0.0.0");
            ok &= Check(sb, "aibrain audit-1106 w3: an inherited OLLAMA_HOST that listens anywhere else is replaced by the endpoint's: " +
                            defaultOverOther + " | " + ipv6 + " | " + wildcardOtherPort + " | " + schemeNoPort,
                defaultOverOther == "localhost:11434" && ipv6 == "[::1]:11500" && wildcardOtherPort == "127.0.0.1:11500" &&
                schemeNoPort == "127.0.0.1:11434");

            ok &= Check(sb, "WITNESS aibrain audit-1106 w3: an inherited OLLAMA_HOST that already listens everywhere on the endpoint's port is kept",
                OllamaClient.ServeHostFor("http://localhost:11434", "0.0.0.0") == null &&
                OllamaClient.ServeHostFor("http://127.0.0.1:11500", "0.0.0.0:11500") == null &&
                OllamaClient.ServeHostFor("http://127.0.0.1:11500", ":11500") == null &&
                OllamaClient.ServeHostFor("http://127.0.0.1:11500", "[::]:11500") == null &&
                OllamaClient.ServeHostFor("http://127.0.0.1:11500", "http://0.0.0.0:11500/") == null);
            return ok;
        }
    }
}
