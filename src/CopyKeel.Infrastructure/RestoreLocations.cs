using CopyKeel.Core;

namespace CopyKeel.Infrastructure;

/// <summary>
/// Grants a restore a write scope independent of backup and saved-version transfers.
/// The selected source, profile backups and application state stay outside that scope.
/// </summary>
public sealed class RestoreLocations(LocalState state, IEnumerable<VolumeBinding> protectedBackups,
    string? manualBackup = null)
{
    private readonly VolumeBinding[] known = protectedBackups.Distinct().ToArray();
    private readonly WindowsFileSystem disk = new(state.Recovery);

    internal static void RequirePlan(SyncPlan plan, OperationControl control)
    {
        if (plan.Restore is not (RestoreMode.MissingOnly or RestoreMode.ReviewAll) || plan.IsArchiveTransfer ||
            plan.Options.PreserveVersions || plan.ProfileId != Guid.Empty || plan.Options.Verification != VerificationMode.Sha256)
            throw new SafetyException("The restore plan needs a new comparison.");
        for (var i = 0; i < plan.Operations.Length; i++)
        {
            if ((i & 255) == 0)
                control.Checkpoint();
            ref readonly var item = ref plan.Operations.ItemRef(i);
            if (item.Keep is not null || item.ArchiveSource is not null || item.Original.Reparse ||
                item.OriginalParent is null || (item.ParentOperation < 0 && item.BackupParent is null) ||
                ContainsArtifact(item.RelativePath, item.Original.IsDirectory))
                throw new SafetyException("Only regular files and checked folders can be restored.");
            if (item.Type == OperationType.CreateDirectory)
            {
                if (!item.Original.IsDirectory || item.OriginalDirectory is null || item.ExpectedBackup.HasValue)
                    throw new SafetyException("A restore cannot replace an existing folder.");
            }
            else if (!item.Original.IsDirectory && item.RestoreSource.HasValue &&
                item.Type == OperationType.CopyFile && !item.ExpectedBackup.HasValue && !item.RestoreTarget.HasValue)
                continue;
            else if (plan.Restore != RestoreMode.ReviewAll || item.Type != OperationType.UpdateFile ||
                item.Original.IsDirectory || item.ExpectedBackup is not { IsDirectory: false, Reparse: false } ||
                !item.ConflictApproved || item.Evidence is null || !item.RestoreSource.HasValue || !item.RestoreTarget.HasValue)
                throw new SafetyException("Review each existing file before replacing it.");
        }
    }

    // The vault is a directory. A regular file named .CopyKeel cannot be a vault.
    internal static bool ContainsArtifact(string relative, bool directory)
    {
        if (!relative.Contains(".copykeel", StringComparison.OrdinalIgnoreCase))
            return false;
        var parts = relative.Split('\\');
        for (var i = 0; i < parts.Length; i++)
            if (Exclusions.IsPotentialArtifact(parts[i]) && (directory || i < parts.Length - 1 ||
                !parts[i].Equals(".CopyKeel", StringComparison.OrdinalIgnoreCase)))
                return true;
        return false;
    }

    public void Validate(Endpoint source, Endpoint destination)
    {
        using var roots = Pin(source, destination, state.Recovery);
    }

    // This is a separate, explicitly requested setup action. Never create missing ancestors.
    public Endpoint CreateFolder(Endpoint source, Endpoint parent, string name)
    {
        if (!RelativePath.IsSafeName(name) || Exclusions.IsReservedName(name))
            throw new SafetyException("Enter one valid folder name without a drive or path.");
        using var roots = Pin(source, parent, state.Recovery, name);
        using var exclusive = state.Recovery.LockForUserAction(parent);
        using var child = WindowsNative.OpenChild(roots.Target.Handle, name, WindowsFileSystem.DirectoryAccess,
            FileShare.ReadWrite, WindowsNative.CreateNew, directory: true, exactCase: WindowsFileSystem.CheckCase(roots.Target, name))
            ?? throw new IOException("The new restore folder could not be created.");
        var info = WindowsNative.Inspect(child);
        WindowsNative.RequireOrdinary(info, directory: true);
        var result = disk.Identify(Path.Combine(parent.DisplayPath, name));
        if (result.Volume != parent.Volume || result.RootId != info.Identity.Id)
            throw new SafetyException("The restore drive changed. Choose the new folder again.");
        return result;
    }

    internal RootLease Pin(Endpoint source, Endpoint target, RecoveryStore recovery, string? newName = null)
    {
        if (!ReferenceEquals(state.Recovery, recovery))
            throw new SafetyException("Restoration needs the same recovery store used to check its locations.");
        var roots = new RootLease();
        try
        {
            roots.Source = PinCurrent(source);
            roots.Target = PinCurrent(target);
            var destination = newName is null ? target.Binding :
                new VolumeBinding(target.Volume, RelativePath.Join(target.RelativeRoot, newName));
            if (source.Binding.Overlaps(destination) || (newName is null && source.Overlaps(target)))
                throw new SafetyException("Choose separate backup and restore folders. Neither can contain the other.");
            if (WindowsNative.IsReadOnlyVolume(roots.Target.Handle))
                throw new SafetyException("The restore drive is read-only. Choose a writable folder.");

            // Pin Active and all its ancestors before opening a lock or writing a record.
            roots.Active = WindowsFileSystem.Pin(disk.Identify(Path.Combine(state.DirectoryPath, "Active")));
            var local = disk.Identify(state.DirectoryPath);
            if (local.Overlaps(source) || local.Binding.Overlaps(destination))
                throw new SafetyException("Choose folders separate from CopyKeel settings and recovery storage.");

            if (WindowsFileSystem.ManualBackupOn(manualBackup, target) is { } entered && destination.Overlaps(entered))
                throw new SafetyException("The restore folder overlaps the backup folder entered in the main window. Choose a separate folder.");
            var profiles = state.LoadProfiles();
            if (profiles.Warning is not null)
                throw new SafetyException("CopyKeel cannot check protected backup locations. " + profiles.Warning);
            foreach (var binding in known.Concat(profiles.Value.Select(profile => profile.Destination!)).Distinct())
            {
                if (!binding.Volume.Id.Equals(destination.Volume.Id, StringComparison.OrdinalIgnoreCase))
                    continue;
                // A binding may come from an import, use short names, or refer to a missing directory.
                var canonical = WindowsFileSystem.ResolveExistingPrefix(destination.Volume.Id + "\\",
                    binding.RelativeRoot, destination.Volume);
                if (destination.Overlaps(binding) || destination.Overlaps(canonical))
                    throw new SafetyException("This restore folder overlaps another known backup. Choose a separate folder.");
            }
            return roots;
        }
        catch
        {
            roots.Dispose();
            throw;
        }
    }

    private WindowsFileSystem.DirectoryLease PinCurrent(Endpoint expected)
    {
        if (disk.Identify(expected.DisplayPath) != expected)
            throw new SafetyException("A selected folder or drive has changed. Choose the folders and compare again.");
        return WindowsFileSystem.Pin(expected);
    }

    internal sealed class RootLease : IDisposable
    {
        internal WindowsFileSystem.DirectoryLease Source = null!;
        internal WindowsFileSystem.DirectoryLease Target = null!;
        internal WindowsFileSystem.DirectoryLease Active = null!;

        public void Dispose()
        {
            Active?.Dispose();
            Target?.Dispose();
            Source?.Dispose();
        }
    }
}
