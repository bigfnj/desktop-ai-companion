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
