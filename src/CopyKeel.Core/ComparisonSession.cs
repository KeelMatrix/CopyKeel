namespace CopyKeel.Core;

public readonly record struct ComparisonEntry(
    int Id, int Parent, string Name, int Depth, FileStamp? Original, FileStamp? Backup,
    ComparisonResult Result, ScanState Scan, bool Selected, bool Approved, int SelectedCount,
    int CandidateCount, string? Detail)
{
    // A link occupies a single name even when a real folder is currently there.
    public bool IsDirectory => Original?.Reparse != true && Backup?.Reparse != true &&
        (Original?.IsDirectory == true || Backup?.IsDirectory == true);
    public bool KeepsBoth => Original?.Link is not null && Result.Action == ProposedAction.Update;
    public bool CanVerifyFile => Scan != ScanState.Excluded && !IsDirectory &&
        Original is { Reparse: false } && Backup is { Reparse: false } &&
        (Result.Action is not (ProposedAction.Block or ProposedAction.Report or ProposedAction.Keep) || Result.ReplacementRestricted);
    public bool Eligible => Result.Action is ProposedAction.Copy or ProposedAction.Update or ProposedAction.Prepare ||
        (Result.Action == ProposedAction.Review && Approved);
}

public sealed record ComparisonSummary(long[] Counts, bool Complete, long ApprovedReviews = 0, long SelectedReviews = 0,
    long KeepBothCount = 0, long NewLinks = 0)
{
    public long this[ComparisonStatus status] => Counts[(int)status];
    public long MissingFiles => this[ComparisonStatus.New];
    public long MissingDirectories => this[ComparisonStatus.NewDirectory];
    public long Unchecked => this[ComparisonStatus.Unscanned];
    public long Existing { get; init; }
    public long ExistingFiles { get; init; }
    public long Blocked { get; init; }
    public long Unchanged => this[ComparisonStatus.ProbablyIdentical] + this[ComparisonStatus.ContentIdentical] +
        this[ComparisonStatus.MatchingFolderIcon];
}

public readonly record struct SelectionTotals(long Files, long Directories, long Bytes);
public readonly record struct NodeHandle(int Id, int Generation);

// Store only differing, replaceable pairs. Copy the digests by value so a
// scanner buffer or subsequent refresh cannot mutate an approved plan.
internal readonly record struct FileDigest(ulong A, ulong B, ulong C, ulong D)
{
    public static FileDigest From(ReadOnlySpan<byte> hash) => hash.Length == 32
        ? System.Runtime.InteropServices.MemoryMarshal.Read<FileDigest>(hash)
        : throw new InvalidDataException("Expected a SHA-256 file digest.");

    public string Hex()
    {
        Span<byte> bytes = stackalloc byte[32];
        System.Runtime.InteropServices.MemoryMarshal.Write(bytes, this);
        return Convert.ToHexString(bytes);
    }
}

// FileStamp is already part of the operation. Keep just identity and change
// time for large plans, then reconstruct the observation beside the open handle.
internal readonly record struct RestoreFile(DirectoryIdentity Identity, long Changed)
{
    public PathObservation Observe(FileStamp stamp) => new(stamp, Identity) { Changed = Changed };
}
internal sealed record RestoreEvidence(RestoreFile Source, RestoreFile? Target = null, FileDigest? SourceDigest = null);
internal sealed record ComparisonDigests(FileDigest Original, FileDigest Backup, RestoreEvidence? Restoration = null)
{
    public FolderIconEvidence? Icon { get; init; }
}

public sealed class ComparisonSession
{
    private struct Node
    {
        public string? Name;
        public string? Detail;
        public FileStamp Original;
        public FileStamp Backup;
        public int Parent;
        public int First;
        public int Next;
        public int Depth;
        public int SelectedCount;
        public int CandidateCount;
        public int SelectedDirectories;
        public int ImplicitDirectories;
        public long SelectedBytes;
        public ComparisonResult Result;
        public ScanState Scan;
        public byte Flags;
        public int Generation;
    }

    private sealed class NodeStore
    {
        private const int BlockBits = 12;
        private const int BlockSize = 1 << BlockBits;
        private readonly List<Node[]> blocks = [];
        public int Count { get; private set; }
        public ref Node this[int id] => ref blocks[id >> BlockBits][id & (BlockSize - 1)];

        public void Grow()
        {
            if ((Count & (BlockSize - 1)) == 0)
                blocks.Add(new Node[BlockSize]);
            Count++;
        }
    }

    private const byte HasOriginal = 1;
    private const byte HasBackup = 2;
    private const byte Selected = 4;
    private const byte Approved = 8;
    private const byte HasSelection = 16;
    private readonly NodeStore nodes = new();
    private readonly Stack<int> free = new();
    private readonly Dictionary<int, (DirectoryIdentity? Original, DirectoryIdentity? Backup)> directories = [];
    private readonly Dictionary<int, ComparisonDigests> evidence = [];
    internal ComparisonDigests? GetEvidence(int id) => evidence.GetValueOrDefault(id);
    private int nextGeneration;
    private ComparisonSummary? summary;

    public ComparisonSession(Endpoint original, Endpoint backup, ComparisonOptions options)
    {
        Original = original;
        Backup = backup;
        Options = options with { Exclusions = [.. options.Exclusions] };
        var directory = new FileStamp(0, 0, FileAttributes.Directory);
        Upsert(-1, -1, "", directory, directory,
            new(ComparisonStatus.MatchedDirectory, ProposedAction.Skip), ScanState.Unscanned);
    }

    // Only an explicit restore scan can supply the read-only source for preflight.
    internal IScanFileSystem? RestoreScanner { get; init; }
    internal string? FreshScope { get; init; }
    public RestoreMode? Restore { get; internal init; }
    public Endpoint Original { get; }
    public Endpoint Backup { get; }
    public ComparisonOptions Options { get; private set; }
    public Guid Identity { get; } = Guid.NewGuid();
    public long Revision { get; private set; }
    public int SelectedCount => nodes[0].SelectedCount;
    public SelectionTotals Selection
    {
        get
        {
            var root = nodes[0];
            return new(root.SelectedCount - root.SelectedDirectories + root.ImplicitDirectories,
                root.SelectedDirectories, root.SelectedBytes);
        }
    }

    private ref Node At(int id) => ref nodes[id];

    public ComparisonEntry Get(int id)
    {
        ref var n = ref At(id);
        return new(id, n.Parent, n.Name ?? throw new ArgumentException("The result is no longer available."),
            n.Depth, (n.Flags & HasOriginal) == 0 ? null : n.Original, (n.Flags & HasBackup) == 0 ? null : n.Backup,
            n.Result, n.Scan, (n.Flags & Selected) != 0, (n.Flags & Approved) != 0,
            n.SelectedCount, n.CandidateCount, n.Detail);
    }

    // Sorting calls this many times per result. Read only the requested field from each stored node.
    internal int CompareField(int left, int right, ResultField field)
    {
        ref readonly var a = ref At(left);
        ref readonly var b = ref At(right);
        return field switch
        {
            ResultField.OriginalSize => CompareStamp(HasOriginal, a.Flags, b.Flags, a.Original.Size, b.Original.Size),
            ResultField.BackupSize => CompareStamp(HasBackup, a.Flags, b.Flags, a.Backup.Size, b.Backup.Size),
            ResultField.OriginalTime => CompareStamp(HasOriginal, a.Flags, b.Flags, a.Original.LastWriteTicks, b.Original.LastWriteTicks),
            ResultField.BackupTime => CompareStamp(HasBackup, a.Flags, b.Flags, a.Backup.LastWriteTicks, b.Backup.LastWriteTicks),
            ResultField.Status => (int)a.Result.Status - (int)b.Result.Status,
            ResultField.Action => (int)a.Result.Action - (int)b.Result.Action,
            ResultField.Verification => (int)a.Result.Verification - (int)b.Result.Verification,
            ResultField.Scan => (int)a.Scan - (int)b.Scan,
            ResultField.Path when a.Parent != b.Parent => StringComparer.OrdinalIgnoreCase.Compare(GetPath(left), GetPath(right)),
            _ => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name)
        };

        static int CompareStamp(byte mask, byte aFlags, byte bFlags, long first, long second)
        {
            if ((aFlags & bFlags & mask) != 0)
                return first.CompareTo(second);
            return (aFlags & mask) - (bFlags & mask);
        }
    }

    public bool Contains(int id) => (uint)id < (uint)nodes.Count && nodes[id].Name is not null;
    public NodeHandle Handle(int id) => Contains(id) ? new(id, nodes[id].Generation) : default;
    public bool Contains(NodeHandle handle) => handle.Generation != 0 && Contains(handle.Id) &&
        nodes[handle.Id].Generation == handle.Generation;
    public DirectoryIdentity? GetDirectoryIdentity(int id, bool backup)
    {
        var pair = directories.GetValueOrDefault(id);
        return backup ? pair.Backup : pair.Original;
    }

    internal (DirectoryIdentity? Original, DirectoryIdentity? Backup) DirectoryIdentities(int id) =>
        directories.GetValueOrDefault(id);

    internal void SetDirectoryIdentities(int id, DirectoryIdentity? original, DirectoryIdentity? backup)
    {
        if (original.HasValue || backup.HasValue)
            directories[id] = (original, backup);
        else
            directories.Remove(id);
    }
    internal int FirstChild(int id) => nodes[id].First;
    internal int NextSibling(int id) => nodes[id].Next;

    public IEnumerable<int> Children(int id)
    {
        for (var child = nodes[id].First; child >= 0; child = nodes[child].Next)
            yield return child;
    }

    public IEnumerable<int> Traverse(int root = 0, bool includeRoot = false)
    {
        var id = root;
        if (includeRoot)
            yield return id;
        while (true)
        {
            if (nodes[id].First is >= 0 and var first)
                id = first;
            else
            {
                while (id != root && nodes[id].Next < 0)
                    id = nodes[id].Parent;
                if (id == root)
                    yield break;
                id = nodes[id].Next;
            }
            yield return id;
        }
    }

    public string GetPath(int id)
    {
        if (id == 0)
            return "";
        var length = 0;
        for (var part = id; part > 0; part = nodes[part].Parent)
            length += nodes[part].Name!.Length + 1;
        return string.Create(length - 1, (nodes, id), static (text, state) =>
        {
            var end = text.Length;
            for (var part = state.id; part > 0; part = state.nodes[part].Parent)
            {
                var name = state.nodes[part].Name!;
                end -= name.Length;
                name.AsSpan().CopyTo(text[end..]);
                if (end > 0)
                    text[--end] = '\\';
            }
        });
    }

    public ComparisonSummary Summarize(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (summary is { } cached)
            return cached with { Counts = [.. cached.Counts] };
        var counts = new long[Enum.GetValues<ComparisonStatus>().Length];
        long existing = 0, existingFiles = 0, blocked = 0;
        long approvedReviews = 0, selectedReviews = 0, keepBoth = 0, newLinks = 0;
        foreach (var id in Traverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var n = nodes[id];
            counts[(int)n.Result.Status]++;
            if (Restore.HasValue)
            {
                if ((n.Flags & (HasOriginal | HasBackup)) == (HasOriginal | HasBackup))
                {
                    existing++;
                    if (!n.Original.IsDirectoryObject && !n.Original.Reparse && !n.Backup.IsDirectoryObject && !n.Backup.Reparse)
                        existingFiles++;
                }
                if (n.Result.Action is ProposedAction.Block or ProposedAction.Report)
                    blocked++;
            }
            if (n.Result.Action == ProposedAction.Update && n.Original.Link is not null)
                keepBoth++;
            if (n.Result.Action == ProposedAction.Copy && n.Original.Link is not null)
                newLinks++;
            if (n.Result.Action == ProposedAction.Review && (n.Flags & Approved) != 0)
            {
                approvedReviews++;
                if ((n.Flags & Selected) != 0)
                    selectedReviews++;
            }
            if (n.Scan is ScanState.Unscanned && n.Result.Status != ComparisonStatus.Unscanned)
                counts[(int)ComparisonStatus.Unscanned]++;
        }
        if (nodes[0].Scan == ScanState.Failed)
            counts[(int)ComparisonStatus.Error]++;
        summary = new(counts, nodes[0].Scan == ScanState.Complete, approvedReviews, selectedReviews, keepBoth, newLinks)
        {
            Existing = existing, ExistingFiles = existingFiles,
            Blocked = blocked + (Restore.HasValue && nodes[0].Scan == ScanState.Failed ? 1 : 0)
        };
        return summary with { Counts = [.. counts] };
    }

    public void Select(IEnumerable<int> ids, bool? include, bool subtree = false)
    {
        var work = ids.Distinct().ToArray();
        if (subtree && work.Length > 1)
        {
            var membership = work.ToHashSet();
            work = work.Where(id =>
            {
                for (var parent = nodes[id].Parent; parent >= 0; parent = nodes[parent].Parent)
                    if (membership.Contains(parent))
                        return false;
                return true;
            }).ToArray();
        }
        var reviewed = 0;
        foreach (var id in work)
        {
            var before = nodes[id];
            reviewed += SetSelection(id, include);
            if (subtree && before.First >= 0)
            {
                foreach (var child in Traverse(id))
                    reviewed += SetSelection(child, include);
                RefreshSubtree(id);
            }
            else
                Refresh(id);
            PropagateSelection(id, before);
        }
        if (work.Length > 0)
            SelectionChanged(reviewed);
    }

    public void SelectAll(IEnumerable<int> ids, bool? include)
    {
        var reviewed = 0;
        try
        {
            foreach (var id in ids)
                reviewed += SetSelection(id, include);
        }
        finally
        {
            RefreshSubtree(0);
            SelectionChanged(reviewed);
        }
    }

    public void Exclude(int id) => Exclude([Handle(id)]);

    public void Exclude(IEnumerable<NodeHandle> targets)
    {
        var selected = new HashSet<int>();
        foreach (var target in targets)
        {
            if (!Contains(target))
                throw new StaleDataException("The comparison changed. Select the items again.");
            if (target.Id == 0)
                throw new ArgumentException("A comparison root cannot be excluded.");
            var relative = GetPath(target.Id);
            RelativePath.Validate(relative);
            if (relative.Split('\\').Any(Exclusions.IsReservedName))
                throw new SafetyException("Review the reserved storage name before excluding the entry.");
            selected.Add(target.Id);
        }
        if (selected.Count == 0)
            return;

        // Validate the whole selection before an excluded folder can discard its children.
        var roots = selected.Where(id =>
        {
            for (var parent = nodes[id].Parent; parent > 0; parent = nodes[parent].Parent)
                if (selected.Contains(parent))
                    return false;
            return true;
        }).ToArray();
        var rules = Options.Exclusions.Concat(roots.Select(id => "/" + GetPath(id).Replace('\\', '/')))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _ = new Exclusions(rules);
        Options = Options with { Exclusions = rules };
        var parents = new HashSet<int>();
        foreach (var id in roots)
        {
            var next = nodes[id].Next;
            var item = Get(id);
            Upsert(id, item.Parent, item.Name, item.Original, item.Backup,
                new(ComparisonStatus.Excluded, ProposedAction.Skip), ScanState.Excluded);
            At(id).Next = next;
            Refresh(id);
            for (var parent = item.Parent; parent >= 0 && parents.Add(parent); parent = nodes[parent].Parent) { }
        }
        foreach (var parent in parents.OrderByDescending(id => nodes[id].Depth))
            Refresh(parent);
        summary = null;
        Revision++;
    }

    public void ApproveReview(int id)
    {
        ref var n = ref At(id);
        if (n.Result.Action != ProposedAction.Review || n.Scan != ScanState.Complete)
            throw new InvalidOperationException("This entry cannot be approved.");
        if (Restore.HasValue && (Restore != RestoreMode.ReviewAll || GetEvidence(id)?.Restoration?.Target is null))
            throw new InvalidOperationException("Compare both files again before replacing the destination file.");
        var before = n;
        n.Flags |= Approved;
        var reviewed = SetSelection(id, true);
        Refresh(id);
        PropagateSelection(id, before);
        SelectionChanged(reviewed, (before.Flags & Approved) == 0 ? 1 : 0);
    }

    private int SetSelection(int id, bool? include)
    {
        ref var n = ref At(id);
        if (!Eligible(n))
            return 0;
        var wasSelected = (n.Flags & Selected) != 0;
        var selected = include ?? !wasSelected;
        n.Flags |= HasSelection;
        if (selected)
            n.Flags |= Selected;
        else
        {
            n.Flags &= unchecked((byte)~Selected);
            // Keeping the destination revokes the decision. A later folder
            // check must never re-enable a previously reviewed replacement.
            if (Restore.HasValue)
                n.Flags &= unchecked((byte)~Approved);
        }
        return n.Result.Action != ProposedAction.Review || selected == wasSelected ? 0 : selected ? 1 : -1;
    }

    private void SelectionChanged(int reviewed, int approvals = 0)
    {
        if (Restore.HasValue && reviewed < 0)
            approvals += reviewed;
        if (summary is not null && (reviewed != 0 || approvals != 0))
            summary = summary with
            {
                SelectedReviews = summary.SelectedReviews + reviewed,
                ApprovedReviews = summary.ApprovedReviews + approvals
            };
        Revision++;
    }

    // Changing a checkbox must not visit every sibling in a wide directory.
    private void PropagateSelection(int id, in Node before)
    {
        ref var after = ref At(id);
        var selected = after.SelectedCount - before.SelectedCount;
        var candidates = after.CandidateCount - before.CandidateCount;
        var bytes = after.SelectedBytes - before.SelectedBytes;
        var folders = after.SelectedDirectories - before.SelectedDirectories;
        var implicitFolders = after.ImplicitDirectories - before.ImplicitDirectories;
        for (var parent = after.Parent; parent >= 0; parent = nodes[parent].Parent)
        {
            ref var n = ref At(parent);
            if ((Eligible(n) || ImplicitRestoreParent(n)) && (n.Flags & Selected) == 0)
            {
                // The first/last checked descendant adds/removes this implicit parent.
                var delta = (n.SelectedCount + selected > 0 ? 1 : 0) - (n.SelectedCount > 0 ? 1 : 0);
                folders += delta;
                implicitFolders += delta;
            }
            n.SelectedCount += selected;
            n.CandidateCount += candidates;
            n.SelectedBytes += bytes;
            n.SelectedDirectories += folders;
            n.ImplicitDirectories += implicitFolders;
        }
    }

    private bool ImplicitRestoreParent(in Node n) => Restore.HasValue && n.Result.Status == ComparisonStatus.NewDirectory &&
        n.Result.Action == ProposedAction.Inspect && n.Scan == ScanState.Partial;

    private static bool Eligible(Node n) => n.Result.Action is ProposedAction.Copy or ProposedAction.Update or ProposedAction.Prepare ||
        (n.Result.Action == ProposedAction.Review && (n.Flags & Approved) != 0);

    internal int Upsert(int id, int parent, string name, FileStamp? original, FileStamp? backup,
        ComparisonResult result, ScanState scan, string? detail = null, bool retainDirectory = true,
        bool replaceIdentity = false, bool retainIconEvidence = false)
    {
        byte flags = 0;
        if (original.HasValue)
            flags |= HasOriginal;
        if (backup.HasValue)
            flags |= HasBackup;

        var previous = id < 0 ? default : nodes[id];
        var typeMatches = previous.Name is not null &&
            (original?.IsDirectory == true || backup?.IsDirectory == true) ==
            ((previous.Original.IsDirectory && (previous.Flags & HasOriginal) != 0) ||
             (previous.Backup.IsDirectory && (previous.Flags & HasBackup) != 0));
        // Listing a folder after adding a sibling can change only its timestamp.
        // Keep choices while its open identities are retained. RefreshNode/ScanFolder
        // invalidate the subtree if either directory has been replaced.
        var knownDirectory = id >= 0 && scan == ScanState.Unscanned &&
            directories.TryGetValue(id, out var identities) &&
            (original is null || original.Value.IsDirectory && identities.Original.HasValue) &&
            (backup is null || backup.Value.IsDirectory && identities.Backup.HasValue);
        var sameEntry = !replaceIdentity && typeMatches && name == previous.Name && flags == (previous.Flags & (HasOriginal | HasBackup)) &&
            (knownDirectory || original.GetValueOrDefault() == previous.Original && backup.GetValueOrDefault() == previous.Backup);
        // Folder icon evidence also depends on the containing folder's attributes and the approved scope.
        // The merge inspects those again even when the file stamp has not changed.
        if (id >= 0 && FolderIcons.IsSettings(name) && evidence.Count != 0 && evidence.GetValueOrDefault(id)?.Icon is not null)
        {
            if (!sameEntry || !retainIconEvidence)
                evidence.Remove(id);
        }
        else if (id >= 0 && previous.Result.Verification is VerificationState.Sha256Match or VerificationState.Sha256Different or VerificationState.Revalidate)
        {
            // A metadata-only merge cannot supersede a content comparison or
            // restore eligibility after interrupted verification.
            if (sameEntry && result.Verification == VerificationState.Metadata &&
                (result.Action != ProposedAction.Block || result.ReplacementRestricted) &&
                (previous.Result.Verification == VerificationState.Sha256Match ||
                 previous.Result.Status == ComparisonStatus.Unscanned || evidence.ContainsKey(id)))
            {
                result = previous.Result;
                scan = previous.Scan;
                detail = previous.Detail;
            }
            else
                evidence.Remove(id);
        }
        var unchanged = sameEntry && (result.Action == previous.Result.Action ||
            ImplicitRestoreParent(previous) && result.Action == ProposedAction.Prepare) &&
            result.Verification != VerificationState.Revalidate;
        if (unchanged)
            flags |= (byte)(previous.Flags & (Selected | Approved | HasSelection));
        if ((flags & HasSelection) == 0 && result.Action is (ProposedAction.Copy or ProposedAction.Update or ProposedAction.Prepare))
            flags |= Selected;

        var sameDirectory = !replaceIdentity && retainDirectory && unchanged &&
            (original?.IsDirectory == true || backup?.IsDirectory == true) &&
            (flags & (HasOriginal | HasBackup)) == (previous.Flags & (HasOriginal | HasBackup));
        var first = sameDirectory && scan is ScanState.Unscanned &&
            result.Action is not (ProposedAction.Block or ProposedAction.Report) ? previous.First : -1;
        if (id >= 0 && previous.First >= 0 && first < 0)
            ClearChildren(id);
        if (first >= 0 || (sameDirectory && previous.Scan == ScanState.Complete && scan == ScanState.Unscanned &&
            result.Action is not (ProposedAction.Block or ProposedAction.Report)))
            scan = previous.Scan;
        if (id < 0)
        {
            if (free.TryPop(out var old))
                id = old;
            else
            {
                id = nodes.Count;
                nodes.Grow();
            }
        }
        nodes[id] = new Node
        {
            Name = name, Detail = detail, Original = original.GetValueOrDefault(), Backup = backup.GetValueOrDefault(),
            Parent = parent, First = first, Next = -1, Depth = parent < 0 ? 0 : nodes[parent].Depth + 1,
            Result = result, Scan = scan, Flags = flags,
            Generation = previous.Name is not null && typeMatches && !replaceIdentity
                ? previous.Generation : checked(++nextGeneration)
        };
        if (!sameDirectory && (replaceIdentity || !typeMatches || scan is ScanState.Excluded ||
            result.Action is ProposedAction.Block or ProposedAction.Report))
            directories.Remove(id);
        return id;
    }

    internal void UpdateDirectory(int id, FileStamp? original, FileStamp? backup, ComparisonResult result,
        ScanState scan, string? detail, DirectoryIdentity? originalIdentity, DirectoryIdentity? backupIdentity)
    {
        var previous = Get(id);
        var prior = DirectoryIdentities(id);
        var replaced = (prior.Original.HasValue && prior.Original != originalIdentity) ||
            (prior.Backup.HasValue && prior.Backup != backupIdentity);
        var next = NextSibling(id);
        Upsert(id, previous.Parent, previous.Name, original, backup, result, scan, detail, replaceIdentity: replaced);
        At(id).Next = next;
        SetDirectoryIdentities(id, originalIdentity, backupIdentity);
    }

    internal void ClearChildren(int id)
    {
        var child = nodes[id].First;
        At(id).First = -1;
        while (child >= 0)
        {
            var next = nodes[child].Next;
            Drop(child);
            child = next;
        }
    }

    internal void Remove(int id)
    {
        var parent = nodes[id].Parent;
        var next = nodes[id].Next;
        var first = nodes[parent].First;
        if (first == id)
            At(parent).First = next;
        else
        {
            var sibling = first;
            while (nodes[sibling].Next != id)
                sibling = nodes[sibling].Next;
            At(sibling).Next = next;
        }
        Drop(id);
    }

    internal void RemoveMissing(HashSet<int> missing)
    {
        if (missing.Count == 0)
            return;
        foreach (var parent in missing.Select(id => nodes[id].Parent).Distinct().ToArray())
        {
            if (!Contains(parent) || missing.Contains(parent))
                continue;
            var previous = -1;
            for (var child = nodes[parent].First; child >= 0;)
            {
                var next = nodes[child].Next;
                if (missing.Contains(child))
                {
                    if (previous < 0)
                        At(parent).First = next;
                    else
                        At(previous).Next = next;
                    Drop(child);
                }
                else
                    previous = child;
                child = next;
            }
        }
    }

    internal void MarkDirectoryUnscanned(int id)
    {
        ClearChildren(id);
        At(id).Scan = ScanState.Unscanned;
    }

    internal void ReplaceChildren(int directory, List<int> children)
    {
        At(directory).First = children.Count == 0 ? -1 : children[0];
        for (var index = 0; index < children.Count; index++)
            At(children[index]).Next = index + 1 == children.Count ? -1 : children[index + 1];
        At(directory).Scan = ScanState.Complete;
        At(directory).Detail = null;
    }

    internal void SetScanFailure(int id, string message)
    {
        ref var n = ref At(id);
        var child = n.First;
        n.First = -1;
        while (child >= 0)
        {
            var next = nodes[child].Next;
            Drop(child);
            child = next;
        }
        n.Result = new(ComparisonStatus.Error, ProposedAction.Report);
        n.Scan = ScanState.Failed;
        n.Detail = message;
        n.Flags &= HasOriginal | HasBackup;
        directories.Remove(id);
    }

    internal void RestoreDirectoryStatus(int id)
    {
        ref var n = ref At(id);
        if (n.Result.Status != ComparisonStatus.Error || n.Scan != ScanState.Failed)
            return;
        n.Result = ComparisonResult.Classify((n.Flags & HasOriginal) != 0 ? n.Original : null,
            (n.Flags & HasBackup) != 0 ? n.Backup : null, 0);
        if (n.Result.Action == ProposedAction.Prepare)
            n.Flags |= Selected;
    }

    internal void UpdateResult(int id, ComparisonResult result, string? detail = null, ComparisonDigests? verified = null)
    {
        ref var n = ref At(id);
        if (verified?.Icon is { } icon && GetEvidence(id)?.Icon is { } previousIcon &&
            icon.References.SequenceEqual(previousIcon.References, StringComparer.OrdinalIgnoreCase))
        {
            // ImmutableArray normally compares by backing array. Reuse equivalent references
            // so an unchanged recheck does not revoke a review approval.
            verified = verified with { Icon = icon with { References = previousIcon.References } };
        }
        if (n.Result.Action != result.Action || result.Verification == VerificationState.Revalidate ||
            (n.Flags & Approved) != 0 && GetEvidence(id) != verified)
        {
            n.Flags &= HasOriginal | HasBackup;
            if (result.Action == ProposedAction.Update)
                n.Flags |= Selected;
        }
        if (verified is not null)
            evidence[id] = verified;
        else if (evidence.Count != 0)
            evidence.Remove(id);
        n.Result = result;
        n.Detail = detail;
        n.Scan = result.Status switch
        {
            ComparisonStatus.Error => ScanState.Failed,
            ComparisonStatus.Unscanned => ScanState.Unscanned,
            _ => ScanState.Complete
        };
    }

    internal void Drop(int root)
    {
        var pending = new Stack<int>();
        pending.Push(root);
        while (pending.TryPop(out var id))
        {
            foreach (var child in Children(id))
                pending.Push(child);
            At(id) = default;
            evidence.Remove(id);
            directories.Remove(id);
            free.Push(id);
        }
    }

    internal void Changed(int root)
    {
        summary = null;
        RefreshSubtree(root);
        for (var parent = nodes[root].Parent; parent >= 0; parent = nodes[parent].Parent)
            Refresh(parent);
        Revision++;
    }

    private void RefreshSubtree(int root)
    {
        var id = root;
        while (true)
        {
            while (nodes[id].First >= 0)
                id = nodes[id].First;
            while (true)
            {
                Refresh(id);
                if (id == root)
                    return;
                if (nodes[id].Next < 0)
                    id = nodes[id].Parent;
                else
                {
                    id = nodes[id].Next;
                    break;
                }
            }
        }
    }

    private void Refresh(int id)
    {
        ref var n = ref At(id);
        n.CandidateCount = 0;
        n.SelectedCount = 0;
        var directory = n.Original.IsDirectory;
        n.SelectedDirectories = 0;
        n.SelectedBytes = 0;
        var implicitDirectories = 0;
        if (n.Scan == ScanState.Partial)
            n.Scan = ScanState.Complete;
        for (var child = n.First; child >= 0; child = nodes[child].Next)
        {
            var entry = nodes[child];
            n.CandidateCount += entry.CandidateCount;
            n.SelectedCount += entry.SelectedCount;
            n.SelectedDirectories += entry.SelectedDirectories;
            n.SelectedBytes += entry.SelectedBytes;
            implicitDirectories += entry.ImplicitDirectories;
            if (n.Scan == ScanState.Complete && entry.Scan is ScanState.Partial or ScanState.Unscanned or ScanState.Failed)
                n.Scan = ScanState.Partial;
        }
        if (Restore.HasValue && n.Result.Status == ComparisonStatus.NewDirectory)
        {
            // Unknown contents are never an empty-directory request. A partially
            // scanned directory can still be needed to hold a checked child.
            var complete = n.Scan == ScanState.Complete;
            n.Result = n.Result with { Action = complete ? ProposedAction.Prepare : ProposedAction.Inspect };
            if (!complete)
                n.Flags &= unchecked((byte)~Selected);
            else if ((n.Flags & HasSelection) == 0)
                n.Flags |= Selected;
        }
        var candidate = Eligible(n);
        if (candidate)
        {
            n.CandidateCount++;
            if ((n.Flags & Selected) != 0)
            {
                n.SelectedCount++;
                if (!directory)
                    n.SelectedBytes += FolderIcons.IsSettings(n.Name!) && GetEvidence(id)?.Icon is { } icon
                        ? (icon.MetadataOnly ? 0 : icon.OutputLength) : n.Original.Size;
            }
        }
        if (directory && (candidate || ImplicitRestoreParent(n)) && n.SelectedCount > 0)
        {
            n.SelectedDirectories++;
            if ((n.Flags & Selected) == 0)
                implicitDirectories++;
        }
        n.ImplicitDirectories = implicitDirectories;
    }
}
