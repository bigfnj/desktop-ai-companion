using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using DesktopAICompanion.Modules;
using DesktopAICompanion.Plugins;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        internal static bool LongFolderUpdates(StringBuilder report, string privateRoot, string fixtureDll)
        {
            bool Witness(string label, Action run)
            {
                try { run(); }
                catch (Exception error)
                {
                    report.AppendLine("INFO: " + label + ": " + error.GetType().Name + ": " + error.Message);
                    return Check(report, label, false);
                }
                return Check(report, label, true);
            }

            // --module-host-selftest runs on the STA without a message loop. Let awaited button handlers
            // resume on this dispatcher just as they do in Settings. No Application or window is needed.
            var previous = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                bool ok = Witness("UPDATE_ALIAS_215_LIFECYCLE", () => LongFolderLifecycle(report, privateRoot, fixtureDll, 215));
                ok &= Witness("UPDATE_ALIAS_246_LIFECYCLE", () => LongFolderLifecycle(report, privateRoot, fixtureDll, 246));
                ok &= Witness("UPDATE_ALIAS_247_BEFORE_DOWNLOAD", () => LongFolderRefusal(report, privateRoot, fixtureDll));
                return ok;
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        }

        private static void RequireAlias(bool condition, string detail)
        {
            if (!condition) throw new InvalidDataException(detail);
        }

        private static ModulesPaneProbe LongFolderPane(StringBuilder report, string root, string fixtureDll, string folder,
            bool includeSibling, out CatalogModule offer)
        {
            var probe = new ModulesPaneProbe(root, "p" + folder.Length);
            string installed = Directory.CreateDirectory(Path.Combine(probe.ModulesRoot, folder)).FullName;
            File.Copy(fixtureDll, Path.Combine(installed, "TestModule.dll"));
            File.WriteAllText(Path.Combine(installed, "original.txt"), "original");
            ModuleInfo admitted = ModuleHostSelfTest.AdmitLongAliasAndRelease(probe.ModulesRoot, folder, out bool released);
            RequireAlias(admitted != null && admitted.Id == "testmodule" && released,
                "The loader did not admit the physical folder as testmodule and release its DLL.");
            probe.Loaded.Add(folder, admitted);
            probe.AdmittedIds.Add(folder, admitted.Id);
            probe.AdmittedPermissions.Add(folder, admitted.Permissions);
            probe.Available(admitted.Id, admitted.Name, "2.0.0");
            offer = probe.Catalog.Modules.Single();
            offer.Permissions = admitted.Permissions;
            if (includeSibling)
            {
                offer.Permissions |= ModulePermissions.AgentTranscripts;
                probe.Offer("sibling", "Sibling", "1.0.0", "3.0.0");
            }
            probe.Build();
            var button = ModulesPaneProbe.Find(probe.Buttons(), "Update to v2.0.0");
            RequireAlias(button != null && button.IsEnabled, "The constructed pane did not offer the admitted alias an update.");
            report.AppendLine("INFO: WITNESS headless pane offered the real " + folder.Length + "-character install as " + admitted.Id);
            return probe;
        }

        private static void ServeAliasPayload(ModulesPaneProbe probe, CatalogModule offer, byte[] dll, string choice)
        {
            using (var bytes = new MemoryStream())
            {
                using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
                {
                    using (var image = zip.CreateEntry("TestModule.dll").Open()) image.Write(dll, 0, dll.Length);
                    using (var writer = new StreamWriter(zip.CreateEntry("choice.txt").Open())) writer.Write(choice);
                }
                var download = new TaskCompletionSource<byte[]>();
                download.SetResult(bytes.ToArray());
                probe.Held[offer.Id] = download;
            }
        }

        private static string StageLongAlias(ModulesPaneProbe probe, CatalogModule offer, string folder, byte[] dll, string choice)
        {
            ServeAliasPayload(probe, offer, dll, choice);
            var staging = probe.Pane.StageUpdateForSelfTest(offer, folder, CancellationToken.None);
            RequireAlias(PumpUntil(() => staging.IsCompleted, 20000), "The pane did not finish staging " + choice);
            return staging.GetAwaiter().GetResult();
        }

        private static bool HoldsAliasPayload(string directory, byte[] dll, string choice)
        {
            return Directory.Exists(directory) && File.ReadAllText(Path.Combine(directory, "choice.txt")) == choice &&
                File.ReadAllBytes(Path.Combine(directory, "TestModule.dll")).SequenceEqual(dll);
        }

        private static bool NoAliasStagingLeft(string directory)
        {
            try { return !Directory.EnumerateFileSystemEntries(directory).Any(); }
            catch (DirectoryNotFoundException) { return true; }
        }

        private static void LongFolderLifecycle(StringBuilder report, string root, string fixtureDll, int length)
        {
            string folder = new string('a', length);
            var probe = LongFolderPane(report, root, fixtureDll, folder, false, out CatalogModule offer);
            byte[] dll = File.ReadAllBytes(fixtureDll);
            string installed = Path.Combine(probe.ModulesRoot, folder);
            string staged = Path.Combine(probe.StagingRoot, folder + ".staged");
            string chosen;
            if (length == 215)
            {
                string first = StageLongAlias(probe, offer, folder, dll, "first");
                chosen = StageLongAlias(probe, offer, folder, dll, "chosen");
                RequireAlias(!string.Equals(first, chosen, StringComparison.OrdinalIgnoreCase) &&
                    Path.GetDirectoryName(first) == probe.StagingRoot && Path.GetDirectoryName(chosen) == probe.StagingRoot &&
                    HoldsAliasPayload(first, dll, "first") && HoldsAliasPayload(chosen, dll, "chosen") &&
                    !Directory.Exists(staged) && !File.Exists(probe.Marker),
                    "The two downloads did not create independent, unpublished payloads.");
                // Discard precisely the first attempt's two real extracted members; the second must still publish.
                File.Delete(Path.Combine(first, "TestModule.dll"));
                File.Delete(Path.Combine(first, "choice.txt"));
                Directory.Delete(first);
            }
            else
            {
                ServeAliasPayload(probe, offer, dll, "first");
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(probe.Buttons(), "Update to v2.0.0"));
                RequireAlias(PumpUntil(() => !probe.Pane.IsBusy, 20000) && probe.RestartQuestions() == 1 &&
                    HoldsAliasPayload(staged, dll, "first") && File.ReadAllLines(probe.Marker).SequenceEqual(new[] { folder }),
                    "The public Update row did not commit its payload and the full alias: " + probe.Pane.StatusText);
                chosen = StageLongAlias(probe, offer, folder, dll, "chosen");
                string prior = Path.Combine(probe.StagingRoot, folder + ".prior");
                var injected = new IOException("fixture publish-move");
                bool interrupted = false, sawPrior = false;
                try
                {
                    PendingModuleUpdates.PublishStaged(folder, chosen, probe.StagingRoot, probe.Marker, null, step =>
                    {
                        if (step != "publish-move") return null;
                        sawPrior = HoldsAliasPayload(prior, dll, "first");
                        return injected;
                    });
                }
                catch (IOException error) when (ReferenceEquals(error, injected)) { interrupted = true; }
                RequireAlias(interrupted && sawPrior && !Directory.Exists(prior) && HoldsAliasPayload(staged, dll, "first") &&
                    HoldsAliasPayload(chosen, dll, "chosen") && File.ReadAllLines(probe.Marker).SequenceEqual(new[] { folder }),
                    "The interrupted move did not restore the set-aside bytes and full marker.");
            }
            PendingModuleUpdates.PublishStaged(folder, chosen, probe.StagingRoot, probe.Marker, null);
            RequireAlias(probe.Downloads.SequenceEqual(new[] { offer.Id, offer.Id }) &&
                File.ReadAllLines(probe.Marker).SequenceEqual(new[] { folder }) && HoldsAliasPayload(staged, dll, "chosen") &&
                File.Exists(Path.Combine(installed, "original.txt")), "The chosen payload or its marker was lost before restart.");
            report.AppendLine("INFO: " + length + "-character alias and chosen payload verified before restart.");
            var log = new List<string>();
            PendingModuleUpdates.ProcessPending(probe.ModulesRoot, probe.StagingRoot, probe.Marker, log.Add);
            RequireAlias(log.Contains("updated module '" + folder + "'") && HoldsAliasPayload(installed, dll, "chosen") &&
                !File.Exists(Path.Combine(installed, "original.txt")) && !Directory.Exists(Path.Combine(probe.ModulesRoot, offer.Id)) &&
                !File.Exists(probe.Marker) && NoAliasStagingLeft(probe.StagingRoot),
                "Restart did not finish the swap under the original alias: " + string.Join(" | ", log));
            log.Clear();
            PendingModuleUpdates.ProcessPending(probe.ModulesRoot, probe.StagingRoot, probe.Marker, log.Add);
            RequireAlias(log.Count == 0 && HoldsAliasPayload(installed, dll, "chosen"), "A second start repeated work.");
        }

        private static void LongFolderRefusal(StringBuilder report, string root, string fixtureDll)
        {
            string folder = new string('a', 247);
            var probe = LongFolderPane(report, root, fixtureDll, folder, true, out CatalogModule offer);
            string installed = Path.Combine(probe.ModulesRoot, folder);
            const string otherUpdate = "untouched-update";
            const string otherRemoval = "untouched-removal";
            File.WriteAllLines(probe.Marker, new[] { otherUpdate });
            File.WriteAllLines(probe.RemovalMarker, new[] { otherRemoval });
            byte[] originalMarker = File.ReadAllBytes(probe.Marker), originalRemoval = File.ReadAllBytes(probe.RemovalMarker);
            byte[] dll = File.ReadAllBytes(fixtureDll);
            bool OriginalInstall()
            {
                return File.ReadAllBytes(Path.Combine(installed, "TestModule.dll")).SequenceEqual(dll) &&
                    File.ReadAllText(Path.Combine(installed, "original.txt")) == "original" &&
                    Directory.EnumerateFileSystemEntries(installed).Count() == 2 &&
                    !Directory.Exists(Path.Combine(probe.ModulesRoot, offer.Id));
            }
            const string reason = "This folder name is too long for an update (247 characters, limit 246). " +
                "Close the app, shorten the folder name, and start it again.";
            string refusal = "Couldn't update " + offer.Name + ": " + reason;
            // A regressed guard must actually reach the download. Decline only the private restart question.
            probe.Answer = (caption, text) => caption.StartsWith("Update ", StringComparison.Ordinal);
            ModulesPaneProbe.Press(ModulesPaneProbe.Find(probe.Buttons(), "Update to v2.0.0"));
            bool singleReported = PumpUntil(() => !probe.Pane.IsBusy, 20000) && probe.Pane.StatusText == refusal;
            int questions = probe.Asked.Count, downloads = probe.Downloads.Count;
            bool single = singleReported && questions == 0 && downloads == 0 && OriginalInstall() &&
                originalMarker.SequenceEqual(File.ReadAllBytes(probe.Marker)) && originalRemoval.SequenceEqual(File.ReadAllBytes(probe.RemovalMarker)) &&
                NoAliasStagingLeft(probe.StagingRoot);
            string singleStatus = probe.Pane.StatusText;

            var batch = ModulesPaneProbe.UpdateAll(probe.Buttons());
            RequireAlias(batch != null && batch.IsEnabled, "The two offered updates did not expose the batch button.");
            ModulesPaneProbe.Press(batch);
            bool finished = PumpUntil(() => !probe.Pane.IsBusy, 20000) && probe.RestartQuestions() == 1;
            string[] lines = probe.Pane.StatusText.Split(new[] { Environment.NewLine }, StringSplitOptions.None);
            bool batchPassed = finished && lines.Contains("✗ " + refusal) && lines.Contains("✓ Sibling v3.0.0 is ready to apply.") &&
                lines.Contains("1 of 2 updates is ready to apply. Your settings are kept. Restart when you're ready to apply it.") &&
                probe.Downloads.Skip(downloads).SequenceEqual(new[] { "sibling" }) &&
                probe.Asked.Count == questions + 1 && probe.ConsentQuestions() == 0 && OriginalInstall() &&
                originalRemoval.SequenceEqual(File.ReadAllBytes(probe.RemovalMarker)) &&
                File.ReadAllLines(probe.Marker).SequenceEqual(new[] { otherUpdate, "sibling" }) &&
                probe.StagedHolds("sibling", "Sibling", "3.0.0") &&
                Directory.EnumerateFileSystemEntries(probe.StagingRoot).Select(Path.GetFileName).SequenceEqual(new[] { "sibling.staged" });
            int beforeDirect = probe.Downloads.Count, beforeQuestions = probe.Asked.Count;
            byte[] beforeMarker = File.ReadAllBytes(probe.Marker);
            string directMessage = "";
            var direct = probe.Pane.StageUpdateForSelfTest(offer, folder, CancellationToken.None);
            RequireAlias(PumpUntil(() => direct.IsCompleted, 20000), "The standalone staging call did not finish.");
            try { direct.GetAwaiter().GetResult(); }
            catch (InvalidDataException error) { directMessage = error.Message; }
            bool directRefused = directMessage == refusal && probe.Downloads.Count == beforeDirect && probe.Asked.Count == beforeQuestions &&
                beforeMarker.SequenceEqual(File.ReadAllBytes(probe.Marker)) && originalRemoval.SequenceEqual(File.ReadAllBytes(probe.RemovalMarker)) &&
                OriginalInstall() && probe.StagedHolds("sibling", "Sibling", "3.0.0") &&
                Directory.EnumerateFileSystemEntries(probe.StagingRoot).Select(Path.GetFileName).SequenceEqual(new[] { "sibling.staged" });
            RequireAlias(single && batchPassed && directRefused, "Single: " + singleStatus + "; " + questions + " questions, " + downloads +
                " downloads. Batch: " + string.Join(" | ", lines) + "; downloads " + string.Join(", ", probe.Downloads) +
                "; questions " + string.Join(" | ", probe.Asked) + "; standalone refusal: " + directMessage);
        }
    }
}
