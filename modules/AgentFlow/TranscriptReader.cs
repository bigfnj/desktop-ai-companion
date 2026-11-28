using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace DesktopAICompanion.AgentFlow
{
    /// <summary>One tool call that has been issued and has no result yet.</summary>
    public sealed class OutstandingCall
    {
        public string Id;
        public string Tool;
        /// <summary>The command text, for rule evaluation only. NEVER logged or spoken.</summary>
        public string Command;
        /// <summary>
        /// The one argument the permission rules can actually address, for a tool that is not a
        /// shell: a file path, a URL, a glob. For rule evaluation only; NEVER logged or spoken.
        ///
        /// Without this, every non-shell call evaluated as `Tool()` with an empty specifier, which
        /// matches no rule, and "no rule matched" means PROMPT -- so every outstanding Read, Edit
        /// or Write read as would-prompt no matter what the rules say. That is a check that cannot
        /// fail, and it is why this field exists rather than defaulting the specifier to empty.
        /// </summary>
        public string Argument;
        public DateTime StartedUtc;
        /// <summary>The permission mode in force when the call was issued.</summary>
        public string Mode;
        /// <summary>
        /// The byte just past the transcript record that COMPLETED this call, as the incremental
        /// cursor read it; zero on the whole-file path, which has no offsets. Cursor bookkeeping,
        /// not a fact about the call: it is what lets a transcript that left the fifteen-minute
        /// window and came back resume its approvals tally where it stopped instead of counting
        /// its whole history again (F058). See TranscriptCursor.
        /// </summary>
        public long CompletedAtByte;
    }

    /// <summary>What one agent session looks like from its transcript alone.</summary>
    public sealed class AgentSession
    {
        public string Agent;          // "claude" or "codex"
        public string SessionId;
        // Path removed 2026-09-21: written by every reader and read by nothing. The cursor
        // keys on the path itself, so nothing downstream ever needed it on the session.
        public string Cwd;
        public string Mode;           // permission mode last seen

        /// <summary>
        /// The app this session runs in, as its transcript names it: Claude's `entrypoint` or Codex's
        /// `session_meta.originator`. Null until the transcript has said. A RAW identifier read off
        /// disk, so it is never spoken or logged as it stands: <see cref="AgentHosts.NameOf(AgentSession)"/>
        /// turns it into words written in this module, and a value it does not know names nothing.
        /// </summary>
        public string Host;

        /// <summary>
        /// The usage limits a Codex rollout last reported, or null (1.10.0). Never set on a Claude session, whose figures
        /// come from the panel instead. See <see cref="CodexLimitReading"/>.
        /// </summary>
        internal CodexLimitReading CodexLimits;
        public DateTime LastWriteUtc;
        public bool SawAnyCall;       // false means the adapter may be stale
        public List<OutstandingCall> Outstanding = new List<OutstandingCall>();

        /// <summary>
        /// Calls that PAIRED, i.e. finished. The detector does not look at these -- a finished call
        /// is not blocking anyone -- but an approval module owes the user an account of what ran on
        /// their behalf WITHOUT asking, and that is exactly this list filtered to WouldAllow.
        ///
        /// Bounded at <see cref="CompletedCap"/> and keeping the MOST RECENT, because a long session
        /// pairs thousands of calls and this is re-read from disk on every poll. The bound is a
        /// memory bound, not an audit window: the module tallies each call id once and remembers
        /// that it has, so a call that falls off this list has already been counted.
        /// </summary>
        public List<OutstandingCall> Completed = new List<OutstandingCall>();

        /// <summary>How many completed calls one session keeps. See <see cref="Completed"/>.</summary>
        public const int CompletedCap = 2000;

        /// <summary>Record a paired call, dropping the oldest once the cap is reached.</summary>
        public void NoteCompleted(OutstandingCall call)
        {
            if (call == null) return;
            Completed.Add(call);
            if (Completed.Count > CompletedCap) Completed.RemoveAt(0);
        }

        /// <summary>Seconds since the transcript was last written.</summary>
        public double IdleSeconds(DateTime nowUtc)
        {
            return (nowUtc - LastWriteUtc).TotalSeconds;
        }
    }

    /// <summary>
    /// Reads the append-only JSONL transcripts that Claude Code and Codex write about their own
    /// sessions, and reports which tool calls are outstanding.
    ///
    /// This is the whole reason AgentFlow needs no IDE integration. Both agents pair a tool call to
    /// its result by id in a file on disk, and they write the same file whether the agent is running
    /// in VS Code, a JetBrains terminal, Antigravity, or a bare shell. An unpaired call plus a
    /// quiet file means the agent is waiting on something.
    ///
    ///   claude   %USERPROFILE%\.claude\projects\&lt;slug&gt;\&lt;session&gt;.jsonl
    ///            message.content[] blocks: tool_use{id,name} paired by tool_result{tool_use_id}
    ///   codex    %USERPROFILE%\.codex\sessions\YYYY\MM\DD\rollout-&lt;ts&gt;-&lt;id&gt;.jsonl
    ///            payload{type,call_id,name}: custom_tool_call / function_call paired by the
    ///            matching *_output record carrying the same call_id
    ///
    /// PRIVACY. These files contain every command the user ran and the full text of what they typed.
    /// Command text is read here ONLY so PermissionRules can evaluate it, and it never leaves this
    /// object: nothing in this module logs it, speaks it, or writes it anywhere. That is the same
    /// line the measurement harnesses in docs/agentflow hold, and it is why the module declares
    /// ModulePermissions.AgentTranscripts so a user sees the read coming before installing.
    /// </summary>
    public static class TranscriptReader
    {
        public const string AgentClaude = "claude";
        public const string AgentCodex = "codex";

        // Codex has renamed its shell entry point at least once (shell_command -> exec_command),
        // and permission-wildcarding's own history adapters record that the rename silently zeroed
        // its whole corpus, because an unknown name is indistinguishable from a session that called
        // no tools. So accept every known spelling, and surface SawAnyCall so a caller can shout
        // rather than report a clean "nothing outstanding".
        private static readonly string[] CodexCallTypes = { "custom_tool_call", "function_call" };
        private static readonly string[] CodexOutputTypes =
            { "custom_tool_call_output", "function_call_output" };

        /// <summary>Environment override for the Claude transcript root.</summary>
        public const string ClaudeRootVariable = "AGENTFLOW_CLAUDE_ROOT";
        /// <summary>Environment override for the Codex transcript root.</summary>
        public const string CodexRootVariable = "AGENTFLOW_CODEX_ROOT";

        /// <summary>
        /// Where Claude Code writes its transcripts, overridable by
        /// <see cref="ClaudeRootVariable"/>.
        ///
        /// The override exists for two reasons, and the second is why it is not just test
        /// scaffolding. An agent can be configured to keep its state somewhere other than
        /// %USERPROFILE%\.claude, in which case the default here finds nothing and the module
        /// would silently appear broken. And it is the only way to exercise this module
        /// end-to-end without writing a fabricated session file into the user's REAL transcript
        /// store, which is both intrusive and indistinguishable from tampering with their history.
        ///
        /// Must be FULLY QUALIFIED, matching the rule the app applies to its own
        /// DESKTOP_AI_COMPANION_DATA_ROOT override: a relative or drive-relative path is ignored
        /// rather than resolved against whatever the working directory happens to be.
        /// </summary>
        public static string ClaudeRoot
        {
            get
            {
                string over = FullyQualifiedOverride(ClaudeRootVariable);
                if (over != null) return over;
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".claude", "projects");
            }
        }

        /// <summary>Where Codex writes its rollouts, overridable by <see cref="CodexRootVariable"/>.</summary>
        public static string CodexRoot
        {
            get
            {
                string over = FullyQualifiedOverride(CodexRootVariable);
                if (over != null) return over;
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".codex", "sessions");
            }
        }

        /// <summary>An override only when it is set AND fully qualified; otherwise null.</summary>
        internal static string FullyQualifiedOverride(string variable)
        {
            string value;
            try { value = Environment.GetEnvironmentVariable(variable); }
            catch (System.Security.SecurityException) { return null; }
            if (string.IsNullOrEmpty(value)) return null;
            value = value.Trim().Trim('"');
            if (value.Length == 0) return null;
            try
            {
                // Path.IsPathFullyQualified rejects both "foo\bar" and "\foo\bar" (drive-relative),
                // which is the distinction that matters: the latter LOOKS absolute and resolves
                // against the current drive.
                if (!Path.IsPathFullyQualified(value)) return null;
            }
            catch (ArgumentException) { return null; }
            return value;
        }

        /// <summary>
        /// Every transcript written within <paramref name="windowSeconds"/>, newest first.
        ///
        /// NOT "the single newest file", which is what the research probe did first and which is
        /// WRONG. Measured 2026-09-16: with two sessions live, the newest-file rule flipped between
        /// them on every poll, attributed one session's call to the other, and reported "nothing
        /// outstanding" whenever it happened to land on the quiet file. A blocked agent would have
        /// been missed entirely whenever a second session wrote more recently, which is the normal
        /// case on a machine running concurrent agents -- exactly the machine this is for.
        ///
        /// <para>
        /// DirectoryInfo, NOT Directory.EnumerateFiles, and the difference is a syscall per file.
        /// The string overload hands back paths, so the write time then costs a separate stat;
        /// FileInfo arrives with that field already filled from the directory scan Windows just
        /// did. MEASURED 2026-09-21, the two implementations alternating in one warm process over
        /// this box's 705 Claude transcripts, both agreeing on the count every time:
        ///
        ///   strings + stat   31.7 / 28.7 / 27.6 / 17.6 / 26.3 / 27.0 ms
        ///   FileInfo         11.1 / 11.4 /  9.2 /  7.3 / 10.5 / 10.5 ms
        ///
        /// That is the LOOP. This whole method, measured the same way before and after, went from
        /// 18.3-20.9 ms to 11.0-12.6 ms -- 1.7x rather than 2.7x, because the sort and the list
        /// building are unchanged and are now most of what is left. Quote the method number when
        /// talking about what a tick costs; the loop number only says which loop is better.
        ///
        /// Warm on purpose. A fresh-process figure answers "which implementation is faster"; the
        /// question here is what the five-hundredth tick of a long-running app costs, and cold
        /// numbers overstate that -- 31 ms cold against 19 ms warm for the same code.
        /// </para>
        /// </summary>
        public static List<string> ActiveTranscripts(string root, double windowSeconds,
                                                     string skipDirectoryName)
        {
            int ignored;
            return ActiveTranscripts(root, windowSeconds, skipDirectoryName, out ignored);
        }

        /// <summary>
        /// <paramref name="inaccessible"/> counts the directories under <paramref name="root"/> that
        /// could not be listed. A control that can run degraded has to SAY so, and this one did
        /// not: the SearchOption overload of EnumerateFiles maps to IgnoreInaccessible = false, so
        /// ONE directory the account may not read threw UnauthorizedAccessException out of the
        /// enumerator, the catch outside the loop kept whatever had been yielded and dropped the
        /// rest -- which is the WHOLE root when the denied directory sits directly under it,
        /// because the enumerator opens each subdirectory's handle while listing its parent, before
        /// any file has been yielded. A blocked session whose transcript sorted after it was never
        /// seen, never announced, never audited, while the tray said "N agents, working" (F059).
        /// The recursion is written out here so every directory is its own try: the denied one is
        /// counted and the walk goes on. Files and directories come from ONE listing per directory,
        /// so the write time still arrives with the enumeration -- the PROPERTY the measurement
        /// above established, not its number: this recursive walk was not re-timed after F059, so
        /// the 11.0-12.6 ms method figure describes the SearchOption overload it replaced, and the
        /// FileSystemWatcher decline in docs/BACKLOG-CLOSED.md leans on that pre-F059 figure
        /// (R-009). Nothing is skipped by attribute, because the overload this replaces skipped
        /// nothing either and a hidden transcript is still a transcript.
        ///
        /// The skip applies to a directory named <paramref name="skipDirectoryName"/> at ANY depth,
        /// by not descending into it. This used to test only a file's immediate parent, so a file
        /// two levels under `subagents` -- the workflow journals at subagents\workflows\wf_*\
        /// journal.jsonl -- was scanned like a session; on this box those were 954 of the 1,042
        /// noise lines in one day's diagnostic log (N-agentflow-02). A blocked SUBAGENT is not a
        /// prompt the user can answer, whatever its depth.
        /// </summary>
        public static List<string> ActiveTranscripts(string root, double windowSeconds,
                                                     string skipDirectoryName, out int inaccessible)
        {
            inaccessible = 0;
            var found = new List<KeyValuePair<DateTime, string>>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return new List<string>();
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-windowSeconds);

            var listing = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = false,   // counted and continued past HERE; skipping in silence is the defect
                AttributesToSkip = 0,
                MatchType = MatchType.Win32,
            };
            var pending = new Stack<DirectoryInfo>();
            pending.Push(new DirectoryInfo(root));
            while (pending.Count > 0)
            {
                DirectoryInfo directory = pending.Pop();
                try
                {
                    foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos("*", listing))
                    {
                        DirectoryInfo child = entry as DirectoryInfo;
                        if (child != null)
                        {
                            if (!string.IsNullOrEmpty(skipDirectoryName)
                                && string.Equals(child.Name, skipDirectoryName,
                                                 StringComparison.OrdinalIgnoreCase))
                                continue;   // a blocked SUBAGENT is not a prompt the user can answer
                            pending.Push(child);
                            continue;
                        }
                        FileInfo file = entry as FileInfo;
                        if (file == null
                            || !file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                            continue;
                        // No try/catch around this the way the stat needed one: the value came with
                        // the enumeration, so reading it cannot fail. A file deleted since the scan
                        // yields its last known time rather than throwing, and the cursor that opens
                        // it afterwards already handles a file that is no longer there.
                        DateTime written = file.LastWriteTimeUtc;
                        if (written >= cutoff)
                            found.Add(new KeyValuePair<DateTime, string>(written, file.FullName));
                    }
                }
                catch (UnauthorizedAccessException) { inaccessible++; }
                catch (IOException) { }   // removed between listing its parent and listing it: nothing to miss
            }

            found.Sort((left, right) => right.Key.CompareTo(left.Key));
            var paths = new List<string>(found.Count);
            foreach (KeyValuePair<DateTime, string> entry in found) paths.Add(entry.Value);
            return paths;
        }

        /// <summary>
        /// Read one Claude transcript whole.
        ///
        /// Never throws. It also never returns null, despite what this comment used to claim:
        /// an unreadable file yields a session with SawAnyCall false, which downstream becomes
        /// AdapterSuspect rather than "skip". That distinction is deliberate -- "I understood
        /// none of this" is not the same answer as "everything is fine".
        ///
        /// This is now the COLD path. TranscriptCursor folds the same records incrementally and
        /// calls the same FoldClaudeRecord, so the two cannot drift: there is one implementation
        /// of what a record means, and the cursor only changes where the byte stream is cut.
        /// </summary>
        public static AgentSession ReadClaude(string path)
        {
            return ReadWhole(path, AgentClaude);
        }

        /// <summary>Read one Codex rollout whole. See ReadClaude: same contract, same fold.</summary>
        public static AgentSession ReadCodex(string path)
        {
            return ReadWhole(path, AgentCodex);
        }

        private static AgentSession ReadWhole(string path, string agent)
        {
            var state = new FoldState();
            foreach (string line in ReadLines(path))
            {
                JsonElement record;
                if (!TryParse(line, out record)) continue;
                if (agent == AgentCodex) FoldCodexRecord(record, state);
                else FoldClaudeRecord(record, state);
            }

            var session = new AgentSession
            {
                Agent = agent,
                SessionId = Path.GetFileNameWithoutExtension(path),
                Cwd = state.Cwd,
                Mode = state.Mode,
                Host = state.Host,
                CodexLimits = state.CodexLimits,
                SawAnyCall = state.SawAnyCall,
            };
            foreach (OutstandingCall call in state.Pending.Values) session.Outstanding.Add(call);
            foreach (OutstandingCall call in state.CompletedSinceSnapshot) session.NoteCompleted(call);
            try { session.LastWriteUtc = File.GetLastWriteTimeUtc(path); }
            catch (IOException) { session.LastWriteUtc = DateTime.UtcNow; }
            catch (UnauthorizedAccessException) { session.LastWriteUtc = DateTime.UtcNow; }
            return session;
        }

        /// <summary>
        /// Parse one record straight from its UTF-8 bytes and fold it, INSIDE the document's using.
        ///
        /// The cursor already holds each record as bytes. Its FoldLine used to decode them to a
        /// UTF-16 string, hand that to TryParse, which let JsonDocument.Parse(string) transcode it
        /// back to UTF-8 into a rented buffer and then CLONED the root so the element could leave
        /// the using -- three copies of every record on the poll worker, for a fold that reads a
        /// handful of strings and keeps no JsonElement at all (F057). Parsing the bytes and folding
        /// inside the using removes two of the three; what is left is the parser's own metadata.
        /// TryParse(string) stays for the whole-file reader, whose StreamReader hands it strings.
        ///
        /// A trailing CR is trimmed at the byte level, as the string path trimmed it; the parser
        /// would tolerate it as whitespace, so the trim only keeps a bare "\r" line from throwing
        /// its way to the same answer. The one behavioural difference is deliberate and small:
        /// invalid UTF-8 inside a record used to decode as U+FFFD and fold, and the byte parser
        /// refuses it, so the record is skipped as a torn line always was. Both agents write valid
        /// UTF-8. SelfCheckFoldEquivalence holds this path and the string path to one answer at
        /// every byte split of a fixture carrying two- and four-byte characters, on LF and on CRLF.
        /// </summary>
        internal static bool TryFoldBytes(byte[] buffer, int length, string agent, FoldState state)
        {
            if (buffer == null || state == null || length < 0 || length > buffer.Length) return false;
            while (length > 0 && buffer[length - 1] == (byte)'\r') length--;
            if (length == 0) return false;
            try
            {
                using (JsonDocument document =
                           JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, length)))
                {
                    JsonElement record = document.RootElement;
                    if (record.ValueKind != JsonValueKind.Object) return false;
                    if (agent == AgentCodex) FoldCodexRecord(record, state);
                    else FoldClaudeRecord(record, state);
                    return true;
                }
            }
            catch (JsonException)
            {
                return false;   // a torn final line while the agent is mid-write
            }
        }

        /// <summary>
        /// One Claude record, folded into the running state.
        ///
        /// The mode read comes BEFORE the message/content guard: a `permission-mode` record
        /// carries no message and no content, so reading the mode afterwards would never see
        /// one. It also carries NO timestamp -- its only keys are permissionMode, sessionId and
        /// type -- which is why the carry-forward is positional, by file order, and why anything
        /// that sorted records by time would drop every mode change on the floor. An incremental
        /// reader preserves that ordering for free, because append order IS file order.
        /// </summary>
        internal static void FoldClaudeRecord(JsonElement record, FoldState state)
        {
            string declared = GetString(record, "permissionMode");
            if (!string.IsNullOrEmpty(declared)) state.Mode = declared;

            string cwd = GetString(record, "cwd");
            if (!string.IsNullOrEmpty(cwd)) state.Cwd = cwd;

            // WHICH APP is driving the session (1.5.0). Read beside cwd, before the message guard, and
            // off every record rather than the first: measured 2026-10-06 over this box's 117 live-root
            // transcripts, it rides on user, assistant, attachment and system records alike, never on a
            // permission-mode record, and first appears on the third line in most files because a file
            // opens with records that carry none. Last writer wins, positionally, as cwd does, so a
            // session resumed in a different app is named by the app that resumed it. No file here
            // carried two values, so that rule is a reading of the format, not a measured case.
            string entry = GetString(record, "entrypoint");
            if (!string.IsNullOrEmpty(entry)) state.Host = entry;

            DateTime when;
            bool haveWhen = TryGetTimestamp(record, out when);

            JsonElement message;
            if (!record.TryGetProperty("message", out message)
                || message.ValueKind != JsonValueKind.Object) return;
            JsonElement content;
            if (!message.TryGetProperty("content", out content)
                || content.ValueKind != JsonValueKind.Array) return;

            foreach (JsonElement block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                string kind = GetString(block, "type");
                if (kind == "tool_use")
                {
                    state.SawAnyCall = true;
                    string id = GetString(block, "id");
                    if (string.IsNullOrEmpty(id)) continue;
                    JsonElement input;
                    string command = null, argument = null;
                    if (block.TryGetProperty("input", out input)
                        && input.ValueKind == JsonValueKind.Object)
                    {
                        command = GetString(input, "command");
                        argument = FirstAddressable(input);
                    }
                    state.Pending[id] = new OutstandingCall
                    {
                        Id = id,
                        Tool = GetString(block, "name") ?? "?",
                        Command = command,
                        Argument = argument,
                        StartedUtc = haveWhen ? when : DateTime.UtcNow,
                        Mode = state.Mode,
                    };
                }
                else if (kind == "tool_result")
                {
                    state.SawAnyCall = true;
                    // MOVED, not dropped. The call finished, so it is not blocking anyone -- and
                    // it is the raw material for the approval audit, because a call that
                    // completed without a prompt is a call the rules approved on the user's
                    // behalf. Dropping it here is why the module could only ever report what it
                    // STOPPED.
                    string id = GetString(block, "tool_use_id");
                    if (!string.IsNullOrEmpty(id)) state.Complete(id);
                }
            }
        }

        /// <summary>
        /// One Codex record, folded into the running state.
        ///
        /// turn_context names itself on the RECORD, and its payload carries no "type" at all, so
        /// it is dispatched before the payload-type switch, which would drop it on the null
        /// guard. The first version of this read payload.type and the fixture invented one no
        /// real rollout has, so the test agreed with the code and both were wrong. session_meta
        /// has the same shape and is dispatched the same way since 1.5.0; it was the one record
        /// the lesson had not reached.
        /// </summary>
        internal static void FoldCodexRecord(JsonElement record, FoldState state)
        {
            DateTime when;
            bool haveWhen = TryGetTimestamp(record, out when);

            JsonElement payload;
            if (!record.TryGetProperty("payload", out payload)
                || payload.ValueKind != JsonValueKind.Object) return;

            if (string.Equals(GetString(record, "type"), "turn_context", StringComparison.Ordinal))
            {
                // approval_policy, NOT collaboration_mode.mode. The latter also says "default"
                // while sitting beside approval_policy `never` and full disk access: Claude's
                // word for "ask me every time", meaning the opposite. Last writer wins, because
                // the policy is per turn.
                string seenPolicy = GetString(payload, "approval_policy");
                if (!string.IsNullOrEmpty(seenPolicy)) state.Mode = seenPolicy;
                return;
            }

            // session_meta names itself on the RECORD too, and the turn_context lesson above had not
            // reached it (found 2026-10-06, 1.5.0). It sat in the payload-type switch below as
            // `kind == "session_meta"`, and measured over this box's 71 rollouts not one session_meta
            // payload carries a "type", so the null guard dropped every one: Codex's cwd was never read,
            // and a Codex notice could never name its project folder. No fixture had a session_meta record
            // at all, so nothing noticed. Dispatched here now, on the record's own type.
            if (string.Equals(GetString(record, "type"), "session_meta", StringComparison.Ordinal))
            {
                string cwd = GetString(payload, "cwd");
                if (!string.IsNullOrEmpty(cwd)) state.Cwd = cwd;
                // The app, from `originator` and NOT from `source` (1.5.0). Measured the same day over the
                // same rollouts: the desktop app writes `originator: "Codex Desktop"` beside
                // `source: "vscode"`, the source a session inside VS Code writes, so a name taken from
                // source would call the desktop app VS Code, the one host the press reaches. The 60
                // subagent threads among them carry an object in source and codex_vscode in originator.
                string originator = GetString(payload, "originator");
                if (!string.IsNullOrEmpty(originator)) state.Host = originator;
                return;
            }

            string kind = GetString(payload, "type");
            if (kind == null) return;

            // The account's usage limits (1.10.0), on every token_count event. Last writer wins, positionally, as the mode
            // does: the newest record is the server's newest answer. A record whose rate_limits is null or missing leaves
            // the last reading standing. The token counts beside it are not read.
            if (string.Equals(kind, "token_count", StringComparison.Ordinal))
            {
                JsonElement limits;
                if (payload.TryGetProperty("rate_limits", out limits))
                {
                    CodexLimitReading reading = CodexLimits.Parse(limits,
                        haveWhen ? new DateTimeOffset(DateTime.SpecifyKind(when, DateTimeKind.Utc)) : DateTimeOffset.UtcNow);
                    if (reading != null) state.CodexLimits = reading;
                }
                return;
            }

            if (Contains(CodexCallTypes, kind))
            {
                state.SawAnyCall = true;
                string id = GetString(payload, "call_id");
                if (string.IsNullOrEmpty(id)) return;
                state.Pending[id] = new OutstandingCall
                {
                    Id = id,
                    Tool = GetString(payload, "name") ?? "?",
                    Command = null,
                    StartedUtc = haveWhen ? when : DateTime.UtcNow,
                    Mode = null,
                };
            }
            else if (Contains(CodexOutputTypes, kind))
            {
                state.SawAnyCall = true;
                string id = GetString(payload, "call_id");
                if (!string.IsNullOrEmpty(id)) state.Complete(id);
            }
        }
        private static readonly string[] AddressableKeys =
            { "file_path", "path", "notebook_path", "url", "pattern" };

        private static string FirstAddressable(JsonElement input)
        {
            foreach (string key in AddressableKeys)
            {
                string value = GetString(input, key);
                if (!string.IsNullOrEmpty(value)) return value;
            }
            return null;
        }

        private static bool Contains(string[] values, string candidate)
        {
            foreach (string value in values)
                if (string.Equals(value, candidate, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>Lines of a file that another process is appending to, right now.</summary>
        private static IEnumerable<string> ReadLines(string path)
        {
            StreamReader reader;
            try
            {
                // ReadWrite share: the agent holds this file open for append while we read it, and
                // a plain File.OpenText would fail with a sharing violation.
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                            FileShare.ReadWrite | FileShare.Delete);
                reader = new StreamReader(stream);
            }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }

            using (reader)
            {
                string line;
                while ((line = ReadLineSafely(reader)) != null)
                {
                    if (line.Length > 0) yield return line;
                }
            }
        }

        private static string ReadLineSafely(StreamReader reader)
        {
            try { return reader.ReadLine(); }
            catch (IOException) { return null; }
        }

        private static bool TryParse(string line, out JsonElement record)
        {
            record = default(JsonElement);
            try
            {
                using (JsonDocument document = JsonDocument.Parse(line))
                {
                    // Clone, because the element is only valid while the document lives.
                    record = document.RootElement.Clone();
                }
                return record.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
                return false;   // a torn final line while the agent is mid-write
            }
        }

        private static string GetString(JsonElement element, string name)
        {
            JsonElement value;
            if (!element.TryGetProperty(name, out value)) return null;
            if (value.ValueKind != JsonValueKind.String) return null;
            return value.GetString();
        }

        private static bool TryGetTimestamp(JsonElement record, out DateTime when)
        {
            when = default(DateTime);
            string text = GetString(record, "timestamp");
            if (string.IsNullOrEmpty(text)) return false;
            DateTime parsed;
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture,
                                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                                   out parsed))
                return false;
            when = parsed;
            return true;
        }
    }

    /// <summary>
    /// Which app a session runs in, in plain words, and whether auto-approve can reach it (1.5.0).
    ///
    /// AN ALLOWLIST, for the reason the prompt-header table in AgentFlowModule is one: the value comes
    /// off disk, and every name handed back is written HERE, so nothing read out of a transcript reaches
    /// a bubble or the log. A value this does not list names nothing, and the caller keeps the wording it
    /// used before it knew any app. An unlisted app is not guessed at, least of all from Codex's
    /// `source`, which says "vscode" for the desktop app too (see FoldCodexRecord).
    ///
    /// Keyed on the AGENT as well as the value, so a Claude transcript that somehow carried
    /// "codex_vscode" names nothing rather than the wrong app. Ordinal, because these are identifiers
    /// the agents write rather than words a person types: a respelling is a new value, and it names
    /// nothing until it is listed here.
    ///
    /// REACH is the press's, not a preference. Auto-approve presses over CDP into the VS Code webviews
    /// whose url carries the agent's extension id, and nowhere else. Claude desktop refuses to start
    /// with a debugging switch unless an Anthropic-signed token is present, and Codex desktop has no
    /// supported way to be given one (docs/IDEAS.md, idea 20, which keeps a desktop press in the
    /// background); the CLI and `codex exec` run in a terminal, which has no card to read. So the two
    /// VS Code rows are the only ones the press reaches, and a session in any other LISTED app is one
    /// the module has to say it cannot answer.
    /// </summary>
    public static class AgentHosts
    {
        public const string ClaudeDesktop = "Claude desktop";
        public const string ClaudeVsCode = "Claude Code in VS Code";
        public const string ClaudeCli = "Claude Code CLI";
        public const string CodexDesktop = "Codex desktop";
        public const string CodexVsCode = "Codex in VS Code";
        public const string CodexExec = "Codex exec";

        private sealed class Row
        {
            public readonly string Agent;
            public readonly string Raw;
            public readonly string Name;
            public readonly bool PressReaches;

            public Row(string agent, string raw, string name, bool pressReaches)
            {
                Agent = agent;
                Raw = raw;
                Name = name;
                PressReaches = pressReaches;
            }
        }

        // The raw values as each agent writes them, read on this box on 2026-10-06: Claude's
        // `entrypoint`, Codex's `session_meta.originator`.
        private static readonly Row[] Known =
        {
            new Row(TranscriptReader.AgentClaude, "claude-desktop", ClaudeDesktop, false),
            new Row(TranscriptReader.AgentClaude, "claude-vscode", ClaudeVsCode, true),
            new Row(TranscriptReader.AgentClaude, "cli", ClaudeCli, false),
            new Row(TranscriptReader.AgentCodex, "Codex Desktop", CodexDesktop, false),
            new Row(TranscriptReader.AgentCodex, "codex_vscode", CodexVsCode, true),
            new Row(TranscriptReader.AgentCodex, "codex_exec", CodexExec, false),
        };

        private static Row Find(string agent, string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            foreach (Row row in Known)
                if (string.Equals(row.Agent, agent, StringComparison.Ordinal)
                    && string.Equals(row.Raw, raw, StringComparison.Ordinal))
                    return row;
            return null;
        }

        /// <summary>The app's name for this agent and raw value, or null when it is not listed.</summary>
        public static string NameOf(string agent, string raw)
        {
            Row row = Find(agent, raw);
            return row == null ? null : row.Name;
        }

        /// <summary>The app a session runs in, by name, or null when its transcript has not named a
        /// listed one.</summary>
        public static string NameOf(AgentSession session)
        {
            return session == null ? null : NameOf(session.Agent, session.Host);
        }

        /// <summary>
        /// Is this session in a LISTED app the press cannot reach? False for an app nobody has
        /// listed, deliberately: "AgentFlow cannot answer prompts there" is a claim about a named
        /// place, and a session whose app is unknown keeps the wording it had before 1.5.0.
        /// </summary>
        public static bool BeyondThePress(AgentSession session)
        {
            Row row = session == null ? null : Find(session.Agent, session.Host);
            return row != null && !row.PressReaches;
        }

        /// <summary>
        /// Is this session in an app the screen sweep reads (a VS Code panel)? False for an app nobody has listed, so a
        /// session whose app is unknown is still judged by its transcript (N-audit-1106-108).
        /// </summary>
        public static bool ScreenReads(AgentSession session)
        {
            Row row = session == null ? null : Find(session.Agent, session.Host);
            return row != null && row.PressReaches;
        }

        /// <summary>
        /// The app a prompt read OFF THE SCREEN is in. The sweep visits only the VS Code webviews, so
        /// the answer is the agent's one row the press reaches, taken from the table rather than written
        /// a second time; null for an agent that has none.
        /// </summary>
        public static string OnScreen(string agent)
        {
            foreach (Row row in Known)
                if (row.PressReaches && string.Equals(row.Agent, agent, StringComparison.Ordinal))
                    return row.Name;
            return null;
        }
    }
}
