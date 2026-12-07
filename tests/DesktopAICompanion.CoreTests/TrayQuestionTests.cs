using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion
{
    /// <summary>
    /// The tray question queue (src/dotNet/TrayQuestions.cs), driven here with a fake clock and a card that only records,
    /// so no window is ever created. --trayquestions-selftest covers the same queue, but its card section puts a real card
    /// on the tray's corner of the live desktop, topmost, which an agent run on the maintainer's box must not do (marathon
    /// 2026-12-01, lane fbcore). These groups need no window: the arbiter is pure and every seam is injected.
    /// </summary>
    internal static partial class Program
    {
        private static void TestTrayMenuQuestionText()
        {
            string prefix = new string('a', 46);
            const string face = "\U0001F642";
            AssertTrue(TrayQuestionRules.ShortQuestionText(prefix + face + "tail") == prefix + "\u2026",
                "C33_TRAY_CODE_POINT: clipping a two-unit character must keep its halves together.");
            AssertTrue(TrayQuestionRules.ShortQuestionText("  " + prefix + face + "  ") == prefix + face,
                "C33_TRAY_FITS: a complete pair within the label budget must remain intact.");
            AssertTrue(TrayQuestionRules.ShortQuestionText(prefix + "  more") == prefix + "\u2026" &&
                TrayQuestionRules.ShortQuestionText(null) == "",
                "C33_TRAY_TRIM: trim the label and its retained prefix.");
        }

        private static readonly DateTimeOffset TrayEpoch = new DateTimeOffset(2026, 12, 1, 16, 0, 0, TimeSpan.Zero);

        /// <summary>A card that records what the arbiter asks of it. Throws from Show while <see cref="Fails"/>, the way the
        /// real card can before its window is on screen (it creates the window's handle first, TrayQuestionCard.Show).</summary>
        private sealed class TrayRecordingCard : IQuestionCardView
        {
            public bool Fails;
            public int Attempts, Displayed;
            public readonly List<string> DisplayedKeys = new List<string>();
            public QuestionEntry Shown;
            public Action<string> OnChoice;

            public void Show(QuestionEntry question, int othersWaiting, Action<string> onChoice)
            {
                Attempts++;
                if (Fails) throw new System.IO.IOException("the card could not be created (CoreTests fixture)");
                Displayed++;
                DisplayedKeys.Add(question.Key);
                Shown = question;
                OnChoice = onChoice;
            }

            public void Update(QuestionEntry question, int othersWaiting) { }
            public void Hide() { Shown = null; OnChoice = null; }
            public void Activate() { }
        }

        private sealed class TrayRig
        {
            public DateTimeOffset Now = TrayEpoch;
            public QuestionHold Hold = QuestionHold.None;
            public readonly TrayRecordingCard Card = new TrayRecordingCard();
            public readonly List<string> Log = new List<string>();
            public int FirstShown;
            /// <summary>The entry the last Ask queued, so a check can read its Remaining countdown (F-A34).</summary>
            public QuestionEntry Last;
            public readonly TrayQuestionArbiter Arbiter;

            public TrayRig()
            {
                Arbiter = new TrayQuestionArbiter(
                    () => Now, () => Hold, Card,
                    id => id, id => id == "calendar" || id == "remembrance",
                    (id, line) => Log.Add(line),
                    q => FirstShown++,
                    run => { },
                    a => a());
            }

            public Task<TrayAnswer> Ask(string key, int timeoutSeconds, bool runsWhileHeld, DateTimeOffset? deadline, string module = "calendar")
            {
                var question = new TrayQuestion
                {
                    Key = key,
                    Text = "Fixture question",
                    Choices = new[] { new TrayChoice("yes", "Yes"), new TrayChoice("skip", "Skip") },
                    TimeoutChoiceId = "skip",
                    Timeout = TimeSpan.FromSeconds(timeoutSeconds),
                    RunsWhileHeld = runsWhileHeld,
                    Deadline = deadline,
                };
                QuestionEntry entry;
                string reason;
                if (!TrayQuestionRules.TryAccept(question, Now, out entry, out reason))
                    throw new InvalidOperationException("The fixture question was refused: " + reason);
                entry.ModuleId = module;
                entry.Completion = TrayQuestionRules.NewAnswer();
                Last = entry;
                Arbiter.Ask(entry, CancellationToken.None);
                return entry.Completion.Task;
            }

            public void Ticks(int seconds)
            {
                for (int i = 0; i < seconds; i++) { Now = Now.AddSeconds(1); Arbiter.Tick(); }
            }
        }

        private static string TrayAnswerText(Task<TrayAnswer> answer)
        {
            if (!answer.IsCompleted) return "unanswered";
            TrayAnswer a = answer.Result;
            return a.Outcome + "/" + (a.ChoiceId ?? "-") + " shown=" + (a.WasShown ? "true" : "false");
        }

        /// <summary>F-B14. The absolute deadline is the end of the question: a press that reaches the arbiter at or after it,
        /// before the 1 s tick has ended the question, answers TimedOut with the timeout choice, as the tick would have, and
        /// never Chosen. The contract (PluginApi.cs, TrayQuestion.Deadline): "Reached on screen it answers TimedOut".</summary>
        private static void TestTrayQuestionDeadlinePress()
        {
            foreach (int ms in new[] { 5999, 6000, 6001 })
            {
                var rig = new TrayRig();
                Task<TrayAnswer> answer = rig.Ask("calendar.join", 15, false, TrayEpoch.AddSeconds(6));
                Action<string> press = rig.Card.OnChoice;
                AssertTrue(press != null && rig.Card.Displayed == 1, "WITNESS: the fixture question was not on the card.");
                rig.Now = TrayEpoch.AddMilliseconds(ms);
                press("yes");
                string got = TrayAnswerText(answer);
                if (ms < 6000)
                    AssertEqual("Chosen/yes shown=true", got, "WITNESS: a press 1 ms before the deadline did not answer Chosen.");
                else
                    AssertEqual("TimedOut/skip shown=true", got,
                        "A press " + ms + " ms after the question was asked, at or past its 6 s deadline, did not answer TimedOut with the timeout choice.");
            }
        }

        /// <summary>F-B15. WasShown is "whether the card was on screen at any point" (PluginApi.cs, TrayAnswer). A card whose
        /// Show threw was never on screen: it is not logged as shown, the first-shown hook (the bubble heads-up) does not
        /// fire, an ordinary question's countdown does not run for a card nobody can see, and a RunsWhileHeld one ends
        /// Expired, unseen. Once the card can be shown, it is, and counts down as before.</summary>
        private static void TestTrayQuestionFailedShow()
        {
            var rig = new TrayRig();
            rig.Card.Fails = true;
            Task<TrayAnswer> ordinary = rig.Ask("calendar.reminder", 15, false, null);
            AssertTrue(rig.Card.Attempts >= 1 && rig.Card.Displayed == 0, "WITNESS: the failing card was never asked to show the question.");
            AssertEqual(0, rig.FirstShown, "The first-shown hook fired for a card that could not be shown.");
            AssertFalse(rig.Arbiter.CardShown, "The arbiter believes a card is on screen after its Show threw.");
            AssertFalse(rig.Log.Exists(l => l.StartsWith("[question] shown", StringComparison.Ordinal)),
                "A card that could not be shown was logged as shown.");
            rig.Ticks(16);
            AssertEqual("unanswered", TrayAnswerText(ordinary),
                "An ordinary question whose card could not be shown was charged its visible countdown and ended.");
            AssertEqual(1, rig.Log.FindAll(l => l.Contains("could not be shown")).Count,
                "The failed show was not logged exactly once across the retries.");
            rig.Card.Fails = false;
            rig.Ticks(1);
            AssertTrue(rig.Card.Displayed == 1 && rig.FirstShown == 1 && rig.Arbiter.CardShown,
                "WITNESS: once the card could be shown, the question was not shown with its first-shown hook.");
            rig.Ticks(15);
            AssertEqual("TimedOut/skip shown=true", TrayAnswerText(ordinary),
                "WITNESS: a question shown after a failed attempt did not count down and time out as seen.");

            var held = new TrayRig();
            held.Card.Fails = true;
            Task<TrayAnswer> urgent = held.Ask("remembrance.limit", 15, true, null, "remembrance");
            held.Ticks(16);
            AssertEqual("Expired/skip shown=false", TrayAnswerText(urgent),
                "A RunsWhileHeld question whose card could not be shown did not end Expired, unseen.");
            AssertEqual(0, held.FirstShown, "The first-shown hook fired for a RunsWhileHeld card that was never shown.");
        }

        /// <summary>F-A34. A question is charged only for time after it was asked. One elapsed interval, from the previous tick,
        /// was charged to every counting question: with another question keeping the timer running, a 60 s stall (a resume,
        /// a busy UI thread), then a 15 s RunsWhileHeld question asked 1 ms before the next tick, ended that question on the
        /// tick at -45.001 s, with its module's timeout choice and no chance to answer. Under a presenting hold (Expired,
        /// unseen) and without one (TimedOut, on the card). WITNESS: it still ends after its own 15 s.</summary>
        private static void TestTrayQuestionChargeSinceAsked()
        {
            foreach (bool held in new[] { true, false })
            {
                string where = held ? "presenting hold" : "no hold";
                var rig = new TrayRig { Hold = held ? QuestionHold.Presenting : QuestionHold.None };
                rig.Ask("calendar.reminder", 120, false, null);
                rig.Now = rig.Now.AddSeconds(60);
                Task<TrayAnswer> urgent = rig.Ask("remembrance.limit", 15, true, null, "remembrance");
                rig.Now = rig.Now.AddMilliseconds(1);
                rig.Arbiter.Tick();
                AssertEqual("unanswered", TrayAnswerText(urgent),
                    "A 15 s RunsWhileHeld question asked after a 60 s gap ended on the next tick, 1 ms after it was asked (" + where + ").");
                rig.Ticks(13);
                AssertEqual("unanswered", TrayAnswerText(urgent), "WITNESS: the question ended before its own 15 s (" + where + ").");
                rig.Ticks(2);
                AssertTrue(urgent.IsCompleted, "WITNESS: the question did not end after its own 15 s (" + where + ").");
            }
        }

        /// <summary>F-A34, Codex A's case. An ordinary question counts only while it is on the card. Queued through a presenting
        /// hold, ticked, 4 s later the hold lifts and it is shown, and 1 ms after that a tick charged it the whole 4.001 s gap
        /// since the previous tick (remaining 10.999 s). It must be charged the 1 ms it has been on the card. WITNESS controls
        /// that must not move: a question visible from the start is charged 1 ms for 1 ms, an ordinary question's 60 s sleep
        /// is capped at 1 s, and a counted (RunsWhileHeld) question pending through a 60 s sleep expires.</summary>
        private static void TestTrayQuestionChargeSinceShown()
        {
            var held = new TrayRig { Hold = QuestionHold.Presenting };
            held.Ask("calendar.reminder", 15, false, null);
            QuestionEntry ordinary = held.Last;
            held.Arbiter.Tick();
            held.Now = held.Now.AddSeconds(4);
            held.Hold = QuestionHold.None;
            held.Arbiter.Reevaluate();
            AssertTrue(held.Card.Shown != null && held.Card.Shown.Key == "calendar.reminder",
                "WITNESS: the ordinary question did not reach the card when the hold lifted.");
            held.Now = held.Now.AddMilliseconds(1);
            held.Arbiter.Tick();
            AssertEqual(14999.0, ordinary.Remaining.TotalMilliseconds,
                "An ordinary question 1 ms on the card was charged the time it waited, held, before it was shown (remaining in ms).");

            var plain = new TrayRig();
            plain.Ask("calendar.reminder", 15, false, null);
            QuestionEntry visible = plain.Last;
            plain.Now = plain.Now.AddMilliseconds(1);
            plain.Arbiter.Tick();
            AssertEqual(14999.0, visible.Remaining.TotalMilliseconds, "WITNESS: a question visible from the start was not charged 1 ms for 1 ms.");
            plain.Now = plain.Now.AddSeconds(60);
            plain.Arbiter.Tick();
            AssertEqual(13999.0, visible.Remaining.TotalMilliseconds, "WITNESS: an ordinary question's 60 s sleep was not capped at 1 s.");

            var counted = new TrayRig { Hold = QuestionHold.Presenting };
            Task<TrayAnswer> urgent = counted.Ask("remembrance.limit", 15, true, null, "remembrance");
            counted.Now = counted.Now.AddSeconds(60);
            counted.Arbiter.Tick();
            AssertEqual("Expired/skip shown=false", TrayAnswerText(urgent), "WITNESS: a counted question pending through a 60 s sleep did not expire.");
        }

        /// <summary>F-A34, the clock stepping back. A RunsWhileHeld question asked (and shown) after the previous tick, then a
        /// clock that steps back to between that tick and the ask: the tick's gap is positive but the question has counted for
        /// less than nothing, and it must be charged nothing, never credited time back.</summary>
        private static void TestTrayQuestionBackwardClock()
        {
            var rig = new TrayRig();
            rig.Ask("calendar.reminder", 120, false, null);
            rig.Arbiter.Tick();
            rig.Now = rig.Now.AddSeconds(1);
            rig.Ask("remembrance.limit", 15, true, null, "remembrance");
            QuestionEntry urgent = rig.Last;
            AssertTrue(rig.Card.Shown != null && rig.Card.Shown.Key == "remembrance.limit", "WITNESS: the urgent question did not take the card.");
            rig.Now = rig.Now.AddMilliseconds(-500);
            rig.Arbiter.Tick();
            AssertEqual(15000.0, urgent.Remaining.TotalMilliseconds,
                "A clock that stepped back behind the ask changed the question's countdown (remaining in ms; above 15000 is time credited back).");
        }

        /// <summary>F-B16. The tray's Answer row (ShowNow) lets the ONE question the user chose through a hold. An urgent
        /// question queued while that card is up is a different question: it must not be displayed while the hold lasts,
        /// and the card the user chose stays. Without a hold an urgent question still takes the card (WITNESS).</summary>
        private static void TestTrayQuestionPresentingOverrideScope()
        {
            var rig = new TrayRig { Hold = QuestionHold.Presenting };
            Task<TrayAnswer> chosen = rig.Ask("calendar.reminder", 60, false, null);
            AssertEqual(0, rig.Card.Displayed, "WITNESS: an ordinary question was shown through the presenting hold.");
            rig.Arbiter.ShowNow();
            AssertTrue(rig.Card.Shown != null && rig.Card.Shown.Key == "calendar.reminder",
                "WITNESS: the Answer row did not show the question the user chose through the hold.");
            Task<TrayAnswer> urgent = rig.Ask("remembrance.limit", 120, true, null, "remembrance");
            AssertFalse(rig.Card.DisplayedKeys.Contains("remembrance.limit"),
                "An urgent question the user did not choose was displayed through the presenting hold, on the strength of the Answer row's choice of another question.");
            AssertTrue(rig.Card.Shown != null && rig.Card.Shown.Key == "calendar.reminder",
                "The question the user chose through the hold was taken off the card by an urgent one.");
            rig.Ticks(1);
            AssertFalse(rig.Card.DisplayedKeys.Contains("remembrance.limit"), "The urgent question was displayed on the next tick of the hold.");
            AssertTrue(rig.Card.Shown != null && rig.Card.Shown.Key == "calendar.reminder", "The chosen card left the screen on the next tick.");
            rig.Now = rig.Now.AddSeconds(1);
            rig.Card.OnChoice("yes");
            AssertEqual("Chosen/yes shown=true", TrayAnswerText(chosen), "WITNESS: the chosen question could not be answered.");
            AssertFalse(rig.Card.DisplayedKeys.Contains("remembrance.limit"),
                "Answering the chosen question let the urgent one through the hold that is still on.");
            rig.Hold = QuestionHold.None;
            rig.Ticks(1);
            AssertTrue(rig.Card.Shown != null && rig.Card.Shown.Key == "remembrance.limit" && !urgent.IsCompleted,
                "WITNESS: the urgent question was not shown once the hold lifted.");

            var open = new TrayRig();
            Task<TrayAnswer> ordinary = open.Ask("calendar.reminder", 60, false, null);
            open.Ask("remembrance.limit", 120, true, null, "remembrance");
            AssertTrue(open.Card.Shown != null && open.Card.Shown.Key == "remembrance.limit" && !ordinary.IsCompleted,
                "WITNESS: with no hold an urgent question no longer takes the card from an ordinary one.");
        }
    }
}
