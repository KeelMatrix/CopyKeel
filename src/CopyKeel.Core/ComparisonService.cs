namespace CopyKeel.Core;

public enum RefreshKind { Immediate, Extend, Recursive, Prepare, Rescan, Verify }

public sealed partial class ComparisonService(IScanFileSystem fileSystem)
{
    private readonly record struct Folder(int Id, string Path, int Levels, bool Verify = false);
    private readonly record struct FolderCursor(int NextSibling, string ParentPath, int Levels);
    private readonly record struct PairResult(ComparisonResult Result, string? Error, ComparisonDigests? Evidence = null);
    private readonly record struct NamePair(int Original, int Backup, int OriginalEnd, int BackupEnd);

    public ComparisonSession Compare(Endpoint original, Endpoint backup, ComparisonOptions options,
        OperationControl control, ProgressTracker progress, Action<ComparisonSession>? firstDirectory = null)
    {
        options.Validate();
        var session = new ComparisonSession(original, backup, options);
        Scan(session, 0, options.Depth ?? int.MaxValue, control, progress, firstDirectory);
        return session;
    }

    public ComparisonSession CompareRestore(Endpoint source, Endpoint destination, RestoreMode mode, int? depth,
        OperationControl control, ProgressTracker progress)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));
        if (source.Overlaps(destination))
            throw new SafetyException("Choose separate backup and restore folders. Neither can be inside the other.");
        // Profiles provide locations only. Restore always starts without exclusions.
        var options = new ComparisonOptions
        {
            Depth = depth, Mode = mode == RestoreMode.ReviewAll ? ComparisonMode.Strict : ComparisonMode.Fast,
            ToleranceMilliseconds = 0
        };
        options.Validate();
        var session = new ComparisonSession(source, destination, options) { Restore = mode, RestoreScanner = fileSystem };
        Scan(session, 0, depth ?? int.MaxValue, control, progress);
        return session;
    }

    public ComparisonSession CompareNewItem(Endpoint originalParent, Endpoint backupParent, string name,
        ComparisonOptions options, OperationControl control, ProgressTracker progress)
    {
        options.Validate();
        if (!RelativePath.IsSafeName(name) || Exclusions.IsReservedName(name))
            throw new ArgumentException("Choose a file or folder with a supported name.");
        using var worker = control.EnterWorker();
        var session = new ComparisonSession(originalParent, backupParent, options) { FreshScope = name };
        var sourceParent = fileSystem.RootIdentity(originalParent, control)
            ?? throw new SafetyException("The original folder could not be identified.");
        var destinationParent = fileSystem.RootIdentity(backupParent, control)
            ?? throw new SafetyException("The backup folder could not be identified.");
        var source = fileSystem.Probe(originalParent, name, control)
            ?? throw new FileNotFoundException("The selected original is missing.");
        if (fileSystem.Probe(backupParent, name, control) is not null)
            throw new SafetyException("The backup already contains an item with this name. Choose another backup folder or use Compare.");
        session.SetDirectoryIdentities(0, sourceParent, destinationParent);
        var exclusions = new Exclusions(options.Exclusions);
        var (result, scan, detail) = Classify(session, exclusions, "", name, source.Stamp, null, collision: false);
        var id = session.Upsert(-1, 0, name, source.Stamp, null, result, scan, detail);
        session.ReplaceChildren(0, [id]);
        progress.AddDiscovered(1);
        progress.AddCompared(1);
        if (CanScan(session, session.Get(id)))
        {
            session.SetDirectoryIdentities(id, source.Identity, null);
            ScanBranch(session, new Folder(id, name, int.MaxValue), exclusions, control, progress, null, refreshBoundary: false);
        }
        session.Changed(0);
        return session;
    }

    public void Scan(ComparisonSession session, int root, int levels, OperationControl control, ProgressTracker progress,
        Action<ComparisonSession>? firstDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(levels, 1);
        using var worker = control.EnterWorker();
        var entry = session.Get(root);
        if (!entry.IsDirectory || entry.Scan == ScanState.Excluded)
            throw new SafetyException("This directory is blocked or excluded.");
        var exclusions = new Exclusions(session.Options.Exclusions);
        var refreshing = session.Revision != 0;
        try
        {
            var folder = new Folder(root, session.GetPath(root), levels);
            if (root == 0 || RefreshNode(session, folder, exclusions, control, progress))
                ScanBranch(session, folder, exclusions, control, progress, firstDirectory, refreshing);
        }
        catch (OperationCanceledException) when (refreshing && session.Contains(root))
        {
            session.MarkDirectoryUnscanned(root);
            throw;
        }
        finally
        {
            session.Changed(session.Contains(root) ? root : entry.Parent);
        }
    }

    public void Extend(ComparisonSession session, int root, OperationControl control, ProgressTracker progress) =>
        Refresh(session, [session.Handle(root)], RefreshKind.Extend, control, progress);

    public void Rescan(ComparisonSession session, int item, OperationControl control, ProgressTracker progress) =>
        Refresh(session, [session.Handle(item)], RefreshKind.Rescan, control, progress);

    public void Verify(ComparisonSession session, IEnumerable<int> ids, OperationControl control, ProgressTracker progress)
        => Refresh(session, ids.Select(session.Handle), RefreshKind.Verify, control, progress);

    public void Refresh(ComparisonSession session, IEnumerable<NodeHandle> items, RefreshKind kind,
        OperationControl control, ProgressTracker progress)
    {
        using var worker = control.EnterWorker();
        var selected = new HashSet<NodeHandle>();
        foreach (var handle in items)
        {
            control.Checkpoint();
            if (session.Contains(handle))
                selected.Add(handle);
        }
        var recursive = kind is RefreshKind.Recursive or RefreshKind.Prepare or RefreshKind.Verify;
        var targets = new HashSet<NodeHandle>();
        foreach (var handle in selected)
        {
            control.Checkpoint();
            var entry = session.Get(handle.Id);
            if ((recursive || kind == RefreshKind.Extend) && HasSelectedAncestor(entry.Parent))
                continue;
            if (kind == RefreshKind.Extend)
            {
                foreach (var id in session.Traverse(handle.Id, includeRoot: true))
                {
                    control.Checkpoint();
                    var child = session.Get(id);
                    if (CanScan(session, child) && child.Scan is ScanState.Unscanned or ScanState.Failed)
                        targets.Add(session.Handle(id));
                }
            }
            else if (kind == RefreshKind.Rescan && !CanScan(session, entry) && entry.Parent >= 0)
                targets.Add(session.Handle(entry.Parent));
            else if (CanScan(session, entry) || kind == RefreshKind.Verify && entry.CanVerifyFile)
                targets.Add(handle);
        }
        if (targets.Count == 0)
            return;
        var exclusions = new Exclusions(session.Options.Exclusions);
        var tolerance = TimeSpan.FromMilliseconds(session.Options.ToleranceMilliseconds).Ticks;
        var stale = new HashSet<int>();
        try
        {
            // Process shallow listings first so a refreshed ancestor can invalidate
            // stale handles before their children are examined or removed.
            IEnumerable<NodeHandle> work = kind is RefreshKind.Rescan or RefreshKind.Immediate
                ? targets.OrderBy(handle => session.Get(handle.Id).Depth) : targets;
            foreach (var handle in work)
            {
                control.Checkpoint();
                if (!session.Contains(handle))
                    continue;
                var item = session.Get(handle.Id);
                if (stale.Count > 0 && HasMissingAncestor(item.Parent))
                    continue;
                if (kind == RefreshKind.Verify && item.CanVerifyFile)
                {
                    VerifyFile(session, item, session.GetPath(handle.Id), tolerance, control, progress);
                    progress.AddCompared(1);
                    continue;
                }
                if (!CanScan(session, item))
                    continue;
                var parentOnly = kind == RefreshKind.Rescan && !selected.Contains(handle);
                var levels = recursive ? int.MaxValue : kind == RefreshKind.Rescan && handle.Id == 0 && !parentOnly
                    ? session.Options.Depth ?? int.MaxValue : 1;
                var folder = new Folder(handle.Id, session.GetPath(handle.Id), levels, kind == RefreshKind.Verify);
                try
                {
                    if (handle.Id == 0 || RefreshNode(session, folder, exclusions, control, progress, stale))
                        ScanBranch(session, folder, exclusions, control, progress, null, refreshBoundary: !parentOnly);
                }
                catch (OperationCanceledException) when (session.Contains(handle.Id))
                {
                    session.MarkDirectoryUnscanned(handle.Id);
                    throw;
                }
            }
        }
        finally
        {
            // Batch removals and recompute ancestors once, including after cancellation.
            session.RemoveMissing(stale);
            session.Changed(0);
        }
        if (kind == RefreshKind.Prepare)
            session.Select(targets.Where(session.Contains).Select(handle => handle.Id), true, subtree: true);

        bool HasSelectedAncestor(int parent)
        {
            for (; parent >= 0; parent = session.Get(parent).Parent)
                if (selected.Contains(session.Handle(parent)))
                    return true;
            return false;
        }

        bool HasMissingAncestor(int parent)
        {
            for (; parent >= 0; parent = session.Get(parent).Parent)
                if (stale.Contains(parent))
                    return true;
            return false;
        }
    }

    private void ScanBranch(ComparisonSession session, Folder root, Exclusions exclusions, OperationControl control,
        ProgressTracker progress, Action<ComparisonSession>? firstDirectory, bool refreshBoundary)
    {
        var ancestry = new Stack<FolderCursor>();
        Folder? work = root;
        while (work is { } folder)
        {
            control.Checkpoint();
            if (ScanFolder(session, folder, exclusions, control, progress, refreshBoundary && folder.Levels == 1))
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
                if (CanScan(session, entry))
                {
                    work = new Folder(id, RelativePath.Join(cursor.ParentPath, entry.Name), cursor.Levels, root.Verify);
                    break;
                }
            }
        }
        control.Checkpoint();
    }

    private bool ScanFolder(ComparisonSession session, Folder folder, Exclusions exclusions,
        OperationControl control, ProgressTracker progress, bool invalidateBoundary)
    {
        var current = session.Get(folder.Id);
        progress.Observe(OperationPhase.Enumerating, folder.Path);
        DirectoryListing? original = null;
        DirectoryListing? backup = null;
        void Discovered(int count) => progress.AddDiscovered(count);
        try
        {
            if (session.Options.EnumerationWorkers == 2 && current.Original.HasValue && current.Backup.HasValue)
            {
                using var suspended = control.SuspendWorker();
                Parallel.Invoke(new ParallelOptions { CancellationToken = control.Token, MaxDegreeOfParallelism = 2 },
                    () => original = ListSide(session.Original),
                    () => backup = ListSide(session.Backup));
            }
            else
            {
                if (current.Original.HasValue)
                    original = fileSystem.List(session.Original, folder.Path, control, Discovered);
                if (current.Backup.HasValue)
                    backup = fileSystem.List(session.Backup, folder.Path, control, Discovered);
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
        var previouslyOpened = session.DirectoryIdentities(folder.Id);
        if ((previouslyOpened.Original.HasValue && previouslyOpened.Original != original?.Identity) ||
            (previouslyOpened.Backup.HasValue && previouslyOpened.Backup != backup?.Identity))
        {
            session.UpdateDirectory(folder.Id, current.Original, current.Backup, session.Get(folder.Id).Result,
                ScanState.Unscanned, null, original?.Identity, backup?.Identity);
        }
        else
            session.SetDirectoryIdentities(folder.Id, original?.Identity, backup?.Identity);
        var left = original?.Entries ?? [];
        var right = backup?.Entries ?? [];
        progress.Observe(OperationPhase.Comparing, folder.Path);
        MergeDirectory(session, folder, left, right, original?.CaseSensitive == true || backup?.CaseSensitive == true,
            exclusions, progress, control, invalidateBoundary);
        return true;

        DirectoryListing ListSide(Endpoint root)
        {
            using var worker = control.EnterWorker();
            control.Checkpoint();
            return fileSystem.List(root, folder.Path, control, Discovered);
        }
    }

    private bool RefreshNode(ComparisonSession session, Folder folder, Exclusions exclusions, OperationControl control,
        ProgressTracker progress, HashSet<int>? missing = null)
    {
        try
        {
            var original = fileSystem.Probe(session.Original, folder.Path, control);
            var backup = fileSystem.Probe(session.Backup, folder.Path, control);
            if (!original.HasValue && !backup.HasValue)
            {
                if (missing is null)
                    session.Remove(folder.Id);
                else
                    missing.Add(folder.Id);
                return false;
            }
            var item = session.Get(folder.Id);
            var (result, scan, detail) = Classify(session, exclusions, RelativePath.Parent(folder.Path), item.Name,
                original?.Stamp, backup?.Stamp, collision: false);
            if (original?.Stamp.Link is not null && result.Action == ProposedAction.Update && backup?.Identity is null)
                throw new StaleDataException("Could not identify the existing backup item. Compare again.");
            session.UpdateDirectory(folder.Id, original?.Stamp, backup?.Stamp, result, scan, detail,
                original?.Identity, backup?.Identity);
            var refreshed = session.Get(folder.Id);
            // The old folder can now be two ordinary files. No child listing
            // will run the usual pair verification in that case.
            if (session.Restore == RestoreMode.ReviewAll && refreshed.CanVerifyFile &&
                result.Action != ProposedAction.Block)
                VerifyFile(session, refreshed, folder.Path, 0, control, progress);
            return CanScan(session, refreshed);
        }
        catch (Exception failure) when (IsFileError(failure))
        {
            session.SetScanFailure(folder.Id, failure.Message);
            return false;
        }
    }

    private void MergeDirectory(ComparisonSession session, Folder folder, List<DiskEntry> original, List<DiskEntry> backup,
        bool caseSensitive, Exclusions exclusions, ProgressTracker progress, OperationControl control, bool invalidateBoundary)
    {
        SortWork.Sort(original, CompareNames, SortCheckpoint);
        SortWork.Sort(backup, CompareNames, SortCheckpoint);
        var existing = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in session.Children(folder.Id))
        {
            if ((existing.Count & 511) == 0)
                SortCheckpoint();
            existing.Add(session.Get(id).Name, id);
        }
        var children = new List<int>(Math.Max(original.Count, backup.Count));
        var toHash = new List<int>();
        var tolerance = TimeSpan.FromMilliseconds(session.Options.ToleranceMilliseconds).Ticks;
        var left = 0;
        var right = 0;
        var reported = 0;
        var constructed = 0;
        try
        {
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
                if (children.Count - reported >= 512)
                {
                    progress.AddCompared(children.Count - reported);
                    reported = children.Count;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A merge mutates reused node links. Discard just this listing rather than publishing a mixed old/new tree.
            session.ReplaceChildren(folder.Id, []);
            foreach (var staged in children)
                session.Drop(staged);
            foreach (var old in existing.Values)
                session.Drop(old);
            session.MarkDirectoryUnscanned(folder.Id);
            throw;
        }

        foreach (var old in existing.Values)
            session.Drop(old);
        session.ReplaceChildren(folder.Id, children);
        progress.AddCompared(children.Count - reported);

        if (toHash.Count > 0)
        {
            var results = new PairResult[toHash.Count];
            try
            {
                using var suspended = control.SuspendWorker();
                Parallel.For(0, toHash.Count, new ParallelOptions
                {
                    CancellationToken = control.Token, MaxDegreeOfParallelism = session.Options.HashWorkers
                }, control.EnterWorker, (index, _, worker) =>
                {
                    var id = toHash[index];
                    var entry = session.Get(id);
                    results[index] = HashPair(session, entry, session.GetPath(id), tolerance, control, progress);
                    return worker;
                }, worker => worker.Dispose());
            }
            catch (OperationCanceledException)
            {
                for (var i = 0; i < toHash.Count; i++)
                    session.UpdateResult(toHash[i], new(ComparisonStatus.Unscanned, ProposedAction.Inspect,
                        VerificationState.Revalidate), "Comparison was interrupted before verification completed.");
                throw;
            }
            for (var i = 0; i < toHash.Count; i++)
                session.UpdateResult(toHash[i], results[i].Result, results[i].Error, results[i].Evidence);
        }

        void Append(string name, FileStamp? source, FileStamp? destination, bool collision)
        {
            if ((++constructed & 511) == 0)
                control.Checkpoint();
            var (result, scan, detail) = Classify(session, exclusions, folder.Path, name, source, destination, collision);
            var icon = FolderIcons.IsSettings(name) && scan != ScanState.Excluded
                ? InspectFolderIcon(session, folder.Id, RelativePath.Join(folder.Path, name), source, destination,
                    result, tolerance, control, progress)
                : null;
            if (icon is { } customization)
            {
                result = customization.Result;
                detail = customization.Error;
            }
            DirectoryIdentity? kept = null;
            if (source?.Link is not null && result.Action == ProposedAction.Update)
            {
                try
                {
                    var existingItem = fileSystem.Probe(session.Backup, RelativePath.Join(folder.Path, name), control);
                    if (existingItem is not { Identity: { } identity, Stamp: var observed } || destination is not { } listed)
                        throw new StaleDataException("The backup item changed. Compare again.");
                    // NTFS directory listings can cache a folder's old timestamp. Use the opened
                    // folder's timestamp and identity together for approval and execution checks.
                    if (listed.IsDirectory)
                        listed = listed with { LastWriteTicks = observed.LastWriteTicks };
                    if (listed != observed)
                        throw new StaleDataException("The backup item changed. Compare again.");
                    destination = observed;
                    kept = identity;
                }
                catch (Exception failure) when (IsFileError(failure))
                {
                    result = new(ComparisonStatus.Error, ProposedAction.Report);
                    detail = failure.Message;
                }
            }
            var directory = source?.IsDirectory == true || destination?.IsDirectory == true;
            var prior = existing.GetValueOrDefault(name, -1);
            var replaced = false;
            // A file rescan only lists its parent. Before retaining discovered
            // siblings, check their IDs even if a replacement copied the old time.
            if (prior >= 0 && folder.Levels == 1 && !invalidateBoundary && directory &&
                scan == ScanState.Unscanned && result.Action != ProposedAction.Block)
            {
                var identities = session.DirectoryIdentities(prior);
                try
                {
                    replaced = Changed(session.Original, identities.Original) || Changed(session.Backup, identities.Backup);
                }
                catch (Exception failure) when (IsFileError(failure))
                {
                    result = new(ComparisonStatus.Error, ProposedAction.Report);
                    scan = ScanState.Failed;
                    detail = failure.Message;
                }

                bool Changed(Endpoint side, DirectoryIdentity? identity) => identity.HasValue &&
                    fileSystem.Probe(side, RelativePath.Join(folder.Path, name), control)?.Identity != identity;
            }
            if (prior >= 0)
                existing.Remove(name);
            var id = session.Upsert(prior, folder.Id, name, source, destination, result, scan, detail,
                retainDirectory: !invalidateBoundary, replaceIdentity: replaced, retainIconEvidence: icon?.Evidence?.Icon is not null);
            if (kept.HasValue)
                session.SetDirectoryIdentities(id, null, kept);
            children.Add(id);
            if (icon is { } inspected)
            {
                session.UpdateResult(id, inspected.Result, inspected.Error, inspected.Evidence);
                return;
            }
            if (!directory && (folder.Verify || session.Options.Mode != ComparisonMode.Fast) &&
                session.Get(id).CanVerifyFile && (folder.Verify ||
                session.Restore == RestoreMode.ReviewAll && result.Action != ProposedAction.Block ||
                source!.Value.Size == destination!.Value.Size &&
                (session.Options.Mode == ComparisonMode.Strict || source.Value.LastWriteTicks != destination.Value.LastWriteTicks)))
                toHash.Add(id);
        }

        void SortCheckpoint()
        {
            control.Checkpoint();
            progress.Observe(OperationPhase.Comparing, folder.Path);
        }
    }

    private (ComparisonResult Result, ScanState Scan, string? Detail) Classify(ComparisonSession session, Exclusions exclusions,
        string parent, string name, FileStamp? original, FileStamp? backup, bool collision)
    {
        var attributes = (original?.Attributes ?? 0) | (backup?.Attributes ?? 0);
        var unscanned = attributes.HasFlag(FileAttributes.Directory) ? ScanState.Unscanned : ScanState.Complete;
        if (Exclusions.IsReservedName(name) && (!session.Restore.HasValue || Exclusions.IsPotentialArtifact(name) &&
            (!name.Equals(".CopyKeel", StringComparison.OrdinalIgnoreCase) ||
             (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)))
        {
            var path = RelativePath.Join(parent, name);
            if (!collision && !attributes.HasFlag(FileAttributes.ReparsePoint) &&
                (!original.HasValue || fileSystem.IsManagedArtifact(session.Original, path, original.Value)) &&
                (!backup.HasValue || fileSystem.IsManagedArtifact(session.Backup, path, backup.Value)))
                return (new(ComparisonStatus.Excluded, ProposedAction.Skip), ScanState.Excluded, "Identified CopyKeel storage artifact.");
            return (new(ComparisonStatus.Conflict, ProposedAction.Block), unscanned,
                "Unidentified entry uses a reserved CopyKeel name. The entry was retained for review.");
        }

        var restricted = (session.Options.ExcludeHidden && attributes.HasFlag(FileAttributes.Hidden)) ||
            (session.Options.ExcludeSystem && attributes.HasFlag(FileAttributes.System));
        if (restricted || exclusions.Matches(parent, name, attributes))
            return (new(ComparisonStatus.Excluded, ProposedAction.Skip), ScanState.Excluded,
                FolderIcons.IsSettings(name) && original is { IsDirectory: false }
                    ? "This exclusion skips Windows folder customization, including custom icons. Include the settings and icon image to preserve them."
                    : null);
        if (collision || !RelativePath.IsSafeName(name))
            return (new(ComparisonStatus.Conflict, ProposedAction.Block), unscanned,
                collision ? "Names collide under Windows case folding." : "Unsafe Windows name.");
        if (session.Restore.HasValue)
        {
            if (original is null)
                return (new(ComparisonStatus.BackupOnly, ProposedAction.Keep), ScanState.Complete,
                    "Only in the destination. This item and its contents stay untouched.");
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                return (new(ComparisonStatus.Conflict, ProposedAction.Block), ScanState.Complete,
                    "Restore skips links and placeholders. Choose a backup containing the ordinary files instead.");
            if (backup.HasValue && original.Value.IsDirectory != backup.Value.IsDirectory)
                return (new(ComparisonStatus.Conflict, ProposedAction.Block), ScanState.Complete,
                    "A file and a folder have the same name. Move or rename the destination item, then compare again.");
            if (session.Restore == RestoreMode.MissingOnly && backup.HasValue && !original.Value.IsDirectory)
                return (new(ComparisonStatus.AlreadyExists, ProposedAction.Keep), ScanState.Complete, null);
        }
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            if (original?.Link is { } sourceLink)
            {
                if (backup is null && session.Backup.Volume.FileSystem == "NTFS")
                    return (new(ComparisonStatus.New, ProposedAction.Copy), ScanState.Complete, "Copies the link itself.");
                if (sourceLink == backup?.Link && original.Value.IsDirectoryObject == backup.Value.IsDirectoryObject)
                    return (new(ComparisonStatus.MatchingLink, ProposedAction.Skip, VerificationState.LinkMatch),
                        ScanState.Complete, "Both links point to the same target.");
                if (backup is { } existing && (!existing.Reparse || existing.Link is not null) &&
                    session.Backup.Volume.FileSystem == "NTFS")
                    return (new(ComparisonStatus.Modified, ProposedAction.Update), ScanState.Complete,
                        "Copy the link here. Choose whether to keep or remove the existing backup item when approving the plan.");
            }
            if (original is null)
                return (new(ComparisonStatus.BackupOnly, ProposedAction.Keep), ScanState.Complete,
                    "This extra link or placeholder stays in the backup. Its contents were not scanned.");
            return (new(ComparisonStatus.Conflict, ProposedAction.Block), ScanState.Complete, "The link or its destination needs review.");
        }
        var result = ComparisonResult.Classify(original, backup, TimeSpan.FromMilliseconds(session.Options.ToleranceMilliseconds).Ticks);
        if (session.Restore == RestoreMode.ReviewAll && result.Action == ProposedAction.Update)
            result = new(ComparisonStatus.Different, ProposedAction.Review, result.Verification);
        // A timestamp difference alone can disappear after Smart or Strict comparison.
        if (session.Options.Mode == ComparisonMode.Fast || original?.Size != backup?.Size)
        {
            if (Restriction(session, original, backup, result) is { } reason)
                return (Blocked(session, original, backup, result), ScanState.Complete, reason);
        }
        return (result, unscanned, result.Action == ProposedAction.Block ?
            "A file and a directory occupy the same relative path." : null);
    }

    private static string? Restriction(ComparisonSession session, FileStamp? original, FileStamp? backup, ComparisonResult result) =>
        original is { IsDirectory: false } source && result.Action is ProposedAction.Copy or ProposedAction.Update or ProposedAction.Review
            ? PlanBuilder.FileRestriction(session.Backup.Volume.FileSystem, source, backup)
            : null;

    private static ComparisonResult Blocked(ComparisonSession session, FileStamp? original, FileStamp? backup,
        ComparisonResult result) => new(ComparisonStatus.Conflict, ProposedAction.Block, result.Verification)
    {
        ReplacementRestricted = original is { IsDirectory: false, Reparse: false } source &&
            backup is { IsDirectory: false, Reparse: false } && session.Backup.Volume.FileSystem is "FAT32" or "exFAT" &&
            PlanBuilder.FileRestriction(session.Backup.Volume.FileSystem, source, null) is null
    };

    private void VerifyFile(ComparisonSession session, ComparisonEntry item, string path, long tolerance,
        OperationControl control, ProgressTracker progress)
    {
        try
        {
            var verified = HashPair(session, item, path, tolerance, control, progress);
            control.Checkpoint();
            session.UpdateResult(item.Id, verified.Result, verified.Error, verified.Evidence);
        }
        catch (OperationCanceledException)
        {
            session.UpdateResult(item.Id, new(ComparisonStatus.Unscanned, ProposedAction.Inspect,
                VerificationState.Revalidate), "Verification stopped. Verify this file again before copying.");
            throw;
        }
    }

    private PairResult HashPair(ComparisonSession session, ComparisonEntry entry, string path,
        long tolerance, OperationControl control, ProgressTracker progress)
    {
        if (FolderIcons.IsSettings(entry.Name) &&
            InspectFolderIcon(session, entry.Parent, path, entry.Original, entry.Backup, entry.Result,
                tolerance, control, progress) is { } icon)
            return icon;
        try
        {
            control.Checkpoint();
            progress.Observe(OperationPhase.Hashing, path);
            bool? equal = null;
            ComparisonDigests? verified = null;
            var parents = session.DirectoryIdentities(entry.Parent);
            var reviewing = session.Restore == RestoreMode.ReviewAll;
            if (entry.Original!.Value.Size == entry.Backup!.Value.Size || reviewing)
            {
                var original = fileSystem.Hash(session.Original, path, entry.Original.Value, parents.Original, control, progress.AddVerified);
                var backup = fileSystem.Hash(session.Backup, path, entry.Backup.Value, parents.Backup, control, progress.AddVerified);
                equal = original.AsSpan().SequenceEqual(backup);
                if (equal == true && entry.Original.Value.Size != entry.Backup.Value.Size)
                    throw new StaleDataException("File lengths changed during comparison. Compare the folders again.");
                if (equal == false)
                {
                    // Bind both identities and change stamps to the reviewed digests.
                    // Equal pairs need no retained evidence.
                    var files = reviewing ? new RestoreEvidence(
                        Observe(session.Original, entry.Original.Value), Observe(session.Backup, entry.Backup.Value)) : null;
                    verified = new(FileDigest.From(original), FileDigest.From(backup), files);
                }
            }
            if (fileSystem.ReadStamp(session.Original, path, parents.Original) != entry.Original ||
                fileSystem.ReadStamp(session.Backup, path, parents.Backup) != entry.Backup)
                throw new StaleDataException("A file changed during verification. Compare the directory again.");
            var result = ComparisonResult.Classify(entry.Original, entry.Backup, tolerance, equal);
            if (Restriction(session, entry.Original, entry.Backup, result) is { } reason)
                return new(Blocked(session, entry.Original, entry.Backup, result), reason);
            if (reviewing && verified is not null)
                result = new(result.Status == ComparisonStatus.Conflict ? ComparisonStatus.Conflict : ComparisonStatus.Different,
                    ProposedAction.Review, VerificationState.Sha256Different);
            return new(result, null, verified);

            RestoreFile Observe(Endpoint root, FileStamp expected)
            {
                if (fileSystem.Probe(root, path, control) is not { Identity: { } identity, Changed: { } changed } observed ||
                    observed.Stamp != expected)
                    throw new StaleDataException("A file changed or is unavailable. Compare again before restoring.");
                return new(identity, changed);
            }
        }
        catch (Exception failure) when (IsFileError(failure))
        {
            return new(new(ComparisonStatus.Error, ProposedAction.Report, VerificationState.Revalidate), failure.Message);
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

    private static bool CanScan(ComparisonSession session, ComparisonEntry item) => item.IsDirectory &&
        (!session.Restore.HasValue || item.Original.HasValue) &&
        item.Result.Action != ProposedAction.Block && item.Scan != ScanState.Excluded;

    internal static bool IsFileError(Exception failure) => failure is IOException or UnauthorizedAccessException or ArgumentException;
}
