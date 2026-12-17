using CopyKeel.App;

namespace CopyKeel.Tests;

public sealed class ExclusionDialogTests
{
    [Theory]
    [InlineData("**/node_modules/**", false, "Valid rule. It is in the list")]
    [InlineData("*.tmp", false, "Valid rule. Add it")]
    [InlineData("/src/LICENSE", false, "Valid rule. Add it")]
    [InlineData("src/node_modules/package.json", false, "matches a rule")]
    [InlineData("src/node_modules", true, "matches a rule")]
    [InlineData("src/cache/deep/file.txt", false, "parent folder “src\\cache” matches")]
    [InlineData("src/report.txt", false, "matches no exclusion rule")]
    public void Check_accepts_rules_and_reports_effective_path_exclusions(string input, bool folder, string result)
    {
        Assert.Contains(result, Dialogs.CheckExclusion(["**/node_modules/**", "/src/cache"], input, folder),
            StringComparison.Ordinal);
    }
}
