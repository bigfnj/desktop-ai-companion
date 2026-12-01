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

        /// <summary>A card that records what the arbiter asks of it.</summary>
        private sealed class TrayRecordingCard : IQuestionCardView
        {
            public int Attempts, Displayed;
            public readonly List<string> DisplayedKeys = new List<string>();
            public QuestionEntry Shown;
            public Action<string> OnChoice;

            public void Show(QuestionEntry question, int othersWaiting, Action<string> onChoice)
            {
                Attempts++;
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
    }
}
