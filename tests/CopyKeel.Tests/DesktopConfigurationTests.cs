using System.Windows;
using System.Windows.Controls;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Theory]
    [InlineData("SaveProfile")]
    [InlineData("DeleteProfile")]
    [InlineData("NewProfile")]
    [InlineData("Rebind")]
    [InlineData("Import")]
    [InlineData("CompareAll")]
    public Task Config_locked_profiles_keep_saved_collection_active_choice_and_edits(string command) => Scenario(async test =>
    {
        var (saved, _) = PrepareWorkflow(test);
        var model = test.Model;
        var state = Path.Combine(test.Store.DirectoryPath, "profiles.json");
        var bytes = File.ReadAllBytes(state);
        var replacement = Directory.CreateDirectory(Path.Combine(test.Root, "Other")).FullName;
        model.Mode = ComparisonMode.Strict;
        await WaitFor(() => model.BackupPath == test.Target);
        if (command == "Rebind")
            model.BackupPath = replacement;
        var events = 0;
        model.Profiles.CollectionChanged += (_, _) => events++;
        using (File.Open(state, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (command == "Import")
            {
                var path = Path.Combine(test.Root, "Imported.json");
                LocalState.Export(path, saved);
                var failure = await Record.ExceptionAsync(() => model.ImportProfile(path));
                Assert.True(failure is IOException or UnauthorizedAccessException);
            }
            else
            {
                if (command is "SaveProfile" or "NewProfile")
                    await DriveDialogs(Application.Current, model, command, ("ProfileName", dialog =>
                    {
                        ById<TextBox>(dialog, "Name").Text = "Not saved";
                        Click(ById<Button>(dialog, "Save"));
                    }));
                else
                    await DriveDialogs(Application.Current, model, command,
                        ("Confirmation", dialog => Click(ById<Button>(dialog, "Confirm"))));
                await WaitFor(() => model.Idle && File.Exists(Path.Combine(test.Store.DirectoryPath, "diagnostic.log")));
            }
        }
        Assert.Equal(bytes, File.ReadAllBytes(state));
        Assert.Equal(0, events);
        Assert.Same(saved, Assert.Single(model.Profiles));
        Assert.Same(saved, model.ActiveProfile);
        Assert.True(model.IsModified);
        Assert.Equal(ComparisonMode.Strict, model.Mode);
        if (command == "Rebind")
            Assert.Equal(replacement, model.BackupPath);
    });

    [Fact]
    public Task Config_profile_limit_rejects_new_profile_without_publishing() => Scenario(async test =>
    {
        var (saved, _) = PrepareWorkflow(test);
        var model = test.Model;
        for (var i = 1; i < 250; i++)
            model.Profiles.Add(saved with { Id = Guid.NewGuid(), Name = $"Projects {i}" });
        test.Store.SaveProfiles(model.Profiles);
        var expected = model.Profiles.ToArray();
        model.Mode = ComparisonMode.Strict;
        await WaitFor(() => model.BackupPath == test.Target);
        await DriveDialogs(Application.Current, model, "NewProfile",
            ("ProfileName", dialog => Click(ById<Button>(dialog, "Save"))));
        await WaitFor(() => model.Idle && model.Status.Contains("250", StringComparison.Ordinal));
        Assert.Equal(expected, model.Profiles);
        Assert.Same(saved, model.ActiveProfile);
        Assert.True(model.IsModified);
    });
}
