using System;
using System.Runtime.CompilerServices;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.PetStudioModule
{
    internal static class StudioInstall
    {
        internal const string OlderHost = "Update Desktop AI Companion to install from the editor. You can still save this companion to a file.";

        // Bind the optional capability in a separate JIT frame. Opening, editing and saving still work when the
        // installed host's Contracts.dll predates the capability. InstallType cannot make a conditional write there.
        internal static string Install(object manager, string id, string xml, Func<string, bool> confirm, Func<bool> draftStillShown)
        {
            if (string.IsNullOrWhiteSpace(id)) return "Give the companion an id to install it under.";
            if (manager == null) return "The host did not provide the companion manager.";
            try { return InstallOnHost(manager, id, xml, confirm, draftStillShown); }
            catch (TypeLoadException) { return OlderHost; }
            catch (MissingMethodException) { return OlderHost; }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string InstallOnHost(object manager, string id, string xml, Func<string, bool> confirm, Func<bool> draftStillShown)
        {
            var host = manager as ICompanionAuthoringInstall;
            if (host == null) return OlderHost;
            string observed, error;
            if (!host.InspectInstallTarget(id, out observed, out error)) return "Couldn't install: " + error;
            if (observed != null)
            {
                string question = "Replace the installed companion '" + id + "' with this draft? The previous animations.xml "
                    + "will be kept in its folder. Copies of '" + id + "' on screen will use the new definition when they reload.";
                if (!confirm(question)) return "Install cancelled. Studio did not write a file.";
                if (!draftStillShown()) return "The draft or install id changed. Review it and try Install again.";
            }
            string kept;
            if (!host.InstallInspectedType(id, xml, observed, out kept, out error)) return error ?? "The host did not complete the install.";
            // A host may add a note to a success (the kept-copy limit could not be held); older hosts leave it null.
            return "Installed as '" + id + "'. It is now in Options, Companions."
                + (kept == null ? "" : " The previous definition is in its folder as " + kept + ".")
                + (string.IsNullOrEmpty(error) ? "" : " " + error);
        }

        internal static bool ReadPicked(ICompanionManager pets, string id, out string installId, out string xml, out string error)
        {
            installId = null;
            if (!pets.TryReadTypeXml(id, out xml, out error) || string.IsNullOrWhiteSpace(xml)) return false;
            installId = id;
            return true;
        }
    }
}
