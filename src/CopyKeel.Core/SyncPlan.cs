using System.Collections.Immutable;

namespace CopyKeel.Core;

public readonly record struct PlannedOperation(
    OperationType Type, string RelativePath, FileStamp Original, FileStamp? ExpectedBackup,
    bool ConflictApproved, int ParentOperation, bool Implicit)
{
    public long Size => Type == OperationType.CreateDirectory ? 0 : Original.Size;
}

public readonly record struct SpaceEstimate(long Incoming, long Growth, long Peak, long Margin);
public sealed record PlanSummary(long Files, long Directories, long Reviewed, SpaceEstimate Space, bool Partial,
    ImmutableArray<string> Warnings);

public sealed class SyncPlan
{
    internal SyncPlan(Guid sessionIdentity, long revision, Guid profileId, Endpoint original, Endpoint backup,
        CopyOptions options, ImmutableArray<PlannedOperation> operations, PlanSummary summary)
    {
        SessionIdentity = sessionIdentity;
        Revision = revision;
        ProfileId = profileId;
        Original = original;
        Backup = backup;
        Options = options;
        Operations = operations;
        Summary = summary;
    }

    internal Guid SessionIdentity { get; }
    internal long Revision { get; }
    public Guid ProfileId { get; }
    public Endpoint Original { get; }
    public Endpoint Backup { get; }
    public CopyOptions Options { get; }
    public ImmutableArray<PlannedOperation> Operations { get; }
    public PlanSummary Summary { get; }

    public ApprovedPlan Approve(ComparisonSession session)
    {
        if (SessionIdentity != session.Identity || Revision != session.Revision || Operations.IsDefaultOrEmpty)
            throw new StaleDataException("The comparison or selection changed after this plan was prepared.");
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
        long files = 0, directories = 0, reviewed = 0, incoming = 0, growth = 0, peak = 0, reservedGrowth = 0;
        var largest = new PriorityQueue<long, long>();
        var warnsSpecial = false;
        var fatLimit = false;
        allocationUnit = Math.Max(allocationUnit, 512);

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
            if (entry.IsDirectory)
            {
                dependencies.Add(id, operations.Count);
                operations.Add(new(OperationType.CreateDirectory, relative, original, null, false, dependency, !entry.Selected));
                directories++;
                continue;
            }

            operations.Add(new(entry.Backup is null ? OperationType.CopyFile : OperationType.UpdateFile,
                relative, original, entry.Backup, entry.Approved, dependency, false));
            files++;
            reviewed += entry.Approved ? 1 : 0;
            warnsSpecial |= (original.Attributes & (FileAttributes.SparseFile | FileAttributes.Encrypted | FileAttributes.Compressed)) != 0;
            fatLimit |= session.Backup.Volume.FileSystem == "FAT32" && original.Size > uint.MaxValue;
            checked
            {
                incoming += original.Size;
                var allocation = Allocate(original.Size, allocationUnit);
                var old = options.PreserveVersions ? 0 : Allocate(entry.Backup?.Size ?? 0, allocationUnit);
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

        var partial = session.Get(0).Scan != ScanState.Complete;
        var warnings = ImmutableArray.CreateBuilder<string>();
        if (partial)
            warnings.Add("Comparison is partial. The plan contains only discovered changes.");
        if (reviewed > 0)
            warnings.Add($"{reviewed:N0} explicitly reviewed destination file(s) will be replaced.");
        if (warnsSpecial)
            warnings.Add("Some original files are compressed, encrypted, or sparse. The plan preserves ordinary file data only.");
        if (fatLimit)
            warnings.Add("FAT32 cannot store a file larger than 4 GiB minus one byte. Those operations will fail safely.");
        var directorySpace = checked(directories * allocationUnit);
        peak = checked(peak + directorySpace + largest.UnorderedItems.Sum(item => item.Element));
        var margin = operations.Count == 0 ? 0 : Math.Max(16L << 20, peak / 100);
        return new(session.Identity, session.Revision, profileId, session.Original, session.Backup, options, operations.ToImmutable(),
            new(files, directories, reviewed, new(incoming, growth + directorySpace, checked(peak + margin), margin), partial, warnings.ToImmutable()));
    }

    private static long Allocate(long bytes, int cluster) => checked((bytes + cluster - 1) / cluster * cluster);
}
