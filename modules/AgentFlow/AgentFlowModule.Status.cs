using System;
using System.Collections.Generic;
using System.Globalization;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentFlow
{
    /// <summary>
    /// The pane's Status card (1.7.0, the owner's request of 2026-10-16: "the same status type bar across the top of the
    /// module that shows Connection to VSCode with a green check or red x, ... how many sessions are currently running and
    /// what we know about the session limit"). Full width and pinned above every other card, as AI Brain's, Remembrance's,
    /// Fortunes' and Reminder's are. One Info row per fact, because the host colours an Info row green when it starts with
    /// ✓ and red when it starts with ✗, and only the connection row is a pass or a fail.
    ///
    /// Every row is rendered from state the poll worker already gathered: the pane is built on the UI thread, and this
    /// module measured what a probe there costs (273-285 ms with the port closed, 1.3.2).
    /// </summary>
    public sealed partial class AgentFlowModule
    {
        private const string GroupStatus = "Status";

        /// <summary>UI thread. The last scan's sessions, as a sentence.</summary>
        private string _sessionsLine = "";
        /// <summary>UI thread. The last panel read's census, as a sentence; empty when the panels could not be read.</summary>
        private string _panelsLine = "";
        /// <summary>UI thread. When the last tick's results arrived.</summary>
        private DateTimeOffset? _lastCheckedAt;
        /// <summary>UI thread. The last scan's Codex usage figures, as a sentence (1.10.0).</summary>
        private string _codexLine = "";

        private IEnumerable<SettingField> StatusFields()
        {
            // The card's flags are read from its FIRST field (host 1.1.6): full width, and sorted ahead of the unpinned
            // cards. "Recently auto-approved" is pinned too and follows, because pinned cards keep their schema order.
            yield return new SettingField
            {
                Id = "aboutStatusVsCode", Label = "Connection to VS Code", Kind = SettingKind.Info, Group = GroupStatus,
                FullWidth = true, PinTop = true,
            };
            yield return new SettingField { Id = "aboutStatusSessions", Label = "Agent sessions", Kind = SettingKind.Info, Group = GroupStatus };
            yield return new SettingField { Id = "aboutStatusPanels", Label = "VS Code panels", Kind = SettingKind.Info, Group = GroupStatus };
            yield return new SettingField { Id = "aboutStatusLimit", Label = "Session limit", Kind = SettingKind.Info, Group = GroupStatus };
            yield return new SettingField { Id = "aboutStatusCodex", Label = "Codex usage", Kind = SettingKind.Info, Group = GroupStatus };
            yield return new SettingField { Id = "aboutStatusAgentFlow", Label = "AgentFlow", Kind = SettingKind.Info, Group = GroupStatus };
        }

        private void AddStatusValues(Dictionary<string, string> values)
        {
            string mode = Mode;
            bool watching = AgentMode.Scans(mode);
            // SetupStatusLine starts the background probe when nothing is cached yet, so the next open has an answer.
            SetupStatusLine();
            values["aboutStatusVsCode"] = ConnectionLine(mode, _setupCache, _portAnswering, _panelReadable);
            values["aboutStatusSessions"] = !watching ? "Not watched: AgentFlow is Off."
                : _sessionsLine.Length > 0 ? _sessionsLine : "Waiting for the first check.";
            values["aboutStatusPanels"] = !watching ? "Not read: AgentFlow is Off."
                : _panelsLine.Length > 0 ? _panelsLine : "Not read: needs the connection above.";
            values["aboutStatusLimit"] = LimitStatusLine(watching, _limitLine, PauseAtLimit, PauseAtPercent);
            values["aboutStatusCodex"] = !watching ? "Not read: AgentFlow is Off."
                : _codexLine.Length > 0 ? _codexLine : "Waiting for the first check.";
            values["aboutStatusAgentFlow"] = "Mode: " + AgentMode.ToDisplay(mode)
                + (_lastCheckedAt.HasValue
                    ? " · last checked " + _lastCheckedAt.Value.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    : watching ? " · not checked yet" : "");
        }

        /// <summary>
        /// The connection row. ✓ only when VS Code's debugging port answers AND an agent panel could be read on the last
        /// look, because a port that answers into nothing readable is exactly the failure this module once shipped looking
        /// healthy with (2026-09-18). Pure, for the self-test.
        /// </summary>
        internal static string ConnectionLine(string mode, SetupReport report, bool portAnswering, bool panelReadable)
        {
            if (!AgentMode.Scans(mode)) return "✗ Not checked: AgentFlow is Off. Pick a mode below to connect.";
            if (report == null) return "Checking…";
            int port = report.Port;
            switch (report.State)
            {
                case SetupState.Listening:
                    if (!portAnswering)
                        return "✗ Port " + port.ToString(CultureInfo.InvariantCulture) + " stopped answering. Is VS Code still open?";
                    if (!panelReadable)
                        return "✗ Port " + port.ToString(CultureInfo.InvariantCulture)
                               + " answers, but no agent panel could be read. Open the Claude Code or Codex panel in VS Code.";
                    return "✓ Connected: port " + port.ToString(CultureInfo.InvariantCulture) + " answers and the agent panels can be read.";
                case SetupState.On:
                    return "✗ Not connected: set up, waiting for VS Code to restart.";
                case SetupState.Off:
                    return "✗ Not connected: VS Code is not set up. Press “" + EnableLabel + "”, then restart VS Code.";
                case SetupState.Inert:
                    return "✗ Not connected: the debugging port is set in a form VS Code ignores. See VSCode Enablement below.";
                case SetupState.OtherPort:
                    return "✗ Not connected: argv.json asks for a different port from the one AgentFlow reads. See VSCode Enablement below.";
                case SetupState.Unreadable:
                    return "✗ Not connected: argv.json is not a file AgentFlow will edit. See VSCode Enablement below.";
                default:
                    return "✗ Not connected: no argv.json found. Use “" + FindArgvLabel + "” below.";
            }
        }

        /// <summary>
        /// The sessions row, from the last scan: how many agent sessions wrote to their transcripts in the last
        /// <see cref="ActiveWindowSeconds"/>, by the app they run in, and how many are waiting on a prompt. Pure.
        /// </summary>
        internal static string SessionsLine(List<Detection> results)
        {
            return SessionsLine(results, true, true);
        }

        /// <summary>
        /// As above, saying which agent was not counted (N-audit-1106-107). A Watch switch that is off means the scan never
        /// read that agent's transcripts, so "None active" or a count without it was not a fact about it; the Codex usage
        /// row beside this one already said "Not read: Watch Codex is off." for the same situation. Pure.
        /// </summary>
        internal static string SessionsLine(List<Detection> results, bool watchClaude, bool watchCodex)
        {
            return SessionsLine(results, watchClaude, watchCodex, null);
        }

        /// <summary>
        /// As above, with the prompts this tick's screen read found on screen and nothing pressed, or null when the screen
        /// was not read (N-audit-1106-108, owner decision (A) with (B)'s wording as the fallback). The detector never
        /// returns Blocked for Claude outside its default mode or Codex under "never", so a count from the transcripts
        /// alone said "None waiting on a prompt." beside a prompt the same tick read off the screen. With a screen read,
        /// the sessions in a VS Code panel are counted from the screen and every other one from its transcript; without
        /// one, "None" is not claimed for the sessions in an auto mode, which nothing judged.
        /// </summary>
        internal static string SessionsLine(List<Detection> results, bool watchClaude, bool watchCodex, int? screenPrompts)
        {
            if (!watchClaude && !watchCodex) return "Not watched: Watch Claude Code and Watch Codex are both off.";
            string line = CountedSessionsLine(results, screenPrompts);
            if (!watchClaude) line += " Claude Code not counted: Watch Claude Code is off.";
            if (!watchCodex) line += " Codex not counted: Watch Codex is off.";
            return line;
        }

        private static string CountedSessionsLine(List<Detection> results, int? screenPrompts)
        {
            // The screen is authoritative for the sessions it reads (N-audit-1106-108): their prompts are counted once, from
            // the screen, and their transcripts neither add to it nor leave them unjudged.
            int waiting = screenPrompts.HasValue ? Math.Max(0, screenPrompts.Value) : 0;
            if (results == null || results.Count == 0)
            {
                // ...and that holds when no transcript is in the window at all (F-A12). Claude Code writes nothing while it waits
                // on a prompt, so a prompt left standing longer than the window has no transcript in it, and this returned before
                // the screen count was read: the row said only "None active" beside a prompt the same tick read off the screen,
                // which is the moment someone back from a break opens the card to see what is waiting.
                string none = "None active in the last " + ((int)(ActiveWindowSeconds / 60)).ToString(CultureInfo.InvariantCulture) + " minutes.";
                return waiting > 0 ? none + " " + WaitingClause(waiting, 0, true) : none;
            }
            var order = new List<string>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int unjudged = 0;
            foreach (Detection detection in results)
            {
                if (detection == null) continue;
                bool onScreen = screenPrompts.HasValue && AgentHosts.ScreenReads(detection.Session);
                if (!onScreen && detection.Outcome == DetectionOutcome.Blocked) waiting++;
                else if (!onScreen && detection.Outcome == DetectionOutcome.StoodDownAutoMode) unjudged++;
                string app = detection.Session == null ? null : AgentHosts.NameOf(detection.Session);
                if (app == null)
                    app = detection.Session != null && detection.Session.Agent == "codex" ? "Codex (app not named)" : "Claude Code (app not named)";
                int count;
                if (!counts.TryGetValue(app, out count)) order.Add(app);
                counts[app] = count + 1;
            }
            var parts = new List<string>();
            foreach (string app in order) parts.Add(counts[app].ToString(CultureInfo.InvariantCulture) + " " + app);
            return results.Count.ToString(CultureInfo.InvariantCulture) + " active in the last "
                   + ((int)(ActiveWindowSeconds / 60)).ToString(CultureInfo.InvariantCulture) + " minutes: "
                   + string.Join(", ", parts.ToArray()) + ". "
                   + WaitingClause(waiting, unjudged, screenPrompts.HasValue);
        }

        /// <summary>"N waiting on a prompt.", "None waiting on a prompt." only when every session was judged, and otherwise
        /// the "None" that names what was not (N-audit-1106-108). Pure.</summary>
        internal static string WaitingClause(int waiting, int unjudged, bool screenRead)
        {
            if (waiting > 0) return waiting.ToString(CultureInfo.InvariantCulture) + " waiting on a prompt.";
            if (unjudged <= 0) return "None waiting on a prompt.";
            return (screenRead ? "None waiting on screen in VS Code or that the transcripts can show; "
                               : "None waiting that the transcripts can show; ")
                   + unjudged.ToString(CultureInfo.InvariantCulture) + " in an auto mode"
                   + (screenRead ? " outside VS Code" : "") + (unjudged == 1 ? " is" : " are") + " not judged.";
        }

        /// <summary>The panels row, from the last panel read: Claude Code panels by state, and the Codex panels. Pure.</summary>
        internal static string PanelsLine(List<PanelUsage> claude, int codexPanels)
        {
            int open = 0, working = 0, subagents = 0;
            if (claude != null)
                foreach (PanelUsage panel in claude)
                {
                    if (panel == null || !panel.Reachable) continue;
                    open++;
                    if (panel.Subagents) subagents++;
                    else if (panel.Working) working++;
                }
            string line = open == 0 ? "No Claude Code panel open"
                : open.ToString(CultureInfo.InvariantCulture) + " Claude Code panel" + (open == 1 ? "" : "s") + ": "
                  + working.ToString(CultureInfo.InvariantCulture) + " working, "
                  + subagents.ToString(CultureInfo.InvariantCulture) + " with subagents working, "
                  + (open - working - subagents).ToString(CultureInfo.InvariantCulture) + " idle";
            return line + " · " + codexPanels.ToString(CultureInfo.InvariantCulture) + " Codex panel" + (codexPanels == 1 ? "" : "s") + ".";
        }

        /// <summary>
        /// The Codex usage row (1.10.0): what the live Codex sessions' rollouts last reported, by app and plan, and that
        /// none of it is acted on. From the scan, so it needs Watch Codex and not the debugging port. Pure.
        /// </summary>
        internal static string CodexStatusLine(List<Detection> results, bool watchCodex, DateTimeOffset now, bool pauseOn, int percent)
        {
            if (!watchCodex) return "Not read: Watch Codex is off.";
            int active = 0;
            if (results != null)
                foreach (Detection detection in results)
                    if (detection != null && detection.Session != null && detection.Session.Agent == TranscriptReader.AgentCodex) active++;
            if (active == 0)
                return "No Codex session active in the last " + ((int)(ActiveWindowSeconds / 60)).ToString(CultureInfo.InvariantCulture) + " minutes.";
            return CodexLimits.Describe(CodexLimits.FromSessions(results), active, now, LimitZone, pauseOn, percent);
        }

        /// <summary>The session-limit row: the last reading, and whether pause & resume is on. Pure.</summary>
        internal static string LimitStatusLine(bool watching, string reading, bool pauseOn, int percent)
        {
            string figure = !watching ? "Not read: AgentFlow is Off."
                : string.IsNullOrEmpty(reading) ? "Not read yet: needs the connection above."
                : reading;
            return figure + " Pause & resume: "
                   + (pauseOn ? "on, at " + percent.ToString(CultureInfo.InvariantCulture) + " %." : "off.");
        }
    }
}
