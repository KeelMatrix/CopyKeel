using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class RestoreIoTests
{
    private readonly OperationControl control = new(CancellationToken.None);

    private string From(string name) => Path.Combine(source.DisplayPath, name);
    private string To(string name) => Path.Combine(target.DisplayPath, name);
    private CopyEngine Engine(Action<CopyCheckpoint, string>? callback = null) =>
        new(disk, state.Recovery, restoration: locations) { Checkpoint = callback };

    private ComparisonSession Compare(RestoreMode mode = RestoreMode.MissingOnly)
    {
        locations.Validate(source, target);
        return new ComparisonService(disk).CompareRestore(source, target, mode, null, control, new());
    }

    private SyncPlan Build(ComparisonSession session, long? available = null) =>
        PlanBuilder.Build(session, Guid.NewGuid(), new() { Retries = 0, PreserveVersions = true },
            disk.Details(target).AllocationUnit, availableBytes: available);

    private RunReport Run(ComparisonSession session, SyncPlan plan, CopyEngine? engine = null) =>
        (engine ?? Engine()).Execute(plan.ApproveRestore(session), control, new(plan));

    private static void Succeeded(RunReport report) =>
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));

    [Fact]
    public void Restore_only_37_scattered_photos_preserving_all_existing_edits_and_every_backup_file()
    {
        var time = DateTime.UtcNow.AddDays(-10);
        var missing = new HashSet<string>();
        var backups = new Dictionary<string, PathObservation?>();
        var existing = new Dictionary<string, PathObservation?>();
        for (var i = 0; i < 185; i++)
        {
            var folder = $@"Year-{i % 17}\Album-{i}";
            Directory.CreateDirectory(From(folder));
            Directory.CreateDirectory(To(folder));
            var path = Path.Combine(folder, "Photo.jpg");
            File.WriteAllText(From(path), $"original-{i}");
            File.SetLastWriteTimeUtc(From(path), time);
            backups.Add(path, disk.Probe(source, path, control));
            if (i % 5 == 0)
                missing.Add(path);
            else
            {
                // Include newer, older and same-size edits with the same timestamp.
                File.WriteAllText(To(path), $"retouch!-{i}");
                File.SetLastWriteTimeUtc(To(path), time.AddDays(i % 3 - 1));
                existing.Add(path, disk.Probe(target, path, control));
            }
        }
        File.WriteAllText(To("local-only"), "untouched");
        var sourceRoot = WindowsNativeStamp(source);
        var session = Compare();
        session.SelectAll(session.Traverse(), true);
        var plan = Build(session);
        Assert.Equal(37, plan.Operations.Length);
        Assert.True(missing.SetEquals(plan.Operations.Select(op => op.RelativePath)));
        Assert.All(plan.Operations, operation => Assert.Equal(OperationType.CopyFile, operation.Type));
        Assert.Equal(VerificationMode.Sha256, plan.Options.Verification);
        Assert.False(plan.Options.PreserveVersions);
        Succeeded(Engine().DryRun(plan, control, new(plan)));
        Assert.All(missing, path => Assert.False(File.Exists(To(path))));
        Succeeded(Run(session, plan));
        Assert.Equal(sourceRoot, WindowsNativeStamp(source));
        foreach (var (path, before) in backups)
        {
            Assert.Equal(before, disk.Probe(source, path, control));
            if (existing.TryGetValue(path, out var edit))
            {
                Assert.Equal(edit, disk.Probe(target, path, control));
                Assert.Equal(File.ReadAllText(From(path)).Replace("original", "retouch!"), File.ReadAllText(To(path)));
            }
            else
                Assert.Equal(File.ReadAllText(From(path)), File.ReadAllText(To(path)));
        }
        Assert.Equal("untouched", File.ReadAllText(To("local-only")));
        Assert.Empty(state.Recovery.Review());
    }

    private static RecoveryFile WindowsNativeStamp(Endpoint folder)
    {
        using var lease = WindowsFileSystem.Pin(folder);
        return RecoveryFile.Capture(WindowsNative.Inspect(lease.Handle));
    }

    [Theory]
    [InlineData(RestoreMode.MissingOnly)]
    [InlineData(RestoreMode.ReviewAll)]
    public void Restore_nested_files_and_empty_directories_to_a_blank_location(RestoreMode mode)
    {
        const string path = @"Album\Camera\photo";
        Folder(@"Backup\Album\Camera");
        Folder(@"Backup\Album\Empty");
        File.WriteAllText(From(path), "image");
        File.WriteAllText(From(path) + ":notes", "keywords");
        File.WriteAllText(From("zero"), "");
        var timestamp = DateTime.UtcNow.AddDays(-3);
        File.SetLastWriteTimeUtc(From(path), timestamp);
        Directory.SetLastWriteTimeUtc(From("Album"), timestamp);
        var session = Compare(mode);
        var plan = Build(session);
        Assert.Equal(2, plan.Summary.Files);
        Assert.Equal(3, plan.Summary.Directories);
        Engine().CheckBeforeApproval(plan);
        Succeeded(Run(session, plan));
        Assert.Equal("image", File.ReadAllText(To(path)));
        Assert.Equal("keywords", File.ReadAllText(To(path) + ":notes"));
        Assert.Equal(timestamp, File.GetLastWriteTimeUtc(To(path)));
        Assert.Equal(timestamp, Directory.GetLastWriteTimeUtc(To("Album")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(To(@"Album\Empty")));
        Assert.Empty(File.ReadAllText(To("zero")));
    }

    [Fact]
    public void Restore_requires_dedicated_approval_guard_space_exclusivity_and_current_profile_bindings()
    {
        File.WriteAllText(From("A"), "record");
        var session = Compare();
        var plan = Build(session);
        Assert.Throws<InvalidOperationException>(() => plan.Approve(session));
        Assert.Throws<SafetyException>(() => Build(session, 0).ApproveRestore(session));
        var unguarded = new CopyEngine(disk, state.Recovery);
        Assert.Throws<SafetyException>(() => unguarded.CheckBeforeApproval(plan));
        Assert.False(Run(session, plan, unguarded).Successful);
        using (state.Recovery.Lock())
            Assert.False(Run(session, plan).Successful);
        var approval = plan.ApproveRestore(session);
        state.SaveProfiles([new() { OriginalPath = source.DisplayPath, Destination = target.Binding }]);
        Assert.False(Engine().Execute(approval, control, new(plan)).Successful);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target.DisplayPath));
        Assert.Empty(state.Recovery.Review());
    }

    [Fact]
    public void Only_a_reviewed_file_is_replaced_even_if_older_newer_or_another_size()
    {
        var now = DateTime.UtcNow;
        foreach (var name in new[] { "A", "B" })
        {
            File.WriteAllText(From(name), "backup contents");
            File.WriteAllText(To(name), "local");
            File.SetLastWriteTimeUtc(From(name), now);
            File.SetLastWriteTimeUtc(To(name), name == "A" ? now.AddDays(2) : now.AddDays(-1));
        }
        var session = Compare(RestoreMode.ReviewAll);
        session.SelectAll(session.Traverse(), true);
        Assert.Empty(Build(session).Operations);
        session.ApproveReview(session.Traverse().Single(id => session.GetPath(id) == "A"));
        var plan = Build(session);
        var only = Assert.Single(plan.Operations);
        Assert.Equal("A", only.RelativePath);
        Assert.True(only.ConflictApproved);
        Assert.NotNull(only.Evidence);
        Assert.Equal(1, plan.Summary.Replacements);
        Engine().CheckBeforeApproval(plan);
        var report = Run(session, plan);
        Succeeded(report);
        Assert.Equal("backup contents", File.ReadAllText(To("A")));
        Assert.Equal("local", File.ReadAllText(To("B")));
        Assert.Empty(state.Recovery.Review());
        Assert.False(Directory.Exists(Path.Combine(root, ".CopyKeel")));
        Assert.False(Directory.Exists(To(".CopyKeel")));
        foreach (var endpoint in new[] { source, target })
            Assert.Throws<SafetyException>(() => ReportWriter.Run(endpoint, "report.csv", ReportFormat.Csv, report, default));
        var reports = Folder("Reports");
        ReportWriter.Run(reports, "report.csv", ReportFormat.Csv, report, default);
        Assert.Contains("Restore", File.ReadAllText(Path.Combine(reports.DisplayPath, "report.csv")));
    }

    [Theory]
    [InlineData(RestoreMode.ReviewAll, true)]
    [InlineData(RestoreMode.ReviewAll, false)]
    [InlineData(RestoreMode.MissingOnly, true)]
    public void Changes_after_approval_with_identical_size_and_timestamp_require_a_new_comparison(RestoreMode mode, bool inSource)
    {
        File.WriteAllText(From("A"), "AAAA");
        if (mode == RestoreMode.ReviewAll)
            File.WriteAllText(To("A"), "BBBB");
        var session = Compare(mode);
        if (mode == RestoreMode.ReviewAll)
            session.ApproveReview(Assert.Single(session.Traverse()));
        var plan = Build(session);
        var approval = plan.ApproveRestore(session);
        var changed = inSource ? From("A") : To("A");
        var time = File.GetLastWriteTimeUtc(changed);
        File.WriteAllText(changed, "CCCC");
        File.SetLastWriteTimeUtc(changed, time);
        var result = Engine().Execute(approval, control, new(plan));
        Assert.Equal(RunStatus.RecompareRequired, Assert.Single(result.Results));
        Assert.False(Engine().CanRetry(result));
        Assert.Equal(inSource ? "CCCC" : "AAAA", File.ReadAllText(From("A")));
        if (mode == RestoreMode.ReviewAll)
            Assert.Equal(inSource ? "BBBB" : "CCCC", File.ReadAllText(To("A")));
        else
            Assert.False(File.Exists(To("A")));
        Assert.Empty(state.Recovery.Review());
    }

    [Fact]
    public void Restore_rejects_changed_target_identity_even_if_content_and_times_match()
    {
        File.WriteAllText(From("A"), "AAAA");
        File.WriteAllText(To("A"), "BBBB");
        var session = Compare(RestoreMode.ReviewAll);
        session.ApproveReview(Assert.Single(session.Traverse()));
        var plan = Build(session);
        File.Copy(To("A"), To("temp"));
        File.Move(To("temp"), To("A"), overwrite: true);
        var report = Run(session, plan);
        Assert.Equal(RunStatus.RecompareRequired, Assert.Single(report.Results));
        Assert.Equal("BBBB", File.ReadAllText(To("A")));
    }

    [Fact]
    public void Restore_refuses_to_discard_an_existing_file_stream_even_when_replacement_was_reviewed()
    {
        File.WriteAllText(From("A"), "incoming");
        File.WriteAllText(To("A"), "existing");
        File.WriteAllText(To("A") + ":notes", "details");
        var session = Compare(RestoreMode.ReviewAll);
        session.ApproveReview(Assert.Single(session.Traverse()));
        var plan = Build(session);
        Assert.Throws<IOException>(() => Engine().CheckBeforeApproval(plan));
        Assert.False(Engine().DryRun(plan, control, new(plan)).Successful);
        Assert.False(Run(session, plan).Successful);
        Assert.Equal("existing", File.ReadAllText(To("A")));
        Assert.Equal("details", File.ReadAllText(To("A") + ":notes"));
        Assert.Empty(state.Recovery.Review());
    }
}
