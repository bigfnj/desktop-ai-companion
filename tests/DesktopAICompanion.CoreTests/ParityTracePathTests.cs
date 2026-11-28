using System;
using System.IO;
using System.Text;
using DesktopAICompanion.Shimeji;

namespace DesktopAICompanion
{
    internal static partial class Program
    {
        private static void RunParityTracePathGroups()
        {
            Run("Parity paths: input share diagnostics", () =>
            {
                const string local = @"Q:\test\result.jsonl", mapped = @"Z:\assets", share = @"\\server.invalid\art\assets";
                var paths = new ParityTracePaths(local, p => p == mapped ? new[] { mapped, share } : new[] { p, p });
                foreach (string role in new[] { "the converter ", "the pets folder ", "the pet folder ", "the scenario's pack folder " })
                {
                    AssertEqual(null, paths.Overlap(mapped, role), "Unrelated spellings overlapped.");
                    paths.Overlap(mapped, role);
                }
                using (var log = new StringWriter())
                {
                    paths.WriteShareNotes(log);
                    string[] lines = log.ToString().Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                    AssertEqual(4, lines.Length, "Each input role needs one share diagnostic.");
                    foreach (string role in new[] { "the converter ", "the pets folder ", "the pet folder ", "the scenario's pack folder " })
                        AssertTrue(Array.Exists(lines, line => line.Contains(role + mapped + " resolves to the share " + share)),
                            "Missing role and resolved spelling for " + role);
                }
            });
            Run("Parity paths: trace share diagnostic", () =>
            {
                const string mapped = @"Z:\out", share = @"\\server.invalid\art\out";
                var paths = new ParityTracePaths(mapped, p => new[] { mapped, share });
                using (var log = new StringWriter())
                {
                    paths.WriteShareNotes(log);
                    AssertTrue(log.ToString().Contains("the trace path resolves to the share " + share), "Missing resolved trace share.");
                }
            });
            Run("Parity paths: resolved folder alias", () =>
            {
                const string view = @"Q:\fixture\pets::$INDEX_ALLOCATION\new.jsonl", folder = @"Q:\fixture\pets";
                var paths = new ParityTracePaths(view, p => p == view ? new[] { view, folder + @"\new.jsonl" } : new[] { p, p });
                AssertEqual("inside the pets folder " + folder, paths.Overlap(folder, "the pets folder "), "Resolved alias did not overlap.");
                var sibling = new ParityTracePaths(@"Q:\fixture\pets2\new.jsonl", p => new[] { p, p });
                AssertEqual(null, sibling.Overlap(folder, "the pets folder "), "Sibling prefix matched a folder.");
            });
            Run("Parity paths: written folder spelling", () =>
            {
                const string input = @"Q:\in", trace = @"Q:\in\out", resolved = @"Q:\elsewhere\out";
                var paths = new ParityTracePaths(trace, p => p == trace ? new[] { trace, resolved } : new[] { input, input });
                AssertEqual("inside the converter " + input, paths.Overlap(input, "the converter "), "Written spelling did not overlap.");
            });
            Run("Parity paths: long path forms", () =>
            {
                AssertEqual(@"\\?\UNC\server.invalid\fixture", ParityTracePaths.LongPathForm(@"\\server.invalid\fixture"), "Share long form changed.");
                AssertEqual(@"\\?\Q:\fixture", ParityTracePaths.LongPathForm(@"\\?\Q:\fixture"), "Prefixed long form changed.");
                AssertEqual(@"\\?\Q:\fixture", ParityTracePaths.LongPathForm(@"\\.\Q:\fixture"), "Device long form changed.");
                AssertEqual(@"\\?\Q:\fixture", ParityTracePaths.LongPathForm(@"Q:\fixture"), "Drive long form changed.");
            });
            Run("Parity paths: written input folder", () =>
            {
                const string input = @"Q:\view", resolved = @"Q:\real", trace = @"Q:\view\out";
                var paths = new ParityTracePaths(trace, p => p == trace ? new[] { trace, trace } : new[] { input, resolved });
                AssertEqual("inside the converter " + input, paths.Overlap(input, "the converter "), "Written input folder did not overlap.");
            });
            Run("Parity paths: final name length", () =>
            {
                var buffer = new StringBuilder(@"\\?\UNC\server.invalid\fixture");
                AssertEqual(null, ParityTracePaths.FinalName(buffer, 0), "An empty final name counted as a resolution.");
                AssertEqual(null, ParityTracePaths.FinalName(buffer, buffer.Capacity + 1), "An incomplete final name counted as a resolution.");
                AssertEqual(@"\\server.invalid\fixture", ParityTracePaths.FinalName(buffer, buffer.Length), "Resolved share spelling changed.");
            });
        }

    }
}
