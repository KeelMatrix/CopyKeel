using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

// Converts the existing read-only SHA-256 advisory groups into actionable,
// one-to-one matches. Ordinary copy remains available for every other group.
public sealed class RenameBackups(WindowsFileSystem disk)
{
    public AdvisoryResult Analyze(ComparisonSession session, OperationControl control, ProgressTracker progress)
    {
        var revision = session.Revision;
        var result = new FileAdvisories(disk).Analyze(session, duplicates: false, confirmRenames: true, control, progress);
        var groups = new List<AdvisoryGroup>(result.Groups.Count);
        foreach (var group in result.Groups)
        {
            control.Checkpoint();
            if (group.Match is not { } match)
            {
                groups.Add(group);
                continue;
            }
            try
            {
                var source = session.Get(match.Original.Id);
                var previous = session.Get(match.Previous.Id);
                var newPath = session.GetPath(source.Id);
                var oldPath = session.GetPath(previous.Id);
                progress.Observe(OperationPhase.Hashing, newPath);
                var originalParent = session.GetDirectoryIdentity(source.Parent, backup: false)
                    ?? throw new StaleDataException("The original folder identity is unavailable. Compare again.");
                var oldParent = session.GetDirectoryIdentity(previous.Parent, backup: true)
                    ?? throw new StaleDataException("The old backup folder identity is unavailable. Compare again.");
                var evidence = new BackupMoveEvidence(oldPath, oldParent, previous.Backup!.Value,
                    match.OriginalFile, match.PreviousFile, match.Digest, null);
                using var files = PinnedMoveFiles.Open(session.Original, session.Backup, newPath,
                    originalParent, source.Original!.Value, evidence, moving: false);
                using var oldOriginal = BackupMoveChecks.RequireOldOriginalAbsent(session.Original, oldPath);
                if (session.Get(source.Parent).Backup.HasValue)
                {
                    using var destination = BackupMoveChecks.PinDestination(session.Backup, newPath,
                        session.GetDirectoryIdentity(source.Parent, backup: true));
                }
                else
                {
                    // A new folder inherits the existing ancestor's encryption
                    // policy. Do not offer a move that would bypass it.
                    var parent = source.Parent;
                    while (!session.Get(parent).Backup.HasValue)
                    {
                        control.Checkpoint();
                        parent = session.Get(parent).Parent;
                    }
                    using var ancestor = WindowsFileSystem.Pin(session.Backup, session.GetPath(parent));
                    BackupMoveChecks.RequireDestinationParent(ancestor,
                        session.GetDirectoryIdentity(parent, backup: true), newPath);
                }
                evidence = evidence with { StreamsSha256 = files.MatchingStreams(control, progress.AddVerified) };
                files.RequireUnchanged();
                groups.Add(group with
                {
                    Move = new(session.Identity, revision, match, newPath, source.Original.Value, evidence),
                    MoveNote = "Ready to review"
                });
            }
            catch (Exception failure) when (ComparisonService.IsFileError(failure))
            {
                groups.Add(group with { MoveNote = failure.Message });
            }
        }
        control.Checkpoint();
        if (session.Revision != revision)
            throw new StaleDataException("The comparison changed. Find renamed files again.");
        return result with { Groups = groups };
    }
}

internal sealed class RenameChangedException(string message) : IOException(message);

internal static class BackupMoveChecks
{
    internal static BackupMoveEvidence RequirePlan(SyncPlan plan, PlannedOperation operation)
    {
        if (plan.IsArchiveTransfer || plan.Restore.HasValue || plan.Backup.Volume.FileSystem != "NTFS" ||
            operation.Type != OperationType.MoveFile || operation.Move is not { } evidence ||
            operation.ExpectedBackup.HasValue || operation.Keep is not null || operation.ArchiveSource is not null ||
            !operation.OriginalParent.HasValue)
            throw new SafetyException("Only an explicitly approved NTFS backup move can reorganize an existing file.");
        return evidence;
    }

    internal static void RequireCompatible(FileStamp original, FileStamp previous)
    {
        if (original.Size < 0 || previous.Size < 0 || original.IsDirectoryObject || previous.IsDirectoryObject ||
            original.Reparse || previous.Reparse || original.Link is not null || previous.Link is not null ||
            (original.Attributes & (FileAttributes.Encrypted | FileAttributes.Offline)) != 0 ||
            (previous.Attributes & (FileAttributes.Encrypted | FileAttributes.Offline)) != 0)
            throw new IOException("This file needs ordinary copying to preserve its filesystem requirements.");
        if (original != previous)
            throw new IOException("The timestamps or attributes differ. Use ordinary copying to preserve the original file details.");
    }

    internal static WindowsFileSystem.DirectoryLease PinDestination(Endpoint backup, string path, DirectoryIdentity? identity)
    {
        if (!identity.HasValue)
            throw new StaleDataException("The destination folder needs to be identified again.");
        var parent = WindowsFileSystem.Pin(backup, RelativePath.Parent(path));
        try
        {
            RequireDestinationParent(parent, identity, path);
            RequireVacant(parent, path);
            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    internal static void RequireParent(WindowsFileSystem.DirectoryLease parent, DirectoryIdentity? identity, string path)
    {
        var info = WindowsNative.Inspect(parent.Handle);
        WindowsNative.RequireOrdinary(info, directory: true);
        if (!identity.HasValue || PlannedPaths.Capture(info) != identity)
            throw new RenameChangedException($"The containing folder changed for {path}. Compare again.");
    }

    internal static void RequireDestinationParent(WindowsFileSystem.DirectoryLease parent, DirectoryIdentity? identity,
        string path)
    {
        RequireParent(parent, identity, path);
        if (WindowsNative.Inspect(parent.Handle).Stamp.Attributes.HasFlag(FileAttributes.Encrypted))
            throw new IOException("The destination is encrypted. Use ordinary copying to apply its encryption requirements.");
    }

    internal static void RequireVacant(WindowsFileSystem.DirectoryLease parent, string path)
    {
        var name = RelativePath.Name(path);
        using var existing = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes,
            FileShare.ReadWrite | FileShare.Delete, exactCase: WindowsFileSystem.CheckCase(parent, name));
        if (existing is not null)
            throw new RenameChangedException($"The new backup name is already in use: {path}. Both files were kept. Compare again.");
    }

    // If the old original folder itself is gone, its former file name is vacant.
    // DirectoryNotFound here refers only to a relative path; Pin treats a missing
    // or changed approved root as a safety failure.
    internal static WindowsFileSystem.DirectoryLease? RequireOldOriginalAbsent(Endpoint original, string previousPath)
    {
        WindowsFileSystem.DirectoryLease parent;
        try
        {
            parent = WindowsFileSystem.Pin(original, RelativePath.Parent(previousPath));
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        try
        {
            var name = RelativePath.Name(previousPath);
            using var existing = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes,
                FileShare.ReadWrite | FileShare.Delete, exactCase: WindowsFileSystem.CheckCase(parent, name));
            if (existing is not null)
                throw new RenameChangedException($"The original again contains {previousPath}. The old backup stays in place. Compare again.");
            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }
}

// Retain the actual handles from verification until the atomic rename. Neither
// path lookup nor a last-write timestamp alone is sufficient proof of identity.
internal sealed class PinnedMoveFiles : IDisposable
{
    private readonly Endpoint original;
    private readonly string newPath;
    private readonly BackupMoveEvidence evidence;
    private readonly WindowsFileSystem.DirectoryLease originalParent;
    private readonly WindowsFileSystem.DirectoryLease previousParent;
    private readonly SafeFileHandle source;
    private readonly SafeFileHandle previous;
    private readonly HandleInfo sourceInfo;
    private readonly HandleInfo previousInfo;
    private readonly List<SafeFileHandle> streams = [];
    private (string Name, long Size)[]? sourceStreams;
    private (string Name, long Size)[]? previousStreams;

    private PinnedMoveFiles(Endpoint original, string newPath, BackupMoveEvidence evidence,
        WindowsFileSystem.DirectoryLease originalParent, WindowsFileSystem.DirectoryLease previousParent,
        SafeFileHandle source, SafeFileHandle previous, HandleInfo sourceInfo, HandleInfo previousInfo)
    {
        this.original = original;
        this.newPath = newPath;
        this.evidence = evidence;
        this.originalParent = originalParent;
        this.previousParent = previousParent;
        this.source = source;
        this.previous = previous;
        this.sourceInfo = sourceInfo;
        this.previousInfo = previousInfo;
    }

    internal SafeFileHandle Previous => previous;
    internal HandleInfo PreviousInfo => previousInfo;

    internal static PinnedMoveFiles Open(Endpoint original, Endpoint backup, string newPath,
        DirectoryIdentity sourceParentId, FileStamp originalStamp, BackupMoveEvidence evidence, bool moving)
    {
        PlanBuilder.RequireSafe(newPath);
        PlanBuilder.RequireSafe(evidence.PreviousPath);
        if (backup.Volume.FileSystem != "NTFS" || original.Overlaps(backup) ||
            newPath.Equals(evidence.PreviousPath, StringComparison.OrdinalIgnoreCase))
            throw new SafetyException("The backup move must use two distinct approved names within an NTFS backup.");
        BackupMoveChecks.RequireCompatible(originalStamp, evidence.PreviousStamp);

        WindowsFileSystem.DirectoryLease? sourceParent = null, oldParent = null;
        SafeFileHandle? source = null, old = null;
        try
        {
            sourceParent = WindowsFileSystem.Pin(original, RelativePath.Parent(newPath));
            BackupMoveChecks.RequireParent(sourceParent, sourceParentId, newPath);
            oldParent = WindowsFileSystem.Pin(backup, RelativePath.Parent(evidence.PreviousPath));
            BackupMoveChecks.RequireParent(oldParent, evidence.PreviousParent, evidence.PreviousPath);
            source = WindowsFileSystem.OpenFile(sourceParent, RelativePath.Name(newPath), WindowsNative.GenericRead, FileShare.Read)
                ?? throw new RenameChangedException("The original file is missing. Compare again.");
            old = WindowsFileSystem.OpenFile(oldParent, RelativePath.Name(evidence.PreviousPath),
                WindowsNative.GenericRead | (moving ? WindowsNative.Delete : 0), FileShare.Read)
                ?? throw new RenameChangedException("The old backup copy is missing. Compare again.");
            var sourceInfo = RequireFile(source, originalStamp, evidence.OriginalFile, newPath);
            var previousInfo = RequireFile(old, evidence.PreviousStamp, evidence.PreviousFile, evidence.PreviousPath);
            return new(original, newPath, evidence, sourceParent, oldParent, source, old, sourceInfo, previousInfo);
        }
        catch
        {
            old?.Dispose();
            source?.Dispose();
            oldParent?.Dispose();
            sourceParent?.Dispose();
            throw;
        }
    }

    internal void VerifyContents(OperationControl control, Action<int>? mainBytes = null, Action<int>? streamBytes = null)
    {
        var originalDigest = Hash(source, sourceInfo.Stamp.Size, control, mainBytes);
        var previousDigest = Hash(previous, previousInfo.Stamp.Size, control, mainBytes);
        if (originalDigest != evidence.Digest || previousDigest != evidence.Digest)
            throw new RenameChangedException("The original or old backup contents changed after rename verification. Compare again.");
        if (MatchingStreams(control, streamBytes) != evidence.StreamsSha256)
            throw new RenameChangedException("The file's additional data streams changed. Compare again.");
        RequireUnchanged();
    }

    internal string? MatchingStreams(OperationControl control, Action<int>? bytes = null)
    {
        var sourceFile = new StreamFile(originalParent, RelativePath.Name(newPath), sourceInfo.Identity);
        var previousFile = new StreamFile(previousParent, RelativePath.Name(evidence.PreviousPath), previousInfo.Identity);
        sourceStreams = original.Volume.FileSystem == "NTFS" ? sourceFile.List() : [];
        previousStreams = previousFile.List();
        if (!sourceStreams.SequenceEqual(previousStreams))
            throw new RenameChangedException("The files have different additional data streams. Keep the old copy and use ordinary copying.");
        // Bound the number of handles held simultaneously through a move.
        if (sourceStreams.Length > 64)
            throw new IOException("The files contain too many additional data streams to pin safely for a move. Use ordinary copying.");
        var sourceDigest = NtfsStreams.DigestPinned(sourceFile, sourceStreams, control, bytes, streams, FileShare.Read);
        var oldDigest = NtfsStreams.DigestPinned(previousFile, previousStreams, control, bytes, streams,
            FileShare.Read | FileShare.Delete);
        if (sourceDigest != oldDigest)
            throw new RenameChangedException("The files have different additional data streams. Keep the old copy and use ordinary copying.");
        return sourceDigest;
    }

    internal void RequireUnchanged()
    {
        if (!RecoveryFile.Capture(sourceInfo).Matches(WindowsNative.Inspect(source)) ||
            !RecoveryFile.Capture(previousInfo).Matches(WindowsNative.Inspect(previous)) ||
            !SourceStreamSetMatches() ||
            previousStreams is null || !previousStreams.SequenceEqual(
                new StreamFile(previousParent, RelativePath.Name(evidence.PreviousPath), previousInfo.Identity).List()))
            throw new RenameChangedException("One of the verified files changed. Compare again before moving it.");
    }

    internal void VerifyInstalledStreams(WindowsFileSystem.DirectoryLease destination, string name,
        RecoveryFile installed, OperationControl control, Action<int>? bytes)
    {
        var file = new StreamFile(destination, name, installed.Identity);
        // In addition to retaining the pinned stream handles, check the new
        // namespace. A newly created or substituted stream must not pass.
        if (previousStreams is null || !previousStreams.SequenceEqual(file.List()) ||
            (previousStreams.Length > 0 && NtfsStreams.Digest(file, control, bytes) != evidence.StreamsSha256) ||
            !installed.Matches(WindowsNative.Inspect(previous)))
            throw new SafetyException("Additional data streams changed during the move. Review the interrupted move before continuing.");
    }

    private bool SourceStreamSetMatches() => sourceStreams is not null &&
        (original.Volume.FileSystem != "NTFS" || sourceStreams.SequenceEqual(
            new StreamFile(originalParent, RelativePath.Name(newPath), sourceInfo.Identity).List()));

    private static HandleInfo RequireFile(SafeFileHandle handle, FileStamp stamp, RestoreFile expected, string path)
    {
        var info = WindowsNative.Inspect(handle);
        if (info.Stamp != stamp || PlannedPaths.Capture(info) != expected.Identity || info.Changed != expected.Changed)
            throw new RenameChangedException($"The file changed since rename verification: {path}. Compare again.");
        if (info.Links != 1)
            throw new RenameChangedException($"The file has multiple hard links: {path}. Use ordinary copying to keep these links separate.");
        return info;
    }

    private static FileDigest Hash(SafeFileHandle handle, long size, OperationControl control, Action<int>? bytes)
    {
        using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
        using var stream = new FileStream(borrowed, FileAccess.Read, 1);
        var digest = WindowsFileSystem.HashStream(stream, control, bytes, out var length);
        if (length != size)
            throw new RenameChangedException("The file size changed during verification. Compare again.");
        return FileDigest.From(digest);
    }

    public void Dispose()
    {
        foreach (var stream in streams)
            stream.Dispose();
        previous.Dispose();
        source.Dispose();
        previousParent.Dispose();
        originalParent.Dispose();
    }
}
