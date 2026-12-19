using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class RestoreIoTests
{
    [Fact]
    public void Missing_manual_backup_is_protected_before_comparison_and_explicit_folder_creation()
    {
        var manual = Path.Combine(target.DisplayPath, "unused", "..", "My backup", "Photos");
        var guard = new RestoreLocations(state, [], manual);
        Assert.Throws<SafetyException>(() => guard.Validate(source, target));
        Assert.Throws<SafetyException>(() => guard.CreateFolder(source, target, "My backup"));
        Assert.False(Directory.Exists(Path.Combine(target.DisplayPath, "My backup")));

        var sibling = guard.CreateFolder(source, target, "Restored photos");
        guard.Validate(source, sibling);
        var nested = Folder(@"Recovered\My backup\Photos\2026");
        Assert.Throws<SafetyException>(() => guard.Validate(source, nested));
        var extended = new RestoreLocations(state, [], @"\\?\" + Path.GetFullPath(manual));
        Assert.Throws<SafetyException>(() => extended.Validate(source, nested));
    }

    [Fact]
    public void Invalid_manual_edits_do_not_block_valid_restore_and_redirected_paths_fail_closed()
    {
        foreach (var text in new[] { "", "not absolute", Path.Combine(target.DisplayPath, "Invalid?") })
            new RestoreLocations(state, [], text).Validate(source, target);

        var link = Path.Combine(root, "Other");
        CreateJunction(link, target.DisplayPath);
        try
        {
            var guard = new RestoreLocations(state, [], Path.Combine(link, "Photos"));
            Assert.ThrowsAny<IOException>(() => guard.Validate(source, target));
        }
        finally
        {
            Directory.Delete(link);
        }
    }
}
