using System.Globalization;
using DesktopAICompanion.Shimeji;

namespace DesktopAICompanion
{
    /// <summary>
    /// F-A28 and F-A29 (phase F audit): two admission rules of the host's parity run, graded on their own here; the run's
    /// own refusal of each (exit 2, no trace) is shown with the real --shimeji-parity-run CLI in the commits that add them.
    /// </summary>
    internal static partial class Program
    {
        private static void RunParityScenarioRuleGroups()
        {
            Run("Parity scenario: a dpiScale that is not finite is refused, 1e400 included", () =>
            {
                double overflow = double.Parse("1e400", NumberStyles.Float, CultureInfo.InvariantCulture);
                foreach (double bad in new[] { overflow, -overflow, double.NaN })
                    AssertTrue(ParityScenarioRules.DpiScaleRefusal(bad) != null, "Admitted dpiScale " + bad.ToString("R", CultureInfo.InvariantCulture));
                foreach (double good in new[] { 1.0, 1.25, 2.0, double.MaxValue })
                    AssertEqual<string>(null, ParityScenarioRules.DpiScaleRefusal(good), "Refused dpiScale " + good.ToString("R", CultureInfo.InvariantCulture) + ".");
            });
            Run("Parity scenario: a start companion inside another's birth namespace is refused", () =>
            {
                foreach (string[] clash in new[] { new[] { "a", "a.b1" }, new[] { "a.b1", "a" }, new[] { "m1", "m2", "m1.b12.b3" }, new[] { "x", "x.b9" } })
                    AssertTrue(ParityScenarioRules.StarterNamespaceRefusal(clash) != null, "Admitted starters " + string.Join(", ", clash) + ".");
                foreach (string[] fine in new[] { new[] { "a", "z" }, new[] { "a", "a.b0" }, new[] { "a", "a.b01" }, new[] { "a", "ab1" },
                    new[] { "m1", "m10.b1" }, new[] { "a", "a.b1x" }, new[] { "a.b", "a" },
                    new[] { "left", "left.b1\n" }, new[] { "left", "left.b1\r\n" } })
                    AssertEqual<string>(null, ParityScenarioRules.StarterNamespaceRefusal(fine), "Refused starters " + string.Join(", ", fine) + ".");
            });
        }
    }
}
