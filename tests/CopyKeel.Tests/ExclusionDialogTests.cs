using CopyKeel.App;

namespace CopyKeel.Tests;

public sealed class ExclusionDialogTests
{
    [Theory]
    [InlineData("**/node_modules/**", "Valid rule. It is in the list")]
    [InlineData("*.tmp", "Valid rule. Add it")]
    [InlineData("/src/LICENSE", "Valid rule. Add it")]
    [InlineData("src/node_modules/package.json", "matches a rule")]
    [InlineData("src/node_modules", "If this path is a folder")]
    [InlineData("src/cache/deep/file.txt", "parent folder “src\\cache” matches")]
    [InlineData("src/report.txt", "matches no exclusion rule")]
    public void Check_accepts_rules_and_reports_effective_path_exclusions(string input, string result)
    {
        Assert.Contains(result, Dialogs.CheckExclusion(["**/node_modules/**", "/src/cache"], input),
            StringComparison.Ordinal);
    }
}
