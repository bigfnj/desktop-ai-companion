using System;
using System.Collections.Generic;

namespace DesktopAICompanion
{
    internal static partial class CatalogTickVariantSelfTest
    {
        // Exercise the production queue, assignment and submission path without constructing a NotifyIcon.
        private static void GalleryTrayNotification(Action<string, bool> check)
        {
            var state = ProcessIcon.BalloonAvailability.Hidden;
            var sent = new List<string>();
            bool accepted = true;
            Action deliveredClick = null;
            int acknowledged = 0;
            int clicks = 0;
            Action click = () => clicks++;
            using (var tray = new ProcessIcon(() => state, (title, text, action) =>
            {
                sent.Add(title + "|" + text);
                deliveredClick = action;
                return accepted;
            }))
            {
                tray.ShowBalloon("hidden", "ignored", click);
                state = ProcessIcon.BalloonAvailability.WaitingForIcon;
                tray.ShowBalloon("module", "early", click);
                tray.ShowStartupBalloon("superseded", () => acknowledged += 10);
                tray.ShowStartupBalloon("saved copy", () => acknowledged++);
                tray.ShowBalloon("module", "later", click);
                tray.AssignTrayIcon(() => { }); // The shell still has no icon.
                bool ok = sent.Count == 0 && acknowledged == 0;
                tray.AssignTrayIcon(() =>
                {
                    sent.Add("ADD");
                    state = ProcessIcon.BalloonAvailability.Ready;
                });
                ok &= string.Join(",", sent) == "ADD,Companion at startup|saved copy"
                    && acknowledged == 1 && deliveredClick == null;
                tray.AssignTrayIcon(() => { });
                ok &= sent.Count == 2 && acknowledged == 1;
                state = ProcessIcon.BalloonAvailability.WaitingForIcon;
                tray.ShowBalloon("module", "update", click);
                tray.AssignTrayIcon(() => state = ProcessIcon.BalloonAvailability.Ready);
                ok &= sent.Count == 3 && sent[2] == "module|update" && deliveredClick == click && clicks == 0;
                deliveredClick?.Invoke();
                accepted = false;
                tray.ShowStartupBalloon("refused", () => acknowledged += 10);
                ok &= sent.Count == 4 && acknowledged == 1 && clicks == 1;
                accepted = true;
                state = ProcessIcon.BalloonAvailability.WaitingForIcon;
                tray.ShowStartupBalloon("shell recovered", () => acknowledged++);
                state = ProcessIcon.BalloonAvailability.Ready;
                tray.ShowBalloon("module", "before timer tick", click);
                ok &= sent.Count == 5 && sent[4] == "Companion at startup|shell recovered" && acknowledged == 2;
                state = ProcessIcon.BalloonAvailability.WaitingForIcon;
                tray.ShowStartupBalloon("unable to record", () => throw new InvalidOperationException("fixture"));
                tray.AssignTrayIcon(() => state = ProcessIcon.BalloonAvailability.Ready);
                ok &= sent.Count == 6 && sent[5] == "Companion at startup|unable to record" && acknowledged == 2;
                state = ProcessIcon.BalloonAvailability.WaitingForIcon;
                tray.ShowStartupBalloon("closing", () => acknowledged += 10);
                tray.Dispose();
                tray.AssignTrayIcon(() => state = ProcessIcon.BalloonAvailability.Ready);
                tray.ShowStartupBalloon("closed", () => acknowledged += 10);
                check("GALLERY_STARTUP_TRAY_DELIVERY", ok && sent.Count == 6 && acknowledged == 2);
            }
        }
    }
}
