using System;
using System.Runtime.InteropServices;

namespace DesktopAICompanion.ReminderModule
{
    /// <summary>
    /// Asks Windows whether now is a bad time to interrupt: a fullscreen app, presentation mode, a full-screen
    /// D3D game, a fullscreen Store app, or Windows' quiet time. Uses SHQueryUserNotificationState, the shell
    /// call the host's question card asks too (UserPresence in src/dotNet/TrayAnchor.cs). A failed call defaults
    /// to "don't hush" so a reminder is never silently dropped on a box where the query misbehaves.
    ///
    /// QUNS_QUIET_TIME is NOT Do Not Disturb (N-tray-questions-03). It is Windows' own quiet period, the first
    /// hour after setup or a feature update, when the shell holds notifications back. This comment called it
    /// "Do Not Disturb / quiet hours" until 2026-10-26. Whether Windows 11's Do Not Disturb (Focus) reaches this
    /// call at all is UNVERIFIED: no Do Not Disturb run has been read on a real machine, and the shell may not
    /// report it here. The pane's switch no longer promises it: since lane bl/d (N-audit-1106-294, owner decision (a)) it
    /// reads "Stay quiet while presenting or while an app is fullscreen", which is what QUNS_BUSY, the commonest answer,
    /// means. The live Do Not Disturb check is still owed for the host's question card: switch Do Not Disturb on, ask a
    /// test question from the debug window, and read the host's "[question] held" line, which is the same call.
    /// </summary>
    internal static class PresentationState
    {
        private enum QUERY_USER_NOTIFICATION_STATE
        {
            QUNS_NOT_PRESENT = 1,
            QUNS_BUSY = 2,                     // a fullscreen app is running, or Presentation Settings are on
            QUNS_RUNNING_D3D_FULL_SCREEN = 3,
            QUNS_PRESENTATION_MODE = 4,
            QUNS_ACCEPTS_NOTIFICATIONS = 5,   // normal
            QUNS_QUIET_TIME = 6,              // Windows' quiet period after setup or a feature update; not Do Not Disturb
            QUNS_APP = 7,                     // a fullscreen Store app
        }

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out QUERY_USER_NOTIFICATION_STATE state);

        /// <summary>Why Windows says now is a bad time to interrupt, in words for the log, or null when it does not (or the
        /// call failed, which never hushes). The cause is what makes a hold readable (N-audit-1106-294): reminders held
        /// under a fullscreen app used to be dropped with no line at all once their window passed.</summary>
        public static string HushCause()
        {
            try
            {
                QUERY_USER_NOTIFICATION_STATE state;
                if (SHQueryUserNotificationState(out state) != 0) return null;   // S_OK is 0; anything else, don't hush
                return CauseOf((int)state);
            }
            catch { return null; }
        }

        /// <summary>The hush cause for a SHQueryUserNotificationState answer, null for one that does not hush. Pure.</summary>
        internal static string CauseOf(int state)
        {
            switch ((QUERY_USER_NOTIFICATION_STATE)state)
            {
                case QUERY_USER_NOTIFICATION_STATE.QUNS_BUSY:
                    return "an app is fullscreen, or Windows' presentation settings are on";
                case QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN:
                    return "a full-screen game or video is running";
                case QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE:
                    return "Windows is in presentation mode";
                case QUERY_USER_NOTIFICATION_STATE.QUNS_QUIET_TIME:
                    return "Windows is in its quiet time after setup or an update";
                case QUERY_USER_NOTIFICATION_STATE.QUNS_APP:
                    return "a fullscreen Store app is running";
                default:
                    return null;
            }
        }
    }
}
