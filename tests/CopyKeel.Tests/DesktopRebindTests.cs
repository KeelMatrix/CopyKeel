using System.Windows;
using System.Windows.Controls;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task Config_rebind_preserves_unrelated_edits_and_requires_both_locations() => Scenario(async test =>
    {
        var (saved, _) = PrepareWorkflow(test);
        var model = test.Model;
        var replacement = Directory.CreateDirectory(Path.Combine(test.Root, "Other backup")).FullName;
        model.Mode = ComparisonMode.Strict;
        model.OriginalPath = Directory.CreateDirectory(Path.Combine(test.Root, "Other original")).FullName;
        model.BackupPath = replacement;
        await DriveDialogs(Application.Current, model, "Rebind", ("Confirmation", dialog => dialog.Close()));
        Assert.Same(saved, model.ActiveProfile);
        Assert.Equal(replacement, model.BackupPath);
        string? text = null;
        await DriveDialogs(Application.Current, model, "Rebind", ("Confirmation", dialog =>
        {
            text = string.Join(" ", Elements<TextBlock>(dialog).Select(element => element.Text));
            var confirm = ById<Button>(dialog, "Confirm");
            Assert.False(confirm.IsDefault);
            Click(confirm);
        }));
        await WaitFor(() => model.ActiveProfile?.Destination != saved.Destination);
        var updated = Assert.Single(test.Store.LoadProfiles().Value);
        Assert.Equal(saved.OriginalPath, updated.OriginalPath);
        Assert.Equal(saved.Comparison.Mode, updated.Comparison.Mode);
        Assert.Equal(new WindowsFileSystem().Identify(replacement).Binding, updated.Destination);
        Assert.Equal(ComparisonMode.Strict, model.Mode);
        Assert.True(model.IsModified);
        Assert.Contains(saved.Destination!.RelativeRoot, text);
        Assert.Contains(replacement, text);
    });

    [Fact]
    public Task Config_rebind_can_pick_a_folder_when_the_saved_drive_is_absent() => Scenario(async test =>
    {
        var model = test.Model;
        var profile = new Profile
        {
            Name = "Disconnected", OriginalPath = test.Source,
            Destination = new(new($@"\\?\Volume{{{Guid.NewGuid()}}}", 0x12345678, "NTFS"), "LostFolder")
        };
        test.Store.SaveProfiles([profile]);
        model.Profiles.Add(profile);
        model.ActiveProfile = profile;
        await model.RebindBackup((_, _) => null);
        Assert.Same(profile, model.ActiveProfile);
        var confirmation = InspectDialog(test.Window, "Confirmation", dialog =>
        {
            var text = string.Join(" ", Elements<TextBlock>(dialog).Select(item => item.Text));
            Assert.Contains(profile.Destination.Volume.Id, text);
            Assert.Contains(profile.Destination.RelativeRoot, text);
            Assert.Contains(test.Target, text);
            Click(ById<Button>(dialog, "Confirm"));
        });
        await model.RebindBackup((_, _) => test.Target);
        await confirmation;
        Assert.Equal(new WindowsFileSystem().Identify(test.Target).Binding, model.ActiveProfile?.Destination);
        Assert.Equal(test.Target, model.BackupPath);
        Assert.False(model.IsModified);
        Assert.Equal(model.ActiveProfile?.Destination, Assert.Single(test.Store.LoadProfiles().Value).Destination);
    });

    [Fact]
    public Task Config_rebind_checks_overlap_with_the_saved_original_even_if_edited() => Scenario(async test =>
    {
        var (saved, _) = PrepareWorkflow(test);
        var model = test.Model;
        model.OriginalPath = Directory.CreateDirectory(Path.Combine(test.Root, "Other original")).FullName;
        model.BackupPath = Path.Combine(test.Source, "Designs");
        model.RunCommand("Rebind");
        await WaitFor(() => model.Idle && File.Exists(Path.Combine(test.Store.DirectoryPath, "diagnostic.log")));
        Assert.Same(saved, model.ActiveProfile);
        Assert.Equal(saved.Destination, Assert.Single(test.Store.LoadProfiles().Value).Destination);
        Assert.True(model.IsModified);
    });
}
