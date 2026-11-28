using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DesktopAICompanion.Shimeji;

namespace DesktopAICompanion
{
    /// <summary>Run all shared revision H and S10 candidate-scanner controls. Each group checks candidate,
    /// stop reason and absolute byte offset after exercising clean positive and negative marker witnesses.</summary>
    internal static partial class Program
    {
        private sealed class ParityScanVector
        {
            public readonly string Name;
            public readonly string Hex;
            public readonly bool Candidate;
            public readonly string Reason;
            public readonly int Offset;

            public ParityScanVector(string name, string hex, bool candidate, string reason, int offset)
            {
                Name = name;
                Hex = hex;
                Candidate = candidate;
                Reason = reason;
                Offset = offset;
            }
        }

        private const string SharedScanSha256 = "1d0b5b24a0bc60b10be325345aadd33ba6f2456bf806ad8e42fa335621908c6e";

        private static void RunParityScanGroups()
        {
            ParityScanVector[] vectors = null;
            Run("Parity scan controls: shared scanner fixture integrity", () => vectors = ReadSharedScanControls());
            if (vectors == null) return;
            foreach (ParityScanVector vector in vectors)
                Run("Parity scan vector " + vector.Name, () => TestParityScanVector(vector));
        }

        private static ParityScanVector[] ReadSharedScanControls()
        {
            // The build embeds the same repository file the comparer and oracle tests read, including its line endings.
            using (Stream source = typeof(Program).Assembly.GetManifestResourceStream("ParityScannerControls.json"))
            using (var copy = new MemoryStream())
            {
                AssertTrue(source != null, "Shared SCANNER-CONTROLS.json resource is missing.");
                source.CopyTo(copy);
                byte[] bytes = copy.ToArray();
                using (JsonDocument document = JsonDocument.Parse(bytes))
                {
                    JsonElement rows = document.RootElement.GetProperty("vectors");
                    AssertEqual(51, rows.GetArrayLength(), "Shared SCANNER-CONTROLS.json vector count differs.");
                    AssertEqual(SharedScanSha256, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                        "Shared SCANNER-CONTROLS.json bytes differ from the reviewed successor.");
                    var result = new ParityScanVector[rows.GetArrayLength()];
                    int index = 0;
                    foreach (JsonElement row in rows.EnumerateArray())
                        result[index++] = new ParityScanVector(row.GetProperty("name").GetString(), row.GetProperty("inputHex").GetString(),
                            row.GetProperty("candidate").GetBoolean(), row.GetProperty("stopReason").GetString(), row.GetProperty("offset").GetInt32());
                    return result;
                }
            }
        }

        private static void TestParityScanVector(ParityScanVector vector)
        {
            // Both 38 bytes long; a complete document stops none at input length (H :60).
            byte[] clean = Encoding.ASCII.GetBytes("{\"schema\":\"shimeji-parity-scenario/2\"}");
            byte[] legacy = Encoding.ASCII.GetBytes("{\"schema\":\"shimeji-parity-scenario/1\"}");
            AssertParityScan("WITNESS clean candidate", clean, true, ParityScenarioScan.ReasonNone, clean.Length);
            AssertParityScan("WITNESS clean no-candidate", legacy, false, ParityScenarioScan.ReasonNone, legacy.Length);
            AssertParityScan("vector", ParityScanBytes(vector.Hex), vector.Candidate, vector.Reason, vector.Offset);
        }

        private static void AssertParityScan(string leg, byte[] input, bool candidate, string reason, int offset)
        {
            ParityScenarioScan.Result result = ParityScenarioScan.Scan(input);
            if (result.Candidate == candidate && string.Equals(result.Reason, reason, StringComparison.Ordinal)
                && result.Offset == offset)
                return;
            throw new InvalidOperationException(
                leg + ": expected candidate " + candidate + ", " + reason + " at " +
                offset.ToString(CultureInfo.InvariantCulture) + "; got candidate " + result.Candidate + ", " +
                (result.Reason ?? "(no reason)") + " at " + result.Offset.ToString(CultureInfo.InvariantCulture) + ".");
        }

        private static byte[] ParityScanBytes(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int index = 0; index < bytes.Length; index++)
                bytes[index] = byte.Parse(hex.Substring(index * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return bytes;
        }
    }
}
