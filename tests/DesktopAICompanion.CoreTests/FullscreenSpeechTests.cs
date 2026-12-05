using System;

namespace DesktopAICompanion
{
    internal static partial class Program
    {
        // FormSpeech also compiles in this harness. Only the app's resource-churn fixture requests
        // transparent forms. The check below calls the production transition without creating a form.
        internal static bool ResourceChurnSelfTestActive { get { return false; } }

        private static void TestFullscreenSpeechStandDown()
        {
            bool visible = true;
            int dismissals = 0;
            Action dismiss = delegate { dismissals++; visible = false; };

            // Entering stand-down is the same transition before a pet hides and before it relocates.
            FormSpeech.DismissForFullscreen(true, visible, dismiss);
            AssertTrue(!visible && dismissals == 1,
                "A visible speech bubble must be dismissed on the scan that demotes it.");

            FormSpeech.DismissForFullscreen(false, visible, dismiss);
            AssertTrue(!visible && dismissals == 1, "Clearing stand-down must leave the interrupted remark dismissed.");

            FormSpeech.DismissForFullscreen(true, visible, dismiss);
            AssertTrue(dismissals == 1, "Entering stand-down with an idle bubble should leave its dwell alone.");

            visible = true;
            FormSpeech.DismissForFullscreen(false, visible, dismiss);
            AssertTrue(visible && dismissals == 1, "A change to the normal topmost band must preserve a visible remark.");
        }
    }
}
