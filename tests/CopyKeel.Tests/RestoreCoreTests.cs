using System.Security.Cryptography;
using System.Text;
using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed class RestoreCoreTests
{
    private static readonly Endpoint Backup = new(@"E:\Photos", "", new("external", 1, "NTFS"), "Photos", 101);
    private static readonly Endpoint Destination = new(@"D:\Photos", "", new("local", 2, "NTFS"), "Photos", 202);
    private static readonly FileStamp Photo = new(100, DateTime.UnixEpoch.Ticks, FileAttributes.Archive);
    private static readonly FileStamp Folder = new(0, Photo.LastWriteTicks, FileAttributes.Directory);
    private readonly OperationControl control = new(CancellationToken.None);
    private readonly Disk disk = new();

    private ComparisonSession Scan(RestoreMode mode = RestoreMode.MissingOnly, int? depth = null, Endpoint? destination = null) =>
        new ComparisonService(disk).CompareRestore(Backup, destination ?? Destination, mode, depth, control, new());

    private static ComparisonEntry Row(ComparisonSession session, string path) =>
        session.Get(session.Traverse().Single(id => session.GetPath(id) == path));

    private static SyncPlan Plan(ComparisonSession session) => PlanBuilder.Build(session, Guid.NewGuid(),
        new() { PreserveVersions = true, Verification = VerificationMode.Basic }, 4096);

    private static int[] Filter(ComparisonSession session, RestoreFilter filter, string search = "") =>
        new ResultQuery(search, null, false, ResultField.Name, false) { RestoreFilter = filter }.Build(session, new HashSet<int>());

    [Fact]
    public void Find_37_scattered_files_without_opening_existing_photos_or_hashing_anything()
    {
        var albums = Enumerable.Range(0, 200).Select(i => new DiskEntry($"album-{i:D3}", Folder)).ToArray();
        disk.Put(Backup, "", albums);
        disk.Put(Destination, "", albums);
        var expected = new List<string>();
        for (int i = 0; i < albums.Length; i++)
        {
            var parent = albums[i].Name;
            var source = Enumerable.Range(0, 20).Select(j => new DiskEntry($"{j:D2}.jpg",
                Photo with { Attributes = j == 0 ? FileAttributes.Hidden : FileAttributes.Archive })).ToArray();
            disk.Put(Backup, parent, source);
            var missing = i % 5 == 0 && i < 185 ? i % source.Length : -1;
            if (missing >= 0)
                expected.Add(RelativePath.Join(parent, source[missing].Name));
            disk.Put(Destination, parent, source.Where((_, j) => j != missing)
                .Select((file, j) => file with { Stamp = Photo with
                {
                    Size = j % 3 == 0 ? Photo.Size : Photo.Size + 1,
                    LastWriteTicks = Photo.LastWriteTicks + (j % 3 - 1) * TimeSpan.TicksPerDay
                } }).ToArray());
        }

        var session = Scan();
        var summary = session.Summarize();
        Assert.Equal(37, expected.Count);
        Assert.True(summary.Complete);
        Assert.Equal(37, summary.MissingFiles);
        Assert.Equal(0, summary.Unchanged);
        Assert.Equal(3_963, summary[ComparisonStatus.AlreadyExists]);
        Assert.Equal(3_963, summary.ExistingFiles);
        Assert.Equal(new SelectionTotals(37, 0, 3_700), session.Selection);
        Assert.Empty(disk.Probed);
        Assert.Equal(402, disk.Listed.Count);
        var missingRows = Filter(session, RestoreFilter.Missing);
        Assert.Equal(expected, missingRows.Select(session.GetPath).Order(StringComparer.Ordinal));
        Assert.Single(Filter(session, RestoreFilter.Missing, "album-005"));
        var existing = Row(session, @"album-001\00.jpg");
        Assert.False(existing.CanVerifyFile || existing.Eligible);
        Assert.Throws<InvalidOperationException>(() => session.ApproveReview(existing.Id));
        session.SelectAll(session.Traverse(), true);
        new ComparisonService(disk).Verify(session, [existing.Id], control, new());
        var plan = Plan(session);
        Assert.Equal(expected, plan.Operations.Select(x => x.RelativePath));
        Assert.All(plan.Operations, operation =>
        {
            Assert.Equal(OperationType.CopyFile, operation.Type);
            Assert.Null(operation.ExpectedBackup);
            Assert.NotNull(operation.RestoreSource);
            Assert.Null(operation.RestoreTarget);
        });
        Assert.Equal(expected, disk.Probed.Select(key => key.Path));
        Assert.All(disk.Probed, key => Assert.Equal(Backup.RootId, key.Root));
        Assert.Equal(0, disk.HashCount);
        Assert.Equal(0, disk.StampReads);
        Assert.Equal(RestoreMode.MissingOnly, plan.Restore);
        Assert.False(plan.Options.PreserveVersions);
        Assert.Equal(VerificationMode.Sha256, plan.Options.Verification);
        Assert.Equal(Guid.Empty, plan.ProfileId);
        Assert.Throws<InvalidOperationException>(() => plan.Approve(session));
        Assert.Throws<InvalidOperationException>(() => plan.ApproveArchiveTransfer());
        Assert.Throws<InvalidOperationException>(() => plan.WithLinkConflictRemoval(true));
        var approval = plan.ApproveRestore(session);
        Assert.Same(plan, approval.Consume());
        Assert.Throws<InvalidOperationException>(() => approval.Consume());
        session.Select([missingRows[0]], false);
        Assert.Throws<StaleDataException>(() => plan.ApproveRestore(session));
        Assert.Equal(36, session.Selection.Files);
    }

    [Theory]
    [InlineData(RestoreMode.MissingOnly)]
    [InlineData(RestoreMode.ReviewAll)]
    public void Destination_only_trees_links_type_conflicts_and_owned_storage_are_never_entered(RestoreMode mode)
    {
        var link = Folder with { Attributes = FileAttributes.Directory | FileAttributes.ReparsePoint,
            Link = new(SymbolicLinkStamp.WindowsTag, "test") };
        var staging = $".copykeel-tmp-{Guid.NewGuid():N}";
        var rollback = $".copykeel-rollback-{Guid.NewGuid():N}";
        disk.Owned.UnionWith([".CopyKeel", staging]);
        disk.Put(Backup, "", new(".CopyKeel", Folder), new(staging, Photo), new(rollback, Photo),
            new(".copykeel-tmp-notes", Photo), new(".copykeel-rollback-report", Photo), new("link", link),
            new("alias", Folder), new("file", Folder), new("folder", Photo), new("unreadable", Folder));
        disk.Put(Destination, "", new("extra", Folder), new("alias", link), new("file", Photo), new("folder", Folder));
        disk.Denied = "unreadable";
        var session = Scan(mode);
        Assert.Equal(["", "", "unreadable"], disk.Listed.Select(x => x.Path));
        Assert.Equal(ScanState.Complete, Row(session, "extra").Scan);
        Assert.Equal(Row(session, "extra").Id, Assert.Single(Filter(session, RestoreFilter.DestinationOnly)));
        Assert.Empty(Filter(session, RestoreFilter.Unchecked));
        var summary = session.Summarize();
        Assert.Equal(2, summary[ComparisonStatus.Excluded]);
        Assert.Equal(6, summary.Blocked);
        Assert.False(summary.Complete);
        Assert.Equal(6, Filter(session, RestoreFilter.Blocked).Length);
        foreach (var id in Filter(session, RestoreFilter.Blocked))
            Assert.Throws<InvalidOperationException>(() => session.ApproveReview(id));
        session.Select([0], true, subtree: true);
        Assert.Equal([".copykeel-rollback-report", ".copykeel-tmp-notes"], Plan(session).Operations.Select(x => x.RelativePath));
        Assert.Equal(0, disk.HashCount);
    }

    [Theory]
    [InlineData(RestoreMode.MissingOnly)]
    [InlineData(RestoreMode.ReviewAll)]
    public void Unknown_folders_cannot_be_restored_empty_but_known_children_can_use_implicit_parents(RestoreMode mode)
    {
        disk.Put(Backup, "", new DiskEntry("Album", Folder));
        disk.Put(Backup, "Album", new("Nested", Folder), new("One", Photo));
        disk.Put(Backup, @"Album\Nested", new("Empty", Folder), new("Two", Photo));
        var session = Scan(mode, depth: 1);
        var album = Row(session, "Album");
        Assert.False(album.Selected || album.Eligible);
        Assert.Equal(1, session.Summarize().Unchecked);
        Assert.Equal(album.Id, Assert.Single(Filter(session, RestoreFilter.Unchecked)));
        session.Select([album.Id], true, subtree: true);
        Assert.Empty(Plan(session).Operations);

        var service = new ComparisonService(disk);
        service.Refresh(session, [session.Handle(album.Id)], RefreshKind.Immediate, control, new());
        Assert.Equal(ScanState.Partial, session.Get(album.Id).Scan);
        Assert.Equal(new SelectionTotals(1, 1, 100), session.Selection);
        var partial = Plan(session);
        Assert.True(partial.Summary.Partial);
        Assert.Equal(["Album", @"Album\One"], partial.Operations.Select(x => x.RelativePath));
        Assert.True(partial.Operations[0].Implicit);
        Assert.Equal(0, partial.Operations[1].ParentOperation);
        Assert.DoesNotContain(partial.Summary.Warnings, text => text.Contains("created empty", StringComparison.Ordinal));
        var first = Row(session, @"Album\One").Id;
        session.Select([first], false);
        Assert.Equal(default, session.Selection);
        Assert.Empty(Plan(session).Operations);

        var nested = Row(session, @"Album\Nested");
        service.Refresh(session, [session.Handle(nested.Id)], RefreshKind.Recursive, control, new());
        Assert.True(session.Summarize().Complete);
        Assert.Equal(3, session.Summarize().MissingDirectories);
        Assert.Equal(new SelectionTotals(1, 3, 100), session.Selection);
        Assert.False(session.Get(first).Selected);
        Assert.Equal(["Album", @"Album\Nested", @"Album\Nested\Empty", @"Album\Nested\Two"],
            Plan(session).Operations.Select(x => x.RelativePath));
        session.SelectAll(session.Traverse(), false);
        session.Select([nested.Id], true, subtree: true);
        var subtree = Plan(session);
        Assert.True(subtree.Operations[0].Implicit);
        Assert.Equal(1, subtree.Summary.Files);
        Assert.Equal(3, subtree.Summary.Directories);
        Assert.Equal(3, session.Selection.Directories);
    }

    [Fact]
    public void Review_hashes_every_regular_pair_and_only_explicit_decisions_can_replace_either_age()
    {
        var names = new[] { "newer", "older", "same-time", "larger", "same-content" };
        disk.Put(Backup, "", names.Select(name => new DiskEntry(name, Photo)).Append(new("missing", Photo)).ToArray());
        disk.Put(Destination, "", new("newer", Photo with { LastWriteTicks = Photo.LastWriteTicks + 2 }),
            new("older", Photo with { LastWriteTicks = Photo.LastWriteTicks - 2 }),
            new("same-time", Photo), new("larger", Photo with { Size = 123 }), new("same-content", Photo));
        foreach (var name in names[..3])
            disk.Bytes[(Destination.RootId, name)] = "edit";
        var session = Scan(RestoreMode.ReviewAll);
        Assert.Equal(10, disk.HashCount);
        Assert.Equal(ComparisonStatus.ContentIdentical, Row(session, "same-content").Result.Status);
        Assert.Equal(ComparisonStatus.Conflict, Row(session, "newer").Result.Status);
        Assert.Equal(ComparisonStatus.Different, Row(session, "older").Result.Status);
        Assert.Equal(5, Filter(session, RestoreFilter.Existing).Length);
        var differences = Filter(session, RestoreFilter.Different);
        Assert.Equal(4, differences.Length);
        session.SelectAll(session.Traverse(), true);
        session.Select([0], true, subtree: true);
        Assert.Equal("missing", Assert.Single(Plan(session).Operations).RelativePath);
        Assert.Equal(0, session.Summarize().ApprovedReviews);
        foreach (var id in differences)
        {
            Assert.False(session.Get(id).Selected);
            Assert.Equal(VerificationState.Sha256Different, session.Get(id).Result.Verification);
            session.ApproveReview(id);
        }
        Assert.Equal(4, session.Summarize().ApprovedReviews);
        Assert.Equal(4, session.Summarize().SelectedReviews);
        var plan = Plan(session);
        Assert.Equal(4, plan.Summary.Replacements);
        Assert.Equal(4, plan.Summary.Reviewed);
        Assert.All(plan.Operations.Where(item => item.ExpectedBackup is not null), item =>
        {
            Assert.True(item.ConflictApproved);
            Assert.NotNull(item.RestoreTarget);
            Assert.NotNull(item.RestoreSource);
            Assert.NotNull(item.Evidence);
        });
        var retry = PlanBuilder.Retry(plan, new HashSet<int> { 0 }, 4096);
        Assert.Equal(RestoreMode.ReviewAll, retry.Restore);
        Assert.Equal(plan.Operations[0], Assert.Single(retry.Operations));
        Assert.Throws<InvalidOperationException>(() => retry.Approve(session));
        Assert.Same(retry, retry.ApproveRestore(session).Consume());
        session.SelectAll(session.Traverse(), false);
        session.Select([0], true, subtree: true);
        Assert.Equal(0, session.Summarize().ApprovedReviews);
        Assert.Equal(0, session.Summarize().SelectedReviews);
        Assert.Equal("missing", Assert.Single(Plan(session).Operations).RelativePath);
        Assert.Throws<StaleDataException>(() => retry.ApproveRestore(session));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Same_stamp_identity_digest_and_change_stamp_changes_revoke_replacement_approval(bool source)
    {
        disk.Put(Backup, "", new("a", Photo), new("b", Photo));
        disk.Put(Destination, "", new DiskEntry("a", Photo));
        disk.Bytes[(Destination.RootId, "a")] = "different";
        var session = Scan(RestoreMode.ReviewAll);
        var a = Row(session, "a").Id;
        var service = new ComparisonService(disk);
        var key = ((source ? Backup : Destination).RootId, "a");

        foreach (var change in new Action[]
        {
            () => disk.Bytes[key] = "edited again",
            () => disk.Ids[key] = 55,
            () => disk.Changes[key] = 77
        })
        {
            session.ApproveReview(a);
            var before = Plan(session);
            change();
            service.Rescan(session, a, control, new());
            Assert.False(session.Get(a).Approved || session.Get(a).Selected);
            Assert.Equal("b", Assert.Single(Plan(session).Operations).RelativePath);
            Assert.Throws<StaleDataException>(() => before.ApproveRestore(session));
        }
        session.ApproveReview(a);
        using var cancel = new CancellationTokenSource();
        disk.OnHash = cancel.Cancel;
        Assert.ThrowsAny<OperationCanceledException>(() => service.Verify(session, [a], new(cancel.Token), new()));
        Assert.False(session.Get(a).Approved || session.Get(a).Eligible);
        Assert.False(session.Summarize().Complete);
        Assert.Equal("b", Assert.Single(Plan(session).Operations).RelativePath);
    }

    [Theory]
    [InlineData("FAT32")]
    [InlineData("exFAT")]
    public void Restricted_volumes_can_restore_new_regular_files_only(string fileSystem)
    {
        var target = Destination with { Volume = Destination.Volume with { FileSystem = fileSystem } };
        disk.Put(Backup, "", new("new", Photo), new("same", Photo), new("changed", Photo),
            new("encrypted", Photo with { Attributes = FileAttributes.Encrypted }));
        disk.Put(target, "", new("same", Photo), new("changed", Photo));
        disk.Bytes[(target.RootId, "changed")] = "edited";
        var session = Scan(RestoreMode.ReviewAll, destination: target);
        Assert.Equal(ComparisonStatus.ContentIdentical, Row(session, "same").Result.Status);
        Assert.Equal(2, session.Summarize().Blocked);
        Assert.Throws<InvalidOperationException>(() => session.ApproveReview(Row(session, "changed").Id));
        Assert.Equal("new", Assert.Single(Plan(session).Operations).RelativePath);
    }

    [Theory]
    [InlineData(RestoreMode.MissingOnly)]
    [InlineData(RestoreMode.ReviewAll)]
    public void Rechecking_a_folder_that_became_a_pair_of_files_uses_the_current_restore_mode(RestoreMode mode)
    {
        disk.Put(Backup, "", new DiskEntry("item", Folder));
        disk.Put(Destination, "", new DiskEntry("item", Folder));
        disk.Put(Backup, "item", new DiskEntry("old child", Photo));
        var session = Scan(mode);
        var item = Row(session, "item").Id;
        disk.Put(Backup, "", new DiskEntry("item", Photo));
        disk.Put(Destination, "", new DiskEntry("item", Photo));
        disk.Bytes[(Destination.RootId, "item")] = "other";
        new ComparisonService(disk).Rescan(session, item, control, new());
        Assert.Empty(session.Children(item));
        Assert.Empty(Plan(session).Operations);
        if (mode == RestoreMode.ReviewAll)
        {
            Assert.Equal(VerificationState.Sha256Different, session.Get(item).Result.Verification);
            session.ApproveReview(item);
            Assert.True(Assert.Single(Plan(session).Operations).ConflictApproved);
        }
        else
        {
            Assert.Equal(0, disk.HashCount);
            Assert.Throws<InvalidOperationException>(() => session.ApproveReview(item));
        }
    }

    [Fact]
    public void Missing_only_rescans_and_verifications_cannot_enable_replacements()
    {
        disk.Put(Backup, "", new DiskEntry("photo", Photo));
        var session = Scan();
        var before = Plan(session);
        disk.Put(Destination, "", new DiskEntry("photo", Photo with { Size = 1 }));
        var service = new ComparisonService(disk);
        service.Rescan(session, Row(session, "photo").Id, control, new());
        service.Verify(session, [0], control, new());
        Assert.Throws<StaleDataException>(() => before.ApproveRestore(session));
        Assert.Throws<InvalidOperationException>(() => session.ApproveReview(Row(session, "photo").Id));
        Assert.Equal(0, disk.HashCount);
        session.SelectAll(session.Traverse(), true);
        Assert.Empty(Plan(session).Operations);
        Assert.Equal(1, session.Summarize().ExistingFiles);
    }

    [Fact]
    public void Reject_overlap_before_enumerating_and_refuse_wrong_approval_or_unavailable_inputs()
    {
        foreach (var target in new[]
        {
            Backup, Backup with { RelativeRoot = "alias" },
            Backup with { RelativeRoot = @"photos\child", RootId = 42 },
            Backup with { RelativeRoot = "", RootId = 42 }
        })
            Assert.Throws<SafetyException>(() => Scan(destination: target));
        Assert.Empty(disk.Listed);
        disk.Put(Backup, "", new DiskEntry("one", Photo));
        var ordinary = new ComparisonService(disk).Compare(Backup, Destination, new(), control, new());
        Assert.Throws<InvalidOperationException>(() => Plan(ordinary).ApproveRestore(ordinary));
        Assert.NotNull(Plan(ordinary).Approve(ordinary));

        var session = Scan();
        var insufficient = PlanBuilder.Build(session, Guid.Empty, new(), 4096, availableBytes: 1);
        Assert.Throws<SafetyException>(() => insufficient.ApproveRestore(session));
        disk.Put(Backup, "", new DiskEntry("one", Photo with { Size = Photo.Size + 1 }));
        Assert.Throws<StaleDataException>(() => Plan(session));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => PlanBuilder.Build(session, Guid.Empty, new(), 4096, cancellation.Token));
    }

    [Theory]
    [InlineData("NTFS", false, false)]
    [InlineData("NTFS", true, true)]
    [InlineData("FAT32", false, true)]
    [InlineData("exFAT", false, true)]
    public void Bind_only_selected_missing_files_when_change_time_cannot_distinguish_edits(
        string fileSystem, bool recent, bool expectDigest)
    {
        var source = Backup with { Volume = Backup.Volume with { FileSystem = fileSystem } };
        disk.Put(source, "", new("existing", Photo), new("chosen", Photo), new("unchecked", Photo));
        disk.Put(Destination, "", new DiskEntry("existing", Photo));
        disk.Changes[(source.RootId, "chosen")] = recent ? DateTime.UtcNow.AddSeconds(1).ToFileTimeUtc() : 123;
        var session = new ComparisonService(disk).CompareRestore(source, Destination,
            RestoreMode.MissingOnly, null, control, new());
        session.Select([Row(session, "unchecked").Id], false);
        Assert.Equal(0, disk.HashCount);
        var plan = Plan(session);
        var chosen = Assert.Single(plan.Operations);
        Assert.Equal("chosen", chosen.RelativePath);
        Assert.Equal(expectDigest, chosen.RestoreDigest.HasValue);
        Assert.Equal(expectDigest ? 1 : 0, disk.HashCount);
        Assert.All(disk.Probed, key => Assert.Equal((source.RootId, "chosen"), key));
        var retry = PlanBuilder.Retry(plan, new HashSet<int> { 0 }, 4096);
        Assert.Equal(chosen, Assert.Single(retry.Operations));
        if (expectDigest)
        {
            disk.OnHash = () => disk.Changes[(source.RootId, "chosen")]++;
            Assert.Throws<StaleDataException>(() => Plan(session));
        }
    }

    private sealed class Disk : IScanFileSystem
    {
        private readonly Dictionary<(ulong Root, string Path), DiskEntry[]> folders = [];
        public readonly HashSet<string> Owned = [];
        public readonly Dictionary<(ulong Root, string Path), string> Bytes = [];
        public readonly Dictionary<(ulong Root, string Path), ulong> Ids = [];
        public readonly Dictionary<(ulong Root, string Path), long> Changes = [];
        public readonly List<(ulong Root, string Path)> Listed = [];
        public readonly List<(ulong Root, string Path)> Probed = [];
        public string? Denied { get; set; }
        public Action? OnHash { get; set; }
        public int HashCount { get; private set; }
        public int StampReads { get; private set; }
        public void Put(Endpoint root, string path, params DiskEntry[] entries) => folders[(root.RootId, path)] = entries;

        public DirectoryListing List(Endpoint root, string path, CancellationToken cancellationToken)
        {
            Listed.Add((root.RootId, path));
            if (path == Denied)
                throw new UnauthorizedAccessException("Fixture denied access.");
            return new([.. folders.GetValueOrDefault((root.RootId, path), [])], false, Identity(root, path));
        }

        public bool IsManagedArtifact(Endpoint root, string relative, FileStamp stamp) => Owned.Contains(relative);

        public PathObservation? Probe(Endpoint root, string relative, OperationControl control)
        {
            control.Checkpoint();
            var key = (root.RootId, relative);
            Probed.Add(key);
            return Find(root, relative) is { } stamp ?
                new(stamp, Identity(root, relative)) { Changed = Changes.GetValueOrDefault(key, 1) } : null;
        }

        private DirectoryIdentity Identity(Endpoint root, string path) => new(Ids.GetValueOrDefault((root.RootId, path), root.RootId), 1);

        private FileStamp? Find(Endpoint root, string path) =>
            folders.GetValueOrDefault((root.RootId, RelativePath.Parent(path)), [])
                .Where(entry => entry.Name == RelativePath.Name(path)).Select(entry => (FileStamp?)entry.Stamp).SingleOrDefault();

        public FileStamp ReadStamp(Endpoint root, string relative)
        {
            StampReads++;
            return Find(root, relative)!.Value;
        }

        public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null)
        {
            HashCount++;
            OnHash?.Invoke();
            control.Checkpoint();
            return SHA256.HashData(Encoding.UTF8.GetBytes(Bytes.GetValueOrDefault((root.RootId, relative), $"{expected.Size}")));
        }
    }
}
