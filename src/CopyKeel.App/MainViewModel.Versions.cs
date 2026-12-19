using System.IO;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class MainViewModel
{
    private async Task ViewVersions()
    {
        var profile = ActiveProfile!;
        var backup = await Track((operation, tracker) =>
        {
            var target = disk.Resolve(profile.Destination!);
            WindowsFileSystem.ValidateRoots(disk.Identify(profile.OriginalPath), target);
            return target;
        }, heading: "Checking saved profile");
        var inventory = await Track((operation, tracker) => versions.List(backup, profile.Id, operation.Token), heading: "Finding saved versions");
        while (dialogs.Versions(inventory) is { } choice)
        {
            if (choice.Action == "Remove")
            {
                if (dialogs.Confirm("Remove saved version", $"Permanently remove the saved version of {choice.Item.RelativePath} from {choice.Item.SavedUtc:g} UTC?",
                    "Delete version", defaultAction: false))
                {
                    await Track((operation, tracker) =>
                    {
                        using var exclusive = store.Recovery.LockForUserAction(backup);
                        versions.Remove(backup, choice.Item);
                        return true;
                    }, heading: "Deleting the selected version");
                }
            }
            else
            {
                var restore = choice.Action == "Restore";
                var target = backup;
                var relative = choice.Item.RelativePath;
                if (!restore)
                {
                    if (dialogs.Save("Export saved version", Path.GetFileName(relative), "All files (*.*)|*.*") is not { } file)
                        continue;
                    (target, relative) = await ExportTarget(file, profile.OriginalPath);
                }
                var sources = ProtectedOriginals(profile.OriginalPath);
                var plan = await Track((operation, tracker) =>
                {
                    RequireOutsideOriginals(target, RelativePath.Parent(relative), sources);
                    var transfer = versions.PrepareTransfer(backup, choice.Item, target, relative, restore, copy);
                    engine.CheckBeforeApproval(transfer);
                    return transfer;
                }, heading: "Checking version and destination");
                if (await dialogs.ConfirmPlan(plan, version: choice.Item, restore: restore) is { } approved)
                {
                    var approval = approved.ApproveArchiveTransfer();
                    if (restore)
                        ClearSession();
                    await RunPlan(approved, approval);
                }
            }
            inventory = await Track((operation, tracker) => versions.List(backup, profile.Id, operation.Token), heading: "Finding saved versions");
        }
    }
}
