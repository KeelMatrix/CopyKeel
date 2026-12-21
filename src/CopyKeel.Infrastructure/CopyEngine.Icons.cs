using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

public sealed partial class CopyEngine
{
    private static void RequireIconFolder(HandleInfo parent, FolderIconEvidence icon)
    {
        if ((parent.Stamp.Attributes & FolderIcons.FolderFlags) != icon.FolderFlags)
            throw new ComparisonChangedException("original folder icon settings");
    }

    private static byte[] ReadPreparedIcon(Stream source, SyncPlan plan, PlannedOperation operation,
        FolderIconEvidence icon, OperationControl control)
    {
        if (operation.Original.Size < 0 || operation.Original.Size > FolderIcons.MaximumBytes)
            throw new StaleDataException("The folder icon settings changed. Compare again.");
        control.Checkpoint();
        var contents = new byte[(int)operation.Original.Size];
        source.ReadExactly(contents);
        if (source.ReadByte() != -1 || FileDigest.From(SHA256.HashData(contents)) != icon.SourceDigest)
            throw new ComparisonChangedException(plan.Restore.HasValue ? "backup source" : "original");
        var projected = FolderIcons.Project(contents, plan.Original, operation.InputPath, icon.FreshScope);
        if (projected is null || projected.Contents.Length != icon.OutputLength ||
            FileDigest.From(SHA256.HashData(projected.Contents)) != icon.OutputDigest)
            throw new StaleDataException("The portable folder icon settings changed. Compare again.");
        return projected.Contents;
    }

    private static void ValidateIconSource(SyncPlan plan, PlannedOperation operation,
        HandleInfo parent, SafeFileHandle handle, OperationControl control)
    {
        var icon = operation.Icon!;
        RequireIconFolder(parent, icon);
        var before = WindowsNative.Inspect(handle);
        RequireRestoreFile(icon.Source.Observe(operation.Original), before, plan.Restore.HasValue ? "backup source" : "original");
        using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
        using var input = new FileStream(borrowed, FileAccess.Read, 1);
        _ = ReadPreparedIcon(input, plan, operation, icon, control);
        if (!WindowsFileSystem.Stable(before, WindowsNative.Inspect(handle)))
            throw new ComparisonChangedException(plan.Restore.HasValue ? "backup source" : "original");
    }

    private static void RequireIconDigest(SafeFileHandle handle, FileDigest expected, long length,
        OperationControl control, string side)
    {
        using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
        using var input = new FileStream(borrowed, FileAccess.Read, 1);
        var digest = WindowsFileSystem.HashStream(input, control, null, out var actualLength);
        if (actualLength != length || FileDigest.From(digest) != expected)
            throw new ComparisonChangedException(side);
    }

    private static (RunStatus Status, string? Message) RepairFolderIcon(SyncPlan plan, PlannedOperation operation,
        OperationControl control, Run? run)
    {
        if (operation.Icon is not { MetadataOnly: true } icon || plan.Restore.HasValue ||
            operation.ExpectedBackup is not { Reparse: false, IsDirectory: false } previous)
            throw new SafetyException("The folder icon repair was not approved.");
        using var sourceParent = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
        PlannedPaths.Require(sourceParent, operation.OriginalParent, operation.RelativePath);
        using var source = OpenSource(sourceParent, operation.InputPath);
        var original = WindowsNative.Inspect(source);
        ValidateIconSource(plan, operation, WindowsNative.Inspect(sourceParent.Handle), source, control);
        WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.Original, original.Stamp);

        using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        PlannedPaths.Require(parent, operation.BackupParent, operation.RelativePath);
        var missingAttributes = (previous.Attributes & icon.IniFlags) != icon.IniFlags;
        using var target = WindowsFileSystem.OpenFile(parent, RelativePath.Name(operation.RelativePath),
            WindowsNative.GenericRead | (run is not null && missingAttributes ? WriteAttributes : 0), FileShare.Read)
            ?? throw new ComparisonChangedException("backup");
        var actual = WindowsNative.Inspect(target);
        RequireRestoreFile(icon.Target?.Observe(previous), actual, "backup");
        WindowsFileSystem.VerifyExpected(operation.RelativePath, previous, actual.Stamp);
        if (missingAttributes && actual.Links != 1)
            throw new SafetyException("The existing icon settings file has multiple hard links. Keep it and repair its attributes manually.");
        RequireIconDigest(target, icon.OutputDigest, icon.OutputLength, control, "backup");
        if (!WindowsFileSystem.Stable(actual, WindowsNative.Inspect(target)))
            throw new ComparisonChangedException("backup");
        if (run is null) return (RunStatus.Completed, null);
        control.Checkpoint();
        run.RequireSafe();
        try
        {
            WindowsNative.AddIconAttributes(target, icon.IniFlags);
            EnableIconFolder(plan, operation, parent, icon.FolderFlags);
            return (RunStatus.Completed, null);
        }
        catch (Exception failure) when (Expected(failure))
        {
            if (Critical(failure)) run.Stop();
            return (RunStatus.IncompleteMetadata, $"The icon settings file was retained, but Windows could not finish enabling the folder icon. Compare again to repair its attributes. {failure.Message}");
        }
    }

    private static (RunStatus Status, string? Message) ActivateInstalledIcon(SyncPlan plan, PlannedOperation operation,
        ActiveMutation record, OperationControl control, Run run)
    {
        var icon = operation.Icon!;
        try
        {
            using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
            PlannedPaths.Require(parent, operation.BackupParent, operation.RelativePath);
            if (WindowsNative.Inspect(parent.Handle).Identity != record.Parent)
                throw new SafetyException("The folder changed after its settings file was installed.");
            using var target = WindowsFileSystem.OpenFile(parent, RelativePath.Name(operation.RelativePath),
                WindowsNative.GenericRead, FileShare.Read) ?? throw new ComparisonChangedException("destination");
            var actual = WindowsNative.Inspect(target);
            // Closing the staging write handle may update its NTFS change time.
            // Require the installed identity and independently check its contents before touching the folder.
            if (record.Installed is { } installed ? installed.Identity != actual.Identity || installed.Links != actual.Links :
                !record.MatchesPrepared(RecoveryFile.Capture(actual), verifiedArchive: true))
                throw new ComparisonChangedException("destination");
            RequireIconDigest(target, icon.OutputDigest, icon.OutputLength, control, "destination");
            if ((actual.Stamp.Attributes & icon.IniFlags) != icon.IniFlags)
                throw new IOException("The installed icon settings attributes changed.");
            EnableIconFolder(plan, operation, parent, icon.FolderFlags);
            return (RunStatus.Completed, null);
        }
        catch (Exception failure) when (Expected(failure) || failure is OperationCanceledException)
        {
            if (Critical(failure)) run.Stop();
            return (RunStatus.IncompleteMetadata, $"The icon settings were installed, but Windows could not finish enabling the folder icon. Compare again to check its attributes. {failure.Message}");
        }
    }

    private static void NotifyIconFolders(SyncPlan plan, Run run)
    {
        if (plan.Summary.IconSettings == 0) return;
        // Refresh only after the other icon images and directory metadata have had a chance to finish.
        // Explorer can otherwise cache the default icon when the settings file is installed first.
        for (var index = 0; index < plan.Operations.Length; index++)
        {
            var operation = plan.Operations[index];
            if (operation.Icon is null || run.Results[index] is not (RunStatus.Completed or RunStatus.IncompleteMetadata))
                continue;
            SHChangeNotify(0x00002000, 0x0005 | 0x2000,
                Path.Combine(plan.Backup.DisplayPath, RelativePath.Parent(operation.RelativePath)), IntPtr.Zero);
        }
    }

    private static void EnableIconFolder(SyncPlan plan, PlannedOperation operation,
        WindowsFileSystem.DirectoryLease parent, FileAttributes flags)
    {
        var existing = WindowsNative.Inspect(parent.Handle);
        if ((existing.Stamp.Attributes & flags) == flags)
            return;
        using var writable = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath),
            WindowsNative.ReadAttributes | WriteAttributes);
        var actual = WindowsNative.Inspect(writable.Handle);
        PlannedPaths.Require(actual, PlannedPaths.Capture(existing), operation.RelativePath);
        WindowsNative.AddIconAttributes(writable.Handle, flags);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(uint eventId, uint flags, string path, IntPtr unused);
}
