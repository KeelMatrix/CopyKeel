using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class SessionRefreshTests
{
    private static readonly Endpoint Original = new("Original", "Original", new("source", 1, "NTFS"), "", 1);
    private static readonly Endpoint Backup = new("Backup", "Backup", new("backup", 2, "NTFS"), "", 1);
    private static readonly FileStamp DirectoryStamp = new(0, 10, FileAttributes.Directory);
    private static readonly FileStamp FileStamp = new(10, 10, FileAttributes.Normal);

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

        public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null)
        {
            Hashed.Add(relative);
            return [1, 2, 3];
        }
    }
}
