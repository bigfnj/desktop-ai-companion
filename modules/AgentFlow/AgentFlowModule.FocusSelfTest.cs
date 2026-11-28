using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.ModuleKit;

namespace DesktopAICompanion.AgentFlow
{
    public sealed partial class AgentFlowModule
    {
        /// <summary>
        /// 1.12.3, the owner's report of 2026-11-02 and the live failure of the press-time hold the same day: an agent card
        /// must not take focus from the card the user is working in, whether it is pressed or not. The guard install and
        /// removal, the press and the detection run for real, in chakra.dll against <see cref="FakeFocusPage"/>'s DOM
        /// model, behind FakeCdpServer; reads stay canned. Sweeps go through SweepOnce, the pairing OnTick runs, with
        /// GuardFocus set as the tick sets it. The focus paths are the ones Codex's audit traced: a Codex approval card's
        /// autofocus on mount, Claude Code's permission-clear refocus (100 ms after the card clears, ten seconds later on its
        /// diff path). Every "never left" check reads the page's focus log, so focus that left at any moment fails it.
        /// </summary>
        private static bool SelfCheckFocusHold(SelfTestProbe probe)
        {
            string why;
            using (FakeFocusPage probePage = FakeFocusPage.TryCreate(out why))
            {
                if (probePage == null)
                {
                    probe.Skip("(1.12.3) the focus checks run the guard and press expressions in Windows' chakra.dll JsRT, and "
                               + "it is not usable here: " + why);
                    return true;
                }
            }
            const string ClaudeCard = "{\"tool\":\"Bash\",\"header\":\"ls\",\"ext\":\"\",\"fp\":\"0badf00d\",\"card\":\"b0000001\","
                                      + "\"fresh\":false,\"options\":[\"Yes\",\"No\"],\"disabled\":[false,false]}";
            const string CodexCards = "{\"cards\":[{\"tool\":\"\",\"header\":\"\",\"ext\":\"\",\"fp\":\"0c0dec0d\",\"card\":\"\","
                                      + "\"fresh\":false,\"options\":[\"Deny\",\"Allow once\"],\"disabled\":[false,false]}],\"blind\":0}";
            string claudeMarker = CdpApprover.ClaudeTargetMarker, codexMarker = CdpApprover.CodexTargetMarker;
            SweepPass pass;

            // ---- (s1) a Codex approval card mounting on its own, no press: the owner's live failure -------------------------
            foreach (bool guard in new[] { true, false })
            {
                using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
                {
                    page.AddFrame("A", "claude", "none");
                    page.AddFrame("C", "codex", "none");
                    page.UserIn("A");
                    using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                                  FocusTarget(page, "C", codexMarker, "none") }))
                    {
                        FocusSweep(server, true, guard, out pass);
                        page.MountCard("C");
                        string state = page.State();
                        if (guard)
                            probe.Check("WITNESS (1.12.3) with the guard on, a Codex approval card that mounts on its own and "
                                        + "autofocuses its button, with no press anywhere, leaves focus in the user's card ("
                                        + FocusBrief(state) + ")",
                                FocusStr(state, null, "focused") == "A" && FocusBool(state, "A", "inputActive")
                                && FocusStr(state, null, "log") == "" && FocusBool(state, "C", "hold"));
                        else
                            probe.Check("(1.12.3) ...and with it off, as in 1.12.2, the same mount takes focus: the case is real ("
                                        + FocusBrief(state) + ")",
                                FocusStr(state, null, "focused") == "C" && FocusStr(state, null, "log") == "C"
                                && !FocusBool(state, "C", "hold") && !FocusBool(state, "C", "patched"));
                    }
                }
            }

            // ---- (s2) Claude Code's card clearing on its own, no press: its 100 ms refocus is held ---------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "none");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.ClearCard("B");
                    page.Advance(300);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) Claude Code's composer refocus 100 ms after a card clears on its own, no press, "
                                + "is held (" + FocusBrief(state) + ")",
                        FocusStr(state, null, "focused") == "A" && FocusStr(state, null, "log") == "" && FocusBool(state, "B", "hold"));
                }
            }

            // ---- (a) a press: synchronous, 50 ms, select() and the permission-clear refocus all held; the guard stays ---------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "sync,timeout,select,effect");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, ClaudeCard) }))
                {
                    string note = FocusSweep(server, true, true, out pass);
                    page.Pump();
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) a press in a card the user is not in leaves focus in the user's card: the card's "
                                + "synchronous, 50 ms, select() and 100 ms permission-clear focus were all held, and focus never "
                                + "left (" + FocusBrief(state) + ")",
                        FocusStr(state, null, "focused") == "A" && FocusBool(state, "A", "inputActive") && FocusStr(state, null, "log") == "");
                    probe.Check("(1.12.3) ...and the approval still happened, once, with no detection line (" + (note ?? "<no note>") + ")",
                        pass.PressedAny && FocusInt(state, "B", "approved") == 1 && note != null
                        && note.IndexOf("auto-approve clicked", StringComparison.Ordinal) >= 0
                        && note.IndexOf(CdpApprover.FocusMovedNote, StringComparison.Ordinal) < 0);
                    page.Advance(5000);
                    string after = page.State();
                    probe.Check("WITNESS (1.12.3) the guard stands after the press and after its card has gone: no settle, no cap, "
                                + "and the webview shell's realm is never touched (" + FocusBrief(after) + ")",
                        FocusBool(after, "B", "hold") && FocusBool(after, "B", "patched") && FocusBool(after, "A", "hold")
                        && !FocusBool(after, "B", "shellGuard") && !FocusBool(after, "B", "shellTouched"));
                }
            }

            // ---- (a2) Claude's diff path: the card clears ten seconds after the press ------------------------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "diff");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, ClaudeCard) }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.Advance(10500);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) Claude's diff path: the card clears ten seconds after the press and the composer "
                                + "focus 100 ms later is held; focus never left the user's card (" + FocusBrief(state) + ")",
                        pass.PressedAny && FocusStr(state, null, "log") == "" && FocusStr(state, null, "focused") == "A");
                }
            }

            // ---- (b) the user IS in the card: their own focus works, and leaving keeps the card's later focus held ---------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "sync,late,effect");
                page.UserIn("B");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, ClaudeCard) }))
                {
                    FocusSweep(server, true, true, out pass);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) in the card the user is in, the guard is on and the card's own focus call made "
                                + "while the card has focus goes through (" + FocusBrief(state) + ")",
                        pass.PressedAny && FocusBool(state, "B", "hold") && FocusStr(state, null, "focused") == "B"
                        && FocusBool(state, "B", "inputActive") && FocusStr(state, null, "log") == "B");
                    page.UserType("B");
                    page.UserPointer("A");
                    page.Advance(700);
                    string left = page.State();
                    probe.Check("WITNESS (1.12.3) the user types in the card and then leaves it: the card's focus 600 ms after the "
                                + "press is held, and the user stays where they went (" + FocusBrief(left) + ")",
                        FocusStr(left, null, "focused") == "A" && FocusStr(left, null, "log") == "B,user:A");
                }
            }
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "late,effect");
                page.UserIn("B");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, ClaudeCard) }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.UserKeyTo("B", "A");
                    page.Advance(700);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) the user leaves the card by keyboard alone: its focus 600 ms after the press is "
                                + "held (" + FocusBrief(state) + ")",
                        pass.PressedAny && FocusStr(state, null, "focused") == "A" && FocusStr(state, null, "log") == "user:A");
                }
            }

            // ---- (s4) the user switches to a guarded card through VS Code: the card's calls then go through ---------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "none");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.Run("__page.frames['B'].inner.focus(); __page.frames['B'].input.focus(); 'ok'");
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) switching to a guarded card through VS Code (the host focuses its frame, an "
                                + "unwrapped path) lets the card's own focus call through afterwards (" + FocusBrief(state) + ")",
                        FocusBool(state, "B", "hold") && FocusStr(state, null, "focused") == "B" && FocusBool(state, "B", "inputActive")
                        && FocusStr(state, null, "log") == "B,B");
                }
            }

            // ---- (c) idempotent across sweeps, and removal restores every realm exactly --------------------------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "none");
                page.UserIn(null);
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.Run("__page.firstWrapper = __page.frames['B'].inner.HTMLElement.prototype.focus; 'ok'");
                    FocusSweep(server, true, true, out pass);
                    FocusSweep(server, true, true, out pass);
                    string same = page.Run("String(__page.firstWrapper === __page.frames['B'].inner.HTMLElement.prototype.focus)");
                    string installed = page.State();
                    int removed = CdpApprover.RemoveFocusGuard(server.Port, 1500);
                    string after = page.State();
                    probe.Check("WITNESS (1.12.3) a sweep's install is a no-op where the guard stands: three sweeps, one wrapper ("
                                + same + ", " + FocusBrief(installed) + ")",
                        same == "true" && FocusBool(installed, "A", "hold") && FocusBool(installed, "B", "hold"));
                    probe.Check("WITNESS (1.12.3) removing the guard puts the exact original focus and select methods back in every "
                                + "panel's realm, with no listener left (" + removed.ToString(CultureInfo.InvariantCulture) + " removed, "
                                + FocusBrief(after) + ")",
                        removed == 2 && FocusBool(after, "A", "exact") && FocusBool(after, "B", "exact")
                        && !FocusBool(after, "A", "hold") && !FocusBool(after, "B", "hold")
                        && FocusInt(after, "A", "listeners") == 0 && FocusInt(after, "B", "listeners") == 0);
                }
            }

            // ---- (r) a reloaded page lost its wrappers: the next sweep puts them back ----------------------------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "none");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.ReloadFrame("B");
                    string reloaded = page.State();
                    FocusSweep(server, true, true, out pass);
                    page.ClearCard("B");
                    page.Advance(300);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) a page reloaded without its guard gets it back at the next sweep, and its refocus "
                                + "is held again (" + FocusBrief(reloaded) + " then " + FocusBrief(state) + ")",
                        !FocusBool(reloaded, "B", "hold") && FocusBool(state, "B", "hold")
                        && FocusStr(state, null, "focused") == "A" && FocusStr(state, null, "log") == "");
                }
            }

            // ---- (d) detection: a focus no in-page guard reaches is reported, and nothing is moved back -----------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "reveal");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, ClaudeCard) }))
                {
                    string note = FocusSweep(server, true, true, out pass);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) a focus no in-page guard reaches (an extension's reveal) is reported on the press's "
                                + "one log line, and AgentFlow moves nothing back (" + FocusBrief(state) + "; " + (note ?? "<no note>") + ")",
                        pass.PressedAny && FocusInt(state, "B", "approved") == 1 && FocusStr(state, null, "log") == "B"
                        && FocusStr(state, null, "focused") == "B"
                        && note != null && note.IndexOf("; " + CdpApprover.FocusMovedNote, StringComparison.Ordinal) > 0);
                }
            }

            // ---- (d2) presses while the user works in another panel: one wait, after the sweep (N-audit-1106-111) -------------
            // Each press made while another panel had focus slept FocusCheckAfterMs inside the sweep's open connection, whose
            // lifetime is four timeouts: six seconds at the tick's 1500 ms, passed here as the tick passes it. Ten Codex cards
            // in two panels, pressed while the user is in panel A, took the sweep past it, and the attach of the panel listed
            // after them threw: "could not finish". E is that panel. The wait is counted through the pass's seam.
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "none");
                page.AddFrame("D", "codex", "none");
                page.AddFrame("E", "codex", "none");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "C", codexMarker, CodexCardsOf("c", 5)),
                                                              FocusTarget(page, "D", codexMarker, CodexCardsOf("d", 5)),
                                                              FocusTarget(page, "E", codexMarker, "none") }))
                {
                    var waits = new List<int>();
                    string note = FocusSweep(server, 1500, ms => waits.Add(ms), out pass);
                    string state = page.State();
                    probe.Check("(N-audit-1106-111) ten Codex cards in two panels, pressed while the user works in a third, all "
                                + "finish inside the sweep's connection: no 'could not finish', ten press lines ("
                                + pass.PressNotes.Count.ToString(CultureInfo.InvariantCulture) + "; " + (note ?? "<no note>") + ")",
                        note != null && note.IndexOf("could not finish", StringComparison.Ordinal) < 0 && pass.PressNotes.Count == 10
                        && FocusInt(state, "C", "approved") == 5 && FocusInt(state, "D", "approved") == 5);
                    probe.Check("(N-audit-1106-111) ...and the look at where focus went waits once for the sweep, after it, not "
                                + "once per press (" + string.Join(",", waits.ConvertAll(ms => ms.ToString(CultureInfo.InvariantCulture)).ToArray()) + ")",
                        waits.Count == 1 && waits[0] == CdpApprover.FocusCheckAfterMs);
                    probe.Check("WITNESS (N-audit-1106-111) focus never left the user's panel, and no press says it did ("
                                + FocusBrief(state) + ")",
                        FocusStr(state, null, "focused") == "A" && FocusStr(state, null, "log") == ""
                        && note != null && note.IndexOf(CdpApprover.FocusMovedNote, StringComparison.Ordinal) < 0);
                }
            }

            // ---- (d3) the Codex queue case: a later press in the same panel keeps the earlier press's record (N-audit-1106-111)
            // The look is made after the sweep, so a second press in the pressed panel comes first. Focus moved there with the
            // first press, so the second found it already there and queued no look of its own; with one record slot per
            // window it overwrote the first press's, whose look then read 'other' and the move went unsaid.
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "reveal");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "C", codexMarker, CodexCardsOf("e", 2)) }))
                {
                    FocusSweep(server, 4000, ms => { }, out pass);
                    string state = page.State();
                    probe.Check("(N-audit-1106-111) a press that took focus is still reported after a later press in the same "
                                + "panel: the look finds its own act among the panel's (" + string.Join(" | ", pass.PressNotes.ToArray()) + ")",
                        pass.PressNotes.Count == 2 && FocusInt(state, "C", "approved") == 2 && FocusStr(state, null, "focused") == "C"
                        && pass.PressNotes[0].EndsWith("; " + CdpApprover.FocusMovedNote, StringComparison.Ordinal)
                        && pass.PressNotes[1].IndexOf(CdpApprover.FocusMovedNote, StringComparison.Ordinal) < 0);
                }
            }

            // ---- (d4) one move is one line: two looks in one panel answer about the same moment (N-audit-1106-111) ------------
            // Both presses are made while the user is in panel A; focus reaches C only after both, as the look is on its way.
            // The look goes to C's later press alone, which is the press focus moved after.
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "none");
                page.UserIn("A");
                bool moved = false;
                Action<string> beforeLook = expression =>
                {
                    if (moved || expression.IndexOf("'was-focused'", StringComparison.Ordinal) < 0) return;
                    moved = true;
                    page.Run("__page.focusTo(__page.frames['C'].inner, __page.frames['C'].input); 'ok'");
                };
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "C", codexMarker, CodexCardsOf("f", 2), beforeLook) }))
                {
                    FocusSweep(server, 4000, ms => { }, out pass);
                    probe.Check("(N-audit-1106-111) focus that reached a panel after two presses there is said once, on the later "
                                + "press's line (" + string.Join(" | ", pass.PressNotes.ToArray()) + ")",
                        moved && pass.PressNotes.Count == 2
                        && pass.PressNotes[0].IndexOf(CdpApprover.FocusMovedNote, StringComparison.Ordinal) < 0
                        && pass.PressNotes[1].EndsWith("; " + CdpApprover.FocusMovedNote, StringComparison.Ordinal));
                }
            }

            // ---- (e) the user's own choice of the pressed card stays theirs --------------------------------------------------------
            for (int schedule = 1; schedule <= 4; schedule++)
            {
                using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
                {
                    page.AddFrame("A", "claude", "none");
                    page.AddFrame("B", "claude", "none");
                    page.UserIn("A");
                    bool chosen = false;
                    Action<string> beforeAct = expression =>
                    {
                        if (schedule != 2 || chosen || expression.IndexOf("b.click()", StringComparison.Ordinal) < 0) return;
                        chosen = true;
                        page.UserPointer("B");
                    };
                    using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                                  FocusTarget(page, "B", claudeMarker, ClaudeCard, beforeAct) }))
                    {
                        string note = null;
                        SweepPass sweepPass = null;
                        Task sweep = Task.Run(() => { note = FocusSweep(server, true, true, out sweepPass); });
                        var waited = Stopwatch.StartNew();
                        while (FocusInt(page.State(), "B", "approved") < 1 && waited.ElapsedMilliseconds < 3000) Thread.Sleep(20);
                        if (schedule == 1) page.UserPointer("B");
                        if (schedule == 3) page.UserKeyTo("A", "B");
                        if (schedule == 4) page.Run("__page.frames['B'].inner.focus(); 'ok'");
                        sweep.Wait(10000);
                        page.Advance(CdpApprover.FocusCheckAfterMs);
                        string state = page.State();
                        string expectLog = schedule == 4 ? "B" : "user:B";
                        string[] names = { "", "a pointer press in the pressed card after the act",
                                           "a pointer press in the pressed card BEFORE the act, while the press was attaching",
                                           "leaving the user's panel for the pressed card by keyboard alone",
                                           "choosing the pressed card through VS Code itself" };
                        probe.Check("WITNESS (1.12.3) the user's own choice of the pressed card stays theirs: " + names[schedule]
                                    + " leaves them there, and nothing moves them back (" + FocusBrief(state) + "; " + (note ?? "<no note>") + ")",
                            sweep.IsCompleted && sweepPass != null && sweepPass.PressedAny && FocusStr(state, null, "focused") == "B"
                            && FocusStr(state, null, "log") == expectLog);
                        if (schedule == 2)
                            probe.Check("(1.12.3) ...and a press that found the user already in the card writes no detection line ("
                                        + (note ?? "<no note>") + ")",
                                note != null && note.IndexOf(CdpApprover.FocusMovedNote, StringComparison.Ordinal) < 0);
                    }
                }
            }

            // ---- (e5) the user's entry through a dropdown that prevents native focus is let through -----------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "none");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "C", codexMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.UserPressNoFocus("C");
                    page.Advance(100);
                    string entered = page.State();
                    probe.Check("WITNESS (1.12.3) with the card guarded, the user's own press on a dropdown that prevents native "
                                + "focus still enters the card: the menu's focus 50 ms later goes through (" + FocusBrief(entered) + ")",
                        FocusBool(entered, "C", "hold") && FocusStr(entered, null, "focused") == "C" && FocusStr(entered, null, "log") == "C");
                    page.UserPointer("A");
                    page.Advance(CdpApprover.FocusGestureMs);
                    page.Run("__page.frames['C'].input.focus(); 'ok'");
                    string later = page.State();
                    probe.Check("WITNESS (1.12.3) ...and once the gesture allowance has passed, a background focus in that card is "
                                + "held again (" + FocusBrief(later) + ")",
                        FocusBool(later, "C", "hold") && !FocusBool(later, "C", "allowing")
                        && FocusStr(later, null, "focused") == "A" && FocusStr(later, null, "log") == "C,user:A");
                }
            }

            // ---- (e6) a press the card's own script dispatches opens nothing (N-agentflow-focus-01) --------------------------
            // The allowance opens only on a TRUSTED press. A page can dispatch pointerdown and mousedown itself, and those
            // arrive with isTrusted false, so without the test a card could open the one-second window for itself and
            // focus whatever it liked inside it. (e5) above is this check's positive control: the same mount and focus
            // after the user's own press goes through.
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "none");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "C", codexMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.ScriptPressNoFocus("C");
                    page.Advance(100);
                    string forged = page.State();
                    probe.Check("(N-agentflow-focus-01) a pointer press the card's own script dispatches opens no gesture allowance, "
                                + "and the menu's focus 50 ms later is held (" + FocusBrief(forged) + ")",
                        FocusBool(forged, "C", "hold") && !FocusBool(forged, "C", "allowing")
                        && FocusStr(forged, null, "focused") == "A" && FocusStr(forged, null, "log") == "");
                }
            }

            // ---- (h) detection answers only for its own press ------------------------------------------------------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("B", "claude", "reveal");
                page.UserIn(null);
                string acted = page.EvaluateAs("B", CdpApprover.BuildClaudeClick(0, "Yes", "press-y"));
                string probeX = page.EvaluateAs("B", CdpApprover.FocusMovedForSelfTest("press-x"));
                string probeY = page.EvaluateAs("B", CdpApprover.FocusMovedForSelfTest("press-y"));
                probe.Check("WITNESS (1.12.3) the pressed panel's record answers only for its own press: another press's id is "
                            + "'other', its own is 'moved' (" + acted + ", " + probeX + ", " + probeY + ")",
                    acted == "clicked" && probeX == "other" && probeY == "moved");
            }

            // ---- (f) a Codex press, its follow-on card's autofocus, and the Codex transport rule by behaviour ----------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "sync,timeout,nextcard");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "C", codexMarker, CodexCards) }))
                {
                    FocusSweep(server, true, true, out pass);
                    page.Pump();
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) a Codex press holds the card's synchronous and 50 ms focus and the follow-on "
                                + "card's autofocus on mount; focus never left the user's card (" + FocusBrief(state) + ")",
                        pass.PressedAny && FocusInt(state, "C", "approved") == 1 && FocusStr(state, null, "log") == ""
                        && FocusStr(state, null, "focused") == "A" && FocusBool(state, "C", "hold"));
                    page.UserPressNoFocus("C");
                    page.UserEscape("C");
                    string keys = page.State();
                    probe.Check("WITNESS (1.12.3) the Codex clicker builds and dispatches no key, and the guard's input observer only "
                                + "listens: the user's trusted press is observed (the gesture allowance opens) and neither it nor a "
                                + "trusted Escape is prevented or stopped (" + FocusBrief(keys) + ")",
                        FocusInt(keys, null, "keysBuilt") == 0 && FocusInt(keys, null, "keysSent") == 0
                        && FocusInt(keys, null, "keyActions") == 0 && FocusBool(keys, "C", "allowing"));
                }
            }

            // ---- (g) the session-limit send into a guarded panel ------------------------------------------------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("S", "chat", "sync,timeout");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "S", claudeMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    string result = CdpApprover.SendPause(server.Port, "S", "pause for the limit", 1500, 0);
                    page.Advance(200);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) the session-limit send into a guarded panel: the panel's focus calls while it "
                                + "types and presses Enter are held (" + result + ", " + FocusBrief(state) + ")",
                        result == "accepted" && FocusStr(state, "S", "sent") == "pause for the limit" && FocusStr(state, null, "log") == ""
                        && FocusStr(state, null, "focused") == "A");
                }
            }

            // ---- (L) the lease: renewed on every sweep's read, lapses exactly when nobody renews it ---------------------------
            int lease = CdpApprover.FocusGuardLeaseMs(10);
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "none");
                page.UserIn("A");
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, "none") }))
                {
                    FocusSweep(server, true, true, out pass);
                    int evaluations = server.EvaluateCount;
                    page.Advance(lease - 20000);
                    FocusSweep(server, true, true, out pass);
                    int renewalCost = server.EvaluateCount - evaluations;
                    page.Advance(lease - 20000);
                    page.ClearCard("B");
                    page.Advance(300);
                    string renewed = page.State();
                    probe.Check("WITNESS (1.12.3) every sweep renews the lease on the read it already sends: past the first lease, "
                                + "inside the renewed one, the card's refocus is still held, and a sweep costs one evaluate per panel ("
                                + renewalCost.ToString(CultureInfo.InvariantCulture) + "; " + FocusBrief(renewed) + ")",
                        renewalCost == 2 && FocusBool(renewed, "B", "hold") && FocusStr(renewed, null, "focused") == "A"
                        && FocusStr(renewed, null, "log") == "");
                    page.Advance(lease);
                    string lapsed = page.State();
                    page.Run("__page.frames['B'].input.focus(); 'ok'");
                    string after = page.State();
                    probe.Check("WITNESS (1.12.3) a guard nobody renews lapses on its own within one lease, restoring exactly: the "
                                + "original methods back, no listener or timer left, and a background focus goes through again ("
                                + FocusBrief(lapsed) + " then " + FocusBrief(after) + ")",
                        !FocusBool(lapsed, "A", "hold") && !FocusBool(lapsed, "B", "hold") && FocusBool(lapsed, "A", "exact")
                        && FocusBool(lapsed, "B", "exact") && FocusInt(lapsed, "B", "listeners") == 0
                        && FocusInt(lapsed, null, "timers") == 0 && FocusStr(after, null, "focused") == "B");
                }
            }
            // With the page's timers stalled, the first call past the lease stops suppressing and restores exactly itself.
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("B", "claude", "none");
                page.UserIn(null);
                string installed = page.EvaluateAs("B", CdpApprover.FocusGuardInstall(60000));
                page.Run("__page.timers = []; 'ok'");
                page.Advance(61000);
                page.Run("__page.frames['B'].input.focus(); 'ok'");
                string state = page.State();
                probe.Check("WITNESS (1.12.3) with the page's timers stalled, the first call past the lease goes through and takes "
                            + "the guard out itself, exactly (" + installed + ", " + FocusBrief(state) + ")",
                    installed == "installed" && FocusStr(state, null, "focused") == "B" && !FocusBool(state, "B", "hold")
                    && FocusBool(state, "B", "exact") && FocusInt(state, "B", "listeners") == 0);
            }

            // ---- (m) the module: the setting, the off path, Shutdown ---------------------------------------------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            using (var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("agentflow-focus"))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "none");
                page.UserIn(null);
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"),
                                                              FocusTarget(page, "B", claudeMarker, "none") }))
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    AgentFlowModule module = SpeakingModule(host, storage, AgentMode.AutoApprove);
                    module._settings.Set(SettingCdpPort, server.Port.ToString(CultureInfo.InvariantCulture));
                    bool wantedByDefault = module.FocusGuardWanted;
                    module._settings.Set(SettingFocusGuard, "false");
                    bool wantedWhenOff = module.FocusGuardWanted;
                    probe.Check("WITNESS (1.12.3) the guard is wanted by default while approving, and not once the setting is "
                                + "off (" + wantedByDefault + ", " + wantedWhenOff + ")",
                        wantedByDefault && !wantedWhenOff);

                    // The off path, as the tick runs it: installed by a guarded sweep, then the setting turned off.
                    module._settings.Set(SettingFocusGuard, "true");
                    FocusSweep(server, true, module.FocusGuardWanted, out pass);
                    module._focusGuardOn = true;
                    string installed = page.State();
                    module._settings.Set(SettingFocusGuard, "false");
                    int removed = module.SyncFocusGuard(module.CdpPort, module.FocusGuardWanted);
                    string off = page.State();
                    probe.Check("WITNESS (1.12.3) turning the setting off takes the guard out of every panel, exactly ("
                                + removed.ToString(CultureInfo.InvariantCulture) + " removed, " + FocusBrief(off) + ")",
                        FocusBool(installed, "A", "hold") && FocusBool(installed, "B", "hold") && removed == 2
                        && FocusBool(off, "A", "exact") && FocusBool(off, "B", "exact"));
                    FocusSweep(server, true, module.FocusGuardWanted, out pass);
                    string offSweep = page.State();
                    probe.Check("(1.12.3) ...and with it off a sweep installs nothing, as in 1.12.2 (" + FocusBrief(offSweep) + ")",
                        !FocusBool(offSweep, "A", "hold") && !FocusBool(offSweep, "B", "patched"));

                    // Shutdown, with the guard standing.
                    module._settings.Set(SettingFocusGuard, "true");
                    FocusSweep(server, true, module.FocusGuardWanted, out pass);
                    module._focusGuardOn = true;
                    int shutdownCaller = Environment.CurrentManagedThreadId;
                    module.Shutdown();
                    // ---- lane bl/d ---- N-audit-1106-093: the removal runs on a worker, not on Shutdown's caller's thread.
                    System.Threading.Tasks.Task removal = module.ShutdownGuardRemovalForSelfTest;
                    bool removalDone = removal != null && removal.Wait(TimeSpan.FromSeconds(20));
                    int removalThread = module.ShutdownGuardRemovalThreadForSelfTest;
                    probe.Check("(N-audit-1106-093) Shutdown hands the guard's removal to a worker, off its caller's thread (" +
                                (removal == null ? "no worker" : (removalDone ? "finished" : "not finished") +
                                 (removalThread != 0 && removalThread != shutdownCaller ? " on a worker" : " on the caller's thread")) + ")",
                        removal != null && removalDone && removalThread != 0 && removalThread != shutdownCaller);
                    string shut = page.State();
                    probe.Check("WITNESS (1.12.3) Shutdown takes the standing guard out of every panel, exactly (" + FocusBrief(shut) + ")",
                        FocusBool(shut, "A", "exact") && FocusBool(shut, "B", "exact")
                        && !FocusBool(shut, "A", "hold") && !FocusBool(shut, "B", "hold")
                        && FocusInt(shut, "A", "listeners") == 0 && FocusInt(shut, "B", "listeners") == 0);

                    // A late install after Shutdown (a sweep that was already on its way) and a removal that failed both lapse
                    // within one lease: the cleanup fallback.
                    FocusSweep(server, true, true, out pass);
                    string late = page.State();
                    page.Advance(lease + 1000);
                    string lateLapsed = page.State();
                    probe.Check("WITNESS (1.12.3) a guard installed after Shutdown lapses within one lease, exactly ("
                                + FocusBrief(late) + " then " + FocusBrief(lateLapsed) + ")",
                        FocusBool(late, "A", "hold") && !FocusBool(lateLapsed, "A", "hold") && !FocusBool(lateLapsed, "B", "hold")
                        && FocusBool(lateLapsed, "A", "exact") && FocusBool(lateLapsed, "B", "exact"));
                }
            }
            // A removal that fails (the panel does not answer) leaves the guard; it lapses within one lease, and the degraded
            // line names a panel whose install failed, once.
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            using (var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("agentflow-focus-lapse"))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "none");
                page.UserIn(null);
                var targetA = FocusTarget(page, "A", claudeMarker, "none");
                using (var server = new FakeCdpServer(new[] { targetA, FocusTarget(page, "C", codexMarker, "none") }))
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    AgentFlowModule module = SpeakingModule(host, storage, AgentMode.AutoApprove);
                    module._settings.Set(SettingCdpPort, server.Port.ToString(CultureInfo.InvariantCulture));
                    FocusSweep(server, true, true, out pass);
                    module._focusGuardOn = true;
                    targetA.RefuseAttach = true;
                    module._settings.Set(SettingFocusGuard, "false");
                    module.SyncFocusGuard(module.CdpPort, module.FocusGuardWanted);
                    targetA.RefuseAttach = false;
                    string failedRemoval = page.State();
                    page.Advance(lease + 1000);
                    string lapsed = page.State();
                    probe.Check("WITNESS (1.12.3) a removal that failed leaves the guard only until its lease lapses, then it is "
                                + "gone exactly (" + FocusBrief(failedRemoval) + " then " + FocusBrief(lapsed) + ")",
                        FocusBool(failedRemoval, "A", "hold") && !FocusBool(failedRemoval, "C", "hold")
                        && !FocusBool(lapsed, "A", "hold") && FocusBool(lapsed, "A", "exact"));

                    page.Run("__page.freezeFocus('C'); 'ok'");
                    var ticket = new FocusGuardTicket { LeaseMs = lease };
                    FocusSweep(server, true, ticket, out pass);
                    module.LogFocusGuardOutcome(ticket);
                    module.LogFocusGuardOutcome(ticket);
                    string expected = FocusGuardDegradedNote(CdpApprover.AgentCodex);
                    string state = page.State();
                    probe.Check("WITNESS (1.12.3) a panel where the guard could not be installed is reported once as not protected, "
                                + "naming its agent, while the others are guarded ("
                                + CountLoggedContaining(host.LoggedLines, "is not protected from taking focus").ToString(CultureInfo.InvariantCulture)
                                + " line(s); " + FocusBrief(state) + ")",
                        ticket.Failed.Count == 1 && ticket.Failed[0].Key == "C" && ticket.Installed.Contains("A")
                        && CountLoggedContaining(host.LoggedLines, "is not protected from taking focus") == 1
                        && CountLoggedContaining(host.LoggedLines, expected) == 1
                        && FocusBool(state, "A", "hold") && !FocusBool(state, "C", "hold"));
                }
            }
            // ---- (V) a guard from another build is replaced, never renewed (round 6) ------------------------------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("B", "claude", "none");
                page.UserIn(null);
                string legacy = page.EvaluateAs("B", CdpApprover.LegacyRound4GuardInstall);
                string legacyState = page.State();
                string current = page.EvaluateAs("B", CdpApprover.FocusGuardInstall(60000));
                string version = page.Run("String(__page.frames['B'].inner.__agentflowFocusGuard && __page.frames['B'].inner.__agentflowFocusGuard.version)");
                page.Advance(61000);
                string lapsed = page.State();
                probe.Check("WITNESS (1.12.3) a round-4 guard (no version, no lease) found by this build is removed exactly and "
                            + "replaced by a leased one, which lapses after one lease with no renewal, restoring everything ("
                            + legacy + ", " + current + ", version " + version + "; " + FocusBrief(lapsed) + ")",
                    legacy == "installed" && FocusBool(legacyState, "B", "hold") && current == "installed"
                    && version == CdpApprover.FocusGuardVersion.ToString(CultureInfo.InvariantCulture)
                    && !FocusBool(lapsed, "B", "hold") && FocusBool(lapsed, "B", "exact")
                    && FocusInt(lapsed, "B", "listeners") == 0 && FocusInt(lapsed, null, "timers") == 0);
            }

            // ---- (W) the lease and the allowance run on the monotonic clock, not the wall clock (round 6) -----------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("B", "claude", "none");
                page.UserIn("A");
                page.EvaluateAs("B", CdpApprover.FocusGuardInstall(60000));
                page.UserPressNoFocus("B");
                page.Advance(100);
                string entered = page.State();
                page.UserPointer("A");
                page.Run("__page.wallSkew = -3600000; 'ok'");
                page.Advance(2000);
                page.Run("__page.frames['B'].input.focus(); 'ok'");
                string allowance = page.State();
                page.Advance(60000);
                string lapsed = page.State();
                probe.Check("WITNESS (1.12.3) with the wall clock set back an hour, the gesture allowance still closes after a second "
                            + "and the lease still lapses after a minute: both run on performance.now() (" + FocusBrief(entered)
                            + " then " + FocusBrief(allowance) + " then " + FocusBrief(lapsed) + ")",
                    FocusStr(entered, null, "focused") == "B" && FocusStr(allowance, null, "focused") == "A"
                    && FocusBool(allowance, "B", "hold") && !FocusBool(lapsed, "B", "hold") && FocusBool(lapsed, "B", "exact"));
            }

            // ---- (U) a panel that does not answer is reported as unconfirmed, not as a failed install (round 6) -------------------
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            using (var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("agentflow-focus-unconfirmed"))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "none");
                page.UserIn(null);
                var targetC = FocusTarget(page, "C", codexMarker, "none");
                targetC.RefuseAttach = true;
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"), targetC }))
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    AgentFlowModule module = SpeakingModule(host, storage, AgentMode.AutoApprove);
                    var ticket = new FocusGuardTicket { LeaseMs = 60000 };
                    FocusSweep(server, true, ticket, out pass);
                    module.LogFocusGuardOutcome(ticket);
                    module.LogFocusGuardOutcome(ticket);
                    probe.Check("WITNESS (1.12.3) a panel whose attach is refused is reported once as unconfirmed, apart from a failed "
                                + "install, beside a healthy panel that is guarded ("
                                + CountLoggedContaining(host.LoggedLines, "could not be confirmed").ToString(CultureInfo.InvariantCulture) + " line(s))",
                        ticket.Installed.Contains("A") && ticket.Unconfirmed.Count == 1 && ticket.Unconfirmed[0].Key == "C"
                        && ticket.Failed.Count == 0
                        && CountLoggedContaining(host.LoggedLines, FocusGuardUnconfirmedNote(CdpApprover.AgentCodex)) == 1
                        && CountLoggedContaining(host.LoggedLines, "could not be installed") == 0);
                    // N-audit-1106-101: the once-per-panel set forgets a panel that has closed. The sweep's ticket lists
                    // both panels; a later sweep that lists neither (both closed) must leave nothing held.
                    int heldOpen = module.GuardDegradedHeldForSelfTest;
                    probe.Check("WITNESS (N-audit-1106-101) the sweep's ticket lists every agent panel it found, and the unconfirmed "
                                + "panel is held while it is listed (" + string.Join(",", ticket.Listed.ToArray()) + "; "
                                + heldOpen.ToString(CultureInfo.InvariantCulture) + " held)",
                        ticket.Listed.Count == 2 && ticket.Listed.Contains("A") && ticket.Listed.Contains("C") && heldOpen == 1);
                    module.LogFocusGuardOutcome(new FocusGuardTicket { LeaseMs = 60000 });
                    probe.Check("(N-audit-1106-101) a panel reported as not protected is forgotten once no sweep lists it ("
                                + heldOpen.ToString(CultureInfo.InvariantCulture) + " then "
                                + module.GuardDegradedHeldForSelfTest.ToString(CultureInfo.InvariantCulture) + " held)",
                        module.GuardDegradedHeldForSelfTest == 0);
                }
            }

            // ---- (U2) an attach that THROWS is counted the same way (N-agentflow-focus-02) -----------------------------------
            // The connection dies at the Codex panel's attach: no reply, no close handshake. The sweep still ends in its
            // generic failure line, and the panel is now also reported once as unconfirmed, as a refused attach is in (U).
            using (FakeFocusPage page = FakeFocusPage.TryCreate(out why))
            using (var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("agentflow-focus-attach-throws"))
            {
                page.AddFrame("A", "claude", "none");
                page.AddFrame("C", "codex", "none");
                page.UserIn(null);
                var targetC = FocusTarget(page, "C", codexMarker, "none");
                targetC.AbortOnAttach = true;
                using (var server = new FakeCdpServer(new[] { FocusTarget(page, "A", claudeMarker, "none"), targetC }))
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    AgentFlowModule module = SpeakingModule(host, storage, AgentMode.AutoApprove);
                    var ticket = new FocusGuardTicket { LeaseMs = 60000 };
                    string ended = FocusSweep(server, true, ticket, out pass);
                    module.LogFocusGuardOutcome(ticket);
                    module.LogFocusGuardOutcome(ticket);
                    probe.Check("WITNESS (N-agentflow-focus-02) an attach that throws still ends the sweep in its failure line ("
                                + (ended ?? "<no note>") + ")",
                        ended != null && ended.IndexOf("could not finish", StringComparison.Ordinal) >= 0);
                    probe.Check("(N-agentflow-focus-02) a panel whose attach throws is reported once as unconfirmed, apart from a failed "
                                + "install, beside a healthy panel that is guarded ("
                                + CountLoggedContaining(host.LoggedLines, "could not be confirmed").ToString(CultureInfo.InvariantCulture) + " line(s))",
                        ticket.Installed.Contains("A") && ticket.Unconfirmed.Count == 1 && ticket.Unconfirmed[0].Key == "C"
                        && ticket.Failed.Count == 0
                        && CountLoggedContaining(host.LoggedLines, FocusGuardUnconfirmedNote(CdpApprover.AgentCodex)) == 1
                        && CountLoggedContaining(host.LoggedLines, "could not be installed") == 0);
                }
            }
            return true;
        }

        /// <summary>One sweep as the tick runs it, guarded with a ten-second interval's lease, or not.</summary>
        private static string FocusSweep(FakeCdpServer server, bool mayPress, bool guard, out SweepPass pass)
        {
            return FocusSweep(server, mayPress,
                guard ? new FocusGuardTicket { LeaseMs = CdpApprover.FocusGuardLeaseMs(10) } : null, out pass);
        }

        /// <summary>One sweep as the tick runs it, with this guard (null: off).</summary>
        private static string FocusSweep(FakeCdpServer server, bool mayPress, FocusGuardTicket ticket, out SweepPass pass)
        {
            var budget = new PressBudget();
            pass = new SweepPass(server.Port, mayPress, false, false, budget, () => true) { GuardFocus = ticket };
            bool sawPanel, sawBlind;
            return SweepOnce(server.Port, pass, budget, 4000, out sawPanel, out sawBlind);
        }

        /// <summary>One pressing, guarded sweep as the tick runs it, at <paramref name="timeoutMs"/>, with the deferred focus
        /// look's wait handed to <paramref name="wait"/> (N-audit-1106-111).</summary>
        private static string FocusSweep(FakeCdpServer server, int timeoutMs, Action<int> wait, out SweepPass pass)
        {
            var budget = new PressBudget();
            pass = new SweepPass(server.Port, true, false, false, budget, () => true)
            {
                GuardFocus = new FocusGuardTicket { LeaseMs = CdpApprover.FocusGuardLeaseMs(10) },
                FocusWait = wait,
            };
            bool sawPanel, sawBlind;
            return SweepOnce(server.Port, pass, budget, timeoutMs, out sawPanel, out sawBlind);
        }

        /// <summary>A Codex read of <paramref name="count"/> cards with no element id, each its own fingerprint so the
        /// repeat guard counts each apart: every press clicks the page's one card, as a queue's next card would be.</summary>
        private static string CodexCardsOf(string prefix, int count)
        {
            var cards = new List<string>();
            for (int i = 0; i < count; i++)
                cards.Add("{\"tool\":\"\",\"header\":\"\",\"ext\":\"\",\"fp\":\"" + prefix + i.ToString("x7", CultureInfo.InvariantCulture)
                          + "\",\"card\":\"\",\"fresh\":false,\"options\":[\"Deny\",\"Allow once\"],\"disabled\":[false,false]}");
            return "{\"cards\":[" + string.Join(",", cards.ToArray()) + "],\"blind\":0}";
        }

        /// <summary>A target whose reads are canned and whose every other expression runs in <paramref name="page"/>
        /// as frame <paramref name="frame"/>.</summary>
        private static FakeCdpServer.Target FocusTarget(FakeFocusPage page, string frame, string marker, string cannedRead)
        {
            return FocusTarget(page, frame, marker, cannedRead, null);
        }

        /// <summary>As above, with <paramref name="before"/> run on each expression just before the page evaluates it: what
        /// the user does while the press is on its way.</summary>
        private static FakeCdpServer.Target FocusTarget(FakeFocusPage page, string frame, string marker, string cannedRead,
                                                        Action<string> before)
        {
            return new FakeCdpServer.Target
            {
                Id = frame,
                Url = "vscode-webview://" + frame.ToLowerInvariant() + "/index.html?" + marker,
                Evaluator = expression =>
                {
                    if (expression == CdpApprover.ReadExpressionForSelfTest || expression == CdpApprover.CodexReadExpressionForSelfTest)
                        return cannedRead;
                    // A guarded read (1.12.3): the real frame and install run in the page, the read itself stays canned,
                    // spliced in as a string literal in place of the read expression.
                    foreach (string read in new[] { CdpApprover.ReadExpressionForSelfTest, CdpApprover.CodexReadExpressionForSelfTest })
                    {
                        string tail = CdpApprover.GuardedReadMiddle + read + CdpApprover.GuardedReadSuffix;
                        if (!expression.StartsWith(CdpApprover.GuardedReadPrefix, StringComparison.Ordinal)
                            || !expression.EndsWith(tail, StringComparison.Ordinal)) continue;
                        string head = expression.Substring(0, expression.Length - tail.Length);
                        return page.EvaluateAs(frame, head + CdpApprover.GuardedReadMiddle + CdpApprover.JsonEncode(cannedRead)
                                                      + CdpApprover.GuardedReadSuffix);
                    }
                    if (before != null) before(expression);
                    return page.EvaluateAs(frame, expression);
                },
            };
        }

        private static string FocusBrief(string state)
        {
            return state == null ? "<no state>" : (state.Length > 400 ? state.Substring(0, 400) : state);
        }

        private static JsonElement? FocusField(string state, string frame, string name)
        {
            if (string.IsNullOrEmpty(state)) return null;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(state))
                {
                    JsonElement at = document.RootElement;
                    if (frame != null && !(at.TryGetProperty("frames", out at) && at.TryGetProperty(frame, out at))) return null;
                    JsonElement value;
                    return at.TryGetProperty(name, out value) ? value.Clone() : (JsonElement?)null;
                }
            }
            catch (JsonException) { return null; }
        }

        private static string FocusStr(string state, string frame, string name)
        {
            JsonElement? value = FocusField(state, frame, name);
            return value.HasValue && value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString() : null;
        }

        private static bool FocusBool(string state, string frame, string name)
        {
            JsonElement? value = FocusField(state, frame, name);
            return value.HasValue && value.Value.ValueKind == JsonValueKind.True;
        }

        private static int FocusInt(string state, string frame, string name)
        {
            JsonElement? value = FocusField(state, frame, name);
            int number;
            return value.HasValue && value.Value.ValueKind == JsonValueKind.Number && value.Value.TryGetInt32(out number) ? number : -1;
        }
    }
}
