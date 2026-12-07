using System;
using System.Reflection;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.PetStudioModule
{
    internal static class StudioInstallSelfCheck
    {
        // A runtime proxy avoids a module type implementing an interface an older host cannot load.
        internal static void RunChecks(SelfTestProbe probe)
        {
            var picker = DispatchProxy.Create<ICompanionManager, PackImportSelfCheck.InstallNewProxy>();
            ((PackImportSelfCheck.InstallNewProxy)(object)picker).Handler = (name, args) =>
            {
                if (name != "TryReadTypeXml" || !Equals(args[0], "a_B.v2")) throw new InvalidOperationException(name);
                args[1] = "<picked/>";
                args[2] = null;
                return true;
            };
            string picked, xml, error;
            probe.Check("studio install: a picked id keeps its case, underscores and dots",
                StudioInstall.ReadPicked(picker, "a_B.v2", out picked, out xml, out error) && picked == "a_B.v2" && xml == "<picked/>");
            probe.Check("studio install: a host without guarded writes offers Save and asks for an update",
                StudioInstall.Install(picker, "fox", "<draft/>", q => false, () => true) == StudioInstall.OlderHost);

            Type capability = typeof(ICompanionManager).Assembly.GetType("DesktopAICompanion.Modules.ICompanionAuthoringInstall");
            if (capability == null)
            {
                probe.Note("Studio install checks used the older-host path because this host lacks conditional writes.");
                return;
            }
            object service = DispatchProxy.Create(capability, typeof(PackImportSelfCheck.InstallNewProxy));
            string hash = new string('a', 64), expected = hash, forwarded = "never called", note = null;
            int writes = 0;
            ((PackImportSelfCheck.InstallNewProxy)service).Handler = (name, args) =>
            {
                if (!Equals(args[0], "fox")) throw new InvalidOperationException("Unexpected id");
                if (name == "InspectInstallTarget")
                {
                    args[1] = expected;
                    args[2] = null;
                }
                else if (name == "InstallInspectedType")
                {
                    if (!Equals(args[1], "<draft/>")) throw new InvalidOperationException("Unexpected XML");
                    writes++;
                    forwarded = (string)args[2];
                    args[3] = expected == null ? null : "animations.xml.kept-1";
                    args[4] = note;
                }
                else throw new InvalidOperationException(name);
                return true;
            };
            int asks = 0;
            string no = StudioInstall.Install(service, "fox", "<draft/>", q => { if (q.Contains("'fox'")) asks++; return false; }, () => true);
            probe.Check("studio install: replacing fox asks by name and No writes nothing",
                asks == 1 && writes == 0 && no.StartsWith("Install cancelled", StringComparison.Ordinal));
            writes = 0;
            string yes = StudioInstall.Install(service, "fox", "<draft/>", q => true, () => true);
            probe.Check("studio install: an approved replacement forwards the inspected hash and reports the saved copy",
                writes == 1 && forwarded == hash && yes.Contains("animations.xml.kept-1"));
            // N-studio-replacement-copies-01: a host that could not hold the kept-copy limit says so beside a success.
            note = "No kept copy could be removed to stay within 999.";
            string noted = StudioInstall.Install(service, "fox", "<draft/>", q => true, () => true);
            note = null;
            probe.Check("studio install: a host's note on a successful replacement is shown with the status",
                noted.StartsWith("Installed as 'fox'", StringComparison.Ordinal) && noted.Contains("No kept copy could be removed to stay within 999."));
            writes = 0;
            string changed = StudioInstall.Install(service, "fox", "<draft/>", q => true, () => false);
            probe.Check("studio install: a different draft after Yes writes nothing", writes == 0 && changed.Contains("changed"));
            expected = null;
            writes = 0;
            asks = 0;
            string fresh = StudioInstall.Install(service, "fox", "<draft/>", q => { asks++; return false; }, () => true);
            probe.Check("studio install: a free id is created without a replacement question",
                asks == 0 && writes == 1 && forwarded == null && fresh.StartsWith("Installed as 'fox'", StringComparison.Ordinal));
        }
    }
}
