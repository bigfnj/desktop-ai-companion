using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.CodingAgent;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// Lane feature/remembrance-next (remembrance 2.8.0): the summary's prompt (the prompt it builds; the built-in one, more
    /// thorough; the user's file read afresh for every summary, an unusable one falling back to the built-in prompt with the
    /// Status line and the log saying so; "Save the built-in prompt to a file…"; a recording's summary, "Summarize a
    /// transcript…", the cloud call and the local merge all following it; a cloud summary cut at the provider's limit saying
    /// so) and the follow-up after the summary (off by default; on, after a recording's summary, through Codex by default
    /// with the summary and not the transcript, saved beside the summary, the summary untouched; a failed one said and the
    /// summary untouched; by hand on the card's CLI and reading; no prompt file, no call; the card's rows). Every CLI call goes
    /// to the shared runner's fake and every cloud call to the fake provider: nothing is started and no model is called. The
    /// transcript, the prompts and the answers are synthetic sentinels, and the log is checked for none of them.
    /// </summary>
    public sealed partial class RemembranceModule
    {
        private const string NextOwnPrompt = "SENTINEL-OWN-PROMPT-5c2e write long minutes\nwith a table of actions";
        private const string NextFollowUpPrompt = "SENTINEL-FOLLOWUP-PROMPT-9a41 draft the announcement";
        private const string NextTranscript = "Quill: the orchard harvest moves to Thursday.\nMarlow: I will book the barn.";
        private const string NextSummaryAnswer = "CLI SUMMARY QZX-SUM: harvest on Thursday; Marlow books the barn.";
        private const string NextFollowUpAnswer = "FOLLOW-UP ANSWER QZX-FUP: the announcement draft.";

        /// <summary>The user message a Claude Code call was sent on stdin (stream-json), or "".</summary>
        private static string ClaudeStdinText(FakeCliCall call)
        {
            try
            {
                var message = System.Text.Json.Nodes.JsonNode.Parse(call.Input.Trim()) as System.Text.Json.Nodes.JsonObject;
                var content = message["message"]["content"] as System.Text.Json.Nodes.JsonArray;
                return (string)content[content.Count - 1]["text"];
            }
            catch (Exception) { return ""; }
        }

        /// <summary>What a model call was sent: Claude Code's stdin message, Codex's stdin as it is.</summary>
        private static string PromptOf(FakeCliCall call)
        {
            return call == null ? "" : call.IsCodex ? call.Input : ClaudeStdinText(call);
        }

        private static void SelfCheckRemembranceNext(Action<string, bool> check)
        {
            SelfCheckNextPrompts(check);
            SelfCheckNextPromptFile(check);
            SelfCheckNextCloudCut(check);
            SelfCheckNextInModule(check);
        }

        // ---- the prompt, pure ----
        private static void SelfCheckNextPrompts(Action<string, bool> check)
        {
            string own = OllamaSummarizer.BuildSingleShotPrompt("Standup", NextTranscript, NextOwnPrompt);
            check("remembrance 2.8.0 prompt: your own prompt opens the summary's prompt in place of the built-in asks, the meeting, the warning and the transcript after it",
                own.StartsWith("SENTINEL-OWN-PROMPT-5c2e write long minutes" + Environment.NewLine + "with a table of actions" + Environment.NewLine, StringComparison.Ordinal) &&
                own.Contains("Meeting: Standup") && own.Contains("do not quote them as fact") && own.Contains("Add nothing that is not in the transcript.") &&
                own.EndsWith("TRANSCRIPT:" + Environment.NewLine + NextTranscript + Environment.NewLine, StringComparison.Ordinal) &&
                !own.Contains(OllamaSummarizer.BuiltInOpening) && !own.Contains("Topics: a part"));
            string blank = OllamaSummarizer.BuildSingleShotPrompt("Standup", NextTranscript, "  \r\n \t ");
            check("WITNESS remembrance 2.8.0 prompt: a blank or whitespace prompt is the built-in one, which opens with the built-in line",
                blank == OllamaSummarizer.BuildSingleShotPrompt("Standup", NextTranscript) &&
                blank.StartsWith(OllamaSummarizer.BuiltInOpening + Environment.NewLine, StringComparison.Ordinal));
            check("remembrance 2.8.0 prompt: the built-in asks are the thorough ones: an overview, a part per topic, a table of action items, open questions, and an ending never cut mid-sentence",
                blank.Contains("Overview: what the meeting was for") && blank.Contains("Topics: a part for each topic") &&
                blank.Contains("Action items: a table with the columns Owner, Action, Details, Due and Follow up with") &&
                blank.Contains("Open questions:") && blank.Contains("never stop in the middle of a sentence") && !blank.Contains("3-6 bullets"));
            check("remembrance 2.8.0 prompt: the CLI's system prompt no longer asks for plain text, which argued against a table",
                !SummaryRoute.SystemPrompt.Contains("plain text") && SummaryRoute.SystemPrompt.StartsWith("You write summaries of meeting transcripts", StringComparison.Ordinal));

            // The local map-reduce: the merge follows the user's prompt, and so does a transcript that fits one part.
            string longTranscript = string.Join("\n", System.Linq.Enumerable.Repeat("a line of orchard talk", 800));
            var prompts = new List<string>();
            Func<string, Task<string>> model = delegate(string prompt) { lock (prompts) prompts.Add(prompt); return Task.FromResult("note"); };
            OllamaSummarizer.SummaryResult merged = OllamaSummarizer.SummarizeWithAsync(model, "Standup", longTranscript, NextOwnPrompt, null,
                CancellationToken.None).GetAwaiter().GetResult();
            string merge = prompts.Find(p => p.StartsWith("Below are notes", StringComparison.Ordinal)) ?? "";
            prompts.Clear();
            OllamaSummarizer.SummarizeWithAsync(model, "Standup", "a short meeting", NextOwnPrompt, null, CancellationToken.None).GetAwaiter().GetResult();
            string single = prompts.Count == 1 ? prompts[0] : "";
            check("remembrance 2.8.0 prompt: a local summary follows your own prompt, in its merge and for a transcript that fits one part",
                merged.Ok && merge.Contains("SENTINEL-OWN-PROMPT-5c2e") && merge.Contains("NOTES:") && !merge.Contains("Topics: a part") &&
                single.StartsWith("SENTINEL-OWN-PROMPT-5c2e", StringComparison.Ordinal));
        }

        // ---- the prompt file, as one summary reads it ----
        private static void SelfCheckNextPromptFile(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dp-remembrance-promptfile-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(scratch);
                string good = System.IO.Path.Combine(scratch, "mine.txt");
                string empty = System.IO.Path.Combine(scratch, "empty.txt");
                string huge = System.IO.Path.Combine(scratch, "huge.txt");
                System.IO.File.WriteAllText(good, "\r\n  " + NextOwnPrompt + "  \r\n");
                System.IO.File.WriteAllText(empty, " \r\n\t \r\n");
                System.IO.File.WriteAllText(huge, new string('x', SummaryPrompt.MaximumCharacters + 1));
                SummaryPrompt.Resolved used = SummaryPrompt.Resolve(true, good);
                SummaryPrompt.Resolved builtIn = SummaryPrompt.Resolve(false, good);
                check("remembrance 2.8.0 prompt file: chosen, its text is the prompt, trimmed; not chosen, the built-in prompt whatever path is saved",
                    used.Text == NextOwnPrompt && used.Problem == null && used.FileName == "mine.txt" && builtIn.Text == null && builtIn.Problem == null &&
                    SummaryPrompt.StatusNote(used) == "" && SummaryPrompt.StatusNote(builtIn) == "");
                SummaryPrompt.Resolved missing = SummaryPrompt.Resolve(true, System.IO.Path.Combine(scratch, "gone.txt"));
                SummaryPrompt.Resolved blank = SummaryPrompt.Resolve(true, empty);
                SummaryPrompt.Resolved unset = SummaryPrompt.Resolve(true, "");
                check("remembrance 2.8.0 prompt file: missing, empty or not chosen, it is the built-in prompt and the Status line says why, never an empty prompt: " +
                      missing.Problem + " | " + blank.Problem + " | " + unset.Problem,
                    missing.Text == null && missing.Problem == "the prompt file is missing" &&
                    blank.Text == null && blank.Problem == "the prompt file is empty" &&
                    unset.Text == null && unset.Problem == "no prompt file is chosen" &&
                    SummaryPrompt.StatusNote(missing) == "  (⚠ the built-in prompt was used: the prompt file is missing)");
                SummaryPrompt.Resolved tooLong = SummaryPrompt.Resolve(true, huge);
                check("remembrance 2.8.0 prompt file: one past the bound is the built-in prompt, said, never cut: " + tooLong.Problem,
                    tooLong.Text == null && tooLong.Problem == "the prompt file is too long (16,001 characters; the most is 16,000)");
                check("remembrance 2.8.0 prompt file: the log's word for a problem names no path: " +
                      SummaryPrompt.ProblemWord(missing.Problem) + ", " + SummaryPrompt.ProblemWord(blank.Problem) + ", " + SummaryPrompt.ProblemWord(tooLong.Problem),
                    SummaryPrompt.ProblemWord(missing.Problem) == "missing" && SummaryPrompt.ProblemWord(blank.Problem) == "empty" &&
                    SummaryPrompt.ProblemWord(tooLong.Problem) == "too-long" && SummaryPrompt.ProblemWord(unset.Problem) == "not-chosen");
            }
            catch (Exception ex) { check("remembrance 2.8.0 prompt file: the checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally { try { System.IO.Directory.Delete(scratch, true); } catch { } }
        }

        // ---- a cloud summary stopped at the provider's output limit says so ----
        private static void SelfCheckNextCloudCut(Action<string, bool> check)
        {
            const string Key = "sk-test-cloud-0123456789abcdef";
            string error;
            var cut = new FakeCloudProvider { AcceptKey = Key, Reply = "CLOUD SUMMARY that stops in the mid", FinishReason = "length" };
            var whole = new FakeCloudProvider { AcceptKey = Key, Reply = "CLOUD SUMMARY that ends.", FinishReason = "stop" };
            using (CloudSummarizer cutCloud = CloudSummarizer.TryCreate("https://cloud.example.invalid/v1/", Key, cut, out error))
            using (CloudSummarizer wholeCloud = CloudSummarizer.TryCreate("https://cloud.example.invalid/v1/", Key, whole, out error))
            {
                CloudResult cutResult = cutCloud.ChatAsync("gpt-test-small", "S", "P", TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                CloudResult wholeResult = wholeCloud.ChatAsync("gpt-test-small", "S", "P", TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                string saved = CloudSummarizer.TextAsSaved(cutResult);
                check("remembrance 2.8.0 cloud: a summary the provider stopped at its output limit is saved with a note saying it ends early",
                    cutResult.Ok && cutResult.StoppedAtLimit && saved.StartsWith("CLOUD SUMMARY that stops in the mid", StringComparison.Ordinal) &&
                    saved.EndsWith(CloudSummarizer.StoppedAtLimitNote, StringComparison.Ordinal));
                check("WITNESS remembrance 2.8.0 cloud: ...and one that ended by itself is saved as it came",
                    wholeResult.Ok && !wholeResult.StoppedAtLimit && CloudSummarizer.TextAsSaved(wholeResult) == "CLOUD SUMMARY that ends.");
            }
        }

        // ---- inside the module: the card, a recording's summary and its follow-up, a failed one, a press ----
        private static void SelfCheckNextInModule(Action<string, bool> check)
        {
            Func<string, string, string, string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.SummaryResult>> savedSummarize = Summarize;
            TranscribeFile savedTranscribe = TranscribeWav;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            Func<string, string> savedSaveTarget = SummaryPrompt.PickSaveTarget;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-next-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            bool notesInFlight = false;
            // A data folder of the module's own, for the cloud key the cloud check saves.
            var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage(Id);
            Func<Func<bool>, bool> pumpUntil = delegate(Func<bool> condition)
            {
                return SpinWait.SpinUntil(delegate { ui.Drain(); return condition(); }, TimeSpan.FromSeconds(15));
            };
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                System.IO.Directory.CreateDirectory(scratch);
                string exe = System.IO.Path.Combine(scratch, "whisper-cli.exe");
                string whisperModel = System.IO.Path.Combine(scratch, "ggml-base.en.bin");
                System.IO.File.WriteAllBytes(exe, new byte[16]);
                System.IO.File.WriteAllBytes(whisperModel, new byte[16]);
                string promptFile = System.IO.Path.Combine(scratch, "my summary prompt.txt");
                string followUpFile = System.IO.Path.Combine(scratch, "my follow-up prompt.txt");
                System.IO.File.WriteAllText(promptFile, NextOwnPrompt);
                System.IO.File.WriteAllText(followUpFile, NextFollowUpPrompt);
                TranscribeWav = delegate(string wav, string transcriptPath, string whisperExe, string modelPath,
                    string meetingName, IReadOnlyList<string> attendees, DateTimeOffset? recordedAt, out bool did)
                {
                    did = true;
                    try { System.IO.File.WriteAllText(transcriptPath, NextTranscript); } catch { }
                    return NextTranscript;
                };
                int localSummaries = 0;
                Summarize = delegate(string endpoint, string summaryModel, string meetingName, string transcript,
                    string instructions, Action<string> report, CancellationToken token)
                {
                    Interlocked.Increment(ref localSummaries);
                    return Task.FromResult(new OllamaSummarizer.SummaryResult { Ok = true, Text = "LOCAL SUMMARY" });
                };
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string>()); };

                using (var cliScratch = new FakeCliScratch())
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    bool codexFails = false;
                    // A Claude Code summary that fails, its follow-up still answered (N-cxr-w34-02).
                    bool claudeSummaryFails = false;
                    var fake = new FakeCliProcess();
                    Func<FakeCliCall, CancellationToken, Task<CliProcessResult>> ordinary = FakeCliProcess.Answering(NextSummaryAnswer);
                    fake.Respond = delegate(FakeCliCall call, CancellationToken token)
                    {
                        if (!call.IsModelCall) return ordinary(call, token);
                        bool followUpCall = PromptOf(call).StartsWith("SENTINEL-FOLLOWUP-PROMPT", StringComparison.Ordinal);
                        if (call.IsCodex)
                            return Task.FromResult(codexFails
                                ? FakeCliProcess.Result(1, FakeCliProcess.CodexFailure("stream disconnected before completion"), "")
                                : FakeCliProcess.Result(0, FakeCliProcess.CodexStream(followUpCall ? NextFollowUpAnswer : NextSummaryAnswer), ""));
                        if (claudeSummaryFails && !followUpCall)
                            return Task.FromResult(FakeCliProcess.Result(1, FakeCliProcess.ClaudeStream("API Error: the service is overloaded", true), ""));
                        string alias = call.After("--model");
                        return Task.FromResult(FakeCliProcess.Result(0, FakeCliProcess.ClaudeStream(followUpCall ? NextFollowUpAnswer : NextSummaryAnswer,
                            false, FakeCliProcess.AnsweredModelFor(alias), alias ?? "fake-default"), ""));
                    };
                    CodingAgentCli runner = cliScratch.NewRunner(fake, new List<string>());
                    Func<string, FakeCliCall> findCall = delegate(string startsWith)
                    {
                        return fake.Calls.Find(c => c.IsModelCall && PromptOf(c).StartsWith(startsWith, StringComparison.Ordinal));
                    };

                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    host.UseStorage(Id, storage);
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                    string store = System.IO.Path.Combine(scratch, "store");
                    s.Set("storageLocation", store);
                    s.Set("summaryOn", "true");
                    s.Set("whisperExe", exe);
                    s.Set("whisperModel", whisperModel);
                    s.Set("summaryModelsCache", "alpha:1b");
                    s.Set(SummaryRoute.SettingKey, CodingAgents.ClaudeId);
                    s.Set(FollowUp.PromptFileKey, followUpFile);   // a follow-up prompt saved, the switch never touched
                    var module = new RemembranceModule();
                    module.CliForDiagnostics = runner;
                    module.Init(host);
                    // One capture after another: a distinct second, so each gets its own folder.
                    Action recordOnce = delegate
                    {
                        Thread.Sleep(1100);
                        module.StartRecordingForSelfTest();
                        Thread.Sleep(80);
                        module.StopRecordingForSelfTest();
                    };
                    // Every line logged before a clear, kept for the leak check at the end (N-audit-1106-285): the clears
                    // scope the checks that look for one line, and the leak check used to see only the lines after the
                    // last of them, so the recording's summary on your own prompt file, its automatic follow-up and the
                    // failed follow-up were never checked for the prompts, the transcript or the answer.
                    var everyLine = new List<string>();
                    Action clearLog = delegate
                    {
                        everyLine.AddRange(host.LoggedLines);
                        host.ClearLoggedLines();
                    };
                    try
                    {
                        OptionsPane pane = host.OptionsPanes[0];
                        IReadOnlyDictionary<string, string> fresh = pane.Load();

                        // ---- the rows and buttons ----
                        SettingField choiceRow = FieldFor(pane, SummaryPrompt.ChoiceKey);
                        SettingField fileRow = FieldFor(pane, SummaryPrompt.FileKey);
                        SettingField promptRow = FieldFor(pane, "summaryPromptShown");
                        check("remembrance 2.8.0 prompt: the Summary card offers the built-in prompt or your own file, the path row live only for the file, a row saying which is in use, and the save button: " +
                              ActionLabelsOf(pane, "Summary"),
                            choiceRow != null && choiceRow.Kind == SettingKind.Radio && choiceRow.Group == "Summary" &&
                            string.Join("|", choiceRow.Options) == "Use the built-in prompt|Use my own prompt file" &&
                            fileRow != null && fileRow.Kind == SettingKind.FilePath && fileRow.Group == "Summary" &&
                            fileRow.FileExtensions != null && string.Join("|", fileRow.FileExtensions) == "txt" &&
                            fileRow.EnabledWhen == "summaryPrompt=Use my own prompt file" &&
                            promptRow != null && promptRow.Kind == SettingKind.Info && promptRow.Group == "Summary" &&
                            ActionLabelsOf(pane, "Summary") == "Save the built-in prompt to a file…");
                        check("remembrance 2.8.0 prompt: a fresh install uses the built-in prompt, and the row says so: " + fresh["summaryPromptShown"],
                            fresh[SummaryPrompt.ChoiceKey] == "Use the built-in prompt" && fresh[SummaryPrompt.FileKey] == "" &&
                            fresh["summaryPromptShown"].StartsWith("The built-in prompt:", StringComparison.Ordinal) && s.Get(SummaryPrompt.ChoiceKey, null) == null);
                        SettingField onRow = FieldFor(pane, FollowUp.OnKey);
                        SettingField cliRow = FieldFor(pane, FollowUp.CliKey);
                        SettingField inputRow = FieldFor(pane, FollowUp.InputKey);
                        SettingField followUpFileRow = FieldFor(pane, FollowUp.PromptFileKey);
                        SettingField sendsClaude = FieldFor(pane, "followUpSendsClaude");
                        SettingField sendsCodex = FieldFor(pane, "followUpSendsCodex");
                        check("remembrance 2.8.0 follow-up: the After the summary card holds the switch, the CLI, what it reads, its prompt file, a Goes through row per CLI and the last follow-up, with its button: " +
                              ActionLabelsOf(pane, FollowUp.CardGroup),
                            onRow != null && onRow.Kind == SettingKind.Bool && ReferenceEquals(GroupLead(pane, FollowUp.CardGroup), onRow) &&
                            string.IsNullOrEmpty(onRow.CardEnabledWhen) &&
                            cliRow != null && cliRow.Kind == SettingKind.Radio && string.Join("|", cliRow.Options) == "Claude Code CLI|Codex CLI" &&
                            inputRow != null && inputRow.Kind == SettingKind.Radio && string.Join("|", inputRow.Options) == "The summary|The summary and the transcript" &&
                            followUpFileRow != null && followUpFileRow.Kind == SettingKind.FilePath && followUpFileRow.Group == FollowUp.CardGroup &&
                            FieldFor(pane, "followUpPromptShown") != null && FieldFor(pane, "followUpLast") != null &&
                            sendsClaude != null && sendsClaude.EnabledWhen == "followUpCli=Claude Code CLI" &&
                            sendsCodex != null && sendsCodex.EnabledWhen == "followUpCli=Codex CLI" &&
                            ActionLabelsOf(pane, FollowUp.CardGroup) == "Run the follow-up on the latest summary");
                        check("remembrance 2.8.0 follow-up: a fresh install shows it off, on Codex CLI, reading the summary: " +
                              fresh[FollowUp.OnKey] + ", " + fresh[FollowUp.CliKey] + ", " + fresh[FollowUp.InputKey],
                            fresh[FollowUp.OnKey] == "false" && fresh[FollowUp.CliKey] == "Codex CLI" && fresh[FollowUp.InputKey] == "The summary" &&
                            s.Get(FollowUp.OnKey, null) == null && s.Get(FollowUp.CliKey, null) == null);
                        check("remembrance 2.8.0 follow-up: each CLI's Goes through row names its vendor and says the summary goes there once more: " + fresh["followUpSendsCodex"],
                            fresh["followUpSendsCodex"].Contains("each summary's text goes to OpenAI once more") &&
                            fresh["followUpSendsClaude"].Contains("each summary's text goes to Anthropic once more") &&
                            fresh["followUpSendsCodex"].Contains("the transcript goes with it"));

                        // ---- off by default: a recording's summary on the built-in prompt makes one call ----
                        module.StartRecordingForSelfTest();
                        Thread.Sleep(80);
                        module.StopRecordingForSelfTest();
                        bool summarized = pumpUntil(delegate { return module.StatusLine().StartsWith("Transcript + summary: ", StringComparison.Ordinal); });
                        Thread.Sleep(150);
                        ui.Drain();
                        List<FakeCliCall> firstCalls = fake.Calls.FindAll(c => c.IsModelCall);
                        check("remembrance 2.8.0 follow-up: off by default, a recording's summary makes no second call (" + firstCalls.Count + " model call)",
                            summarized && firstCalls.Count == 1 && PromptOf(firstCalls[0]).StartsWith(OllamaSummarizer.BuiltInOpening, StringComparison.Ordinal));

                        // ---- lane bl/d ----
                        // N-audit-1106-389: the summary's route is read again just before the transcript leaves. The user's
                        // change lands DURING transcription (inside the transcribe seam), after the stop has read the route.
                        TranscribeFile transcribing = TranscribeWav;
                        Func<Action, string> recordChanging = delegate(Action change)
                        {
                            TranscribeWav = delegate(string wav, string transcriptPath, string whisperExe, string modelPath,
                                string meeting, IReadOnlyList<string> attendees, DateTimeOffset? recordedAt, out bool did)
                            {
                                change();
                                return transcribing(wav, transcriptPath, whisperExe, modelPath, meeting, attendees, recordedAt, out did);
                            };
                            int callsBefore = fake.Calls.FindAll(c => c.IsModelCall).Count;
                            int localBefore = Volatile.Read(ref localSummaries);
                            recordOnce();
                            pumpUntil(delegate { return module.StatusLine().StartsWith("Transcript", StringComparison.Ordinal); });
                            Thread.Sleep(150);
                            ui.Drain();
                            TranscribeWav = transcribing;
                            string line = module.StatusLine();
                            int bar = line.IndexOf("  |  ", StringComparison.Ordinal);
                            if (bar >= 0) line = line.Substring(0, bar);
                            int named = line.LastIndexOf(": ", StringComparison.Ordinal);
                            return (named >= 0 ? line.Substring(0, named) : line) + ": calls " +
                                (fake.Calls.FindAll(c => c.IsModelCall).Count - callsBefore + Volatile.Read(ref localSummaries) - localBefore);
                        };
                        string turnedOff = recordChanging(delegate { s.Set("summaryOn", "false"); });
                        s.Set("summaryOn", "true");
                        check("remembrance summary route: a summary turned off while the recording transcribes is not sent, and the Status line says so (" +
                              "Transcript (summary not sent: the summary was turned off after the recording stopped): calls 0 expected; got " + turnedOff + ")",
                            turnedOff == "Transcript (summary not sent: the summary was turned off after the recording stopped): calls 0");
                        string moved = recordChanging(delegate { s.Set(SummaryRoute.SettingKey, "codex"); });
                        s.Set(SummaryRoute.SettingKey, CodingAgents.ClaudeId);
                        check("remembrance summary route: a summary whose engine changed while the recording transcribes is sent nowhere, and the Status line says so (" +
                              "Transcript (summary not sent: where the summary runs changed after the recording stopped): calls 0 expected; got " + moved + ")",
                            moved == "Transcript (summary not sent: where the summary runs changed after the recording stopped): calls 0");
                        string unchanged = recordChanging(delegate { s.Set("summaryOn", "true"); });
                        check("remembrance summary route: WITNESS a setting rewritten to the same value still sends the summary once (" +
                              "Transcript + summary: calls 1 expected; got " + unchanged + ")",
                            unchanged == "Transcript + summary: calls 1");
                        s.Set(FollowUp.OnKey, "true");
                        string followUpOff = recordChanging(delegate { s.Set(FollowUp.OnKey, "false"); });
                        check("remembrance summary route: a follow-up turned off while the recording transcribes is not sent, the summary still is (" +
                              "Transcript + summary (follow-up not sent: it was turned off after the recording stopped): calls 1 expected; got " + followUpOff + ")",
                            followUpOff == "Transcript + summary (follow-up not sent: it was turned off after the recording stopped): calls 1");
                        s.Set(FollowUp.OnKey, "false");

                        // ---- Save the built-in prompt to a file… ----
                        string savedPromptPath = System.IO.Path.Combine(scratch, "saved prompt.txt");
                        string suggested = null;
                        SummaryPrompt.PickSaveTarget = delegate(string name) { suggested = name; return savedPromptPath; };
                        PaneAction saveAction = PaneActionFor(pane, "Summary", SummaryPrompt.SaveLabel);
                        string saveAnswer = Press(saveAction, CopyOf(fresh), ui, TimeSpan.FromSeconds(5)) ?? "(no answer)";
                        string savedText = ReadWhenWritten(savedPromptPath);
                        SummaryPrompt.PickSaveTarget = delegate { return null; };
                        string cancelAnswer = Press(saveAction, CopyOf(fresh), ui, TimeSpan.FromSeconds(5));
                        check("remembrance 2.8.0 prompt: Save the built-in prompt to a file writes the built-in prompt to the file picked, changes no setting, and Cancel writes nothing: " + saveAnswer,
                            saveAnswer.StartsWith("✓ Saved the built-in prompt as saved prompt.txt.", StringComparison.Ordinal) &&
                            suggested == SummaryPrompt.SuggestedFileName && savedText == SummaryPrompt.BuiltInFileText() &&
                            SummaryPrompt.Usable(savedText) == OllamaSummarizer.BuiltInInstructions.Replace("\n", "\r\n") &&
                            cancelAnswer == "Unchanged." && s.Get(SummaryPrompt.ChoiceKey, null) == null && s.Get(SummaryPrompt.FileKey, null) == null);

                        // ---- an Apply of your own file and the follow-up on ----
                        Dictionary<string, string> apply = CopyOf(pane.Load());
                        apply[SummaryPrompt.ChoiceKey] = SummaryPrompt.FileDisplay;
                        apply[SummaryPrompt.FileKey] = promptFile;
                        apply[FollowUp.OnKey] = "true";
                        bool applied = pane.Save(apply);
                        IReadOnlyDictionary<string, string> afterApply = pane.Load();
                        check("remembrance 2.8.0 prompt: an Apply of your own file stores the choice and the path, and the row names the file and its size, never its text: " +
                              afterApply["summaryPromptShown"],
                            applied && s.Get(SummaryPrompt.ChoiceKey, null) == "file" && s.Get(SummaryPrompt.FileKey, null) == promptFile &&
                            afterApply["summaryPromptShown"].StartsWith("Your file my summary prompt.txt, " + SummaryPrompt.SizeOf(NextOwnPrompt) + ".", StringComparison.Ordinal) &&
                            !afterApply["summaryPromptShown"].Contains("SENTINEL"));

                        // ---- on: a recording's summary on your file, then the follow-up through Codex ----
                        fake.Clear();
                        clearLog();
                        recordOnce();
                        bool followed = pumpUntil(delegate { return module.StatusLine().StartsWith("Transcript + summary + follow-up: ", StringComparison.Ordinal); });
                        FakeCliCall summaryCall = findCall("SENTINEL-OWN-PROMPT");
                        FakeCliCall followUpCall = findCall("SENTINEL-FOLLOWUP-PROMPT");
                        string summaryPrompt = PromptOf(summaryCall);
                        check("remembrance 2.8.0 prompt: a recording's summary sends your file's text on stdin, in place of the built-in prompt, never on the command line",
                            summaryCall != null && !summaryCall.IsCodex && summaryPrompt.Contains(NextTranscript.Split('\n')[0]) &&
                            !summaryPrompt.Contains(OllamaSummarizer.BuiltInOpening) && summaryCall.After("--system-prompt") == SummaryRoute.SystemPrompt &&
                            !summaryCall.Arguments.Exists(a => a.Contains("SENTINEL-OWN")));
                        string followUpPrompt = PromptOf(followUpCall);
                        List<FakeCliCall> modelCallsInOrder = fake.Calls.FindAll(c => c.IsModelCall);
                        check("remembrance 2.8.0 follow-up: after a recording's summary, the follow-up goes through Codex by default with its prompt file's text and the summary, not the transcript",
                            followed && followUpCall != null && followUpCall.IsCodex && modelCallsInOrder.IndexOf(followUpCall) > modelCallsInOrder.IndexOf(summaryCall) &&
                            followUpPrompt.Contains("SUMMARY:") && followUpPrompt.Contains(NextSummaryAnswer) &&
                            !followUpPrompt.Contains("Model: Claude Code CLI") && !followUpPrompt.Contains("orchard harvest moves") &&
                            followUpCall.InstructionsAtCall == FollowUp.SystemPrompt);
                        string summaryFile = null, followUpWritten = null;
                        foreach (string f in System.IO.Directory.GetFiles(store, "*.summary.md", System.IO.SearchOption.AllDirectories))
                        {
                            string followUpPath = FollowUp.PathFor(f);
                            if (System.IO.File.Exists(followUpPath)) { summaryFile = f; followUpWritten = followUpPath; }
                        }
                        string followUpText = followUpWritten == null ? null : ReadWhenWritten(followUpWritten);
                        string summaryText = summaryFile == null ? null : ReadWhenWritten(summaryFile);
                        IReadOnlyDictionary<string, string> afterRun = pane.Load();
                        check("remembrance 2.8.0 follow-up: the answer is saved beside the summary as \"<name> - follow-up.md\" under a header saying the summary went to OpenAI, and the Status line says so: " +
                              (followUpWritten == null ? "(no file)" : System.IO.Path.GetFileName(followUpWritten)) + " | " + afterRun["followUpLast"],
                            followUpText != null && followUpWritten.EndsWith(" - follow-up.md", StringComparison.Ordinal) && followUpText.Contains(NextFollowUpAnswer) &&
                            followUpText.Contains("(the summary was sent to OpenAI with your follow-up prompt") &&
                            afterRun["followUpLast"].StartsWith("✓ ", StringComparison.Ordinal) && afterRun["status"].StartsWith("Transcript + summary + follow-up: ", StringComparison.Ordinal));
                        check("remembrance 2.8.0 follow-up: the summary's file stays the summary's alone, the follow-up written beside it",
                            summaryText != null && summaryText.Contains(NextSummaryAnswer) && !summaryText.Contains(NextFollowUpAnswer));

                        // ---- the file edited with no Apply: the next summary reads the new text. And a failed follow-up ----
                        System.IO.File.WriteAllText(promptFile, "SENTINEL-EDITED-PROMPT-77ab the same, but shorter");
                        codexFails = true;
                        fake.Clear();
                        var before = new HashSet<string>(System.IO.Directory.GetFiles(store, "*.summary.md", System.IO.SearchOption.AllDirectories),
                            StringComparer.OrdinalIgnoreCase);
                        recordOnce();
                        string failedLine = null;
                        bool failedSaid = pumpUntil(delegate { failedLine = module.StatusLine(); return failedLine.StartsWith("Transcript + summary (follow-up failed: ", StringComparison.Ordinal); });
                        check("WITNESS remembrance 2.8.0 prompt file: an edit to the file reaches the next summary with no Apply",
                            findCall("SENTINEL-EDITED-PROMPT-77ab") != null && findCall("SENTINEL-OWN-PROMPT") == null);
                        string failedSummary = null;
                        bool failedFollowUpWritten = false;
                        foreach (string f in System.IO.Directory.GetFiles(store, "*.summary.md", System.IO.SearchOption.AllDirectories))
                            if (!before.Contains(f))
                            {
                                failedSummary = ReadWhenWritten(f);
                                failedFollowUpWritten |= System.IO.File.Exists(FollowUp.PathFor(f));
                            }
                        string failedPart = failedLine == null ? "(no Status line)" : failedLine.Split(new[] { "  |  " }, StringSplitOptions.None)[0];
                        check("remembrance 2.8.0 follow-up: a failed follow-up writes no follow-up, leaves the summary as the CLI wrote it, and the Status line says so: " + failedPart,
                            failedSaid && failedPart.Contains("; the summary is unchanged): ") && failedSummary != null && failedSummary.Contains(NextSummaryAnswer) &&
                            !failedFollowUpWritten);
                        codexFails = false;

                        // ---- by hand: the switch off, Claude Code and the transcript on screen, the latest summary ----
                        Dictionary<string, string> onScreen = CopyOf(pane.Load());
                        onScreen[FollowUp.OnKey] = "false";
                        onScreen[FollowUp.CliKey] = "Claude Code CLI";
                        onScreen[FollowUp.InputKey] = FollowUp.InputBothDisplay;
                        fake.Clear();
                        string pressed = Press(PaneActionFor(pane, FollowUp.CardGroup, FollowUp.RunLabel), onScreen, ui, TimeSpan.FromSeconds(5)) ?? "(no answer)";
                        bool handRan = pumpUntil(delegate { return module.StatusLine().StartsWith("Follow-up: ", StringComparison.Ordinal); });
                        FakeCliCall handCall = findCall("SENTINEL-FOLLOWUP-PROMPT");
                        string handPrompt = PromptOf(handCall);
                        check("remembrance 2.8.0 follow-up: Run the follow-up on the latest summary runs it by hand on the CLI the card shows, the switch off, on the newest summary: " + pressed,
                            handRan && handCall != null && !handCall.IsCodex && pressed.StartsWith("Running the follow-up through Claude Code CLI on ", StringComparison.Ordinal) &&
                            handPrompt.Contains(NextSummaryAnswer) && s.Get(FollowUp.CliKey, null) == null);
                        check("remembrance 2.8.0 follow-up: with \"The follow-up reads\" on the summary and the transcript, the transcript goes too",
                            handCall != null && handPrompt.Contains("TRANSCRIPT:") && handPrompt.Contains("orchard harvest moves to Thursday"));

                        // ---- both prompt files gone: the summary goes out on the built-in prompt, said; no follow-up is sent ----
                        System.IO.File.Delete(promptFile);
                        System.IO.File.Delete(followUpFile);
                        fake.Clear();
                        clearLog();
                        recordOnce();
                        string noneLine = null;
                        bool noneSaid = pumpUntil(delegate { noneLine = module.StatusLine(); return noneLine.StartsWith("Transcript + summary (follow-up failed: ", StringComparison.Ordinal); });
                        List<FakeCliCall> goneCalls = fake.Calls.FindAll(c => c.IsModelCall);
                        string nonePart = noneLine == null ? "(no Status line)" : noneLine.Split(new[] { "  |  " }, StringSplitOptions.None)[0];
                        check("remembrance 2.8.0 prompt file: a file gone at the summary sends the built-in prompt, and the Status line and the log say so, naming no path: " + nonePart,
                            noneSaid && goneCalls.Count >= 1 && PromptOf(goneCalls[0]).StartsWith(OllamaSummarizer.BuiltInOpening, StringComparison.Ordinal) &&
                            nonePart.EndsWith("(⚠ the built-in prompt was used: the prompt file is missing)", StringComparison.Ordinal) &&
                            host.LoggedLines.Exists(l => l.Contains("summary prompt: the user's prompt file was not used (missing), so the built-in prompt was sent")) &&
                            !host.LoggedLines.Exists(l => l.Contains("my summary prompt") || l.Contains("my follow-up prompt")));
                        string refusedPress = Press(PaneActionFor(pane, FollowUp.CardGroup, FollowUp.RunLabel), onScreen, ui, TimeSpan.FromSeconds(5)) ?? "";
                        check("remembrance 2.8.0 follow-up: with its prompt file gone, nothing is sent and both the stop and the button say so: " + refusedPress,
                            noneSaid && goneCalls.Count == 1 && nonePart.Contains("follow-up failed: the follow-up prompt file is missing; the summary is unchanged") &&
                            refusedPress == "✗ No follow-up runs without its prompt: the follow-up prompt file is missing.");

                        // ...and with the follow-up off, the summary's own Status line says so.
                        s.Set(FollowUp.OnKey, "false");
                        fake.Clear();
                        recordOnce();
                        string offLine = null;
                        bool offSaid = pumpUntil(delegate { offLine = module.StatusLine(); return offLine.StartsWith("Transcript + summary: ", StringComparison.Ordinal); });
                        string offPart = offLine == null ? "(no Status line)" : offLine.Split(new[] { "  |  " }, StringSplitOptions.None)[0];
                        check("remembrance 2.8.0 prompt file: ...and with no follow-up, the summary's Status line says the built-in prompt was used: " + offPart,
                            offSaid && offPart.EndsWith("(⚠ the built-in prompt was used: the prompt file is missing)", StringComparison.Ordinal));
                        s.Set(FollowUp.OnKey, "true");

                        // ---- Summarize a transcript…: the prompt file the card SHOWS, then the follow-up ----
                        System.IO.File.WriteAllText(followUpFile, NextFollowUpPrompt);
                        string screenPrompt = System.IO.Path.Combine(scratch, "on screen.txt");
                        System.IO.File.WriteAllText(screenPrompt, "SENTINEL-SCREEN-PROMPT-31cd");
                        string manual = System.IO.Path.Combine(scratch, "Orchard.transcript.txt");
                        System.IO.File.WriteAllText(manual, NextTranscript);
                        host.PickedFiles = new List<string> { manual };
                        Dictionary<string, string> manualScreen = CopyOf(pane.Load());
                        manualScreen[SummaryPrompt.FileKey] = screenPrompt;
                        fake.Clear();
                        Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), manualScreen, ui, TimeSpan.FromSeconds(5));
                        bool manualDone = pumpUntil(delegate { return module.StatusLine().StartsWith("Summarized + follow-up: Orchard", StringComparison.Ordinal); });
                        check("remembrance 2.8.0 prompt: Summarize a transcript sends the prompt file the card shows, applied or not, and the follow-up runs after it",
                            manualDone && findCall("SENTINEL-SCREEN-PROMPT-31cd") != null && findCall("SENTINEL-FOLLOWUP-PROMPT") != null &&
                            System.IO.File.Exists(System.IO.Path.Combine(scratch, "Orchard - follow-up.md")) && s.Get(SummaryPrompt.FileKey, null) == promptFile);

                        // ---- a transcript not named "*.transcript.txt", the follow-up reading it too (N-audit-1106-279) ----
                        // "Notes 1.txt" summarizes to "Notes 1.summary.md", and no "Notes 1.transcript.txt" exists: the follow-up
                        // sends the file that was picked. Then, that file gone, a press on the latest summary says the transcript
                        // is not there, never that it could not be read.
                        string notes = System.IO.Path.Combine(scratch, "Notes 1.txt");
                        System.IO.File.WriteAllText(notes, NextTranscript);
                        host.PickedFiles = new List<string> { notes };
                        Dictionary<string, string> notesScreen = CopyOf(pane.Load());
                        notesScreen[FollowUp.InputKey] = FollowUp.InputBothDisplay;
                        Func<string, bool> notesFinished = delegate(string line)
                        {
                            // A prompt warning and the device details both follow the outcome after two spaces.
                            string outcome = line.Split(new[] { "  " }, 2, StringSplitOptions.None)[0];
                            return outcome.EndsWith(": Notes 1", StringComparison.Ordinal) &&
                                (outcome.StartsWith("Summarized", StringComparison.Ordinal) || outcome.StartsWith("Summary failed (", StringComparison.Ordinal));
                        };
                        // Observe the actual preceding status before a fast background job can replace it.
                        bool rejectsPrevious = !notesFinished(module.StatusLine());
                        check("follow-up: waiting for Notes 1 rejects the preceding Orchard completion", rejectsPrevious);
                        if (!rejectsPrevious) return;
                        fake.Clear();
                        notesInFlight = true;
                        Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), notesScreen, ui, TimeSpan.FromSeconds(5));
                        string notesLine = null;
                        bool notesDone = pumpUntil(delegate { notesLine = module.StatusLine(); return notesFinished(notesLine); });
                        notesInFlight = !notesDone;
                        FakeCliCall notesCall = findCall("SENTINEL-FOLLOWUP-PROMPT");
                        string notesPrompt = PromptOf(notesCall);
                        check("follow-up: a transcript picked by any .txt name goes with its summary when the follow-up reads both (N-audit-1106-279): " +
                              (notesLine == null ? "(no Status line)" : notesLine.Split(new[] { "  |  " }, StringSplitOptions.None)[0]),
                            notesDone && notesLine.StartsWith("Summarized + follow-up: Notes 1", StringComparison.Ordinal) && notesCall != null &&
                            notesPrompt.Contains("TRANSCRIPT:") && notesPrompt.Contains("orchard harvest moves to Thursday") &&
                            System.IO.File.Exists(System.IO.Path.Combine(scratch, "Notes 1 - follow-up.md")));
                        check("WITNESS follow-up: no transcript of the summary's own name was there to find",
                            !System.IO.File.Exists(System.IO.Path.Combine(scratch, "Notes 1.transcript.txt")));
                        if (!notesDone) return; // The background job may still need the transcript.
                        System.IO.File.Delete(notes);
                        fake.Clear();
                        Press(PaneActionFor(pane, FollowUp.CardGroup, FollowUp.RunLabel), onScreen, ui, TimeSpan.FromSeconds(5));
                        string goneLine = null;
                        bool goneSaid = pumpUntil(delegate { goneLine = module.StatusLine(); return goneLine.StartsWith("Follow-up failed (", StringComparison.Ordinal); });
                        check("follow-up: a transcript that is not there is said so, never \"could not be read\" (N-audit-1106-279): " +
                              (goneLine == null ? "(no Status line)" : goneLine.Split(new[] { "  |  " }, StringSplitOptions.None)[0]),
                            goneSaid && goneLine.StartsWith("Follow-up failed (there is no transcript beside the summary): Notes 1", StringComparison.Ordinal) &&
                            findCall("SENTINEL-FOLLOWUP-PROMPT") == null);

                        // ---- two files of one name, the second summary failing: the pair stays the one on disk (N-cxr-w34-02) ----
                        // "<name>.transcript.txt" and "<name>.txt" both summarize to "<name>.summary.md". The first is summarized,
                        // the second fails on the CLI and leaves the first's summary in place, and a press of "Run the follow-up
                        // on the latest summary" must send that summary with the FIRST file's text. Both orders: "Plan" first
                        // summarizes the ".transcript.txt" file, "Field" the plain ".txt" one, which no lookup by name finds.
                        const string FirstText = "Quill: SENTINEL-FIRST-TEXT-4b1e the fence goes up on Monday.";
                        const string SecondText = "Marlow: SENTINEL-SECOND-TEXT-8d2f the fence waits for spring.";
                        Func<string, string, string, string> summarizePicked = delegate(string file, string text, string endsAs)
                        {
                            System.IO.File.WriteAllText(file, text);
                            host.PickedFiles = new List<string> { file };
                            Dictionary<string, string> pickScreen = CopyOf(pane.Load());
                            pickScreen[FollowUp.OnKey] = "false";
                            fake.Clear();
                            Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), pickScreen, ui, TimeSpan.FromSeconds(5));
                            string line = null;
                            pumpUntil(delegate { line = module.StatusLine(); return line.StartsWith(endsAs, StringComparison.Ordinal); });
                            return line == null ? "(no Status line)" : line.Split(new[] { "  |  " }, StringSplitOptions.None)[0];
                        };
                        Func<string> pressFollowUp = delegate
                        {
                            fake.Clear();
                            Press(PaneActionFor(pane, FollowUp.CardGroup, FollowUp.RunLabel), onScreen, ui, TimeSpan.FromSeconds(5));
                            pumpUntil(delegate { return module.StatusLine().StartsWith("Follow-up", StringComparison.Ordinal); });
                            return PromptOf(findCall("SENTINEL-FOLLOWUP-PROMPT"));
                        };
                        string[][] orders =
                        {
                            new[] { "Plan", "Plan.transcript.txt", "Plan.txt" },
                            new[] { "Field", "Field.txt", "Field.transcript.txt" },
                        };
                        foreach (string[] order in orders)
                        {
                            string firstLine = summarizePicked(System.IO.Path.Combine(scratch, order[1]), FirstText, "Summarized: " + order[0]);
                            claudeSummaryFails = true;
                            string secondLine = summarizePicked(System.IO.Path.Combine(scratch, order[2]), SecondText, "Summary failed (");
                            claudeSummaryFails = false;
                            string sent = pressFollowUp();
                            check("WITNESS follow-up: " + order[1] + " was summarized, and " + order[2] + " failed and left that summary in place: " +
                                  firstLine + " | " + secondLine,
                                firstLine.StartsWith("Summarized: " + order[0], StringComparison.Ordinal) &&
                                secondLine.StartsWith("Summary failed (", StringComparison.Ordinal) && secondLine.EndsWith("): " + order[0], StringComparison.Ordinal) &&
                                System.IO.File.Exists(System.IO.Path.Combine(scratch, order[0] + CaptureStore.SummarySuffix)));
                            check("follow-up: a failed summary of a second file with the same name leaves the follow-up on the first file's transcript (N-cxr-w34-02): " +
                                  order[1] + " then " + order[2],
                                sent.Contains("TRANSCRIPT:") && sent.Contains("SENTINEL-FIRST-TEXT-4b1e") && !sent.Contains("SENTINEL-SECOND-TEXT-8d2f"));
                        }

                        // ---- a cloud summary sends it too, as its prompt ----
                        const string CloudKey = "sk-test-cloud-0123456789abcdef";
                        var provider = new FakeCloudProvider { AcceptKey = CloudKey };
                        module.CloudHandlerForDiagnostics = provider;
                        string keyError;
                        // Proved on the host this summary goes to, as a Validate there records it (N-audit-1106-278): a key is
                        // sent only to the host it was proved on, recorded with the key.
                        bool keySaved = module._cloudKeys != null && module._cloudKeys.TrySet(CloudKey, "https://cloud.example.invalid", out keyError);
                        Dictionary<string, string> cloudScreen = CopyOf(pane.Load());
                        cloudScreen[SummaryRoute.SettingKey] = SummaryRoute.CloudDisplay;
                        cloudScreen["cloudProvider"] = "custom";
                        cloudScreen["cloudEndpoint"] = "https://cloud.example.invalid/v1";
                        cloudScreen["cloudModel"] = "gpt-test-small";
                        cloudScreen[FollowUp.OnKey] = "false";
                        cloudScreen[SummaryPrompt.FileKey] = screenPrompt;
                        string barn = System.IO.Path.Combine(scratch, "Barn.transcript.txt");
                        System.IO.File.WriteAllText(barn, NextTranscript);
                        host.PickedFiles = new List<string> { barn };
                        Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), cloudScreen, ui, TimeSpan.FromSeconds(5));
                        bool cloudDone = pumpUntil(delegate { return module.StatusLine().StartsWith("Summarized: Barn", StringComparison.Ordinal); });
                        string[] chat = provider.LastChat();
                        check("remembrance 2.8.0 prompt: a cloud summary sends your prompt file's text as its prompt, the transcript after it: " +
                              (keySaved ? "" : "no key saved, ") + module.StatusLine().Split(new[] { "  |  " }, StringSplitOptions.None)[0],
                            keySaved && cloudDone && chat != null && chat[3].Contains("SENTINEL-SCREEN-PROMPT-31cd") && chat[3].Contains("orchard harvest moves") &&
                            !chat[3].Contains("Topics: a part"));

                        // ---- lane bl/d round-1 rework (R4) ---- (last in this block: it leaves the follow-up's CLI and scope SAVED,
                        // which the earlier checks of a fresh, never-saved follow-up must not see) the follow-up's scope and CLI,
                        // changed WHILE the summary is being
                        // answered (the fake CLI applies the change as the summary call arrives), are read again at dispatch: a
                        // narrower scope is honoured, another CLI holds it. WITNESS: with no change the transcript goes with it.
                        Func<FakeCliCall, CancellationToken, Task<CliProcessResult>> answering = fake.Respond;
                        Func<Action, string> duringSummary = delegate(Action change)
                        {
                            bool changed = false;
                            fake.Respond = delegate(FakeCliCall call, CancellationToken token)
                            {
                                if (call.IsModelCall && !changed && !PromptOf(call).StartsWith("SENTINEL-FOLLOWUP-PROMPT", StringComparison.Ordinal))
                                {
                                    changed = true;
                                    if (change != null) change();
                                }
                                return answering(call, token);
                            };
                            fake.Clear();
                            recordOnce();
                            pumpUntil(delegate
                            {
                                string now = module.StatusLine();
                                return now.StartsWith("Transcript + summary + follow-up", StringComparison.Ordinal) ||
                                       now.StartsWith("Transcript + summary (follow-up", StringComparison.Ordinal);
                            });
                            fake.Respond = answering;
                            FakeCliCall follow = fake.Calls.Find(c => c.IsModelCall && PromptOf(c).StartsWith("SENTINEL-FOLLOWUP-PROMPT", StringComparison.Ordinal));
                            // The Status line up to the recording's name, which starts with its date; a prompt note may follow the name.
                            string line = module.StatusLine();
                            System.Text.RegularExpressions.Match named = System.Text.RegularExpressions.Regex.Match(line, @"^(.*?): \d{4}-\d{2}-\d{2} ");
                            return (named.Success ? named.Groups[1].Value : line) + ": " +
                                   (follow == null ? "no follow-up" : PromptOf(follow).Contains("TRANSCRIPT:") ? "with the transcript" : "without the transcript");
                        };
                        s.Set(FollowUp.OnKey, "true");
                        s.Set(FollowUp.CliKey, CodingAgents.CodexId);
                        s.Set(FollowUp.InputKey, FollowUp.InputBothId);
                        string scopeKept = duringSummary(null);
                        string scopeNarrowed = duringSummary(delegate { s.Set(FollowUp.InputKey, FollowUp.InputSummaryId); });
                        s.Set(FollowUp.InputKey, FollowUp.InputBothId);
                        string cliMoved = duringSummary(delegate { s.Set(FollowUp.CliKey, CodingAgents.ClaudeId); });
                        s.Set(FollowUp.CliKey, CodingAgents.CodexId);
                        s.Set(FollowUp.InputKey, FollowUp.InputSummaryId);
                        check("remembrance summary route: a follow-up narrowed to the summary while the summary runs leaves the transcript out (" +
                              "with the transcript, then without it expected; got " + scopeKept + " / " + scopeNarrowed + ")",
                            scopeKept == "Transcript + summary + follow-up: with the transcript" &&
                            scopeNarrowed == "Transcript + summary + follow-up: without the transcript");
                        check("remembrance summary route: a follow-up whose CLI changed while the summary runs is held, and the Status line says why (" +
                              "Transcript + summary (follow-up not sent: the follow-up's CLI changed after the recording stopped): no follow-up expected; got " +
                              cliMoved + ")",
                            cliMoved == "Transcript + summary (follow-up not sent: the follow-up's CLI changed after the recording stopped): no follow-up");

                        everyLine.AddRange(host.LoggedLines);
                        check("remembrance 2.8.0 follow-up: no log line carries the prompts, the transcript, the summary or the follow-up's answer (" +
                              everyLine.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " lines, N-audit-1106-285)",
                            !everyLine.Exists(l => l.Contains("SENTINEL-") || l.Contains("orchard harvest") || l.Contains("QZX-SUM") || l.Contains("QZX-FUP")));
                        check("remembrance 2.8.0 follow-up: ...and the local summarizer was never asked", localSummaries == 0);
                    }
                    finally { try { module.Shutdown(); } catch { } }
                }
            }
            catch (Exception ex) { check("remembrance 2.8.0: the checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                Summarize = savedSummarize;
                TranscribeWav = savedTranscribe;
                ListModels = savedLister;
                SummaryPrompt.PickSaveTarget = savedSaveTarget;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { storage.Dispose(); } catch { }
                if (!notesInFlight)
                    try { System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// "Run the follow-up on the latest summary" picks only from the summaries this module wrote (N-audit-1106-039): in
        /// a scratch storage folder, ours by each layout's shape (flat in the root, per capture, by date) beside newer
        /// summaries that are not: one in a folder Remembrance did not name (as "recording.summary.md" too, the name a
        /// capture folder holds), one of another name in a day folder and in the root, and one stamped for another day.
        /// </summary>
        private static void SelfCheckLatestSummaryShapes(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-latest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            DateTime t0 = DateTime.UtcNow.AddHours(-6);
            Func<string, int, string> plant = delegate(string relative, int hoursAfter)
            {
                string path = System.IO.Path.Combine(scratch, relative);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                System.IO.File.WriteAllText(path, "a summary");
                System.IO.File.SetLastWriteTimeUtc(path, t0.AddHours(hoursAfter));
                return path;
            };
            try
            {
                string flat = plant("Standup - 2026-10-01 09-00-00.summary.txt", 0);
                string perCapture = plant(System.IO.Path.Combine("2026-10-29 09-30 Standup", "recording.summary.md"), 1);
                string byDate = plant(System.IO.Path.Combine("2026-10-30", "2026-10-30 10-00 Review.summary.md"), 2);
                var foreign = new List<string>
                {
                    plant(System.IO.Path.Combine("Notes", "budget.summary.md"), 4),
                    plant(System.IO.Path.Combine("Notes", "recording.summary.md"), 4),
                    plant(System.IO.Path.Combine("2026-10-30", "my notes.summary.md"), 4),
                    plant(System.IO.Path.Combine("2026-10-30", "2026-10-29 10-00 Elsewhere.summary.md"), 4),
                    plant("diary.summary.md", 4),
                };
                List<string> ours = CaptureStore.ModuleSummaries(scratch);
                check("latest summary: the walk takes the summaries Remembrance wrote, flat, per capture and by date (" +
                      ours.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " found)",
                    ours.Count == 3 && ours.Contains(flat) && ours.Contains(perCapture) && ours.Contains(byDate));

                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                host.SettingsFor(Id).Set("storageLocation", scratch);
                host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                var module = new RemembranceModule();
                module.Init(host);
                try
                {
                    string latest = module.LatestSummaryPath();
                    check("latest summary: the follow-up never picks a newer summary Remembrance did not write (N-audit-1106-039): " +
                          (latest == null ? "none" : latest.Substring(scratch.Length)),
                        latest == byDate);
                    check("WITNESS latest summary: each summary it must pass over is newer than the one it picks",
                        foreign.TrueForAll(f => System.IO.File.GetLastWriteTimeUtc(f) > System.IO.File.GetLastWriteTimeUtc(byDate)));
                }
                finally { try { module.Shutdown(); } catch { } }
            }
            catch (Exception ex) { check("latest summary: the checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                try { System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }
    }
}
