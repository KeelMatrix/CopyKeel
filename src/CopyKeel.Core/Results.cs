namespace CopyKeel.Core;

public enum ResultField { Name, Path, Status, OriginalSize, BackupSize, OriginalTime, BackupTime, Action, Verification, Scan }

public sealed record ResultQuery(string Search, ComparisonStatus? Status, bool Flat, ResultField Sort, bool Descending)
{
    public int[] Build(ComparisonSession session, IReadOnlySet<int> expanded, CancellationToken cancellationToken = default)
    {
        var searching = !string.IsNullOrWhiteSpace(Search);
        var all = Flat || searching || Status.HasValue;
        if (all)
        {
            var results = new List<int>();
            foreach (var id in session.Traverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entry = session.Get(id);
                if (Status is { } status && status != entry.Result.Status &&
                    (status != ComparisonStatus.Unscanned || entry.Scan != ScanState.Unscanned))
                    continue;
                if (searching && !entry.Name.Contains(Search, StringComparison.OrdinalIgnoreCase) &&
                    !session.GetPath(id).Contains(Search, StringComparison.OrdinalIgnoreCase))
                    continue;
                results.Add(id);
            }
            if (Sort == ResultField.Path)
            {
                var ordered = results.Select(id => (Id: id, Path: session.GetPath(id)));
                return (Descending ? ordered.OrderByDescending(item => item.Path, StringComparer.OrdinalIgnoreCase) :
                    ordered.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase)).Select(item => item.Id).ToArray();
            }
            results.Sort((left, right) => Compare(session, left, right));
            return results.ToArray();
        }

        var visible = new List<int>();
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
            var children = session.Children(parent).ToArray();
            if (children.Length > 1 && (Sort != ResultField.Name || Descending))
                Array.Sort(children, (left, right) => Compare(session, left, right));
            for (var index = children.Length - 1; index >= 0; index--)
                pending.Push(children[index]);
        }
    }

    private int Compare(ComparisonSession session, int left, int right)
    {
        var a = session.Get(left);
        var b = session.Get(right);
        var result = Sort switch
        {
            ResultField.Status => a.Result.Status.CompareTo(b.Result.Status),
            ResultField.OriginalSize => Nullable.Compare(a.Original?.Size, b.Original?.Size),
            ResultField.BackupSize => Nullable.Compare(a.Backup?.Size, b.Backup?.Size),
            ResultField.OriginalTime => Nullable.Compare(a.Original?.LastWriteTicks, b.Original?.LastWriteTicks),
            ResultField.BackupTime => Nullable.Compare(a.Backup?.LastWriteTicks, b.Backup?.LastWriteTicks),
            ResultField.Action => a.Result.Action.CompareTo(b.Result.Action),
            ResultField.Verification => a.Result.Verification.CompareTo(b.Result.Verification),
            ResultField.Scan => a.Scan.CompareTo(b.Scan),
            ResultField.Path when a.Parent != b.Parent => StringComparer.OrdinalIgnoreCase.Compare(session.GetPath(left), session.GetPath(right)),
            _ => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name)
        };
        if (result == 0)
            result = left.CompareTo(right);
        return Descending ? -Math.Sign(result) : result;
    }
}

public sealed record AdvisoryGroup(string Kind, long Size, int OriginalCount, int BackupCount, IReadOnlyList<string> Examples);
public sealed record AdvisoryResult(IReadOnlyList<AdvisoryGroup> Groups, IReadOnlyList<string> Errors, long Omitted);

public sealed class FileAdvisories(IScanFileSystem fileSystem)
{
    private readonly record struct Candidate(int Id, bool Backup, long Size);
    private sealed class Group
    {
        public int Original, Backup;
        public List<string> Paths { get; } = [];
    }

    public AdvisoryResult Analyze(ComparisonSession session, bool duplicates, bool confirmRenames,
        OperationControl control, ProgressTracker progress)
    {
        var candidates = new List<Candidate>();
        foreach (var id in session.Traverse())
        {
            control.Checkpoint();
            var item = session.Get(id);
            if (item.Scan != ScanState.Complete || item.IsDirectory ||
                item.Result.Action is ProposedAction.Block or ProposedAction.Report)
                continue;
            if ((duplicates || item.Result.Status == ComparisonStatus.New) && item.Original is { } original)
                candidates.Add(new(id, false, original.Size));
            if (!duplicates && item.Result.Status == ComparisonStatus.BackupOnly && item.Backup is { } backup)
                candidates.Add(new(id, true, backup.Size));
        }
        candidates.Sort(static (a, b) => a.Size.CompareTo(b.Size));

        var results = new List<AdvisoryGroup>();
        var errors = new List<string>();
        long omitted = 0;
        for (var start = 0; start < candidates.Count;)
        {
            control.Checkpoint();
            var end = start + 1;
            var size = candidates[start].Size;
            while (end < candidates.Count && candidates[end].Size == size)
                end++;
            var possible = new Group();
            for (var index = start; index < end; index++)
            {
                if (candidates[index].Backup)
                    possible.Backup++;
                else
                    possible.Original++;
            }
            if (duplicates ? possible.Original > 1 : possible.Original > 0 && possible.Backup > 0)
            {
                if (!duplicates && !confirmRenames)
                {
                    for (var index = start; index < Math.Min(end, start + 12); index++)
                        possible.Paths.Add(Label(candidates[index]));
                    Add("Possible rename or move", size, possible);
                }
                else
                {
                    var byDigest = new Dictionary<string, Group>(StringComparer.Ordinal);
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
                            var hash = fileSystem.Hash(root, path, stamp, control, progress.AddVerified);
                            var key = Convert.ToHexString(hash);
                            if (!byDigest.TryGetValue(key, out var group))
                                byDigest.Add(key, group = new Group());
                            if (candidate.Backup)
                                group.Backup++;
                            else
                                group.Original++;
                            if (group.Paths.Count < 12)
                                group.Paths.Add(Label(candidate));
                        }
                        catch (Exception failure) when (ComparisonService.IsFileError(failure))
                        {
                            if (errors.Count < 1000)
                                errors.Add($"{path} — {failure.Message}");
                            else
                                omitted++;
                        }
                        progress.AddCompared(1);
                    }
                    foreach (var group in byDigest.Values)
                        if (duplicates ? group.Original > 1 : group.Original > 0 && group.Backup > 0)
                            Add(duplicates ? "Duplicate originals (SHA-256)" : "Rename or move candidate (SHA-256)", size, group);
                }
            }
            start = end;
        }
        return new(results, errors, omitted);

        string Label(Candidate candidate) => (candidate.Backup ? "Backup · " : "Original · ") + session.GetPath(candidate.Id);

        void Add(string kind, long bytes, Group group)
        {
            if (results.Count < 10_000)
                results.Add(new(kind, bytes, group.Original, group.Backup, group.Paths));
            else
                omitted++;
        }
    }
}
