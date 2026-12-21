namespace CopyKeel.Core;

public enum RestoreFilter { All, Missing, Existing, Different, DestinationOnly, Unchecked, Blocked }

public enum ResultField { Name, Path, Status, OriginalSize, BackupSize, OriginalTime, BackupTime, Action, Verification, Scan }

public sealed record ResultQuery(string Search, ComparisonStatus? Status, bool Flat, ResultField Sort, bool Descending,
    bool NeedsAttentionOnly = false)
{
    public static bool NeedsAttention(ComparisonStatus status) =>
        status is ComparisonStatus.Conflict or ComparisonStatus.Different or ComparisonStatus.Error;

    public RestoreFilter RestoreFilter { get; init; }
    public bool IsFlat => Flat || !string.IsNullOrWhiteSpace(Search) || Status.HasValue || NeedsAttentionOnly ||
        RestoreFilter != RestoreFilter.All;

    private bool MatchesRestore(ComparisonEntry entry) => RestoreFilter switch
    {
        RestoreFilter.Missing => entry.Result.Status is ComparisonStatus.New or ComparisonStatus.NewDirectory,
        RestoreFilter.Existing => entry.Original.HasValue && entry.Backup.HasValue,
        RestoreFilter.Different => entry.Result.Action == ProposedAction.Review,
        RestoreFilter.DestinationOnly => entry.Result.Status == ComparisonStatus.BackupOnly,
        RestoreFilter.Unchecked => entry.Scan == ScanState.Unscanned,
        RestoreFilter.Blocked => entry.Result.Action is ProposedAction.Block or ProposedAction.Report,
        _ => true
    };

    public IEnumerable<int> MatchingIds(ComparisonSession session, CancellationToken cancellationToken = default)
    {
        var searching = !string.IsNullOrWhiteSpace(Search);
        var includeRoot = (NeedsAttentionOnly || Status == ComparisonStatus.Error || RestoreFilter == RestoreFilter.Blocked) &&
            session.Get(0).Scan == ScanState.Failed;
        foreach (var id in session.Traverse(includeRoot: includeRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = session.Get(id);
            if (RestoreFilter != RestoreFilter.All && !MatchesRestore(entry))
                continue;
            if (NeedsAttentionOnly && (!NeedsAttention(entry.Result.Status) || entry.Approved))
                continue;
            if (Status is { } status && status != entry.Result.Status &&
                (status != ComparisonStatus.Unscanned || entry.Scan != ScanState.Unscanned))
                continue;
            if (searching && !entry.Name.Contains(Search, StringComparison.OrdinalIgnoreCase) &&
                !session.GetPath(id).Contains(Search, StringComparison.OrdinalIgnoreCase))
                continue;
            yield return id;
        }
    }

    public int[] Build(ComparisonSession session, IReadOnlySet<int> expanded, CancellationToken cancellationToken = default)
    {
        if (IsFlat)
        {
            var results = MatchingIds(session, cancellationToken).ToList();
            if (Sort == ResultField.Path)
            {
                var keyed = new List<(int Id, string Path)>(results.Count);
                foreach (var id in results)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    keyed.Add((id, session.GetPath(id)));
                }
                SortWork.Sort(keyed, (left, right) =>
                {
                    var order = StringComparer.OrdinalIgnoreCase.Compare(left.Path, right.Path);
                    return order == 0 ? left.Id.CompareTo(right.Id) : Descending ? -Math.Sign(order) : order;
                }, cancellationToken.ThrowIfCancellationRequested);
                return keyed.Select(item => item.Id).ToArray();
            }
            SortWork.Sort(results, (left, right) => Compare(session, left, right), cancellationToken.ThrowIfCancellationRequested);
            return results.ToArray();
        }

        var visible = new List<int>();
        if (Sort == ResultField.Name && !Descending)
        {
            var continuations = new Stack<int>();
            var current = session.FirstChild(0);
            while (current >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                visible.Add(current);
                var next = session.NextSibling(current);
                var child = expanded.Contains(current) ? session.FirstChild(current) : -1;
                if (child >= 0)
                {
                    if (next >= 0)
                        continuations.Push(next);
                    current = child;
                }
                else
                    current = next >= 0 ? next : continuations.TryPop(out var sibling) ? sibling : -1;
            }
            return visible.ToArray();
        }
        var pending = new Stack<int>();
        AddChildren(0);
        while (pending.TryPop(out var id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            visible.Add(id);
            if (expanded.Contains(id))
                AddChildren(id);
        }
        return visible.ToArray();

        void AddChildren(int parent)
        {
            var children = new List<int>();
            foreach (var child in session.Children(parent))
            {
                cancellationToken.ThrowIfCancellationRequested();
                children.Add(child);
            }
            SortWork.Sort(children, (left, right) => Compare(session, left, right), cancellationToken.ThrowIfCancellationRequested);
            for (var index = children.Count - 1; index >= 0; index--)
                pending.Push(children[index]);
        }
    }

    private int Compare(ComparisonSession session, int left, int right)
    {
        var result = session.CompareField(left, right, Sort);
        if (result == 0)
            result = left.CompareTo(right);
        return Descending ? -Math.Sign(result) : result;
    }
}

public sealed record AdvisoryGroup(string Kind, long Size, int OriginalCount, int BackupCount, IReadOnlyList<string> Examples)
{
    internal RenameMatch? Match { get; init; }
    public BackupMoveCandidate? Move { get; internal init; }
    public string? MoveNote { get; internal init; }
}
public sealed record AdvisoryResult(IReadOnlyList<AdvisoryGroup> Groups, IReadOnlyList<string> Errors, long Omitted);

public sealed class FileAdvisories(IScanFileSystem fileSystem)
{
    private readonly record struct Candidate(int Id, bool Backup, long Size);
    private sealed class Group
    {
        public int Original, Backup;
        private int first;
        public List<int>? Examples { get; private set; }
        public RestoreFile? OriginalFile { get; private set; }
        public RestoreFile? PreviousFile { get; private set; }

        public void Include(int index, bool backup, PathObservation? observation = null)
        {
            var sideCount = backup ? ++Backup : ++Original;
            // Keep identity evidence only for a unique representative on either side.
            var file = sideCount == 1 && observation is { Identity: { } identity, Changed: { } changed }
                ? (RestoreFile?)new RestoreFile(identity, changed) : null;
            if (backup)
                PreviousFile = file;
            else
                OriginalFile = file;
            if (Original + Backup == 1)
            {
                first = index;
                return;
            }
            // Store indexes until a group actually appears in the bounded output.
            Examples ??= [first];
            if (Examples.Count < 12)
                Examples.Add(index);
            else if (sideCount == 1)
                Examples[^1] = index; // Show at least one path from each side of a possible rename.
        }
    }

    public AdvisoryResult Analyze(ComparisonSession session, bool duplicates, bool confirmRenames,
        OperationControl control, ProgressTracker progress)
    {
        var candidates = new List<Candidate>();
        var prepareMoves = !duplicates && confirmRenames && session.Restore is null &&
            session.Backup.Volume.FileSystem == "NTFS";
        foreach (var id in session.Traverse())
        {
            control.Checkpoint();
            var item = session.Get(id);
            if (item.Scan != ScanState.Complete || item.IsDirectory || item.Original?.Reparse == true || item.Backup?.Reparse == true ||
                (!duplicates && FolderIcons.IsSettings(item.Name)) ||
                item.Result.Status == ComparisonStatus.Excluded ||
                item.Result.Action is ProposedAction.Block or ProposedAction.Report)
                continue;
            if ((duplicates || item.Result.Status == ComparisonStatus.New) && item.Original is { } original)
                candidates.Add(new(id, false, original.Size));
            if (!duplicates && item.Result.Status == ComparisonStatus.BackupOnly && item.Backup is { } backup)
                candidates.Add(new(id, true, backup.Size));
        }
        SortWork.Sort(candidates, static (a, b) => a.Size.CompareTo(b.Size), control.Checkpoint);

        var results = new List<AdvisoryGroup>();
        var errors = new List<string>();
        long omitted = 0;
        for (var start = 0; start < candidates.Count;)
        {
            control.Checkpoint();
            var end = start;
            var size = candidates[start].Size;
            var possible = new Group();
            while (end < candidates.Count && candidates[end].Size == size)
            {
                if ((end & 511) == 0)
                    control.Checkpoint();
                possible.Include(end, candidates[end].Backup);
                end++;
            }
            if (duplicates ? possible.Original > 1 : possible.Original > 0 && possible.Backup > 0)
            {
                if (!duplicates && !confirmRenames)
                {
                    Add("Possible rename or move", size, possible);
                }
                else
                {
                    var byDigest = new Dictionary<FileDigest, Group>();
                    var completeBucket = true;
                    for (var index = start; index < end; index++)
                    {
                        control.Checkpoint();
                        var candidate = candidates[index];
                        var item = session.Get(candidate.Id);
                        var path = session.GetPath(candidate.Id);
                        progress.Observe(OperationPhase.Hashing, path);
                        try
                        {
                            var root = candidate.Backup ? session.Backup : session.Original;
                            var stamp = (candidate.Backup ? item.Backup : item.Original)!.Value;
                            var parentIdentity = session.GetDirectoryIdentity(item.Parent, candidate.Backup);
                            var hash = prepareMoves
                                ? fileSystem.HashObserved(root, path, stamp, parentIdentity, control, progress.AddVerified)
                                : new ObservedHash(fileSystem.Hash(root, path, stamp, parentIdentity, control, progress.AddVerified), default);
                            var key = FileDigest.From(hash.Digest);
                            if (!byDigest.TryGetValue(key, out var group))
                                byDigest.Add(key, group = new Group());
                            group.Include(index, candidate.Backup, hash.Observation);
                        }
                        catch (Exception failure) when (ComparisonService.IsFileError(failure))
                        {
                            completeBucket = false;
                            if (errors.Count < 1000)
                                errors.Add($"{path} — {failure.Message}");
                            else
                                omitted++;
                        }
                        progress.AddCompared(1);
                    }
                    foreach (var (digest, group) in byDigest)
                    {
                        control.Checkpoint();
                        if (duplicates ? group.Original > 1 : group.Original > 0 && group.Backup > 0)
                            Add(duplicates ? "Duplicate originals (SHA-256)" : "Rename or move candidate (SHA-256)", size, group,
                                digest, completeBucket);
                    }
                }
            }
            start = end;
        }
        return new(results, errors, omitted);

        string Label(Candidate candidate) => (candidate.Backup ? "Backup · " : "Original · ") + session.GetPath(candidate.Id);

        void Add(string kind, long bytes, Group group, FileDigest? digest = null, bool completeBucket = true)
        {
            if (results.Count == 10_000)
            {
                omitted++;
                return;
            }
            var examples = group.Examples!.Select(index => Label(candidates[index])).ToArray();
            var result = new AdvisoryGroup(kind, bytes, group.Original, group.Backup, examples);
            if (prepareMoves && digest is { } verified)
            {
                if (!completeBucket)
                    result = result with { MoveNote = "Some files of this size could not be checked. Compare again before moving." };
                else if (group.Original != 1 || group.Backup != 1)
                    result = result with { MoveNote = "More than one matching file. CopyKeel cannot select a unique old name." };
                else if (group.OriginalFile is { } source && group.PreviousFile is { } previous)
                {
                    var first = candidates[group.Examples![0]];
                    var second = candidates[group.Examples[1]];
                    result = result with
                    {
                        Match = new(session.Handle(first.Backup ? second.Id : first.Id),
                            session.Handle(first.Backup ? first.Id : second.Id), source, previous, verified)
                    };
                }
                else
                    result = result with { MoveNote = "File identity could not be verified." };
            }
            else if (!duplicates && confirmRenames)
                result = result with { MoveNote = "Moving backup files requires an NTFS backup volume." };
            results.Add(result);
        }
    }
}
