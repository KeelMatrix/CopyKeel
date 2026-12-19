using System.Diagnostics;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class RestoreIoTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("CopyKeel-restore-").FullName;
    private readonly WindowsFileSystem disk;
    private readonly RestoreLocations locations;
    private readonly Endpoint source;
    private readonly Endpoint target;
    private readonly LocalState state;

    public RestoreIoTests()
    {
        state = new LocalState(Path.Combine(root, "Local"));
        disk = new WindowsFileSystem(state.Recovery);
        source = Folder("Backup");
        target = Folder("Recovered");
        locations = new RestoreLocations(state, [source.Binding]);
    }

    private Endpoint Folder(string path) => disk.Identify(Directory.CreateDirectory(Path.Combine(root, path)).FullName);

    [Fact]
    public void Manual_restore_can_create_exactly_one_confirmed_folder_even_if_the_original_is_missing()
    {
        var missing = Path.Combine(root, "Missing");
        state.SaveProfiles([new() { OriginalPath = missing, Destination = source.Binding }]);
        var parent = disk.Identify(root);
        Assert.Throws<ArgumentException>(() => disk.Identify("NotAbsolute"));
        Assert.Throws<DirectoryNotFoundException>(() => disk.Identify(missing));
        Assert.False(Directory.Exists(missing));
        var created = locations.CreateFolder(source, parent, "Different location");
        locations.Validate(source, created);
        Assert.Equal(disk.Identify(Path.Combine(root, "Different location")), created);
        Assert.False(Directory.Exists(missing));
        Assert.ThrowsAny<IOException>(() => locations.CreateFolder(source, parent, "Different location"));
        Assert.Throws<SafetyException>(() => locations.CreateFolder(source, parent, @"New\Nested"));
        Assert.False(Directory.Exists(Path.Combine(root, "New")));
        Assert.Throws<SafetyException>(() => locations.CreateFolder(source, source, "Unsafe"));
        Assert.False(Directory.Exists(Path.Combine(source.DisplayPath, "Unsafe")));
    }

    [Fact]
    public void Overlap_replaced_folders_reassigned_volumes_and_app_storage_fail_closed()
    {
        locations.Validate(source, target);
        Assert.Throws<SafetyException>(() => locations.Validate(source, source));
        var child = Folder(@"Backup\Child");
        Assert.Throws<SafetyException>(() => locations.Validate(source, child));
        Assert.Throws<SafetyException>(() => locations.Validate(child, source));
        var local = disk.Identify(state.DirectoryPath);
        Assert.Throws<SafetyException>(() => locations.Validate(local, target));
        Assert.Throws<SafetyException>(() => locations.Validate(source, local));
        Assert.Throws<SafetyException>(() => locations.Validate(source, Folder(@"Local\Active")));
        Assert.Throws<SafetyException>(() => locations.Validate(source, target with { Volume = target.Volume with { Serial = ~target.Volume.Serial } }));
        Assert.Throws<SafetyException>(() => locations.Validate(source with { DisplayPath = local.DisplayPath }, target));
        Directory.Move(target.DisplayPath, target.DisplayPath + "-old");
        Assert.Throws<DirectoryNotFoundException>(() => locations.Validate(source, target));
        Directory.CreateDirectory(target.DisplayPath);
        Assert.Throws<SafetyException>(() => locations.CreateFolder(source, target, "Unsafe"));
        Assert.False(Directory.Exists(Path.Combine(target.DisplayPath, "Unsafe")));
    }

    [Fact]
    public void Saved_and_manual_backup_bindings_remain_protected_when_missing_renamed_or_unreadable()
    {
        var nested = Folder(@"Recovered\Archive");
        Assert.Throws<SafetyException>(() => new RestoreLocations(state, [nested.Binding]).Validate(source, target));
        state.SaveProfiles([new() { OriginalPath = target.DisplayPath, Destination = nested.Binding }]);
        Assert.Throws<SafetyException>(() => locations.Validate(source, target));
        Assert.Throws<SafetyException>(() => locations.Validate(source, Folder(@"Recovered\Archive\Photos")));
        Directory.Move(nested.DisplayPath, nested.DisplayPath + "-old");
        Assert.Throws<SafetyException>(() => locations.CreateFolder(source, target, "Archive"));
        Assert.False(Directory.Exists(nested.DisplayPath));
        using var locked = File.Open(Path.Combine(state.DirectoryPath, "profiles.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<SafetyException>(() => locations.Validate(source, Folder("Other")));
    }

    [Fact]
    public void A_redirected_parent_or_root_cannot_point_into_backup_data()
    {
        var link = Path.Combine(root, "Link");
        CreateJunction(link, source.DisplayPath);
        try
        {
            Assert.ThrowsAny<IOException>(() => disk.Identify(link));
            Assert.ThrowsAny<IOException>(() => locations.Validate(source, target with { DisplayPath = link }));
            Assert.ThrowsAny<IOException>(() => locations.CreateFolder(source, target with { DisplayPath = link }, "Unsafe"));
            Assert.False(Directory.Exists(Path.Combine(source.DisplayPath, "Unsafe")));
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    private static void CreateJunction(string link, string destination)
    {
        var junction = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var option in new[] { "/d", "/c", "mklink", "/J", link, destination })
            junction.ArgumentList.Add(option);
        using var process = Process.Start(junction)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, output);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
