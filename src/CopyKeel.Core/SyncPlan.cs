using System.Collections.Immutable;

namespace CopyKeel.Core;

public sealed record KeptBackup(Guid Id, DirectoryIdentity Identity, bool RemoveAfterInstall = false)
{
    public static string Name(string relativePath, Guid id)
    {
        var name = RelativePath.Name(relativePath);
        var suffix = $" (saved {id.ToString("N")[..12]})";
        var length = Math.Min(name.Length, 255 - suffix.Length);
        if (char.IsHighSurrogate(name[length - 1]))
            length--;
        return name[..length] + suffix;
    }
}

public readonly record struct PlannedOperation(
    OperationType Type, string RelativePath, FileStamp Original, FileStamp? ExpectedBackup,
    bool ConflictApproved, int ParentOperation, bool Implicit, string? ArchiveSource = null,
    DirectoryIdentity? OriginalParent = null, DirectoryIdentity? BackupParent = null,
    DirectoryIdentity? OriginalDirectory = null, KeptBackup? Keep = null)
{
    public long Size => Type == OperationType.CreateDirectory ? 0 : Original.Size;
    public string InputPath => ArchiveSource ?? RelativePath;
}

public readonly record struct SpaceEstimate(long Incoming, long Growth, long Peak, long Margin);
public sealed record PlanSummary(long Files, long Directories, long Reviewed, SpaceEstimate Space, bool Partial,
    ImmutableArray<string> Warnings);

public sealed class SyncPlan
{
    internal SyncPlan(Guid sessionIdentity, long revision, Guid profileId, Endpoint original, Endpoint backup,
        CopyOptions options, ImmutableArray<PlannedOperation> operations, PlanSummary summary, bool archiveTransfer = false)
    {
        SessionIdentity = sessionIdentity;
        Revision = revision;
        ProfileId = profileId;
        Original = original;
        Backup = backup;
        Options = options;
        Operations = operations;
        Summary = summary;
        IsArchiveTransfer = archiveTransfer;
    }

    internal Guid SessionIdentity { get; }
    internal long Revision { get; }
    public Guid ProfileId { get; }
    public Endpoint Original { get; }
    public Endpoint Backup { get; }
    public CopyOptions Options { get; }
    public ImmutableArray<PlannedOperation> Operations { get; }
    public PlanSummary Summary { get; }
    public bool IsArchiveTransfer { get; }

    public bool Matches(ComparisonSession session) =>
        !IsArchiveTransfer && SessionIdentity == session.Identity && Revision == session.Revision;

    public ApprovedPlan Approve(ComparisonSession session)
    {
        if (!Matches(session) || Operations.IsDefaultOrEmpty)
            throw new StaleDataException("The comparison or selection changed after this plan was prepared.");
        return new ApprovedPlan(this);
    }

    public SyncPlan WithLinkConflictRemoval(bool remove)
    {
        var operations = Operations.Select(operation => operation.Keep is { } keep
            ? operation with { Keep = keep with { RemoveAfterInstall = remove } }
            : operation).ToImmutableArray();
        // Keep the conservative space estimate. The old data still exists until the link is installed.
        return new(SessionIdentity, Revision, ProfileId, Original, Backup, Options, operations, Summary, IsArchiveTransfer);
    }

    public ApprovedPlan ApproveArchiveTransfer()
    {
        if (!IsArchiveTransfer || Operations.IsDefaultOrEmpty)
            throw new InvalidOperationException("An archive transfer plan is required.");
        return new ApprovedPlan(this);
    }
}

public sealed class ApprovedPlan
{
    private int used;
    internal ApprovedPlan(SyncPlan plan) => Plan = plan;
    public SyncPlan Plan { get; }

    public SyncPlan Consume()
    {
        if (Interlocked.Exchange(ref used, 1) != 0)
            throw new InvalidOperationException("This approval has already been used. Prepare a fresh plan.");
        return Plan;
    }
}

public static class PlanBuilder
{
    public static SyncPlan Build(ComparisonSession session, Guid profileId, CopyOptions options, int allocationUnit,
        CancellationToken cancellationToken = default)
    {
        options.Validate();
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>();
        var dependencies = new Dictionary<int, int>();

        foreach (var id in session.Traverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = session.Get(id);
            if (entry.Original is not { } original || !entry.Eligible)
                continue;
            if (!entry.Selected && (!entry.IsDirectory || entry.SelectedCount == 0 || entry.Backup.HasValue))
                continue;

            var relative = session.GetPath(id);
            RelativePath.Validate(relative);
            var dependency = dependencies.TryGetValue(entry.Parent, out var parent) ? parent : -1;
            var sourceParent = session.GetDirectoryIdentity(entry.Parent, backup: false);
            var backupParent = session.GetDirectoryIdentity(entry.Parent, backup: true);
            if (entry.IsDirectory)
            {
                dependencies.Add(id, operations.Count);
                operations.Add(new(OperationType.CreateDirectory, relative, original, null, false, dependency, !entry.Selected,
                    OriginalParent: sourceParent, BackupParent: backupParent,
                    OriginalDirectory: session.GetDirectoryIdentity(id, backup: false)));
                continue;
            }

            var keep = entry.KeepsBoth ? new KeptBackup(Guid.NewGuid(), session.GetDirectoryIdentity(id, backup: true)
                ?? throw new StaleDataException("The backup item needs to be checked again. Compare the folders.")) : null;
            operations.Add(new(entry.Backup is null ? OperationType.CopyFile : OperationType.UpdateFile,
                relative, original, entry.Backup, entry.Approved, dependency, false,
                OriginalParent: sourceParent, BackupParent: backupParent, Keep: keep));
        }

        var partial = session.Get(0).Scan != ScanState.Complete;
        var approved = operations.ToImmutable();
        return new(session.Identity, session.Revision, profileId, session.Original, session.Backup, options, approved,
            Summarize(session.Backup, options, approved, partial, allocationUnit));
    }

    internal static SyncPlan ArchiveTransfer(Endpoint source, Endpoint destination, Guid profileId, string sourceName,
        string target, FileStamp sourceStamp, FileStamp? expected, IEnumerable<string> parents, CopyOptions options, int allocationUnit,
        DirectoryIdentity? existingTargetParent = null)
    {
        if (profileId == Guid.Empty || !RelativePath.IsSafeName(sourceName) || sourceStamp.IsDirectory ||
            sourceStamp.Reparse || expected is { IsDirectory: true } or { Reparse: true })
            throw new SafetyException("Invalid archived file or destination.");
        options.Validate();
        RelativePath.Validate(target);
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>();
        foreach (var parent in parents)
        {
            RelativePath.Validate(parent);
            if (!target.StartsWith(parent + "\\", StringComparison.Ordinal))
                throw new SafetyException("Archive transfer directory escapes the planned parents.");
            operations.Add(new(OperationType.CreateDirectory, parent, new(0, 0, FileAttributes.Directory), null,
                false, operations.Count - 1, true,
                BackupParent: operations.Count == 0 ? existingTargetParent : null));
        }
        operations.Add(new(expected.HasValue ? OperationType.UpdateFile : OperationType.CopyFile, target, sourceStamp,
            expected, expected.HasValue, operations.Count - 1, false, sourceName,
            BackupParent: operations.Count == 0 ? existingTargetParent : null));
        var list = operations.ToImmutable();
        return new(Guid.Empty, 0, profileId, source, destination, options, list,
            Summarize(destination, options, list, partial: false, allocationUnit), archiveTransfer: true);
    }

    public static SyncPlan Retry(SyncPlan plan, IReadOnlySet<int> retryIndices, int allocationUnit,
        IReadOnlyDictionary<int, DirectoryIdentity>? createdDirectories = null)
    {
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>();
        var indices = new Dictionary<int, int>();
        for (var index = 0; index < plan.Operations.Length; index++)
        {
            if (!retryIndices.Contains(index))
                continue;
            var operation = plan.Operations[index];
            var parent = indices.TryGetValue(operation.ParentOperation, out var previous) ? previous : -1;
            var backupParent = operation.BackupParent;
            if (operation.ParentOperation >= 0 && parent < 0)
            {
                if (createdDirectories is null || !createdDirectories.TryGetValue(operation.ParentOperation, out var created))
                    throw new StaleDataException("A retry cannot establish the identity of a required backup directory. Compare again.");
                backupParent = created;
            }
            indices[index] = operations.Count;
            operations.Add(operation with { ParentOperation = parent, BackupParent = backupParent });
        }
        var list = operations.ToImmutable();
        return new(plan.SessionIdentity, plan.Revision, plan.ProfileId, plan.Original, plan.Backup, plan.Options, list,
            Summarize(plan.Backup, plan.Options, list, plan.Summary.Partial, allocationUnit), plan.IsArchiveTransfer);
    }

    private static PlanSummary Summarize(Endpoint backup, CopyOptions options, ImmutableArray<PlannedOperation> operations,
        bool partial, int allocationUnit)
    {
        long files = 0, directories = 0, reviewed = 0, incoming = 0, growth = 0, peak = 0, reservedGrowth = 0;
        var largest = new PriorityQueue<long, long>();
        var warnsSpecial = false;
        var fatLimit = false;
        allocationUnit = Math.Max(allocationUnit, 512);
        foreach (var operation in operations)
        {
            if (operation.Type == OperationType.CreateDirectory)
            {
                directories++;
                continue;
            }
            var original = operation.Original;
            files++;
            reviewed += operation.ConflictApproved ? 1 : 0;
            warnsSpecial |= (original.Attributes & (FileAttributes.SparseFile | FileAttributes.Encrypted | FileAttributes.Compressed)) != 0;
            fatLimit |= backup.Volume.FileSystem == "FAT32" && original.Size > uint.MaxValue;
            checked
            {
                incoming += original.Size;
                var allocation = Allocate(original.Size, allocationUnit);
                var old = options.PreserveVersions || operation.Keep is not null ? 0 : Allocate(operation.ExpectedBackup?.Size ?? 0, allocationUnit);
                peak = Math.Max(peak, reservedGrowth + allocation);
                growth += allocation - old;
                reservedGrowth += Math.Max(0, allocation - old);
                if (options.Workers > 1)
                {
                    largest.Enqueue(allocation, allocation);
                    if (largest.Count >= options.Workers)
                        largest.Dequeue();
                }
            }
        }

        var warnings = ImmutableArray.CreateBuilder<string>();
        if (partial)
            warnings.Add("Comparison is partial. The plan contains only discovered changes.");
        if (reviewed > 0)
            warnings.Add($"{reviewed:N0} explicitly reviewed destination file(s) will be replaced.");
        if (operations.Any(operation => operation.Original.Link is not null))
            warnings.Add("Symbolic links keep their original target paths. A link may still point outside the backup or require WSL.");
        if (warnsSpecial)
            warnings.Add("Some original files are compressed, encrypted, or sparse. The plan preserves ordinary file data only.");
        if (files > 0 && backup.Volume.FileSystem == "NTFS")
            warnings.Add("New backup files inherit destination security. CopyKeel does not transfer original ACLs or ownership.");
        if (fatLimit)
            warnings.Add("FAT32 cannot store a file larger than 4 GiB minus one byte. Those operations will fail safely.");
        if (backup.Volume.FileSystem is "FAT32" or "exFAT" && operations.Any(operation => operation.Type == OperationType.UpdateFile))
            warnings.Add("This backup filesystem allows new files only. Existing files will be kept because replacement recovery is unverified.");
        var directorySpace = checked(directories * allocationUnit);
        peak = checked(peak + directorySpace + largest.UnorderedItems.Sum(item => item.Element));
        var margin = operations.IsEmpty ? 0 : Math.Max(16L << 20, peak / 100);
        return new(files, directories, reviewed, new(incoming, growth + directorySpace, checked(peak + margin), margin),
            partial, warnings.ToImmutable());
    }

    private static long Allocate(long bytes, int cluster) => checked((bytes + cluster - 1) / cluster * cluster);
}
