using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("denied")]
    [InlineData("disconnected")]
    public Task Saved_versions_remain_readable_when_original_is_unavailable(string reason) => Scenario(async test =>
    {
        var (profile, backup, version) = CreateVersion(test);
        var directory = new DirectoryInfo(test.Source);
        using var user = WindowsIdentity.GetCurrent();
        var permissions = directory.GetAccessControl(AccessControlSections.Access);
        var denial = new FileSystemAccessRule(user.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        try
        {
            switch (reason)
            {
                case "missing":
                    File.Delete(Path.Combine(test.Source, version.RelativePath));
                    directory.Delete();
                    break;
                case "denied":
                    permissions.AddAccessRule(denial);
                    directory.SetAccessControl(permissions);
                    Assert.ThrowsAny<IOException>(() => new WindowsFileSystem().Identify(test.Source));
                    break;
                case "disconnected":
                    var used = DriveInfo.GetDrives().Select(drive => drive.Name[0]);
                    var free = "ZYXWVUTSRQPONMLKJIHGFEDCBA".Except(used).First();
                    profile = profile with { OriginalPath = $@"{free}:\{Path.GetFileName(test.Root)}\Original" };
                    break;
            }
            test.Model.Profiles.Add(profile);
            test.Model.ActiveProfile = profile;
            await DriveDialogs(Application.Current, test.Model, "Versions", ("Versions", dialog =>
            {
                var grid = ById<DataGrid>(dialog, "DialogList");
                Assert.Equal(version, Assert.Single(grid.Items.OfType<SavedVersion>()));
                grid.SelectedItem = grid.Items[0];
                Assert.True(ById<Button>(dialog, "ExportVersion").IsEnabled);
                Assert.False(ById<Button>(dialog, "DeleteVersion").IsEnabled);
                Assert.False(ById<Button>(dialog, "RestoreVersion").IsEnabled);
            }));
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(test.Root, "Export")).FullName, "restored.txt");
            if (reason == "disconnected")
            {
                await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, file));
                Assert.False(File.Exists(file));
            }
            else
            {
                if (reason == "missing")
                    await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, test.Source));
                var approve = InspectDialog(test.Window, "PlanReview", dialog =>
                {
                    Assert.Contains(file, ById<TextBox>(dialog, "PlanDestination").Text);
                    Click(ById<Button>(dialog, "ApprovePlan"));
                });
                await test.Model.TransferVersion(backup, version, file);
                await approve;
                Assert.Equal("previous", File.ReadAllText(file));
                await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, file));
            }
            await Assert.ThrowsAnyAsync<IOException>(() => test.Model.TransferVersion(backup, version, exportPath: null));
            Assert.Single(new VersionVault().List(backup, profile.Id).Versions);
            Assert.Equal("replacement", File.ReadAllText(Path.Combine(test.Target, version.RelativePath)));
        }
        finally
        {
            if (reason == "denied")
            {
                permissions.RemoveAccessRuleSpecific(denial);
                directory.SetAccessControl(permissions);
            }
        }
    });

    [Fact]
    public Task Version_export_rechecks_protected_originals_after_approval() => Scenario(async test =>
    {
        var (profile, backup, version) = CreateVersion(test);
        test.Model.Profiles.Add(profile);
        test.Model.ActiveProfile = profile;
        var protectedFile = Path.Combine(test.Source, "protected.txt");
        await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, protectedFile));
        var export = Directory.CreateDirectory(Path.Combine(test.Root, "Export")).FullName;
        var file = Path.Combine(export, "version.txt");
        var approve = InspectDialog(test.Window, "PlanReview", dialog =>
        {
            test.Model.OriginalPath = export;
            Click(ById<Button>(dialog, "ApprovePlan"));
        });
        await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, file));
        await approve;
        Assert.False(File.Exists(file));
        Assert.False(File.Exists(protectedFile));
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(test.Source, version.RelativePath)));
    });

    [Fact]
    public Task Version_export_refuses_linked_ancestors_and_unverified_vaults() => Scenario(async test =>
    {
        var (profile, backup, version) = CreateVersion(test);
        test.Model.Profiles.Add(profile);
        test.Model.ActiveProfile = profile;
        var root = new WindowsFileSystem().Identify(test.Root);
        SymbolicLinkTests.GiveLink(root, "alias", SymbolicLinkStamp.WindowsTag, "Original", directory: true);
        var alias = Path.Combine(test.Root, "alias");
        var destination = Path.Combine(test.Root, "export.txt");
        await Assert.ThrowsAnyAsync<IOException>(() => test.Model.TransferVersion(backup, version, Path.Combine(alias, "export.txt")));
        test.Model.OriginalPath = Path.Combine(alias, "missing");
        await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, destination));
        test.Model.OriginalPath = test.Source;
        File.WriteAllText(Path.Combine(test.Root, ".CopyKeel", "owner.v1"), "{}");
        await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, destination));
        Assert.False(File.Exists(destination));
        Assert.False(File.Exists(Path.Combine(test.Source, "export.txt")));
    });

    [Fact]
    public Task Version_export_rechecks_ownership_after_approval() => Scenario(async test =>
    {
        var (profile, backup, version) = CreateVersion(test);
        test.Model.Profiles.Add(profile);
        test.Model.ActiveProfile = profile;
        var destination = Path.Combine(test.Root, "export.txt");
        var approve = InspectDialog(test.Window, "PlanReview", dialog =>
        {
            File.WriteAllText(Path.Combine(test.Root, ".CopyKeel", "owner.v1"), "{}");
            Click(ById<Button>(dialog, "ApprovePlan"));
        });
        await Assert.ThrowsAsync<SafetyException>(() => test.Model.TransferVersion(backup, version, destination));
        await approve;
        Assert.False(File.Exists(destination));
    });

    [Fact]
    public Task Version_restore_with_accessible_original_keeps_the_replaced_backup() => Scenario(async test =>
    {
        var (profile, backup, version) = CreateVersion(test);
        test.Model.Profiles.Add(profile);
        test.Model.ActiveProfile = profile;
        await DriveDialogs(Application.Current, test.Model, "Versions",
            ("Versions", dialog =>
            {
                var grid = ById<DataGrid>(dialog, "DialogList");
                grid.SelectedItem = grid.Items[0];
                Click(ById<Button>(dialog, "RestoreVersion"));
            }),
            ("PlanReview", dialog => Click(ById<Button>(dialog, "ApprovePlan"))),
            ("Versions", dialog => Assert.Equal(2, ById<DataGrid>(dialog, "DialogList").Items.Count)));
        Assert.Equal("previous", File.ReadAllText(Path.Combine(test.Target, version.RelativePath)));
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(test.Source, version.RelativePath)));
        Assert.Equal(2, new VersionVault().List(backup, profile.Id).Versions.Count);
    });

    [Fact]
    public Task Version_browser_rejects_a_different_backup_volume() => Scenario(async test =>
    {
        var (profile, backup, _) = CreateVersion(test);
        var wrong = backup.Binding with { Volume = backup.Volume with { Serial = backup.Volume.Serial ^ 1 } };
        var changed = profile with { Destination = wrong };
        test.Model.Profiles.Add(changed);
        test.Model.ActiveProfile = changed;
        var before = test.Model.Status;
        test.Model.RunCommand("Versions");
        await WaitFor(() => test.Model.Idle && test.Model.Status != before);
        Assert.Contains("volume", test.Model.Status, StringComparison.OrdinalIgnoreCase);
        Assert.Single(new VersionVault().List(backup, profile.Id).Versions);
    });

    private static (Profile Profile, Endpoint Backup, SavedVersion Version) CreateVersion(DesktopCase test)
    {
        var disk = new WindowsFileSystem();
        var backup = disk.Identify(test.Target);
        var profile = new Profile { OriginalPath = test.Source, Destination = backup.Binding };
        var file = Path.Combine(test.Target, "document.txt");
        File.WriteAllText(file, "previous");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(Path.Combine(test.Source, "document.txt"), "replacement");
        var control = new OperationControl(CancellationToken.None);
        var session = new ComparisonService(disk).Compare(disk.Identify(test.Source), backup, new(), control, new());
        var plan = PlanBuilder.Build(session, profile.Id, new() { PreserveVersions = true }, 4096);
        var result = new CopyEngine(disk, test.Store.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(result.Successful, string.Join("\n", result.Issues));
        return (profile, backup, Assert.Single(new VersionVault().List(backup, profile.Id).Versions));
    }
}
