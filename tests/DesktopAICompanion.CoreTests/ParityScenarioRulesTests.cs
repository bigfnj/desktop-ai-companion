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
        }
    }
}
