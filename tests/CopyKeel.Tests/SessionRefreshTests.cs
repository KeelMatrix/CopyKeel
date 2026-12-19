using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class SessionRefreshTests
{
    private static readonly Endpoint Original = new("Original", "Original", new("source", 1, "NTFS"), "", 1);
    private static readonly Endpoint Backup = new("Backup", "Backup", new("backup", 2, "NTFS"), "", 1);
    private static readonly FileStamp DirectoryStamp = new(0, 10, FileAttributes.Directory);
    private static readonly FileStamp FileStamp = new(10, 10, FileAttributes.Normal);

    [Theory]
    [InlineData(ComparisonMode.Fast)]
    [InlineData(ComparisonMode.Smart)]
    [InlineData(ComparisonMode.Strict)]
    public void Verify_refreshes_overlapping_folders_once_and_rechecks_each_matching_pair(ComparisonMode mode)
    {
        var disk = new TestDisk();
        foreach (var side in new[] { Original, Backup })
        {
            disk.Put(side, "", 1, new DiskEntry("photos", DirectoryStamp));
            disk.Put(side, "photos", 2, new("same", FileStamp), new("sub", DirectoryStamp));
            disk.Put(side, @"photos\sub", 3, new DiskEntry("different-time", side == Original
                ? FileStamp with { LastWriteTicks = TimeSpan.TicksPerMinute } : FileStamp));
        }
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Mode = mode }, Control(), new());
        var items = session.Traverse().Select(session.Handle).Reverse().ToArray();
        for (var repeat = 0; repeat < 2; repeat++)
        {
            disk.Listed.Clear();
            disk.Hashed.Clear();
            disk.Rechecked.Clear();
            service.Refresh(session, items, RefreshKind.Verify, Control(), new());
            Assert.Equal(new[] { "photos", "photos", @"photos\sub", @"photos\sub" }, disk.Listed);
            Assert.Equal(new[] { @"photos\same", @"photos\same", @"photos\sub\different-time", @"photos\sub\different-time" }, disk.Hashed);
            Assert.Equal(disk.Hashed, disk.Rechecked);
            Assert.Equal(2, session.Summarize()[ComparisonStatus.ContentIdentical]);
        }
        disk.ChangeAfterHash = true;
        service.Refresh(session, items, RefreshKind.Verify, Control(), new());
        Assert.Equal(2, session.Summarize()[ComparisonStatus.Error]);
        Assert.Equal(0, session.Summarize()[ComparisonStatus.ContentIdentical]);
    }

    [Theory]
    [InlineData(RefreshKind.Rescan, false)]
    [InlineData(RefreshKind.Recursive, false)]
    [InlineData(RefreshKind.Rescan, true)]
    public void Timestamp_change_does_not_reselect_a_nested_replacement(RefreshKind kind, bool outside)
    {
        var disk = new TestDisk();
        var recent = FileStamp with { LastWriteTicks = TimeSpan.TicksPerMinute };
        foreach (var side in new[] { Original, Backup })
        {
            disk.Put(side, "", 1, new DiskEntry("outer", DirectoryStamp));
            disk.Put(side, "outer", 2, new("inner", DirectoryStamp), new("peer", FileStamp));
            var stamp = side == Original ? recent : FileStamp;
            disk.Put(side, @"outer\inner", 3, new("skip", stamp), new("take", stamp));
        }
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new(), Control(), new());
        var outer = Find(session, 0, "outer");
        var inner = Find(session, outer, "inner");
        var skip = session.Handle(Find(session, inner, "skip"));
        session.Select([skip.Id], false);
        disk.Put(Original, "outer", 2, new("inner", DirectoryStamp with { LastWriteTicks = 55 }), new("peer", FileStamp));
        disk.Put(Original, @"outer\inner", 3, new("skip", recent), new("take", recent), new("more", recent));
        var target = kind == RefreshKind.Recursive ? outer : outside ? Find(session, outer, "peer") : Find(session, inner, "take");
        service.Refresh(session, [session.Handle(target)], kind, Control(), new());
        Assert.True(session.Contains(skip));
        Assert.False(session.Get(skip.Id).Selected);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.Equal(outside ? [@"outer\inner\take"] : new[] { @"outer\inner\more", @"outer\inner\take" },
            plan.Operations.Select(op => op.RelativePath));
        Assert.Equal(OperationType.UpdateFile, plan.Operations.Last().Type);

        disk.Put(Original, @"outer\inner", 3, new("skip", recent with { Size = 21 }), new("take", recent));
        service.Rescan(session, Find(session, inner, "take"), Control(), new());
        Assert.True(session.Get(Find(session, inner, "skip")).Selected);
        Assert.Equal(2, PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations.Length);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(30)]
    public void Sibling_rescan_drops_children_if_the_folder_was_replaced(long timestamp)
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new("folder", DirectoryStamp), new("peer", FileStamp));
        disk.Put(Original, "folder", 2, new DiskEntry("nested", FileStamp));
        disk.Put(Backup, "", 3);
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new(), Control(), new());
        var folder = session.Handle(Find(session, 0, "folder"));
        var nested = session.Handle(Find(session, folder.Id, "nested"));
        disk.Put(Original, "", 1, new("folder", DirectoryStamp with { LastWriteTicks = timestamp }), new("peer", FileStamp));
        disk.Put(Original, "folder", 4, new DiskEntry("nested", FileStamp));
        service.Rescan(session, Find(session, 0, "peer"), Control(), new());
        Assert.False(session.Contains(folder));
        Assert.False(session.Contains(nested));
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.True(plan.Summary.Partial);
        Assert.Equal(new[] { "folder", "peer" }, plan.Operations.Select(op => op.RelativePath));
    }

    [Fact]
    public void Replaced_empty_sibling_is_no_longer_reported_as_fully_scanned()
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new("folder", DirectoryStamp), new("peer", FileStamp));
        disk.Put(Original, "folder", 2);
        disk.Put(Backup, "", 3);
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new(), Control(), new());
        var prior = session.Handle(Find(session, 0, "folder"));
        Assert.True(session.Summarize().Complete);
        disk.Put(Original, "folder", 4, new DiskEntry("appeared", FileStamp));
        service.Rescan(session, Find(session, 0, "peer"), Control(), new());
        Assert.False(session.Contains(prior));
        Assert.False(session.Summarize().Complete);
        Assert.Equal(ScanState.Unscanned, session.Get(Find(session, 0, "folder")).Scan);
    }

    [Fact]
    public void One_file_rescan_per_parent_preserves_unrelated_discovered_subtrees_and_skips_stale_handles()
    {
        var disk = new TestDisk();
        var files = Enumerable.Range(0, 500).Select(i => new DiskEntry($"item-{i}", FileStamp)).ToArray();
        disk.Put(Original, "", 1, [.. files, new("folder", DirectoryStamp)]);
        disk.Put(Original, "folder", 2, new DiskEntry("nested", FileStamp));
        disk.Put(Backup, "", 3);
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new(), Control(), new());
        var items = session.Children(0).Where(id => !session.Get(id).IsDirectory).Select(session.Handle).ToArray();
        var nested = session.Handle(Find(session, Find(session, 0, "folder"), "nested"));
        session.Select([nested.Id], false);
        disk.Put(Original, "", 1, new DiskEntry("folder", DirectoryStamp));
        disk.Listed.Clear();
        service.Refresh(session, items, RefreshKind.Rescan, Control(), new());
        Assert.Equal(new[] { "", "" }, disk.Listed);
        Assert.True(session.Contains(nested));
        Assert.False(session.Get(nested.Id).Selected);
        Assert.Equal(1, session.Summarize()[ComparisonStatus.New]);
        var revision = session.Revision;
        service.Refresh(session, items, RefreshKind.Rescan, Control(), new());
        Assert.Equal(revision, session.Revision);
        Assert.Equal(2, disk.Listed.Count);
    }

    [Fact]
    public void Extending_a_wide_boundary_updates_the_session_once_even_when_folders_disappear()
    {
        var disk = new TestDisk();
        var folders = Enumerable.Range(0, 1024).Select(i => new DiskEntry($"folder-{i:D4}", DirectoryStamp)).ToArray();
        disk.Put(Original, "", 1, folders);
        disk.Put(Backup, "", 2);
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Depth = 1 }, Control(), new());
        var revision = session.Revision;
        Assert.Equal(1024, session.Summarize()[ComparisonStatus.Unscanned]);
        var kept = folders.Where((_, i) => i % 2 == 0).ToArray();
        disk.Put(Original, "", 1, kept);
        foreach (var folder in kept)
            disk.Put(Original, folder.Name, 3, new DiskEntry("item", FileStamp));
        disk.Listed.Clear();
        service.Extend(session, 0, Control(), new());
        Assert.Equal(revision + 1, session.Revision);
        Assert.Equal(kept.Length, disk.Listed.Count);
        Assert.Equal(kept.Length, session.Children(0).Count());
        Assert.True(session.Summarize().Complete);
        Assert.Equal(kept.Length, session.Summarize()[ComparisonStatus.New]);
        Assert.Equal(new SelectionTotals(kept.Length, kept.Length, kept.Length * FileStamp.Size), session.Selection);
    }

    [Fact]
    public void Cancelled_extension_leaves_consistent_partial_totals_and_revokes_the_old_plan()
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new("a", DirectoryStamp), new("b", DirectoryStamp));
        disk.Put(Backup, "", 2);
        disk.Put(Original, "a", 3, new DiskEntry("first", FileStamp));
        disk.Put(Original, "b", 4, new DiskEntry(".copykeel-tmp-cancel", FileStamp));
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Depth = 1 }, Control(), new());
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        using var cancelled = new CancellationTokenSource();
        disk.OnOwnershipCheck = cancelled.Cancel;
        Assert.ThrowsAny<OperationCanceledException>(() => service.Extend(session, 0, new(cancelled.Token), new()));
        Assert.False(plan.Matches(session));
        Assert.False(session.Summarize().Complete);
        Assert.Equal(1, session.Summarize()[ComparisonStatus.Unscanned]);
        Assert.Equal(new SelectionTotals(1, 2, FileStamp.Size), session.Selection);
    }

    [Fact]
    public void On_demand_scan_probes_both_sides_and_refreshes_appeared_deleted_and_changed_types()
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new DiskEntry("photos", DirectoryStamp));
        disk.Put(Original, "photos", 2, new DiskEntry("same", FileStamp));
        disk.Put(Backup, "", 3);
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Depth = 1 }, Control(), new());
        var photos = Find(session, 0, "photos");

        disk.Put(Backup, "", 3, new DiskEntry("photos", DirectoryStamp));
        disk.Put(Backup, "photos", 4, new DiskEntry("same", FileStamp));
        service.Scan(session, photos, 1, Control(), new());
        Assert.Equal(ComparisonStatus.ProbablyIdentical, session.Get(Find(session, photos, "same")).Result.Status);
        Assert.Equal(new DirectoryIdentity(4, 4), session.GetDirectoryIdentity(photos, backup: true));

        disk.Put(Backup, "", 3, new DiskEntry("photos", FileStamp));
        service.Scan(session, photos, 1, Control(), new());
        Assert.Equal(ProposedAction.Block, session.Get(photos).Result.Action);
        Assert.Empty(session.Children(photos));

        disk.Put(Original, "", 1);
        disk.Put(Backup, "", 3);
        var old = session.Handle(photos);
        service.Rescan(session, photos, Control(), new());
        Assert.False(session.Contains(old));
        Assert.Empty(session.Children(0));
    }

    [Fact]
    public void Depth_limited_refresh_drops_cached_descendants_and_preserves_unrelated_results()
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new("photos", DirectoryStamp), new("video", DirectoryStamp));
        disk.Put(Backup, "", 2);
        disk.Put(Original, "photos", 3, new DiskEntry("deep", DirectoryStamp));
        disk.Put(Original, @"photos\deep", 4, new DiskEntry("old", FileStamp));
        disk.Put(Original, "video", 5, new DiskEntry("other", FileStamp));
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Depth = null }, Control(), new());
        var photos = Find(session, 0, "photos");
        var deep = Find(session, photos, "deep");
        var old = session.Handle(Find(session, deep, "old"));
        var other = session.Handle(Find(session, Find(session, 0, "video"), "other"));
        disk.Put(Original, @"photos\deep", 9, new DiskEntry("new", FileStamp));
        disk.Listed.Clear();

        service.Scan(session, photos, 1, Control(), new());
        Assert.Equal(ScanState.Unscanned, session.Get(deep).Scan);
        Assert.False(session.Contains(old));
        Assert.True(session.Contains(other));
        Assert.DoesNotContain(disk.Listed, path => path.Contains('\\'));

        service.Scan(session, photos, int.MaxValue, Control(), new());
        var inserted = Find(session, deep, "new");
        Assert.Equal(old.Id, inserted);
        Assert.False(session.Contains(old));
        Assert.True(session.Contains(other));
    }

    [Fact]
    public void Recursive_refresh_detects_an_identity_change_with_identical_directory_metadata()
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new DiskEntry("photos", DirectoryStamp));
        disk.Put(Backup, "", 2);
        disk.Put(Original, "photos", 3, new DiskEntry("same", FileStamp));
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Depth = null }, Control(), new());
        var photos = Find(session, 0, "photos");
        var folderHandle = session.Handle(photos);
        var child = Find(session, photos, "same");
        var childHandle = session.Handle(child);
        session.Select([child], false);
        disk.Put(Original, "photos", 4, new DiskEntry("same", FileStamp));

        service.Scan(session, 0, int.MaxValue, Control(), new());
        Assert.False(session.Contains(folderHandle));
        Assert.False(session.Contains(childHandle));
        Assert.Equal(new DirectoryIdentity(4, 4), session.GetDirectoryIdentity(photos, backup: false));
        Assert.True(session.Get(Find(session, photos, "same")).Selected);
    }

    [Fact]
    public void Rooted_context_rule_does_not_exclude_a_basename_elsewhere_and_integrity_respects_it()
    {
        var disk = new TestDisk();
        foreach (var root in new[] { Original, Backup })
        {
            disk.Put(root, "", 1, new("name", FileStamp), new("sub", DirectoryStamp));
            disk.Put(root, "sub", 2, new DiskEntry("name", FileStamp));
        }
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Depth = null }, Control(), new());
        session.Exclude(Find(session, 0, "name"));
        service.Rescan(session, 0, Control(), new());
        var excluded = Find(session, 0, "name");
        var kept = Find(session, Find(session, 0, "sub"), "name");
        service.Verify(session, [excluded, kept], Control(), new());

        Assert.Equal("/name", Assert.Single(session.Options.Exclusions));
        Assert.Equal(ScanState.Excluded, session.Get(excluded).Scan);
        Assert.False(session.Get(excluded).Eligible);
        Assert.Equal(ComparisonStatus.ContentIdentical, session.Get(kept).Result.Status);
        Assert.Equal(new[] { @"sub\name", @"sub\name" }, disk.Hashed);
        Assert.Empty(new FileAdvisories(disk).Analyze(session, duplicates: true, confirmRenames: false, Control(), new()).Groups);
    }

    [Fact]
    public void Reserved_names_need_ownership_evidence_and_unidentified_entries_remain_visible()
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new(".CopyKeel", DirectoryStamp), new(".copykeel-tmp-untouched", FileStamp));
        disk.Put(Backup, "", 2, new DiskEntry(".copykeel-rollback-managed", FileStamp));
        disk.Managed.Add(".copykeel-rollback-managed");
        var session = new ComparisonService(disk).Compare(Original, Backup, new() { Exclusions = ["**"] }, Control(), new());
        Assert.Equal(ProposedAction.Block, session.Get(Find(session, 0, ".CopyKeel")).Result.Action);
        Assert.Equal(ComparisonStatus.Conflict, session.Get(Find(session, 0, ".copykeel-tmp-untouched")).Result.Status);
        Assert.Equal(ComparisonStatus.Excluded, session.Get(Find(session, 0, ".copykeel-rollback-managed")).Result.Status);
    }

    [Fact]
    public void Cancellation_during_merge_tears_down_only_the_partial_listing()
    {
        var disk = new TestDisk();
        disk.Put(Original, "", 1, new("changed", DirectoryStamp), new("untouched", DirectoryStamp));
        disk.Put(Backup, "", 2);
        disk.Put(Original, "untouched", 3, new DiskEntry("other", FileStamp));
        var items = Enumerable.Range(0, 1600).Select(i => new DiskEntry($"file-{i:D4}", FileStamp))
            .Append(new DiskEntry(".copykeel-tmp-cancel", FileStamp)).ToArray();
        disk.Put(Original, "changed", 4, items);
        var service = new ComparisonService(disk);
        var session = service.Compare(Original, Backup, new() { Depth = null }, Control(), new());
        var scope = Find(session, 0, "changed");
        var unaffected = session.Handle(Find(session, Find(session, 0, "untouched"), "other"));
        using var cancellation = new CancellationTokenSource();
        disk.OnOwnershipCheck = cancellation.Cancel;

        Assert.ThrowsAny<OperationCanceledException>(() => service.Scan(session, scope, 1, new(cancellation.Token), new()));
        Assert.Empty(session.Children(scope));
        Assert.Equal(ScanState.Unscanned, session.Get(scope).Scan);
        Assert.True(session.Contains(unaffected));
        Assert.All(session.Traverse(), id => Assert.True(session.Contains(id)));
    }

    [Fact]
    public void Sorting_checks_cancellation_and_surfaces_the_expected_exception()
    {
        using var cancellation = new CancellationTokenSource();
        var items = Enumerable.Range(0, 25_000).Reverse().ToList();
        var comparisons = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => SortWork.Sort(items, (left, right) =>
        {
            if (++comparisons == 5_000)
                cancellation.Cancel();
            return left.CompareTo(right);
        }, cancellation.Token.ThrowIfCancellationRequested));
        Assert.InRange(comparisons, 5_000, 12_000);
    }

    [Fact]
    public void Windows_enumeration_publishes_incremental_batches_and_checks_cancel_before_return()
    {
        var fixture = Path.Combine(Path.GetTempPath(), $"CopyKeel-scan-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(fixture);
            for (var index = 0; index < 550; index++)
                File.WriteAllText(Path.Combine(fixture, $"item-{index:D4}"), "");
            var windows = new WindowsFileSystem();
            using var cancel = new CancellationTokenSource();
            var callbacks = new List<int>();
            Assert.ThrowsAny<OperationCanceledException>(() => windows.List(windows.Identify(fixture), "", new OperationControl(cancel.Token),
                count =>
                {
                    callbacks.Add(count);
                    cancel.Cancel();
                }));
            Assert.Equal(new[] { 512 }, callbacks);
        }
        finally
        {
            if (Directory.Exists(fixture))
                Directory.Delete(fixture, recursive: true);
        }
    }

    private static int Find(ComparisonSession session, int directory, string name) =>
        Assert.Single(session.Children(directory), id => session.Get(id).Name == name);

    private static OperationControl Control() => new(CancellationToken.None);

    private sealed class TestDisk : IScanFileSystem
    {
        private readonly Dictionary<(Endpoint, string), (DirectoryIdentity Identity, DiskEntry[] Entries)> directories = [];
        public List<string> Listed { get; } = [];
        public List<string> Hashed { get; } = [];
        public List<string> Rechecked { get; } = [];
        public bool ChangeAfterHash { get; set; }
        public HashSet<string> Managed { get; } = [];
        public Action? OnOwnershipCheck { get; set; }

        public void Put(Endpoint root, string relative, int identity, params DiskEntry[] entries) =>
            directories[(root, relative)] = (new((ulong)identity, identity), entries);

        public DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken)
        {
            Listed.Add(relative);
            var (identity, entries) = directories[(root, relative)];
            return new([.. entries], false, identity);
        }

        public PathObservation? Probe(Endpoint root, string relative, OperationControl control)
        {
            if (!directories.TryGetValue((root, RelativePath.Parent(relative)), out var parent))
                return null;
            foreach (var entry in parent.Entries)
                if (entry.Name == RelativePath.Name(relative))
                    return new(entry.Stamp, entry.Stamp.IsDirectory ? directories[(root, relative)].Identity : null);
            return null;
        }

        public bool IsManagedArtifact(Endpoint root, string relative, FileStamp stamp)
        {
            OnOwnershipCheck?.Invoke();
            return Managed.Contains(relative);
        }

        public FileStamp ReadStamp(Endpoint root, string relative) => Probe(root, relative, Control())!.Value.Stamp;

        public FileStamp ReadStamp(Endpoint root, string relative, DirectoryIdentity? parent)
        {
            Assert.Equal(directories[(root, RelativePath.Parent(relative))].Identity, parent);
            Rechecked.Add(relative);
            var stamp = ReadStamp(root, relative);
            return ChangeAfterHash ? stamp with { Size = stamp.Size + 1 } : stamp;
        }

        public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null)
        {
            Hashed.Add(relative);
            return [1, 2, 3];
        }
    }
}
