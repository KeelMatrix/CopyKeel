namespace CopyKeel.Core;

public sealed class ComparisonService(IScanFileSystem fileSystem)
{
    private readonly record struct Folder(int Id, string Path, int Levels);
    private readonly record struct FolderCursor(int NextSibling, string ParentPath, int Levels);
    private readonly record struct NamePair(int Original, int Backup, int OriginalEnd, int BackupEnd);

    public ComparisonSession Compare(Endpoint original, Endpoint backup, ComparisonOptions options,
        OperationControl control, ProgressTracker progress, Action<ComparisonSession>? firstDirectory = null)
    {
        options.Validate();
        var session = new ComparisonSession(original, backup, options);
        Scan(session, 0, options.Depth ?? int.MaxValue, control, progress, firstDirectory);
        return session;
    }

    public void Scan(ComparisonSession session, int root, int levels, OperationControl control, ProgressTracker progress,
        Action<ComparisonSession>? firstDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(levels, 1);
        var entry = session.Get(root);
        if (!CanScan(entry))
            throw new SafetyException("This directory is blocked or excluded.");
        var exclusions = new Exclusions(session.Options.Exclusions);
        try
        {
            ScanBranch(session, new(root, session.GetPath(root), levels), exclusions, control, progress, firstDirectory);
        }
        finally
        {
            session.Changed(root);
        }
    }

    public void Extend(ComparisonSession session, int root, OperationControl control, ProgressTracker progress)
    {
        var boundaries = session.Traverse(root, includeRoot: true).Where(id =>
        {
            var entry = session.Get(id);
            return CanScan(entry) && entry.Scan is (ScanState.Unscanned or ScanState.Failed);
        }).ToArray();
        var exclusions = new Exclusions(session.Options.Exclusions);
        try
        {
            foreach (var id in boundaries)
                ScanBranch(session, new(id, session.GetPath(id), 1), exclusions, control, progress, null);
        }
        finally
        {
            session.Changed(root);
        }
    }

    public void Rescan(ComparisonSession session, int item, OperationControl control, ProgressTracker progress)
    {
        if (item == 0)
            Scan(session, 0, session.Options.Depth ?? int.MaxValue, control, progress);
        else
        {
            var before = session.Get(item);
            Scan(session, session.Get(item).Parent, 1, control, progress);
            if (before.IsDirectory && session.Contains(item))
            {
                var after = session.Get(item);
                if (before.Name == after.Name && before.Parent == after.Parent && CanScan(after))
                    Scan(session, item, 1, control, progress);
            }
        }
    }

    public void Verify(ComparisonSession session, IEnumerable<int> ids, OperationControl control, ProgressTracker progress)
    {
        var targets = ids.Distinct().ToArray();
        var tolerance = TimeSpan.FromMilliseconds(session.Options.ToleranceMilliseconds).Ticks;
        try
        {
            foreach (var id in targets)
            {
                control.Checkpoint();
                var item = session.Get(id);
                if (item is { IsDirectory: false, Original: not null, Backup: not null } &&
                    item.Result.Action is not (ProposedAction.Block or ProposedAction.Report))
                    VerifyFile(session, item, session.GetPath(id), tolerance, control, progress);
            }
        }
        finally
        {
            session.Changed(0);
        }
    }

    private void ScanBranch(ComparisonSession session, Folder root, Exclusions exclusions, OperationControl control,
        ProgressTracker progress, Action<ComparisonSession>? firstDirectory)
    {
        var ancestry = new Stack<FolderCursor>();
        Folder? work = root;
        while (work is { } folder)
        {
            control.Checkpoint();
            if (ScanFolder(session, folder, exclusions, control, progress))
            {
                firstDirectory?.Invoke(session);
                firstDirectory = null;
                if (folder.Levels > 1 && session.FirstChild(folder.Id) >= 0)
                    ancestry.Push(new(session.FirstChild(folder.Id), folder.Path, folder.Levels - 1));
            }
            work = null;
            while (ancestry.TryPop(out var cursor))
            {
                var id = cursor.NextSibling;
                if (id < 0)
                    continue;
                var sibling = session.NextSibling(id);
                if (sibling >= 0)
                    ancestry.Push(cursor with { NextSibling = sibling });
                var entry = session.Get(id);
                if (CanScan(entry))
                {
                    work = new Folder(id, RelativePath.Join(cursor.ParentPath, entry.Name), cursor.Levels);
                    break;
                }
            }
        }
        control.Checkpoint();
    }

    private bool ScanFolder(ComparisonSession session, Folder folder, Exclusions exclusions,
        OperationControl control, ProgressTracker progress)
    {
        var current = session.Get(folder.Id);
        progress.Observe(OperationPhase.Enumerating, folder.Path);
        DirectoryListing? original = null;
        DirectoryListing? backup = null;
        try
        {
            if (session.Options.EnumerationWorkers == 2 && current.Original.HasValue && current.Backup.HasValue)
            {
                Parallel.Invoke(new ParallelOptions { CancellationToken = control.Token, MaxDegreeOfParallelism = 2 },
                    () => original = fileSystem.List(session.Original, folder.Path, control.Token),
                    () => backup = fileSystem.List(session.Backup, folder.Path, control.Token));
            }
            else
            {
                if (current.Original.HasValue)
                    original = fileSystem.List(session.Original, folder.Path, control.Token);
                if (current.Backup.HasValue)
                    backup = fileSystem.List(session.Backup, folder.Path, control.Token);
            }
        }
        catch (AggregateException failure) when (failure.Flatten().InnerExceptions.All(IsFileError))
        {
            session.SetScanFailure(folder.Id, failure.Flatten().InnerExceptions[0].Message);
            return false;
        }
        catch (Exception failure) when (IsFileError(failure))
        {
            session.SetScanFailure(folder.Id, failure.Message);
            return false;
        }

        control.Checkpoint();
        session.RestoreDirectoryStatus(folder.Id);
        var left = original?.Entries ?? [];
        var right = backup?.Entries ?? [];
        progress.AddDiscovered((long)left.Count + right.Count);
        progress.Observe(OperationPhase.Comparing, folder.Path);
        MergeDirectory(session, folder, left, right, original?.CaseSensitive == true || backup?.CaseSensitive == true,
            exclusions, progress, control);
        return true;
    }

    private void MergeDirectory(ComparisonSession session, Folder folder, List<DiskEntry> original, List<DiskEntry> backup,
        bool caseSensitive, Exclusions exclusions, ProgressTracker progress, OperationControl control)
    {
        original.Sort(CompareNames);
        backup.Sort(CompareNames);
        var existing = session.Children(folder.Id).ToDictionary(id => session.Get(id).Name, StringComparer.Ordinal);
        var children = new List<int>(Math.Max(original.Count, backup.Count));
        var toHash = new List<int>();
        var tolerance = TimeSpan.FromMilliseconds(session.Options.ToleranceMilliseconds).Ticks;
        var left = 0;
        var right = 0;
        while (left < original.Count || right < backup.Count)
        {
            var pair = NextNames(original, backup, left, right);
            var leftCount = pair.OriginalEnd - pair.Original;
            var rightCount = pair.BackupEnd - pair.Backup;
            if (leftCount > 1 || rightCount > 1 ||
                (caseSensitive && leftCount == 1 && rightCount == 1 && original[left].Name != backup[right].Name))
            {
                for (var i = left; i < pair.OriginalEnd; i++)
                    Append(original[i].Name, original[i].Stamp, null, collision: true);
                for (var i = right; i < pair.BackupEnd; i++)
                {
                    var entry = backup[i];
                    // Same spelling on both sides needs one blocked row.
                    if (leftCount > 0 && original.BinarySearch(entry, ExactNameComparer.Instance) >= 0)
                        continue;
                    Append(entry.Name, null, entry.Stamp, collision: true);
                }
            }
            else
            {
                DiskEntry? source = leftCount == 0 ? null : original[left];
                DiskEntry? destination = rightCount == 0 ? null : backup[right];
                Append((source ?? destination)!.Value.Name, source?.Stamp, destination?.Stamp, collision: false);
            }
            left = pair.OriginalEnd;
            right = pair.BackupEnd;
        }

        foreach (var old in existing.Values)
            session.Drop(old);
        session.ReplaceChildren(folder.Id, children);
        progress.AddCompared(children.Count);

        if (toHash.Count > 0)
        {
            var results = new (ComparisonResult Result, string? Error)[toHash.Count];
            try
            {
                Parallel.For(0, toHash.Count, new ParallelOptions
                {
                    CancellationToken = control.Token, MaxDegreeOfParallelism = session.Options.HashWorkers
                }, index =>
                {
                    var id = toHash[index];
                    var entry = session.Get(id);
                    results[index] = HashPair(session, entry, session.GetPath(id), tolerance, control, progress);
                });
            }
            catch (OperationCanceledException)
            {
                for (var i = 0; i < toHash.Count; i++)
                    session.UpdateResult(toHash[i], new(ComparisonStatus.Unscanned, ProposedAction.Inspect,
                        VerificationState.Revalidate), "Comparison was interrupted before verification completed.");
                throw;
            }
            for (var i = 0; i < toHash.Count; i++)
                session.UpdateResult(toHash[i], results[i].Result, results[i].Error);
        }

        void Append(string name, FileStamp? source, FileStamp? destination, bool collision)
        {
            var attributes = (source?.Attributes ?? 0) | (destination?.Attributes ?? 0);
            var directory = attributes.HasFlag(FileAttributes.Directory);
            var restricted = (session.Options.ExcludeHidden && attributes.HasFlag(FileAttributes.Hidden)) ||
                (session.Options.ExcludeSystem && attributes.HasFlag(FileAttributes.System));
            ComparisonResult result;
            ScanState scan;
            string? detail = null;
            if (Exclusions.IsOwned(name) || restricted || exclusions.Matches(folder.Path, name, attributes))
            {
                result = new(ComparisonStatus.Excluded, ProposedAction.Skip);
                scan = ScanState.Excluded;
            }
            else if (collision || !RelativePath.IsSafeName(name) || attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                result = new(ComparisonStatus.Conflict, ProposedAction.Block);
                detail = collision ? "Names collide under Windows case folding." :
                    attributes.HasFlag(FileAttributes.ReparsePoint) ? "Reparse points are skipped." : "Unsafe Windows name.";
                scan = directory ? ScanState.Unscanned : ScanState.Complete;
            }
            else
            {
                result = ComparisonResult.Classify(source, destination, tolerance);
                scan = directory ? ScanState.Unscanned : ScanState.Complete;
                if (result.Action == ProposedAction.Block)
                    detail = "A file and a directory occupy the same relative path.";
            }

            var id = session.Upsert(existing.Remove(name, out var prior) ? prior : -1, folder.Id, name,
                source, destination, result, scan, detail);
            children.Add(id);
            if (!directory && result.Action is not (ProposedAction.Block or ProposedAction.Skip) &&
                source.HasValue && destination.HasValue && source.Value.Size == destination.Value.Size &&
                session.Options.Mode != ComparisonMode.Fast)
                toHash.Add(id);
            else if (session.Options.Mode != ComparisonMode.Fast && result.Status == ComparisonStatus.ProbablyIdentical &&
                (session.Options.Mode == ComparisonMode.Strict || source!.Value.LastWriteTicks != destination!.Value.LastWriteTicks))
                toHash.Add(id);
        }
    }

    private void VerifyFile(ComparisonSession session, ComparisonEntry item, string path, long tolerance,
        OperationControl control, ProgressTracker progress)
    {
        var verified = HashPair(session, item, path, tolerance, control, progress);
        session.UpdateResult(item.Id, verified.Result, verified.Error);
    }

    private (ComparisonResult Result, string? Error) HashPair(ComparisonSession session, ComparisonEntry entry, string path,
        long tolerance, OperationControl control, ProgressTracker progress)
    {
        try
        {
            control.Checkpoint();
            progress.Observe(OperationPhase.Hashing, path);
            var equal = false;
            if (entry.Original!.Value.Size == entry.Backup!.Value.Size)
            {
                var original = fileSystem.Hash(session.Original, path, entry.Original.Value, control, progress.AddVerified);
                var backup = fileSystem.Hash(session.Backup, path, entry.Backup.Value, control, progress.AddVerified);
                equal = original.AsSpan().SequenceEqual(backup);
            }
            if (fileSystem.ReadStamp(session.Original, path) != entry.Original ||
                fileSystem.ReadStamp(session.Backup, path) != entry.Backup)
                throw new StaleDataException("A file changed during verification. Compare the directory again.");
            return (ComparisonResult.Classify(entry.Original, entry.Backup, tolerance, equal), null);
        }
        catch (Exception failure) when (IsFileError(failure))
        {
            return (new(ComparisonStatus.Error, ProposedAction.Report, VerificationState.Revalidate), failure.Message);
        }
    }

    private static int CompareNames(DiskEntry a, DiskEntry b)
    {
        var folded = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        return folded == 0 ? StringComparer.Ordinal.Compare(a.Name, b.Name) : folded;
    }

    private sealed class ExactNameComparer : IComparer<DiskEntry>
    {
        public static readonly ExactNameComparer Instance = new();
        public int Compare(DiskEntry a, DiskEntry b) => CompareNames(a, b);
    }

    private static NamePair NextNames(List<DiskEntry> left, List<DiskEntry> right, int a, int b)
    {
        var direction = a == left.Count ? 1 : b == right.Count ? -1 :
            StringComparer.OrdinalIgnoreCase.Compare(left[a].Name, right[b].Name);
        var name = direction <= 0 ? left[a].Name : right[b].Name;
        var endA = a;
        var endB = b;
        while (endA < left.Count && StringComparer.OrdinalIgnoreCase.Equals(left[endA].Name, name))
            endA++;
        while (endB < right.Count && StringComparer.OrdinalIgnoreCase.Equals(right[endB].Name, name))
            endB++;
        return new(a, b, endA, endB);
    }

    private static bool CanScan(ComparisonEntry item) => item.IsDirectory &&
        item.Result.Action != ProposedAction.Block && item.Scan != ScanState.Excluded;

    internal static bool IsFileError(Exception failure) => failure is IOException or UnauthorizedAccessException or ArgumentException;
}
