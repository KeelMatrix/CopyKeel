using System.Collections.Immutable;

namespace CopyKeel.Core;

public static partial class PlanBuilder
{
    // Moves are deliberately reviewed as their own plan. Ordinary checked files
    // and existing conflict decisions do not implicitly authorize moving old names.
    public static SyncPlan BuildMoves(ComparisonSession session, Guid profileId, CopyOptions options,
        IReadOnlyList<BackupMoveCandidate> candidates, int allocationUnit,
        CancellationToken cancellationToken = default, long? availableBytes = null, OperationControl? control = null)
    {
        options.Validate();
        if (session.Restore.HasValue || session.Backup.Volume.FileSystem != "NTFS" || candidates.Count == 0)
            throw new SafetyException("Choose verified moves from an NTFS backup comparison.");
        var revision = session.Revision;
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>();
        var folders = new Dictionary<int, int>();
        var newNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var oldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in candidates)
        {
            Checkpoint();
            if (candidate.SessionId != session.Identity || candidate.Revision != revision ||
                !session.Contains(candidate.Match.Original) || !session.Contains(candidate.Match.Previous))
                throw new StaleDataException("The comparison changed. Find renamed files again.");
            var original = session.Get(candidate.Match.Original.Id);
            var previous = session.Get(candidate.Match.Previous.Id);
            var evidence = candidate.Evidence;
            if (original is not { Result.Status: ComparisonStatus.New, Result.Action: ProposedAction.Copy, Scan: ScanState.Complete, Backup: null } ||
                previous is not { Result.Status: ComparisonStatus.BackupOnly, Result.Action: ProposedAction.Keep, Scan: ScanState.Complete, Original: null } ||
                original.Original != candidate.Original || previous.Backup != evidence.PreviousStamp ||
                original.IsDirectory || previous.IsDirectory || candidate.Original.Reparse || evidence.PreviousStamp.Reparse ||
                session.GetPath(original.Id) != candidate.NewPath || session.GetPath(previous.Id) != evidence.PreviousPath ||
                session.GetDirectoryIdentity(previous.Parent, backup: true) != evidence.PreviousParent ||
                !newNames.Add(candidate.NewPath) || !oldNames.Add(evidence.PreviousPath))
                throw new StaleDataException("The verified move no longer matches the comparison. Find renamed files again.");
            RequireSafe(candidate.NewPath);
            RequireSafe(evidence.PreviousPath);
            var dependency = PrepareParent(original.Parent);
            operations.Add(new(OperationType.MoveFile, candidate.NewPath, candidate.Original, null, false,
                dependency, false, OriginalParent: SourceDirectory(original.Parent),
                BackupParent: dependency < 0 ? BackupDirectory(original.Parent) : null)
            {
                Move = evidence
            });
        }
        if (oldNames.Overlaps(newNames))
            throw new SafetyException("A move cannot reuse another selected move's destination or the same name.");
        Checkpoint();
        if (session.Revision != revision)
            throw new StaleDataException("The comparison changed while preparing the moves.");
        var list = operations.ToImmutable();
        return new(session.Identity, revision, profileId, session.Original, session.Backup, options, list,
            Summarize(session.Backup, options, list, session.Get(0).Scan != ScanState.Complete,
                allocationUnit, availableBytes, cancellationToken));

        int PrepareParent(int id)
        {
            var pending = new Stack<int>();
            while (!folders.ContainsKey(id))
            {
                Checkpoint();
                var entry = session.Get(id);
                if (entry.Original is not { IsDirectory: true, Reparse: false } ||
                    entry.Result.Action is ProposedAction.Block or ProposedAction.Report ||
                    entry.Scan is ScanState.Excluded or ScanState.Failed)
                    throw new StaleDataException("A containing folder needs to be compared again.");
                if (entry.Backup.HasValue)
                {
                    _ = BackupDirectory(id);
                    break;
                }
                pending.Push(id);
                id = entry.Parent;
            }

            var dependency = folders.GetValueOrDefault(id, -1);
            while (pending.TryPop(out var child))
            {
                var entry = session.Get(child);
                var path = session.GetPath(child);
                RequireSafe(path);
                var index = operations.Count;
                operations.Add(new(OperationType.CreateDirectory, path, entry.Original!.Value, null,
                    false, dependency, true, OriginalParent: SourceDirectory(entry.Parent),
                    BackupParent: dependency < 0 ? BackupDirectory(entry.Parent) : null,
                    OriginalDirectory: SourceDirectory(child)));
                folders.Add(child, index);
                dependency = index;
            }
            return dependency;
        }

        DirectoryIdentity SourceDirectory(int id) => session.GetDirectoryIdentity(id, backup: false)
            ?? throw new StaleDataException("The original folder identity is unavailable. Compare again.");

        DirectoryIdentity BackupDirectory(int id)
        {
            if (session.Get(id).Backup is not { IsDirectory: true, Reparse: false } ||
                session.GetDirectoryIdentity(id, backup: true) is not { } identity)
                throw new StaleDataException("The destination folder identity is unavailable. Compare again.");
            return identity;
        }

        void Checkpoint()
        {
            cancellationToken.ThrowIfCancellationRequested();
            control?.Checkpoint();
        }
    }

    internal static void RequireSafe(string path)
    {
        RelativePath.Validate(path);
        if (path.Split('\\').Any(Exclusions.IsReservedName))
            throw new SafetyException("A backup move cannot use CopyKeel-managed storage.");
    }
}
