using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace DesktopAICompanion
{
    internal static partial class Program
    {
        private static void TestSettingsExplicitWrites()
        {
            string path = Path.Combine(_testRoot, "settings-write-intent.json");
            LocalData Open() { return new LocalData(new AppSettingsStore(path, new string[0])); }
            var firstStore = new AppSettingsStore(path, new string[0]);
            var first = new LocalData(firstStore);
            var second = Open();
            double defaultVolume = AppSettingsDocument.CreateDefault().Volume;

            AssertTrue(second.SetVolume(0.8) && second.SetThemeMode("dark"), "Could not set up the sibling writer.");
            bool direct = first.SetVolume(defaultVolume);
            var afterDirect = Open();
            direct &= Math.Abs(afterDirect.GetVolume() - defaultVolume) < 0.000001 && afterDirect.GetThemeMode() == "dark";
            string backupPath = path + ".bak";
            File.WriteAllText(path, "\n" + File.ReadAllText(path) + "\n");
            byte[] formattedPrimary = File.ReadAllBytes(path);
            byte[] priorBackup = File.ReadAllBytes(backupPath);
            int writesBefore = firstStore.DurableWrites;
            bool alreadyDurable = first.SetVolume(defaultVolume) && firstStore.DurableWrites == writesBefore &&
                formattedPrimary.SequenceEqual(File.ReadAllBytes(path)) && priorBackup.SequenceEqual(File.ReadAllBytes(backupPath));

            JsonObject edited = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            edited["volume"] = 2;
            File.WriteAllText(path, edited.ToJsonString());
            byte[] beforeRepair = File.ReadAllBytes(path);
            writesBefore = firstStore.DurableWrites;
            bool repaired = first.SetSpeechEnabled(first.GetSpeechEnabled()) && firstStore.DurableWrites == writesBefore + 1 &&
                JsonNode.Parse(File.ReadAllText(path))["volume"].GetValue<double>() == 1.0 &&
                beforeRepair.SequenceEqual(File.ReadAllBytes(backupPath));

            AssertTrue(second.SetVolume(0.7), "Could not change the volume before Reset.");
            bool reset;
            using (LocalData.Batch batch = first.BeginBatch())
            {
                first.SetVolume(defaultVolume);
                reset = batch.Commit();
            }
            var afterReset = Open();
            reset &= Math.Abs(afterReset.GetVolume() - defaultVolume) < 0.000001 && afterReset.GetThemeMode() == "dark";

            AssertTrue(second.SetVolume(0.9), "Could not change the volume before Apply.");
            using (LocalData.Batch batch = first.BeginBatch(reapplyUnchanged: false))
            {
                first.SetVolume(defaultVolume);
                first.SetSpeechDuration(19);
                AssertTrue(batch.Commit(), "The form-wide Apply did not commit.");
            }
            using (first.BeginBatch()) { first.SetVolume(defaultVolume); }
            bool failedCommit;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (LocalData.Batch held = first.BeginBatch())
            {
                first.SetVolume(defaultVolume);
                failedCommit = !held.Commit();
            }
            AssertTrue(first.SetSpeechDuration(20), "Could not save after abandoning the reset.");
            var afterApply = Open();
            bool untouched = Math.Abs(afterApply.GetVolume() - 0.9) < 0.000001 && afterApply.GetSpeechDuration() == 20;

            AssertTrue(second.SetPetMonitor("alpha", 1) && second.SetPetMonitor("bravo", 2), "Could not set up the monitor pins.");
            bool unpinned = first.SetPetMonitor("ALPHA", -1);
            var afterPin = Open();
            unpinned &= afterPin.GetPetMonitor("alpha", 3) == -1 && afterPin.GetPetMonitor("bravo", 3) == 2;

            var legacyStore = new AppSettingsStore(path, new string[0]);
            var legacy = legacyStore.Load();
            legacy.PetSizes.Add(new CompanionSizeEntry { Id = "alpha", Level = 2 });
            AssertTrue(legacyStore.Save(legacy), "Could not seed a legacy level-only size override.");
            var clearing = Open();
            AssertTrue(clearing.GetEffectivePetScalePercent("alpha") == 200 && Open().SetPetScalePercent("alpha", 175),
                "Could not obtain a stale view of a level-only override.");
            bool cleared = clearing.SetPetScalePercent("alpha", 0);
            var afterSize = Open();
            cleared &= afterSize.GetEffectivePetScalePercent("alpha") == 100 &&
                !legacyStore.Load().PetSizes.Exists(entry => entry.Id == "alpha");

            AssertTrue(direct && alreadyDurable && repaired && reset && failedCommit && untouched && unpinned && cleared,
                "Expected explicit volume reapply and reset to win, form Apply and rollback to keep the sibling volume, " +
                "and a named unpin to preserve the sibling pin (direct " + direct + ", reset " + reset +
                ", durable bytes preserved " + alreadyDurable + ", normalization persisted " + repaired + ", failed commit " + failedCommit +
                ", unrelated " + untouched + ", keyed " + unpinned + ", legacy size clear " + cleared + ").");
        }
    }
}
