using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Theory]
    [InlineData("other.txt", 511)]
    [InlineData(".copykeel-tmp-unknown", 0)]
    public Task ExcludeBatch_rejected_batch_keeps_entire_comparison_usable(string second, int count) => Scenario(async test =>
    {
        var model = test.Model;
        var profile = new Profile
        {
            Name = "Rules", OriginalPath = test.Source, Destination = new WindowsFileSystem().Identify(test.Target).Binding,
            Comparison = new() { Exclusions = Enumerable.Range(0, count).Select(i => $"/skip{i}").ToArray() }
        };
        model.Profiles.Add(profile);
        model.ActiveProfile = profile;
        File.WriteAllText(Path.Combine(test.Source, "first.txt"), "first");
        File.WriteAllText(Path.Combine(test.Source, second), "second");
        await CompareFixture(model);
        var before = model.Rows;
        var selection = model.Selection;
        model.Highlight([before.Single(row => row.Name == "first.txt"), before.Single(row => row.Name == second)]);
        Assert.True(model.Commands["Exclude"].CanExecute(null));
        model.RunCommand("Exclude");
        await WaitFor(() => model.Idle && File.Exists(Path.Combine(test.Store.DirectoryPath, "diagnostic.log")));
        Assert.True(model.Commands["Apply"].CanExecute(null));
        Assert.True(model.Commands["Exclude"].CanExecute(null));
        Assert.Same(before, model.Rows);
        Assert.Equal(selection, model.Selection);
        Assert.False(model.IsModified);
    });
}
