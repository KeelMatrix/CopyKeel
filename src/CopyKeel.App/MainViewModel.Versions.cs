using System.IO;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class MainViewModel
{
    private async Task ViewVersions()
    {
        var profile = ActiveProfile!;
        var backup = await Track((_, _) => disk.Resolve(profile.Destination!), heading: "Checking backup drive");
        while (true)
        {
            var (inventory, canChangeBackup) = await Track((operation, _) =>
            {
                var items = versions.List(backup, profile.Id, operation.Token);
                try
                {
                    WindowsFileSystem.ValidateRoots(disk.Identify(profile.OriginalPath), backup);
                    return (items, true);
                }
                catch (Exception failure) when (IsLocationError(failure))
                {
                    return (items, false);
                }
            }, heading: "Finding saved versions");
            if (dialogs.Versions(inventory, canChangeBackup) is not { } choice)
                return;
            if (choice.Action == "Remove")
            {
                if (dialogs.Confirm("Remove saved version", $"Permanently remove the saved version of {choice.Item.RelativePath} from {choice.Item.SavedUtc:g} UTC?",
                    "Delete version", defaultAction: false))
                {
                    var sources = ProtectedOriginals(profile.OriginalPath);
                    await Track((operation, tracker) =>
                    {
                        WindowsFileSystem.ValidateRoots(disk.Identify(profile.OriginalPath), backup);
                        RequireOutsideOriginals(backup, "", sources);
                        using var exclusive = store.Recovery.LockForUserAction(backup);
                        versions.Remove(backup, choice.Item);
                        return true;
                    }, heading: "Deleting the selected version");
                }
            }
            else if (choice.Action == "Restore")
                await TransferVersion(backup, choice.Item, exportPath: null);
            else if (dialogs.Save("Export saved version", Path.GetFileName(choice.Item.RelativePath), "All files (*.*)|*.*") is { } file)
                await TransferVersion(backup, choice.Item, file);
        }
    }

    internal async Task TransferVersion(Endpoint backup, SavedVersion version, string? exportPath)
    {
        if (ActiveProfile is not { } profile || profile.Destination != backup.Binding)
            throw new SafetyException("Check the selected profile and backup drive again.");
        var restore = exportPath is null;
        var path = restore ? null : Path.GetFullPath(exportPath!);
        var relative = path is null ? version.RelativePath : Path.GetFileName(path);
        var sources = ProtectedOriginals(profile.OriginalPath);
        var plan = await Track((operation, _) =>
        {
            var target = path is null ? backup : disk.Identify(Path.GetDirectoryName(path)!);
            CheckDestination(target, operation);
            var transfer = versions.PrepareTransfer(backup, version, target, relative, restore, copy);
            if (transfer.ProfileId != profile.Id)
                throw new SafetyException("The selected version belongs to another profile.");
            engine.CheckBeforeApproval(transfer);
            return transfer;
        }, heading: "Checking version and destination");
        if (await dialogs.ConfirmPlan(plan, version: version, restore: restore) is not { } approved)
            return;
        if (profile != ActiveProfile)
            throw new StaleDataException("The selected profile changed during review. Open saved versions again.");
        sources = ProtectedOriginals(profile.OriginalPath);
        using var selected = await Track((operation, _) =>
        {
            CheckDestination(approved.Backup, operation);
            return versions.PinForTransfer(backup, version);
        }, heading: "Rechecking version and destination");
        var approval = approved.ApproveArchiveTransfer();
        if (restore)
            ClearSession();
        await RunPlan(approved, approval);

        void CheckDestination(Endpoint target, OperationControl operation)
        {
            if (restore)
            {
                WindowsFileSystem.ValidateRoots(disk.Identify(profile.OriginalPath), backup);
                RequireOutsideOriginals(target, RelativePath.Parent(relative), sources);
                return;
            }
            RequireOutsideOriginals(target, relative, (sources.Known, []));
            foreach (var source in sources.Entered)
            {
                operation.Checkpoint();
                try
                {
                    WindowsFileSystem.RequireSeparateExport(target, relative, source);
                }
                catch (Exception failure) when (IsLocationError(failure))
                {
                    throw new SafetyException($"Choose an export location outside {source}. " +
                        $"If its drive is disconnected, reconnect it so CopyKeel can check the folders are separate. {failure.Message}");
                }
            }
        }
    }
}
