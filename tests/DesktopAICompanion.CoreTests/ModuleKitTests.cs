using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.ModuleKit.Testing;
using DesktopAICompanion.Modules;
// ALIASES, NOT SIMPLE NAMES. This harness compiles src\Portable\AppSettingsStore.cs and
// src\dotNet\RuntimeGeometry.cs into itself, and each declared a same-named production twin in the
// enclosing namespace (DesktopAICompanion.UnicodeTextProgress until RA-253, 2026-10-01, and
// DesktopAICompanion.AtomicFile until F358, 2026-09-30, when the host started compiling ModuleKit's files
// by source link, so neither twin exists any more; the aliases stay as the guard against the next). C#
// resolves a simple name against the enclosing namespace BEFORE the compilation unit's using
// directives, so inside `namespace DesktopAICompanion` the bare names bound to the twins compiled
// here -- silently, with no warning (CS0436 needs identical fully-qualified names) -- and two of the
// ModuleKit groups below spent their whole life testing the host's copies while the ModuleKit copies
// every module ships had no direct test (F382). The aliases pin the ModuleKit types, and each group
// asserts the assembly it landed in, so the next same-named type cannot rebind them in silence.
using KitAtomicFile = DesktopAICompanion.ModuleKit.AtomicFile;
using KitUnicode = DesktopAICompanion.ModuleKit.UnicodeTextProgress;
using KitCrossSessionLock = DesktopAICompanion.ModuleKit.CrossSessionLock;

namespace DesktopAICompanion
{
    /// <summary>
    /// Regression groups for DesktopAICompanion.ModuleKit — the support library module authors reference. These
    /// assert the behaviour a module DEPENDS on: that a settings write survives a crash, that a resource
    /// lookup tolerates a namespace change, that text is never cut through a surrogate pair, and that a
    /// module which cannot persist degrades instead of throwing.
    /// </summary>
    internal static partial class Program
    {
        private const string ModuleKitAssemblyName = "DesktopAICompanion.ModuleKit";

        private static void TestModuleKitAtomicFile()
        {
            // The type under test must be the one inside ModuleKit.dll, not the twin compiled into this exe.
            AssertEqual(ModuleKitAssemblyName, typeof(KitAtomicFile).Assembly.GetName().Name,
                "This group bound to an AtomicFile outside ModuleKit.dll, so it would test the wrong copy.");

            string directory = Path.Combine(_testRoot, "modulekit-atomic");
            string path = Path.Combine(directory, "settings.json");

            AssertTrue(KitAtomicFile.TryWriteAllText(path, "{\"a\":1}", null),
                "A first write into a not-yet-existing directory failed.");
            AssertEqual("{\"a\":1}", File.ReadAllText(path), "The written content did not round-trip.");

            AssertTrue(KitAtomicFile.TryWriteAllText(path, "{\"a\":2}", null), "An overwrite failed.");
            AssertEqual("{\"a\":2}", File.ReadAllText(path), "The overwrite did not replace the content.");

            // UTF-8 with NO BOM: a stray BOM has broken this app's own XML/JSON readers before.
            byte[] bytes = File.ReadAllBytes(path);
            AssertFalse(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "The atomic write emitted a UTF-8 BOM.");

            // A backup keeps the PREVIOUS content, so a bad write is recoverable.
            string backup = Path.Combine(directory, "settings.bak");
            AssertTrue(KitAtomicFile.TryWriteAllText(path, "{\"a\":3}", backup), "A write with a backup failed.");
            AssertEqual("{\"a\":3}", File.ReadAllText(path), "The backed-up write did not land.");
            AssertEqual("{\"a\":2}", File.ReadAllText(backup), "The backup did not capture the prior content.");

            // Failure is reported, not thrown: a module that cannot persist should degrade.
            AssertFalse(KitAtomicFile.TryWriteAllText("not-a-full-path.json", "x", null),
                "A relative path was accepted; it must be refused rather than written somewhere surprising.");

            // No temp files are left behind.
            foreach (string leftover in Directory.GetFiles(directory))
                AssertFalse(leftover.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase),
                    "A temp file survived an atomic write: " + leftover);
        }

        /// <summary>
        /// The MoveFileEx fallback of AtomicFile past MAX_PATH (N-gates-01; until F358 the host carried a twin
        /// copy, exercised here side by side, and now compiles this same file), reached through the
        /// test seam that refuses File.Replace, the way the Fortunes VectorCache probe reaches it. The raw
        /// P/Invoke was handed the plain path and failed with ERROR_FILENAME_EXCED_RANGE once that path passed
        /// 260 characters, while File.Replace on the happy path accepted the same path, so the fallback was
        /// durable only under a short data root: measured on 2026-09-29, a 74-character %TEMP% passed and a
        /// 107-character one lost the save. The WITNESS runs the same forced fallback at a short path, where
        /// it always worked, so a failure past MAX_PATH is the length and nothing else.
        /// </summary>
        private static void TestAtomicReplaceFallbackPastMaxPath()
        {
            AssertEqual(ModuleKitAssemblyName, typeof(KitAtomicFile).Assembly.GetName().Name,
                "This group bound to an AtomicFile outside ModuleKit.dll, so it would test the wrong copy.");

            // Past MAX_PATH on the directory alone, whatever TEMP the harness runs under: the shortest
            // realistic one (C:\Users\x\AppData\Local\Temp) is 30 characters, and this adds 300.
            string longDirectory = Path.Combine(_testRoot, "atomic-long",
                new string('a', 120), new string('b', 120), new string('c', 40));
            AssertTrue(longDirectory.Length > 260,
                "WITNESS: the long fixture must be past MAX_PATH to test anything; it is " +
                longDirectory.Length + " characters.");
            string shortDirectory = Path.Combine(_testRoot, "atomic-short");
            AssertTrue(Path.Combine(shortDirectory, "settings.json").Length < 260,
                "WITNESS: the short fixture must be inside MAX_PATH, or both runs test the same thing.");

            // WITNESS first: the forced fallback at a short path, which is where it has always worked.
            RunForcedFallbackReplace(shortDirectory);
            RunForcedFallbackReplace(longDirectory);
        }

        /// <summary>One driver for both path lengths. It used to take the twin's label and a delegate over
        /// AtomicFile.ReplaceExisting's shape because the host carried a second copy that was exercised side by
        /// side; F358 deleted that copy and both remaining calls passed the same constants, so the parameters
        /// varied over nothing (RA-337). The label literal stays as it was: tests/mutate-selftest-guards.py
        /// matches "ModuleKit AtomicFile: the MoveFileEx fallback" in the reshaped FAIL line.</summary>
        private static void RunForcedFallbackReplace(string directory)
        {
            Directory.CreateDirectory(directory);
            string destination = Path.Combine(directory, "settings.json");
            string temporary = Path.Combine(directory, ".settings.json.tmp");
            string backup = Path.Combine(directory, "settings.bak");
            File.WriteAllText(destination, "old");
            File.WriteAllText(temporary, "new");
            if (File.Exists(backup)) File.Delete(backup);

            int refused = 0;
            Action<string, string, string, bool> unsupported = delegate
            {
                refused++;
                throw new PlatformNotSupportedException("File.Replace refused by the test seam");
            };
            string where = directory.Length > 260 ? "past MAX_PATH" : "at a short path";
            string label = "ModuleKit AtomicFile: the MoveFileEx fallback";
            try
            {
                KitAtomicFile.ReplaceExisting(temporary, destination, backup, System.Threading.CancellationToken.None, unsupported);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(label + " threw " + where + " (" + directory.Length +
                    " characters): " + ex.GetType().Name + ": " + ex.Message);
            }
            AssertEqual(1, refused, "WITNESS: " + label + " was not reached " + where +
                ", so the File.Replace seam did not refuse.");
            AssertEqual("new", File.ReadAllText(destination), label + " did not replace the file " + where + ".");
            AssertFalse(File.Exists(temporary), label + " left the temporary file behind " + where + ".");
            AssertEqual("old", File.ReadAllText(backup), label + " did not keep the previous content as the backup " + where + ".");
        }

        private static void TestModuleKitEmbeddedResources()
        {
            // This harness embeds nothing, so assert against an assembly that does: ModuleKit itself has no
            // resources, which is the "absent" case, and every absent lookup must degrade rather than throw.
            // Through the alias, so `kit` really is ModuleKit.dll: the bare name bound to this exe (F382).
            Assembly kit = typeof(KitAtomicFile).Assembly;
            AssertEqual(ModuleKitAssemblyName, kit.GetName().Name, "The 'kit' assembly is not ModuleKit.dll.");
            AssertFalse(EmbeddedResources.Exists(kit, "definitely-not-here.png"),
                "A missing resource reported as present.");
            AssertEqual(null, EmbeddedResources.LoadBytes(kit, "definitely-not-here.png"),
                "A missing resource returned bytes.");
            AssertEqual("", EmbeddedResources.LoadText(kit, "definitely-not-here.txt"),
                "A missing resource returned text.");
            AssertEqual(null, EmbeddedResources.LoadJson<string[]>(kit, "definitely-not-here.json"),
                "A missing resource deserialized to something.");

            // Null/empty arguments are tolerated (a module may pass a computed name).
            AssertEqual(null, EmbeddedResources.LoadBytes(null, "x.png"), "A null assembly threw or returned data.");
            AssertEqual("", EmbeddedResources.LoadText(kit, null), "A null suffix returned text.");

            // The suffix match is the contract: the SDK prefixes a manifest name with namespace + folder,
            // so callers match on the trailing file name -- and the suffix must start at a segment boundary
            // (F229), or "icon.png" also finds "tray-icon.png". The pure rule first.
            AssertTrue(EmbeddedResources.MatchesResourceName("Mod.Assets.icon.png", "icon.png"),
                "A segment-aligned suffix did not match.");
            AssertTrue(EmbeddedResources.MatchesResourceName("icon.png", "ICON.PNG"),
                "An exact name did not match case-insensitively.");
            AssertFalse(EmbeddedResources.MatchesResourceName("Mod.Assets.tray-icon.png", "icon.png"),
                "A longer file name that merely ends the same way matched.");
            AssertFalse(EmbeddedResources.MatchesResourceName("Mod.Assets.myicon.png", "icon.png"),
                "A suffix starting mid-segment matched.");

            // Then the loader, against this harness's own two embedded fixtures. The csproj lists the decoy
            // FIRST, and the manifest keeps that order, so a loader that matched with a bare EndsWith would
            // hand back tray-icon.png for "icon.png". The WITNESS asserts the order and that the bytes differ,
            // because a check that would pass on either fixture proves nothing.
            Assembly self = typeof(Program).Assembly;
            string[] names = self.GetManifestResourceNames();
            string iconName = Array.Find(names, n => n.EndsWith(".Fixtures.icon.png", StringComparison.Ordinal));
            string decoyName = Array.Find(names, n => n.EndsWith(".Fixtures.tray-icon.png", StringComparison.Ordinal));
            AssertTrue(iconName != null && decoyName != null, "The colliding fixtures are not embedded.");
            AssertTrue(Array.IndexOf(names, decoyName) < Array.IndexOf(names, iconName),
                "WITNESS: the decoy must be listed before the real resource for this test to bite.");
            byte[] iconBytes = ReadManifestResource(self, iconName);
            byte[] decoyBytes = ReadManifestResource(self, decoyName);
            AssertFalse(BytesEqual(iconBytes, decoyBytes), "WITNESS: the two fixtures must differ.");
            AssertTrue(BytesEqual(iconBytes, EmbeddedResources.LoadBytes(self, "icon.png")),
                "LoadBytes(\"icon.png\") did not return icon.png's bytes (the decoy tray-icon.png won).");
            AssertTrue(BytesEqual(decoyBytes, EmbeddedResources.LoadBytes(self, "tray-icon.png")),
                "LoadBytes(\"tray-icon.png\") did not return tray-icon.png's bytes.");
            AssertTrue(EmbeddedResources.Exists(self, "icon.png") && EmbeddedResources.Exists(self, "Fixtures.icon.png"),
                "A resource that exists was not found by its trailing name.");
        }

        private static byte[] ReadManifestResource(Assembly assembly, string name)
        {
            using (Stream stream = assembly.GetManifestResourceStream(name))
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                return buffer.ToArray();
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static void TestModuleKitUnicodeBoundaries()
        {
            // The ModuleKit copy, asserted: the host's twin in RuntimeGeometry.cs is covered by
            // TestSpeechGeometryAndUnicode, and this group used to test it a second time by accident (F382).
            AssertEqual(ModuleKitAssemblyName, typeof(KitUnicode).Assembly.GetName().Name,
                "This group bound to a UnicodeTextProgress outside ModuleKit.dll, so it would test the wrong copy.");

            // "A" + a non-BMP emoji (surrogate PAIR) + "B": the emoji occupies two UTF-16 code units.
            string text = "A\U0001F600B";
            AssertEqual(4, text.Length, "The fixture is not the expected length in code units.");

            AssertEqual(1, KitUnicode.NextCodePointBoundary(text, 0), "Advancing over 'A' was wrong.");
            AssertEqual(3, KitUnicode.NextCodePointBoundary(text, 1),
                "Advancing over a surrogate pair must move by two code units, not one.");
            AssertEqual(4, KitUnicode.NextCodePointBoundary(text, 3), "Advancing over 'B' was wrong.");
            AssertEqual(4, KitUnicode.NextCodePointBoundary(text, 99), "Past the end must clamp.");
            AssertEqual(0, KitUnicode.NextCodePointBoundary("", 0), "Empty text must stay at 0.");
            AssertEqual(1, KitUnicode.NextCodePointBoundary(text, -5), "A negative index must clamp to 0.");

            // Truncating INTO the pair backs off, so no lone surrogate is ever produced.
            AssertEqual("A", KitUnicode.TruncateAtCodePointBoundary(text, 2),
                "Truncation split a surrogate pair.");
            AssertEqual("A\U0001F600", KitUnicode.TruncateAtCodePointBoundary(text, 3),
                "Truncation at a whole-pair boundary was wrong.");
            AssertEqual(text, KitUnicode.TruncateAtCodePointBoundary(text, 99),
                "A cap beyond the length must return the whole string.");
            AssertEqual("", KitUnicode.TruncateAtCodePointBoundary(text, 0), "A zero cap must be empty.");
            AssertEqual("", KitUnicode.TruncateAtCodePointBoundary(null, 5), "Null must be empty.");

            foreach (string clipped in new[]
            {
                KitUnicode.TruncateAtCodePointBoundary(text, 2),
                KitUnicode.TruncateAtCodePointBoundary(text, 3),
            })
                if (clipped.Length > 0)
                    AssertFalse(char.IsHighSurrogate(clipped[clipped.Length - 1]),
                        "Truncation left a dangling high surrogate.");
        }

        private sealed class ProbeSettings
        {
            public string Name { get; set; }
            public int Count { get; set; }
            public List<string> Items { get; set; }
        }

        private static void TestModuleKitJsonSettingsStore()
        {
            string path = Path.Combine(_testRoot, "modulekit-json", "settings.json");
            var store = new JsonSettingsStore<ProbeSettings>(path, "coretests");

            // A missing file yields defaults rather than throwing — a module must still start.
            ProbeSettings fresh = store.Load();
            AssertTrue(fresh != null, "Load() returned null for a missing file.");
            AssertEqual(null, fresh.Name, "A fresh document was not default-constructed.");

            fresh.Name = "pearl";
            fresh.Count = 3;
            fresh.Items = new List<string> { "a", "b" };
            AssertTrue(store.Save(fresh), "Save() failed.");
            AssertTrue(File.Exists(path), "Save() did not create the file.");

            ProbeSettings loaded = store.Load();
            AssertEqual("pearl", loaded.Name, "A string did not round-trip.");
            AssertEqual(3, loaded.Count, "An int did not round-trip.");
            AssertTrue(loaded.Items != null && loaded.Items.Count == 2, "A list did not round-trip.");

            // Update mutates and persists in one step, and the write keeps the previous document as a
            // backup (F230), as the two stores this class was distilled from do.
            AssertTrue(store.Update(s => s.Count = 7), "Update() failed.");
            AssertEqual(7, store.Load().Count, "Update() did not persist.");
            AssertTrue(File.Exists(store.BackupPath_), "Save() kept no backup of the previous document.");
            AssertTrue(File.ReadAllText(store.BackupPath_).Contains("\"Count\": 3"),
                "The backup is not the previous document.");

            // Corrupt content degrades to defaults instead of throwing, says so, and is NOT written over:
            // Update on a document that is merely unreadable to this build would replace the user's
            // settings with defaults (F230). The file is left byte for byte.
            File.WriteAllText(path, "{ this is not json");
            ProbeSettings recovered = store.Load();
            AssertTrue(recovered != null, "A corrupt file threw instead of returning defaults.");
            AssertEqual(null, recovered.Name, "A corrupt file did not fall back to defaults.");
            AssertTrue(store.LastLoadWasUnreadable, "An unreadable file was not reported as such.");
            AssertFalse(store.Update(s => s.Count = 9), "Update() wrote defaults over an unreadable file.");
            AssertEqual("{ this is not json", File.ReadAllText(path), "Update() changed an unreadable file.");

            // "Unreadable" also covers a file that cannot be READ at that moment, not only one that is corrupt
            // (RA-210): held open without sharing by another process, say. The flag says so and Update refuses,
            // because a document this process could not see is one it must not write defaults over either.
            // WITNESS: released, the same file reads and the flag clears.
            File.WriteAllText(path, "{\"Name\":\"held\"}");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                ProbeSettings whileHeld = store.Load();
                AssertTrue(whileHeld != null && whileHeld.Name == null, "A locked file did not fall back to defaults.");
                AssertTrue(store.LastLoadWasUnreadable, "A locked file was not reported as unreadable.");
                AssertFalse(store.Update(s => s.Name = "over"), "Update() wrote over a file it could not read.");
            }
            AssertEqual("held", store.Load().Name, "WITNESS: the released file did not read back.");
            AssertFalse(store.LastLoadWasUnreadable, "WITNESS: a readable file stayed flagged unreadable.");

            // A BOM-prefixed file still parses (the reader trims it).
            File.WriteAllText(path, "{\"Name\":\"gus\"}", new UTF8Encoding(true));
            AssertEqual("gus", store.Load().Name, "A BOM-prefixed settings file failed to parse.");
            AssertFalse(store.LastLoadWasUnreadable, "A readable file was reported unreadable.");

            // Update holds ONE cross-session lease across read, mutate and write (F231). With the lease held
            // elsewhere it declines outright, where Load-then-Save under two leases let a second instance
            // write in between and lose. Held the way the settings-store lock test holds its lock: the lease
            // file open with no sharing.
            using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                AssertFalse(store.Update(s => s.Name = "raced"), "Update() proceeded without the lease.");
            }
            AssertEqual("gus", store.Load().Name, "A declined Update() still changed the file.");

            // The lease is held across mutate and is not re-entrant on its own (its file half is a
            // FileShare.None handle), so a mutate that read or saved through the same store used to wait the
            // full 3 s and fail in silence (RA-212). The owning thread reuses its lease: the nested verbs answer
            // at once, a nested Load sees the pre-mutation document, and Update's own save wins over a nested Save.
            bool nestedSave = false;
            ProbeSettings nestedLoad = null;
            var nestedWatch = System.Diagnostics.Stopwatch.StartNew();
            AssertTrue(store.Update(s =>
            {
                nestedLoad = store.Load();
                s.Name = "outer";
                nestedSave = store.Save(new ProbeSettings { Name = "inner" });
            }), "Update() with nested verbs failed.");
            nestedWatch.Stop();
            AssertTrue(nestedSave, "a Save from inside Update's mutate was refused (the lease is not re-entrant).");
            AssertTrue(nestedLoad != null && nestedLoad.Name == "gus", "a Load from inside Update's mutate did not read the document.");
            AssertTrue(nestedWatch.ElapsedMilliseconds < 2500, "the nested verbs waited on the lease (" + nestedWatch.ElapsedMilliseconds + " ms).");
            AssertEqual("outer", store.Load().Name, "Update's own save did not win over the nested Save.");
            // WITNESS the lease was released with the outermost scope: another holder can take it now.
            using (new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                AssertFalse(store.Update(s => s.Name = "raced"), "WITNESS: the lease was still held after Update returned.");

            AssertFalse(store.Save(null), "Saving null reported success.");
        }

        /// <summary>
        /// WavAudio, the header writer a module uses to hand PCM to IHost.PlaySound. Asserted here because the host
        /// cannot reach it (RA-221: --audio-selftest's comment said CoreTests covered it, and nothing did): the
        /// container fields are the ones a decoder reads, the float overload clamps rather than wraps, and bad
        /// input answers null.
        /// </summary>
        private static void TestModuleKitWavAudio()
        {
            byte[] wav = WavAudio.FromPcm(new short[] { 0, 1000, -1000, 0 }, 8000, 1);
            AssertTrue(wav != null && wav.Length == 44 + 8, "A 4-sample mono WAV is not 44 header bytes plus 8 data bytes.");
            AssertEqual("RIFF", Encoding.ASCII.GetString(wav, 0, 4), "No RIFF tag.");
            AssertEqual(36 + 8, BitConverter.ToInt32(wav, 4), "The RIFF chunk size is not everything after its own field.");
            AssertEqual("WAVE", Encoding.ASCII.GetString(wav, 8, 4), "No WAVE tag.");
            AssertEqual("fmt ", Encoding.ASCII.GetString(wav, 12, 4), "No fmt chunk.");
            AssertEqual(16, BitConverter.ToInt32(wav, 16), "The fmt chunk is not the 16-byte PCM shape.");
            AssertEqual(1, BitConverter.ToInt16(wav, 20), "Not WAVE_FORMAT_PCM.");
            AssertEqual(1, BitConverter.ToInt16(wav, 22), "The channel count is wrong.");
            AssertEqual(8000, BitConverter.ToInt32(wav, 24), "The sample rate is wrong.");
            AssertEqual(16000, BitConverter.ToInt32(wav, 28), "The byte rate is not rate times block align.");
            AssertEqual(2, BitConverter.ToInt16(wav, 32), "The block align is wrong for 16-bit mono.");
            AssertEqual(16, BitConverter.ToInt16(wav, 34), "Not 16 bits per sample.");
            AssertEqual("data", Encoding.ASCII.GetString(wav, 36, 4), "No data chunk.");
            AssertEqual(8, BitConverter.ToInt32(wav, 40), "The data chunk size is wrong.");
            AssertEqual(1000, BitConverter.ToInt16(wav, 46), "The second sample did not round-trip.");
            AssertEqual(-1000, BitConverter.ToInt16(wav, 48), "The third sample did not round-trip.");
            // The float overload clamps rather than wraps: 2.0 lands on short.MaxValue, -2.0 on its negative.
            byte[] clamped = WavAudio.FromPcm(new float[] { 2f, -2f }, 44100, 2);
            AssertTrue(clamped != null && BitConverter.ToInt16(clamped, 44) == short.MaxValue && BitConverter.ToInt16(clamped, 46) == -short.MaxValue,
                "An out-of-range float sample was not clamped.");
            AssertEqual(2, BitConverter.ToInt16(clamped, 22), "The stereo channel count did not land in the header.");
            AssertTrue(WavAudio.FromPcm((short[])null, 8000, 1) == null && WavAudio.FromPcm(new short[1], 100, 1) == null
                       && WavAudio.FromPcm(new short[1], 8000, 3) == null && WavAudio.FromPcm(new short[0], 8000, 1) == null,
                "Bad input (null, an absurd rate, three channels, no samples) did not answer null.");
            // A partial frame is bad input too (F-A16): an odd-length stereo buffer ends mid-frame, and its data chunk was
            // written as a size no 4-byte block divides. The float overload delegates to the 16-bit one, so both refuse it.
            foreach (int partial in new[] { 1, 3, 5 })
            {
                AssertTrue(WavAudio.FromPcm(new short[partial], 16000, 2) == null,
                    "A stereo buffer of " + partial + " 16-bit samples (a partial frame) did not answer null.");
                AssertTrue(WavAudio.FromPcm(new float[partial], 16000, 2) == null,
                    "A stereo buffer of " + partial + " float samples (a partial frame) did not answer null.");
            }
            byte[] whole = WavAudio.FromPcm(new short[6], 16000, 2);
            AssertTrue(whole != null && BitConverter.ToInt32(whole, 40) == 12 && BitConverter.ToInt16(whole, 32) == 4,
                "WITNESS: three whole stereo frames were refused, or did not write a 12-byte data chunk of 4-byte blocks.");
        }

        /// <summary>
        /// SpeechStyleSettings hands every field set its own copy of the font and colour menus (F-A19). SettingField.Options
        /// is a settable string[], and Fields handed out the two static arrays, so changing one option through one returned
        /// set changed it in every set this ModuleKit copy had built or would build, prefixed or not. The menus are changed
        /// through one prefixed set; a second prefixed set, the unprefixed set and a set built afterwards must all still
        /// show the original first option. The originals are put back in a finally, so a failing run leaves the static
        /// arrays as it found them.
        /// </summary>
        private static void TestModuleKitSpeechStyleOptions()
        {
            AssertEqual(ModuleKitAssemblyName, typeof(SpeechStyleSettings).Assembly.GetName().Name,
                "SpeechStyleSettings bound to a type outside ModuleKit.dll.");
            Func<SettingField[], string, string, SettingField> field = delegate(SettingField[] set, string prefix, string key)
            {
                foreach (SettingField f in set) if (f.Id == prefix + key) return f;
                return null;
            };
            SettingField[] first = SpeechStyleSettings.Fields("style", "first.");
            SettingField[] second = SpeechStyleSettings.Fields("style", "second.");
            SettingField[] plain = SpeechStyleSettings.Fields("style");
            SettingField firstFont = field(first, "first.", SpeechStyleSettings.FontKey);
            SettingField firstColour = field(first, "first.", SpeechStyleSettings.ColorKey);
            AssertTrue(firstFont != null && firstFont.Kind == SettingKind.Enum && firstFont.Options != null && firstFont.Options.Length > 1
                       && firstColour != null && firstColour.Kind == SettingKind.Enum && firstColour.Options != null && firstColour.Options.Length > 1,
                "WITNESS: the font and colour fields are not menus with options, so nothing below reads a real array.");
            string font = firstFont.Options[0];
            string colour = firstColour.Options[0];
            try
            {
                firstFont.Options[0] = "Changed on one pane";
                firstColour.Options[0] = "Changed on one pane";
                SettingField[] later = SpeechStyleSettings.Fields("style", "later.");
                AssertTrue(field(second, "second.", SpeechStyleSettings.FontKey).Options[0] == font
                           && field(plain, "", SpeechStyleSettings.FontKey).Options[0] == font
                           && field(later, "later.", SpeechStyleSettings.FontKey).Options[0] == font,
                    "Changing a font option through one returned field set changed it in another set, the unprefixed set or a later one.");
                AssertTrue(field(second, "second.", SpeechStyleSettings.ColorKey).Options[0] == colour
                           && field(plain, "", SpeechStyleSettings.ColorKey).Options[0] == colour
                           && field(later, "later.", SpeechStyleSettings.ColorKey).Options[0] == colour,
                    "Changing a colour option through one returned field set changed it in another set, the unprefixed set or a later one.");
            }
            finally
            {
                firstFont.Options[0] = font;
                firstColour.Options[0] = colour;
            }
        }

        /// <summary>
        /// CrossSessionLock disposes the WindowsIdentity it opens to read the current user (F-A15). GetCurrent() opens the
        /// process token, and an identity left undisposed held that handle until its finalizer ran: two per lock taken by
        /// name, one in BuildGlobalMutexName and one in TryAcquire. Counted inside a no-GC region, so no finalizer can hand a
        /// handle back during a phase; each phase is 64 calls and may grow the process's handle count by fewer than 16.
        /// WITNESS first: 64 identities opened and NOT disposed in the same region must grow it by at least 48, or the count
        /// cannot see a token handle and the two legs after it could not fail.
        /// </summary>
        private static void TestModuleKitCrossSessionLockHandles()
        {
            AssertEqual(ModuleKitAssemblyName, typeof(KitCrossSessionLock).Assembly.GetName().Name,
                "CrossSessionLock bound to a type outside ModuleKit.dll.");
            const int Calls = 64;
            string data = Path.Combine(NewDirectory("modulekit-lock-handles"), "probe.json");
            string name = KitCrossSessionLock.BuildGlobalMutexName("coretests", data);
            // Every path once before counting, so a first call's one-off handles (the hash provider, the ACL types) are not
            // counted against the loop.
            for (int i = 0; i < 8; i++)
            {
                KitCrossSessionLock.BuildGlobalMutexName("coretests", data);
                using (KitCrossSessionLock.TryAcquire(name, data, 1000)) { }
                using (System.Security.Principal.WindowsIdentity.GetCurrent()) { }
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var opened = new List<System.Security.Principal.WindowsIdentity>(Calls);
            using (System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess())
            {
                Func<int> handles = delegate { self.Refresh(); return self.HandleCount; };
                handles();
                AssertTrue(GC.TryStartNoGCRegion(32L * 1024 * 1024),
                    "No no-GC region could be opened, so no handle count here would mean anything.");
                int collections = GC.CollectionCount(0);
                int witness, built, acquired;
                try
                {
                    int start = handles();
                    for (int i = 0; i < Calls; i++) opened.Add(System.Security.Principal.WindowsIdentity.GetCurrent());
                    int afterWitness = handles();
                    for (int i = 0; i < Calls; i++) KitCrossSessionLock.BuildGlobalMutexName("coretests", data);
                    int afterBuild = handles();
                    for (int i = 0; i < Calls; i++) using (KitCrossSessionLock.TryAcquire(name, data, 1000)) { }
                    int afterAcquire = handles();
                    witness = afterWitness - start;
                    built = afterBuild - afterWitness;
                    acquired = afterAcquire - afterBuild;
                }
                finally
                {
                    if (System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion) GC.EndNoGCRegion();
                    foreach (System.Security.Principal.WindowsIdentity identity in opened) identity.Dispose();
                }
                Console.WriteLine("  NOTE: handle count growth over " + Calls + " calls each: undisposed identities +" + witness +
                    ", BuildGlobalMutexName +" + built + ", TryAcquire and Dispose +" + acquired + ".");
                AssertEqual(collections, GC.CollectionCount(0),
                    "A collection ran inside the no-GC region, so a finalizer could have handed handles back mid-count.");
                AssertTrue(witness >= 48, "WITNESS: 64 undisposed WindowsIdentity objects grew the handle count by only " +
                    witness + ", so this count cannot see a token handle.");
                AssertTrue(built < 16, "64 CrossSessionLock.BuildGlobalMutexName calls left " + built +
                    " handles open until finalization; it must dispose the WindowsIdentity it reads the user from.");
                AssertTrue(acquired < 16, "64 CrossSessionLock.TryAcquire and Dispose cycles left " + acquired +
                    " handles open until finalization; it must dispose the WindowsIdentity its mutex ACL reads the user from.");
            }
        }

        /// <summary>
        /// The symbols ModuleKit and Contracts ship INSIDE their DLLs (DebugType embedded) carry a document
        /// table naming every source file, and until 2026-10-01 those names were the maintainer's absolute
        /// paths (RA-208): fifteen D:\...\src\DesktopAICompanion.ModuleKit\*.cs strings in every modules-dist
        /// zip, inside a compressed blob no byte-scan of the DLL could see. PathMap in both csproj files
        /// rewrites the project directory to a /_/ root; this reads the table back the way a debugger would.
        /// The module's two TEXT records too (N-bd-w12-converter-1-01): the SDK's default Source Link record
        /// mapped the absolute checkout folder, which PathMap does not reach, to a raw URL with the commit, in
        /// every modules-dist zip, while the table read clean. Any Source Link record fails, since both projects
        /// turn it off; the compilation-options record must be present and name no absolute path.
        /// </summary>
        private static void TestModuleKitShippedSymbols()
        {
            // WITNESS for the rooted-path test the compilation-options leg uses: no build input reaches that record
            // with a path today (its keys are the compiler, language, counts and defines), so these strings are
            // what keep the test from passing everything.
            AssertTrue(NamesRootedPath("output-kind\0x\0C:\\build\\obj"), "WITNESS the rooted-path test misses a drive path written with a backslash");
            AssertTrue(NamesRootedPath("output-kind\0x\0c:/build/obj"), "WITNESS the rooted-path test misses a drive path written with a forward slash");
            AssertTrue(NamesRootedPath("output-kind\0x\0\\\\server\\share\\obj"), "WITNESS the rooted-path test misses a UNC path");
            AssertTrue(NamesRootedPath("output-kind\0x\0//server/share/obj"), "WITNESS the rooted-path test misses a share root written with forward slashes");
            // A URL is not a share root. "https://" leans on BOTH lookbehinds (its "s:/" on the drive's, its "//" on
            // the share's), so on its own it cannot say which one broke. A scheme that ends in a digit is no drive
            // under any pattern, so only the share root's lookbehind keeps this one out; it runs first.
            AssertFalse(NamesRootedPath("s3://example.invalid/x"), "the rooted-path test reads a URL's two slashes as a share root");
            AssertFalse(NamesRootedPath("https://example.invalid/x"), "the rooted-path test reads a URL's scheme as a drive");
            AssertShippedSymbolsCarryNoBuildPath(typeof(KitAtomicFile).Assembly, "ModuleKit");
            AssertShippedSymbolsCarryNoBuildPath(typeof(IModule).Assembly, "Contracts");
        }

        // The two module-level Portable PDB records that hold text, by their kind GUIDs from the Portable PDB
        // format; the converter's Program.CheckAssemblySymbols reads the same two.
        private static readonly Guid SourceLinkRecordKind = new Guid("CC110556-A091-4D38-9FEC-25AB9A351A6A");
        private static readonly Guid CompilationOptionsRecordKind = new Guid("B5FEEC05-8CD0-4A83-96DA-466284BB4BD8");

        // A drive with either slash, or a share (UNC) root with either slash, anywhere in the text: the pattern of the
        // converter's Program.RecordNamesAbsolutePath, which reads the same record from its own two dlls.
        // N-bd-w13-review-02: this copy took a backslash share only, so //server/share passed here while the converter
        // caught it. The lookbehinds keep a URL out: "https:" has a letter before its colon, and its two slashes follow
        // a colon. A run of slashes, or two followed by a slash or a space, names no share.
        private static bool NamesRootedPath(string text)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![A-Za-z])[A-Za-z]:[\\/]|(?<![:\\/])(\\\\|//)[^\\/\s]");
        }

        private static string Clip(string text)
        {
            return text.Length > 160 ? text.Substring(0, 160) : text;
        }

        private static void AssertShippedSymbolsCarryNoBuildPath(Assembly assembly, string label)
        {
            string location = assembly.Location;
            AssertTrue(!string.IsNullOrEmpty(location) && File.Exists(location), label + ": the assembly has no file to read symbols from.");
            var documents = new List<string>();
            bool embedded = false;
            string sourceLink = null, compilationOptions = null;
            using (FileStream file = File.OpenRead(location))
            using (var pe = new PEReader(file))
            {
                foreach (DebugDirectoryEntry entry in pe.ReadDebugDirectory())
                {
                    if (entry.Type != DebugDirectoryEntryType.EmbeddedPortablePdb) continue;
                    embedded = true;
                    using (MetadataReaderProvider provider = pe.ReadEmbeddedPortablePdbDebugDirectoryData(entry))
                    {
                        MetadataReader pdb = provider.GetMetadataReader();
                        foreach (DocumentHandle handle in pdb.Documents)
                            documents.Add(pdb.GetString(pdb.GetDocument(handle).Name));
                        // Module-level records only; the binary ones (metadata references) are not read as text.
                        foreach (CustomDebugInformationHandle handle in pdb.CustomDebugInformation)
                        {
                            CustomDebugInformation record = pdb.GetCustomDebugInformation(handle);
                            if (record.Parent.Kind != HandleKind.ModuleDefinition) continue;
                            Guid kind = pdb.GetGuid(record.Kind);
                            if (kind == SourceLinkRecordKind)
                                sourceLink = Encoding.UTF8.GetString(pdb.GetBlobBytes(record.Value));
                            else if (kind == CompilationOptionsRecordKind)
                                compilationOptions = Encoding.UTF8.GetString(pdb.GetBlobBytes(record.Value));
                        }
                    }
                }
            }
            AssertTrue(embedded, label + ": no embedded portable PDB; DebugType embedded is the shipping shape.");
            AssertTrue(documents.Count > 0, label + ": WITNESS the embedded PDB names no source document at all.");
            foreach (string name in documents)
            {
                bool driveRooted = name.Length >= 2 && char.IsLetter(name[0]) && name[1] == ':';
                AssertFalse(driveRooted || name.IndexOf(".ai-work", StringComparison.OrdinalIgnoreCase) >= 0,
                    label + ": the shipped symbols name an absolute build path: " + name);
                AssertTrue(name.StartsWith("/_/", StringComparison.Ordinal),
                    label + ": a source document is not under the mapped /_/ root: " + name);
            }
            AssertTrue(sourceLink == null,
                label + ": the shipped symbols carry a Source Link record, which maps the checkout folder outside PathMap's reach: " + (sourceLink == null ? "" : Clip(sourceLink)));
            AssertTrue(compilationOptions != null, label + ": WITNESS the embedded PDB carries no compilation-options record, so the module records went unread.");
            AssertFalse(NamesRootedPath(compilationOptions),
                label + ": the compilation-options record names an absolute path: " + Clip(compilationOptions.Replace('\0', ' ')));
        }

        private static void TestModuleKitModulePaths()
        {
            // The host-provisioned directory is used as-is.
            using (var storage = new TempModuleStorage("probe"))
            {
                ModulePaths paths = ModulePaths.FromStorage(storage, "probe");
                AssertPathEqual(storage.DataDirectory, paths.Root);

                string file = paths.File("state.json");
                AssertPathEqual(Path.Combine(storage.DataDirectory, "state.json"), file);
                AssertTrue(Directory.Exists(paths.Root), "File() did not ensure the directory exists.");

                string sub = paths.Directory_("cache");
                AssertTrue(Directory.Exists(sub), "Directory_() did not create the subdirectory.");
            }

            // A module handed NO storage gets no root, not a temp folder (N-aibrain-02). The %TEMP% fallback
            // this group used to assert is the shape N-gates-02 removed from AiBrain: a directory nobody
            // owned or swept, written on every headless --module-selftest run. The shipped host always
            // provisions a storage directory, so in the product the branch is unreachable; a test host that
            // hands none gets HasRoot false, a Warning that names the module and the missing storage, and a
            // clear exception from every path member. Nothing is created anywhere.
            string oldFallback = Path.Combine(Path.GetTempPath(), "DesktopAICompanion.probe");
            if (Directory.Exists(oldFallback)) Directory.Delete(oldFallback, true);
            ModulePaths none = ModulePaths.FromStorage(null, "probe");
            AssertFalse(none.HasRoot, "A null storage produced a root.");
            AssertTrue(none.Warning != null && none.Warning.Contains("'probe'") && none.Warning.Contains("no storage directory"),
                "The no-storage warning does not name the module and the missing storage: " + none.Warning);
            AssertThrows<InvalidOperationException>(() => { string r = none.Root; },
                "Root did not throw with no storage.");
            AssertThrows<InvalidOperationException>(() => none.Ensure(), "Ensure() did not throw with no storage.");
            AssertThrows<InvalidOperationException>(() => none.File("state.json"),
                "File() did not throw with no storage; it used to hand out a %TEMP% path and create it.");
            AssertThrows<InvalidOperationException>(() => none.Directory_("cache"), "Directory_() did not throw with no storage.");
            AssertFalse(Directory.Exists(oldFallback),
                "A module handed no storage created the old %TEMP%\\DesktopAICompanion.<id> fallback directory.");
            // A blank directory from a storage handle is the same case as none.
            AssertFalse(ModulePaths.FromStorage(new BlankStorage(), "probe").HasRoot, "A blank storage directory produced a root.");
            // WITNESS: the same members work as before once there IS a root, so the throws above are the
            // no-storage state and not a broken class.
            using (var storage = new TempModuleStorage("probe"))
            {
                ModulePaths rooted = ModulePaths.FromStorage(storage, "probe");
                AssertTrue(rooted.HasRoot && rooted.Warning == null, "WITNESS: a real storage did not yield a root.");
                AssertPathEqual(storage.DataDirectory, rooted.Ensure());
            }

            AssertThrows<ArgumentException>(() => ModulePaths.FromRoot(""), "An empty root was accepted.");
        }

        /// <summary>A storage handle whose directory is blank, for the ModulePaths no-root case.</summary>
        private sealed class BlankStorage : IModuleStorage
        {
            public string DataDirectory { get { return "   "; } }
        }

        private static void TestModuleKitSelfTestProbe()
        {
            var passing = new SelfTestProbe();
            passing.Check("a true assertion", true);
            passing.Note("some context");
            string detail;
            AssertTrue(passing.Finish(out detail), "An all-pass probe reported failure.");
            AssertTrue(detail.Contains("PASS: a true assertion"), "The report omitted the assertion.");
            AssertTrue(detail.Contains("RESULT=PASS"), "The report omitted the RESULT line.");

            var failing = new SelfTestProbe();
            failing.Check("a true assertion", true);
            failing.Check("a false assertion", false);
            AssertFalse(failing.Passed, "A failed assertion did not flip the result.");
            AssertFalse(failing.Finish(out detail), "A probe with a failure reported success.");
            AssertTrue(detail.Contains("FAIL: a false assertion"), "The report omitted the failure.");
            AssertTrue(detail.Contains("RESULT=FAIL"), "The report omitted the failing RESULT line.");

            // A throwing assertion becomes a failure, not an escape.
            var throwing = new SelfTestProbe();
            throwing.Check("throws", () => { throw new InvalidOperationException("boom"); });
            AssertFalse(throwing.Passed, "A throwing assertion did not fail the probe.");
            AssertFalse(throwing.Finish(out detail), "A throwing probe reported success.");
            AssertTrue(detail.Contains("boom"), "The report omitted the exception message.");

            // The gate greps for SKIP:, so the probe must emit exactly that token.
            var skipped = new SelfTestProbe();
            skipped.Skip("nothing bundled");
            skipped.Finish(out detail);
            AssertTrue(detail.Contains("SKIP: nothing bundled"), "Skip() did not emit a SKIP: line.");
        }

        /// <summary>
        /// The two settings doubles follow the HOST's rules (RA-213): ordinal keys and null stored as "".
        /// MemoryModuleSettings is the degraded production path a module falls back to under a host that
        /// hands no settings, and FakeModuleSettings is what every module self-test runs against, so a
        /// module that read one answer under the app and another under either double was being tested
        /// against a contract the app does not keep.
        /// </summary>
        private static void TestModuleKitSettingsDoubles()
        {
            var memory = new MemoryModuleSettings();
            memory.Set("Key", "value");
            AssertEqual("value", memory.Get("Key", "fallback"), "An ordinal key did not read back.");
            AssertEqual("fallback", memory.Get("key", "fallback"), "MemoryModuleSettings compares keys case-insensitively; the host compares ordinally.");
            memory.Set("cleared", null);
            AssertEqual("", memory.Get("cleared", "fallback"), "MemoryModuleSettings stored a null instead of \"\", so Get answered the stored null.");
            AssertEqual(7, memory.GetInt("missing", 7), "A missing int did not fall back.");
            AssertFalse(memory.Save(), "MemoryModuleSettings.Save reported a write it cannot make.");

            var fake = new FakeModuleSettings();
            fake.Set("Key", "value");
            AssertEqual("fallback", fake.Get("key", "fallback"), "FakeModuleSettings compares keys case-insensitively.");
            fake.Set("cleared", null);
            AssertEqual("", fake.Get("cleared", "fallback"), "FakeModuleSettings stored a null instead of \"\".");
            AssertTrue(fake.Save(), "A plain Save on the fake failed.");
            AssertEqual("", fake.Get("cleared", "fallback"), "The cleared key did not survive Save as \"\".");

            // A negative integer round-trips in every culture (F-A18). The in-tree writers store integers in the invariant
            // culture (the host's options pane for every Int field from host 1.14.0, SpeechStyleSettings, BrokerSettings),
            // so every reader parses with it: MemoryModuleSettings always did, while FakeModuleSettings (and the host, until
            // 1.14.0) parsed with the current culture, which in ar-EG, fa-IR and he-IL rejects the ASCII -7. WITNESS first:
            // the current-culture parse rejects it in at least one of the five, so the culture axis is live. The failure
            // text formats what was read with the invariant culture, so it does not print -7 in the culture under test.
            string stored = (-7).ToString(System.Globalization.CultureInfo.InvariantCulture);
            System.Globalization.CultureInfo startCulture = System.Globalization.CultureInfo.CurrentCulture;
            string[] cultures = { "sv-SE", "fi-FI", "ar-EG", "fa-IR", "he-IL" };
            try
            {
                var rejecting = new List<string>();
                foreach (string name in cultures)
                {
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(name);
                    int current;
                    if (!int.TryParse(stored, out current) || current != -7) rejecting.Add(name);
                }
                Console.WriteLine("  NOTE: the current culture rejects the invariant -7 in " +
                    (rejecting.Count == 0 ? "none" : string.Join(", ", rejecting)) + " of " + string.Join(", ", cultures) + ".");
                AssertTrue(rejecting.Count > 0, "WITNESS: the current culture parsed the invariant -7 in every one of " +
                    string.Join(", ", cultures) + ", so no culture here tells an invariant reader from a current-culture one.");
                foreach (string name in cultures)
                {
                    System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(name);
                    var memoryNegative = new MemoryModuleSettings();
                    memoryNegative.Set("n", stored);
                    int memoryRead = memoryNegative.GetInt("n", 999);
                    AssertTrue(memoryRead == -7, "MemoryModuleSettings did not read the invariant -7 back under " + name +
                        "; it read " + memoryRead.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
                    var fakeNegative = new FakeModuleSettings();
                    fakeNegative.Set("n", stored);
                    int fakeRead = fakeNegative.GetInt("n", 999);
                    AssertTrue(fakeRead == -7, "FakeModuleSettings did not read the invariant -7 back under " + name +
                        "; it read " + fakeRead.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
                    // The handle RecordingHost.GetSettings hands a module (N-bd-coordinator-01) parses on its own.
                    IModuleSettings handleNegative = new RecordingHost().GetSettings("n");
                    handleNegative.Set("n", stored);
                    int handleRead = handleNegative.GetInt("n", 999);
                    AssertTrue(handleRead == -7, "RecordingHost's settings handle did not read the invariant -7 back under " + name +
                        "; it read " + handleRead.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
                }
            }
            finally { System.Globalization.CultureInfo.CurrentCulture = startCulture; }
        }

        private static void TestModuleKitRecordingHost()
        {
            var host = new RecordingHost();

            // Contributions are recorded.
            host.AddTrayItems(new List<TrayItem> { new TrayItem { Label = "Do a thing" } });
            host.AddOptionsPane(new OptionsPane { Title = "Probe" });
            AssertEqual(1, host.TrayItems.Count, "A tray item was not recorded.");
            AssertEqual(1, host.OptionsPanes.Count, "An options pane was not recorded.");

            // Events reach a subscriber.
            int spawned = 0;
            host.CompanionSpawned += pet => spawned++;
            host.RaiseCompanionSpawned(new FakeCompanion());
            AssertEqual(1, spawned, "RaiseCompanionSpawned did not reach the handler.");

            // Speech is captured.
            host.SayAll("hello");
            AssertEqual(1, host.SaidLines.Count, "SayAll was not captured.");
            AssertEqual("hello", host.SaidLines[0], "The captured line was wrong.");

            // A registration handle UNREGISTERS (R-053): the chain entry and the public-list delegate both go,
            // for every registration style, so a module's Shutdown that drops a Dispose is visible through
            // this double. WITNESS first: the responders fire while registered.
            int dropFired = 0, pokeFired = 0, petDropFired = 0, petPokeFired = 0;
            IDisposable dropHandle = host.RegisterDropResponder(0, delegate { dropFired++; return true; });
            IDisposable pokeHandle = host.RegisterPokeResponder("m", 0, delegate { pokeFired++; return true; });
            IDisposable petDropHandle = host.RegisterCompanionDropResponder(5, delegate(ICompanion p) { petDropFired++; return false; });
            IDisposable petPokeHandle = host.RegisterCompanionPokeResponder("m", 5, delegate(ICompanion p) { petPokeFired++; return false; });
            host.RaiseDrop();
            host.RaisePokeResponders();
            AssertTrue(dropFired == 1 && petDropFired == 1 && pokeFired == 1 && petPokeFired == 1,
                "WITNESS: the four registered responders did not all fire while registered.");
            AssertTrue(host.DropResponders.Count == 1 && host.CompanionDropResponders.Count == 1 &&
                       host.PokeResponders.Count == 1 && host.CompanionPokeResponders.Count == 1,
                "WITNESS: the public lists do not hold the four registrations.");
            dropHandle.Dispose(); pokeHandle.Dispose(); petDropHandle.Dispose(); petPokeHandle.Dispose();
            AssertFalse(host.RaiseDrop(), "A disposed drop responder still claimed the drop.");
            AssertFalse(host.RaisePokeResponders(), "A disposed poke responder still claimed the poke.");
            AssertTrue(dropFired == 1 && petDropFired == 1 && pokeFired == 1 && petPokeFired == 1,
                "A disposed responder fired again: the handle removed nothing from the chain.");
            AssertTrue(host.DropResponders.Count == 0 && host.CompanionDropResponders.Count == 0 &&
                       host.PokeResponders.Count == 0 && host.CompanionPokeResponders.Count == 0,
                "A disposed registration stayed in its public list.");
            IDisposable hotkeyHandle = host.RegisterHotkey("Ctrl+Alt+K", delegate { });
            AssertEqual(1, host.RegisteredHotkeys.Count, "WITNESS: a hotkey was not recorded.");
            hotkeyHandle.Dispose();
            AssertEqual(0, host.RegisteredHotkeys.Count, "A disposed hotkey stayed recorded.");
            dropHandle.Dispose();   // a second Dispose is a no-op, as the host's Remover is

            // The speech chain arbitrates as the host does (RA-216): priority first with registration order
            // on ties, nothing while SpeechEnabled is off, a throwing responder declined and logged, and a
            // ONE-SHOT ShowBubble. Fallback-first registration is the shape that caught the old walk.
            var speechOrder = new List<string>();
            IDisposable fallback = host.RegisterSpeechResponder("m", 0, delegate(SpeechRequest r) { speechOrder.Add("fallback"); return true; });
            IDisposable engine = host.RegisterSpeechResponder("m", 10, delegate(SpeechRequest r)
            {
                speechOrder.Add("engine");
                r.ShowBubble(0); r.ShowBubble(0);
                r.SuppressBubble = true;
                return true;
            });
            // The ORDER is asserted before the return value: under a registration-order walk the fallback claims
            // first and the offer comes back false, and that symptom would otherwise mask the cause.
            bool engineClaimed = host.RaiseSpeechRequest("line one", null);
            AssertTrue(speechOrder.Count == 1 && speechOrder[0] == "engine",
                "The priority-10 engine registered second did not win over the priority-0 fallback registered first.");
            AssertTrue(engineClaimed, "The claiming engine's SuppressBubble did not come back.");
            AssertEqual(1, host.ShownBubbles.Count, "ShowBubble is not one-shot: two calls recorded two bubbles.");
            host.SpeechEnabled = false;
            speechOrder.Clear();
            AssertFalse(host.RaiseSpeechRequest("muted", null), "A speech offer was made while SpeechEnabled was off.");
            AssertEqual(0, speechOrder.Count, "A responder ran while SpeechEnabled was off.");
            host.SpeechEnabled = true;
            engine.Dispose();
            IDisposable thrower = host.RegisterSpeechResponder("m", 20, delegate(SpeechRequest r) { throw new InvalidOperationException("boom"); });
            speechOrder.Clear();
            int loggedBefore = host.LoggedLines.Count;
            AssertFalse(host.RaiseSpeechRequest("line two", null), "The fallback's claim (SuppressBubble false) came back true.");
            AssertTrue(speechOrder.Count == 1 && speechOrder[0] == "fallback",
                "A throwing responder was not treated as declined: the fallback after it did not run.");
            AssertTrue(host.LoggedLines.Count == loggedBefore + 1 && host.LoggedLines[loggedBefore].Contains("treated as declined"),
                "A throwing speech responder was not recorded in the log.");
            thrower.Dispose(); fallback.Dispose();
            AssertEqual(0, host.SpeechResponders.Count, "Disposed speech responders stayed in the public list.");
            AssertFalse(host.RaiseSpeechRequest("nobody", null), "An offer with no responders was claimed.");

            // PlayedSounds and StoppedSoundOwners are snapshots too (RA-215): Reminder plays its chime from a
            // pool thread while the test thread reads Count and [0].
            List<byte[]> playedView = host.PlayedSounds;
            host.PlaySound("m", new byte[3], 1.0);
            AssertEqual(0, playedView.Count, "A PlayedSounds view handed to a test moved under it.");
            AssertEqual(1, host.PlayedSounds.Count, "A fresh PlayedSounds read did not see the play.");
            AssertEqual(3, host.PlayedSounds[0].Length, "The recorded buffer is not the one handed in.");
            host.ClearPlayedSounds();
            AssertEqual(0, host.PlayedSounds.Count, "ClearPlayedSounds left a buffer behind.");
            List<string> stoppedView = host.StoppedSoundOwners;
            host.StopSound("m");
            AssertTrue(stoppedView.Count == 0 && host.StoppedSoundOwners.Count == 1, "StoppedSoundOwners is handed out live.");
            host.ClearStoppedSoundOwners();
            AssertEqual(0, host.StoppedSoundOwners.Count, "ClearStoppedSoundOwners left an owner behind.");
            // PlayedAnimations joined the snapshot set last (N-reminder-05): AgentFlow and Reminder read its
            // Count and indexer after raises their own tests make, and a module may play from any thread.
            List<string> animationView = host.PlayedAnimations;
            host.TryPlayAnimation(null, "wave");
            host.PlayAnimationAll(new[] { "boing", "jump" });
            AssertEqual(0, animationView.Count, "A PlayedAnimations view handed to a test moved under it.");
            AssertEqual(3, host.PlayedAnimations.Count, "A fresh PlayedAnimations read did not see the plays.");
            AssertTrue(host.PlayedAnimations[0] == "wave" && host.PlayedAnimations[2] == "jump", "The recorded animations are not the ones handed in, in order.");
            host.ClearPlayedAnimations();
            AssertEqual(0, host.PlayedAnimations.Count, "ClearPlayedAnimations left an animation behind.");
            // PickFilesToOpen records each request with all three values (N-bd-w3-remembrance-1-02): the fake answered
            // PickedFiles and dropped the title, the file kind and the extensions, so a module that asked the host's
            // dialog for the wrong kind of file passed its self-test. The extensions are a copy, so a module reusing its
            // array cannot rewrite the record. WITNESS: PickedFiles is still what comes back.
            var picker = new RecordingHost { PickedFiles = new List<string> { "a.wav" } };
            string[] askedFor = { "wav", "mp3" };
            IReadOnlyList<string> pickedBack = picker.PickFilesToOpen("Choose a recording", "Audio", askedFor);
            AssertTrue(pickedBack != null && pickedBack.Count == 1 && pickedBack[0] == "a.wav",
                "WITNESS: PickFilesToOpen no longer answers PickedFiles.");
            askedFor[0] = "txt";
            List<PickFileRequest> pickRequests = picker.PickFileRequests;
            AssertEqual(1, pickRequests.Count, "A PickFilesToOpen request was not recorded.");
            AssertTrue(pickRequests[0].Title == "Choose a recording" && pickRequests[0].FileKindLabel == "Audio" &&
                       pickRequests[0].Extensions != null && pickRequests[0].Extensions.Count == 2 &&
                       pickRequests[0].Extensions[0] == "wav" && pickRequests[0].Extensions[1] == "mp3",
                "The recorded PickFilesToOpen request does not hold the title, file kind and extensions passed: " + pickRequests[0]);
            picker.PickFilesToOpen("Second", "Text", new[] { "txt" });
            AssertEqual(1, pickRequests.Count, "A PickFileRequests view handed to a test moved under it.");
            AssertEqual(2, picker.PickFileRequests.Count, "A fresh PickFileRequests read did not see the second request.");
            picker.ClearPickFileRequests();
            AssertEqual(0, picker.PickFileRequests.Count, "ClearPickFileRequests left a request behind.");

            // PublishContext as the host does it (N-audit-1106-379). An empty key is dropped: the host returns at once,
            // and the fake stored and raised it as "", which ReadContext("") then answered. A subscriber that throws is
            // logged and skipped, and the next subscriber still runs: the fake invoked the multicast with no catch, so the
            // first throw escaped into the publisher and starved the rest. WITNESS: a normal subscriber sees a real key,
            // and ReadContext answers it.
            var context = new RecordingHost();
            var heard = new List<string>();
            context.ContextChanged += delegate(string key) { heard.Add("first:" + key); };
            context.PublishContext("m", "", "{\"v\":1}");
            AssertTrue(heard.Count == 0 && !context.PublishedContext.ContainsKey("") && context.ReadContext("") == "",
                "An empty context key was stored or raised; the host drops it.");
            context.PublishContext("m", null, "{\"v\":1}");
            AssertTrue(heard.Count == 0 && context.PublishedContext.Count == 0, "A null context key was stored or raised; the host drops it.");
            context.ContextChanged += delegate(string key) { throw new InvalidOperationException("boom"); };
            context.ContextChanged += delegate(string key) { heard.Add("third:" + key); };
            int contextLogBefore = context.LoggedLines.Count;
            bool escaped = false;
            try { context.PublishContext("m", "probe.key", "{\"v\":2}"); }
            catch (InvalidOperationException) { escaped = true; }
            AssertFalse(escaped, "A throwing ContextChanged subscriber escaped into the publisher.");
            AssertTrue(heard.Count == 2 && heard[0] == "first:probe.key",
                "WITNESS: a normal ContextChanged subscriber did not see the published key.");
            AssertEqual("third:probe.key", heard[1], "The subscriber after a throwing one did not run: the throw starved the rest.");
            AssertTrue(context.LoggedLines.Count == contextLogBefore + 1 &&
                       context.LoggedLines[contextLogBefore].Contains("ContextChanged subscriber threw and was skipped: InvalidOperationException: boom"),
                "A throwing ContextChanged subscriber was not recorded in the log.");
            AssertEqual("{\"v\":2}", context.ReadContext("probe.key"), "WITNESS: ReadContext did not answer the published key.");

            // The recorded lists are SNAPSHOTS taken under a lock (N-remembrance-01): a module appends from
            // whatever thread it calls on, the test reads on its own, and List<T> is safe for neither an
            // append during a foreach nor a Count read during a growth. A view handed out before an append
            // keeps its count; a fresh read sees the append; the Clear* methods are the reset, since a
            // Clear() on the view clears a copy.
            List<string> view = host.SaidLines;
            host.SayAll("later");
            AssertEqual(1, view.Count, "A list handed to a test moved under it: the fake hands out its live list again.");
            AssertEqual(2, host.SaidLines.Count, "A fresh read did not see the later line.");
            AssertEqual(2, host.BroadcastLines.Count, "The broadcast copy did not see both lines.");
            host.ClearSaidLines();
            AssertEqual(0, host.SaidLines.Count, "ClearSaidLines left lines behind.");
            AssertEqual(0, host.BroadcastLines.Count, "ClearSaidLines left the broadcast copy behind.");
            AssertEqual(0, host.SaidToCompanions.Count, "ClearSaidLines left the targeted copy behind.");

            // ...and a pool thread appending while this thread enumerates: nothing thrown, nothing lost. The
            // writer parks half way so one snapshot is provably taken mid-append (the WITNESS that the reader
            // overlapped the writer at all), then the rest is appended under continuous enumeration.
            var stress = new RecordingHost();
            const int Lines = 20000;
            var midway = new System.Threading.ManualResetEventSlim();
            var proceed = new System.Threading.ManualResetEventSlim();
            var enumeratedOnce = new System.Threading.ManualResetEventSlim();
            System.Threading.Tasks.Task writer = System.Threading.Tasks.Task.Run(delegate
            {
                for (int i = 0; i < Lines; i++)
                {
                    if (i == Lines / 2) { midway.Set(); proceed.Wait(); }
                    // The SECOND rendezvous (RA-338): the writer parks again at three quarters until the reader
                    // has completed one enumeration pass, so `enumerated > 0` below is a property of this code
                    // and not of the scheduler. Without it the reader had to observe IsCompleted == false in the
                    // few instructions after proceed.Set(), while the writer's remaining half took a millisecond
                    // or two: a reader descheduled right there saw the writer finished, enumerated nothing, and
                    // the group failed on a run nobody could reproduce. A THROW rather than a hang when the
                    // reader never signals, surfaced through GetResult() below as this group's own message.
                    if (i == Lines * 3 / 4 && !enumeratedOnce.Wait(TimeSpan.FromSeconds(30)))
                        throw new TimeoutException("The reader never signalled its first enumeration pass.");
                    stress.Log("probe", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            });
            AssertTrue(midway.Wait(TimeSpan.FromSeconds(30)), "The writer never reached the half-way mark.");
            AssertEqual(Lines / 2, stress.LoggedLines.Count,
                "WITNESS: the snapshot taken while the writer is parked half way does not hold exactly the lines written so far.");
            proceed.Set();
            int enumerated = 0;
            while (!writer.IsCompleted)
            {
                foreach (string line in stress.LoggedLines)
                    if (line == null) throw new InvalidOperationException("A null line was recorded.");
                enumerated++;
                if (enumerated == 1) enumeratedOnce.Set();
            }
            writer.GetAwaiter().GetResult();
            AssertEqual(Lines, stress.LoggedLines.Count, "Lines appended from a pool thread were lost.");
            AssertTrue(enumerated > 0, "The reader never enumerated while the writer ran.");
            stress.ClearLoggedLines();
            AssertEqual(0, stress.LoggedLines.Count, "ClearLoggedLines left lines behind.");

            // Responders are arbitrated in registration order: the first that returns true wins.
            var order = new List<string>();
            host.RegisterPokeResponder("first", 0, () => { order.Add("first"); return false; });
            host.RegisterPokeResponder("second", 0, () => { order.Add("second"); return true; });
            host.RegisterPokeResponder("third", 0, () => { order.Add("third"); return true; });
            AssertTrue(host.RaisePokeResponders(), "No poke responder claimed the poke.");
            AssertEqual(2, order.Count, "Arbitration did not stop at the first responder that spoke.");

            // ...and by PRIORITY across both registration styles, as the real host does. The double used
            // to discard the priority and run every legacy registration before any pet-aware one, so a
            // legacy responder at 0 pre-empted a pet-aware one at 10 -- the opposite of what a module
            // saw once loaded for real (F233). Registered legacy-first at the LOWER priority, so both the
            // priority order and the style interleaving are what decide this.
            var arbitrated = new RecordingHost();
            var fired = new List<string>();
            arbitrated.RegisterDropResponder(0, () => { fired.Add("legacy@0"); return true; });
            arbitrated.RegisterCompanionDropResponder(10, pet => { fired.Add("pet-aware@10"); return true; });
            AssertTrue(arbitrated.RaiseDrop(new FakeCompanion()), "No drop responder claimed the drop.");
            AssertEqual(1, fired.Count, "A claiming responder did not stop the chain.");
            AssertEqual("pet-aware@10", fired[0],
                "The higher-priority pet-aware responder did not run before the lower-priority legacy one.");
            // Equal priorities keep registration order, pet-aware first this time, so the tie-break is
            // what decides and not the style.
            var tied = new RecordingHost();
            var tiedOrder = new List<string>();
            tied.RegisterCompanionPokeResponder("a", 5, pet => { tiedOrder.Add("pet-aware"); return false; });
            tied.RegisterPokeResponder("b", 5, () => { tiedOrder.Add("legacy"); return true; });
            AssertTrue(tied.RaisePokeResponders(), "No poke responder claimed the tied poke.");
            AssertEqual("pet-aware", tiedOrder[0], "Equal priorities did not keep registration order.");
            AssertEqual(2, tiedOrder.Count, "The tied chain did not run both responders in order.");

            // ONE HANDLE PER CALL (N-bd-coordinator-01). CompanionHost builds a fresh ModuleSettings from settings.json on
            // every GetSettings, so a Set() without Save() on one handle never reaches the next one. RecordingHost handed
            // every call the module's one store until 2026-12-01, so a module that counted on such a value passed here and
            // lost it in the app. A held handle still reads, for a key it holds nothing unsaved for, what a test seeds into
            // the store after it was taken (read-through): the module self-tests that seed after Init stand on that. Its
            // own module id, so the store starts empty, and ahead of the legs below, so each of these three is the first
            // assertion its mutant breaks.
            IModuleSettings held = host.GetSettings("handles");
            host.SettingsFor("handles").Set("seeded", "yes");
            AssertEqual("yes", held.Get("seeded", null),
                "A held settings handle did not read a value seeded into the store after it was taken (read-through).");
            held.Set("k", "unsaved");
            AssertEqual("fallback", host.GetSettings("handles").Get("k", "fallback"),
                "A Set() without Save() on one settings handle was seen through the next GetSettings; the host's next handle reads settings.json, which that value never reached.");
            held.Save();
            AssertEqual("unsaved", host.GetSettings("handles").Get("k", null),
                "WITNESS: a value saved on one settings handle was not seen through the next GetSettings.");

            // Settings land in the module's store, one per module id, so a test can assert what a pane persisted.
            IModuleSettings settings = host.GetSettings("probe");
            settings.Set("k", "v");
            settings.Save();
            AssertEqual("v", host.SettingsFor("probe").Get("k", null), "Settings did not persist in the fake.");
            AssertEqual(1, host.SettingsFor("probe").SaveCount, "Save() was not counted.");

            // A failed Save() puts the values back (N-blinkingled-02): the host hands a fresh instance loaded
            // from disk to every GetSettings, and a write that failed never reached it, so a module that
            // re-reads after a failed write sees the click did nothing. The same handle still shows a Set()
            // before Save(), as the host's does.
            FakeModuleSettings probeSettings = host.SettingsFor("probe");
            probeSettings.FailSaves = true;
            settings.Set("k", "unsaved");
            AssertEqual("unsaved", settings.Get("k", null), "A Set() was not visible on the same handle before Save().");
            AssertFalse(settings.Save(), "FailSaves did not fail the save.");
            AssertEqual("v", settings.Get("k", null),
                "A failed Save() kept the unsaved value; the host's next GetSettings would have read the disk.");
            AssertEqual(2, probeSettings.SaveCount, "A failed Save() was not counted.");
            probeSettings.FailSaves = false;
            settings.Set("k", "saved");
            AssertTrue(settings.Save(), "WITNESS: a Save() with FailSaves off failed.");
            AssertEqual("saved", settings.Get("k", null), "WITNESS: a successful Save() did not keep the value.");

            // Storage is absent unless the test provides it (mirroring an undeclared Storage permission).
            AssertEqual(null, host.GetStorage("probe"), "Storage was handed out without being provided.");

            // The default pet manager refuses everything with a reason, like the host's own denying bridge.
            string error;
            ICompanionManager pets = host.GetCompanionManager("probe");
            AssertFalse(pets.ValidateXml("<xml/>", out error), "The default pet manager validated.");
            AssertTrue(!string.IsNullOrEmpty(error), "The refusal carried no reason.");
            AssertEqual("", pets.CompanionsDirectory, "The denying pet manager exposed a pets directory.");

            // The sentinel version keeps the loader's MinHostVersion gate quiet by default.
            AssertEqual("9999.0.0", host.HostVersion, "The default host version is not the high sentinel.");

            // Declared enforces EVERY gate the host has, not only the two Audio verbs (F234). A module that
            // declared only Speech: its link is refused and not recorded, its speech responder is never
            // offered anything, and it gets the denying companion manager.
            var gated = new RecordingHost { Declared = ModulePermissions.Speech };
            bool responderRan = false;
            gated.RegisterSpeechResponder("probe", 0, request => { responderRan = true; return true; });
            AssertFalse(gated.OpenLink("probe", "https://example.invalid/"), "OpenLink succeeded without Network.");
            AssertEqual(0, gated.OpenedLinks.Count, "A refused OpenLink was still recorded.");
            AssertFalse(gated.RaiseSpeechRequest("hello", null), "A speech responder was offered a line without Voice.");
            AssertFalse(responderRan, "A speech responder ran for a module that never declared Voice.");
            // Identity, not type: the host's CONFIGURED manager defaults to a denying one too, so "is
            // DenyingCompanionManager" would be true either way. What the gate hands out is a fresh
            // denying bridge that is NOT the configured object.
            AssertFalse(ReferenceEquals(gated.GetCompanionManager("probe"), gated.CompanionManager),
                "A module without Companions was handed the configured companion manager.");
            // WITNESS: the same calls succeed once the flags are declared, so the refusals above are the
            // gates and not a broken double.
            var permitted = new RecordingHost
            {
                Declared = ModulePermissions.Speech | ModulePermissions.Network | ModulePermissions.Voice | ModulePermissions.Companions,
            };
            bool permittedRan = false;
            permitted.RegisterSpeechResponder("probe", 0, request => { permittedRan = true; return true; });
            AssertTrue(permitted.OpenLink("probe", "https://example.invalid/"), "OpenLink failed with Network declared.");
            AssertEqual(1, permitted.OpenedLinks.Count, "A permitted OpenLink was not recorded.");
            permitted.RaiseSpeechRequest("hello", null);
            AssertTrue(permittedRan, "A speech responder was skipped with Voice declared.");
            AssertTrue(ReferenceEquals(permitted.GetCompanionManager("probe"), permitted.CompanionManager),
                "A module with Companions was not handed the configured companion manager.");
        }
    }
}
