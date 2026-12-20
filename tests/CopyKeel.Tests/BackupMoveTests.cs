using System.Runtime.InteropServices;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class BackupMoveTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("CopyKeel-moves-").FullName;
    private readonly WindowsFileSystem disk = new();
    private readonly OperationControl control = new(CancellationToken.None);
    private readonly Endpoint original;
    private readonly Endpoint backup;
    private readonly LocalState state;

    public BackupMoveTests()
    {
        original = disk.Identify(Directory.CreateDirectory(Path.Combine(root, "Original")).FullName);
        backup = disk.Identify(Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName);
        state = new(Path.Combine(root, "State"));
    }

    private string Source(string path) => Path.Combine(original.DisplayPath, path);
    private string Target(string path) => Path.Combine(backup.DisplayPath, path);

    private void Pair(string old, string renamed, string content = "backup data")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Source(renamed))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Target(old))!);
        File.WriteAllText(Source(renamed), content);
        File.SetLastWriteTimeUtc(Source(renamed), DateTime.UtcNow.AddDays(-1));
        File.Copy(Source(renamed), Target(old));
        File.SetAttributes(Target(old), File.GetAttributes(Source(renamed)));
        File.SetLastWriteTimeUtc(Target(old), File.GetLastWriteTimeUtc(Source(renamed)));
    }

    private ComparisonSession Compare(ComparisonOptions? options = null) =>
        new ComparisonService(disk).Compare(original, backup, options ?? new(), control, new());

    private AdvisoryResult Analyze(ComparisonSession session) =>
        new RenameBackups(disk).Analyze(session, control, new());

    private BackupMoveCandidate Match(ComparisonSession session) =>
        Assert.Single(Analyze(session).Groups.Select(group => group.Move).OfType<BackupMoveCandidate>());

    private SyncPlan Plan(ComparisonSession session, params BackupMoveCandidate[] moves) =>
        PlanBuilder.BuildMoves(session, Guid.NewGuid(), new() { Retries = 0, Verification = VerificationMode.Basic },
            moves, disk.Details(backup).AllocationUnit);

    private CopyEngine Engine(Action<CopyCheckpoint, string>? callback = null) =>
        new(disk, state.Recovery) { Checkpoint = callback };

    [Fact]
    public void Move_renames_and_relocates_verified_files_without_copying_bytes()
    {
        Pair(@"Old\Photos\one.jpg", @"New\Trips\renamed.jpg", "photo contents");
        Pair("before.txt", "after.txt", "second file");
        File.WriteAllText(Target("keep.txt"), "backup-only");
        File.WriteAllText(Source("new.txt"), "ordinary new file");
        var session = Compare();
        var before = disk.Probe(backup, @"Old\Photos\one.jpg", control);
        var source = disk.Probe(original, @"New\Trips\renamed.jpg", control);
        var matches = Analyze(session).Groups.Select(group => group.Move).OfType<BackupMoveCandidate>().ToArray();
        Assert.Equal(2, matches.Length);
        var plan = Plan(session, matches);
        Assert.Equal(2, plan.Summary.Moves);
        Assert.Equal(2, plan.Summary.Directories);
        Assert.Equal(0, plan.Summary.Space.Incoming);
        Assert.Equal(matches.Sum(move => move.Size), plan.Summary.ReusedBytes);
        Assert.DoesNotContain(plan.Operations, operation => operation.RelativePath == "new.txt");
        Assert.True(Engine().DryRun(plan, control, new()).Successful);
        Assert.False(Directory.Exists(Target("New")));
        Assert.True(File.Exists(Target("before.txt")));

        var progress = new ProgressTracker(plan);
        var report = Engine().Execute(plan.Approve(session), control, progress);
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(0, progress.Snapshot().TransferredBytes);
        Assert.Equal(0, progress.Snapshot().CommittedBytes);
        Assert.Equal(2, progress.Snapshot().PlannedMoves);
        Assert.Equal(2, progress.Snapshot().CommittedFiles);
        Assert.Equal(plan.Summary.ReusedBytes * 2, progress.Snapshot().VerifiedBytes);
        Assert.Equal(1d, progress.Snapshot().EstimatedWorkProgress);
        Assert.Equal(before!.Value.Identity, disk.Probe(backup, @"New\Trips\renamed.jpg", control)!.Value.Identity);
        Assert.Equal(source, disk.Probe(original, @"New\Trips\renamed.jpg", control));
        Assert.Equal("photo contents", File.ReadAllText(Target(@"New\Trips\renamed.jpg")));
        Assert.Equal("second file", File.ReadAllText(Target("after.txt")));
        Assert.False(File.Exists(Target(@"Old\Photos\one.jpg")));
        Assert.False(File.Exists(Target("before.txt")));
        Assert.True(Directory.Exists(Target(@"Old\Photos")));
        Assert.Equal("backup-only", File.ReadAllText(Target("keep.txt")));
        Assert.False(File.Exists(Target("new.txt")));
        Assert.Empty(state.Recovery.Review());
        var fresh = Compare();
        Assert.Equal(1, fresh.Summarize()[ComparisonStatus.New]);
        Assert.Equal(2, fresh.Summarize()[ComparisonStatus.ProbablyIdentical]);
    }

    [Fact]
    public void Size_only_ambiguous_and_different_contents_do_not_authorize_moves()
    {
        Pair("old.bin", "new.bin", "same");
        File.Copy(Source("new.bin"), Source("another.bin"));
        File.WriteAllText(Target("different.bin"), "DIFF");
        var session = Compare();
        var size = new FileAdvisories(disk).Analyze(session, false, false, control, new());
        Assert.All(size.Groups, group => Assert.Null(group.Move));
        var verified = Analyze(session);
        var ambiguous = Assert.Single(verified.Groups);
        Assert.Equal(2, ambiguous.OriginalCount);
        Assert.Equal(1, ambiguous.BackupCount);
        Assert.Null(ambiguous.Move);
        Assert.Contains("unique", ambiguous.MoveNote);
    }

    [Fact]
    public void No_moves_are_offered_when_metadata_differs_or_an_item_is_excluded()
    {
        Pair("old.txt", "new.txt");
        File.SetLastWriteTimeUtc(Target("old.txt"), DateTime.UtcNow.AddDays(-7));
        var result = Analyze(Compare());
        Assert.Null(Assert.Single(result.Groups).Move);
        Assert.Contains("timestamps", result.Groups[0].MoveNote);
        var excluded = Analyze(Compare(new() { Exclusions = ["/old.txt"] }));
        Assert.Empty(excluded.Groups);
    }

    [Fact]
    public void Changing_the_comparison_invalidates_move_candidates_and_approval()
    {
        Pair("old.txt", "new.txt");
        var session = Compare();
        var match = Match(session);
        var plan = Plan(session, match);
        var originalId = session.Traverse().Single(id => session.GetPath(id) == "new.txt");
        session.Select([originalId], false);
        Assert.Throws<StaleDataException>(() => Plan(session, match));
        Assert.Throws<StaleDataException>(() => plan.Approve(session));
        Assert.True(File.Exists(Target("old.txt")));
        Assert.False(File.Exists(Target("new.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Same_size_same_timestamp_edit_on_either_side_requires_a_fresh_comparison(bool editOriginal)
    {
        Pair("old.txt", "new.txt", "AAAA");
        var session = Compare();
        var plan = Plan(session, Match(session));
        var changed = editOriginal ? Source("new.txt") : Target("old.txt");
        var timestamp = File.GetLastWriteTimeUtc(changed);
        File.WriteAllText(changed, "BBBB");
        File.SetLastWriteTimeUtc(changed, timestamp);
        var report = Engine().Execute(plan.Approve(session), control, new(plan));
        Assert.Equal(RunStatus.RecompareRequired, Assert.Single(report.Results));
        Assert.False(report.HasRetryCandidates());
        Assert.False(File.Exists(Target("new.txt")));
        Assert.Equal(editOriginal ? "AAAA" : "BBBB", File.ReadAllText(Target("old.txt")));
        Assert.Empty(state.Recovery.Review());
    }

    [Theory]
    [InlineData("destination")]
    [InlineData("original")]
    [InlineData("race")]
    [InlineData("original-race")]
    public void Newly_occupied_names_never_get_overwritten_or_lose_the_previous_backup(string changed)
    {
        Pair("old.txt", "new.txt");
        var session = Compare();
        var plan = Plan(session, Match(session));
        if (changed == "destination")
            File.WriteAllText(Target("new.txt"), "external destination");
        else if (changed == "original")
            File.WriteAllText(Source("old.txt"), "external original");
        var engine = Engine((step, _) =>
        {
            if (changed == "race" && step == CopyCheckpoint.BeforeBackupMove)
                File.WriteAllText(Target("new.txt"), "external destination");
            if (changed == "original-race" && step == CopyCheckpoint.BeforeBackupMove)
                File.WriteAllText(Source("old.txt"), "external original");
        });
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.False(report.Successful);
        Assert.Equal(RunStatus.RecompareRequired, Assert.Single(report.Results));
        Assert.Equal("backup data", File.ReadAllText(Target("old.txt")));
        if (changed is "original" or "original-race")
        {
            Assert.Equal("external original", File.ReadAllText(Source("old.txt")));
            Assert.False(File.Exists(Target("new.txt")));
        }
        else
            Assert.Equal("external destination", File.ReadAllText(Target("new.txt")));
        Assert.Empty(state.Recovery.Review());
    }

    [Fact]
    public void Matching_streams_move_with_the_file_and_differing_streams_require_copying()
    {
        Pair("old.txt", "new.txt");
        File.WriteAllText(Source("new.txt") + ":details", "stream original");
        File.WriteAllText(Target("old.txt") + ":details", "stream different");
        File.SetLastWriteTimeUtc(Target("old.txt"), File.GetLastWriteTimeUtc(Source("new.txt")));
        Assert.Null(Assert.Single(Analyze(Compare()).Groups).Move);
        File.WriteAllText(Target("old.txt") + ":details", "stream original");
        File.SetLastWriteTimeUtc(Target("old.txt"), File.GetLastWriteTimeUtc(Source("new.txt")));
        var session = Compare();
        var plan = Plan(session, Match(session));
        Assert.True(Engine().Execute(plan.Approve(session), control, new(plan)).Successful);
        Assert.Equal("stream original", File.ReadAllText(Target("new.txt") + ":details"));
        Assert.Equal("stream original", File.ReadAllText(Source("new.txt") + ":details"));
        Assert.False(File.Exists(Target("old.txt")));
    }

    [Fact]
    public void Verified_named_stream_cannot_be_modified_at_the_move_boundary()
    {
        Pair("old.txt", "new.txt");
        File.WriteAllText(Source("new.txt") + ":detail", "AAAA");
        File.WriteAllText(Target("old.txt") + ":detail", "AAAA");
        File.SetLastWriteTimeUtc(Target("old.txt"), File.GetLastWriteTimeUtc(Source("new.txt")));
        var session = Compare();
        var plan = Plan(session, Match(session));
        var edited = false;
        var engine = Engine((step, _) =>
        {
            if (step != CopyCheckpoint.BeforeBackupMove) return;
            try
            {
                using var stream = new FileStream(Target("old.txt") + ":detail", FileMode.Open, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                stream.Write("BBBB"u8);
                edited = true;
            }
            catch (IOException) { }
        });
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.False(edited, "The verified alternate stream must be protected during the commit.");
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal("AAAA", File.ReadAllText(Target("new.txt") + ":detail"));
    }

    [Fact]
    public void Hard_linked_backup_is_never_offered_as_a_move()
    {
        Pair("old.txt", "new.txt");
        var alias = Path.Combine(root, "outside-alias.txt");
        Assert.True(CreateHardLinkW(alias, Target("old.txt"), 0));
        var group = Assert.Single(Analyze(Compare()).Groups);
        Assert.Null(group.Move);
        Assert.Contains("hard links", group.MoveNote);
        Assert.True(File.Exists(alias));
        Assert.True(File.Exists(Target("old.txt")));
    }

    [Theory]
    [InlineData((int)CopyCheckpoint.Prepared, false)]
    [InlineData((int)CopyCheckpoint.Renamed, true)]
    [InlineData((int)CopyCheckpoint.InstalledRecorded, true)]
    public void Interrupted_move_recovery_only_accounts_for_the_file(int checkpoint, bool moved)
    {
        Pair("old.txt", "new.txt");
        var session = Compare();
        var plan = Plan(session, Match(session));
        var engine = Engine((step, _) =>
        {
            if (step == (CopyCheckpoint)checkpoint)
                throw new SimulatedInterruption();
        });
        Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        var review = Assert.Single(state.Recovery.Review());
        Assert.True(review.IsMove);
        Assert.Contains("old.txt", review.Previous.Location);
        Assert.Contains("new.txt", review.Installed.Location);
        Assert.DoesNotContain(RecoveryReviewAction.RestorePrevious, review.AvailableActions);
        Assert.DoesNotContain(RecoveryReviewAction.PreserveConflicts, review.AvailableActions);
        var recovery = state.Recovery.Reconcile();
        Assert.Equal(1, recovery.Resolved);
        Assert.Empty(recovery.Warnings);
        Assert.Equal("backup data", File.ReadAllText(Target(moved ? "new.txt" : "old.txt")));
        Assert.False(File.Exists(Target(moved ? "old.txt" : "new.txt")));
        Assert.Empty(state.Recovery.Review());
        Assert.Equal(0, state.Recovery.Reconcile().Resolved);
    }

    [Fact]
    public void Cancel_after_preparing_the_move_preserves_the_original_name()
    {
        Pair("old.txt", "new.txt");
        var session = Compare();
        var plan = Plan(session, Match(session));
        using var cancel = new CancellationTokenSource();
        var engine = Engine((step, _) =>
        {
            if (step == CopyCheckpoint.Prepared) cancel.Cancel();
        });
        var report = engine.Execute(plan.Approve(session), new(cancel.Token), new(plan));
        Assert.True(report.Interrupted);
        Assert.True(report.HasRetryCandidates());
        Assert.True(File.Exists(Target("old.txt")));
        Assert.False(File.Exists(Target("new.txt")));
        Assert.Empty(state.Recovery.Review());
        var retry = PlanBuilder.Retry(plan, new HashSet<int> { 0 }, 4096, report.CreatedDirectories);
        Assert.True(Engine().Execute(retry.Approve(session), control, new(retry)).Successful);
    }

    [Fact]
    public void Retry_reuses_a_created_parent_and_keeps_cumulative_results()
    {
        Pair("old.txt", @"New\Folder\new.txt", "locked");
        Pair("old2.txt", "new2.txt", "second");
        var session = Compare();
        var plan = Plan(session, Analyze(session).Groups.Select(group => group.Move).OfType<BackupMoveCandidate>().ToArray());
        RunReport first;
        using (File.Open(Target("old.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            first = Engine().Execute(plan.Approve(session), control, new(plan));
        Assert.True(first.HasRetryCandidates());
        Assert.Equal(1, first.Results.Count(status => status == RunStatus.Failed));
        Assert.Equal(2, first.CreatedDirectories.Count);
        var retry = PlanBuilder.Retry(plan,
            Enumerable.Range(0, first.Results.Length).Where(first.IsRetryable).ToHashSet(), 4096, first.CreatedDirectories);
        Assert.Equal(OperationType.MoveFile, Assert.Single(retry.Operations).Type);
        var report = first.WithRetry(Engine().Execute(retry.Approve(session), control, new(retry)));
        Assert.True(report.Successful);
        Assert.Equal(4, report.Results.Length);
        Assert.Equal("locked", File.ReadAllText(Target(@"New\Folder\new.txt")));
        Assert.Equal("second", File.ReadAllText(Target("new2.txt")));
        Assert.Empty(state.Recovery.Review());
    }


    [Fact]
    public void A_new_stream_appearing_before_rename_cannot_be_silently_moved()
    {
        Pair("old.txt", "new.txt");
        var session = Compare();
        var plan = Plan(session, Match(session));
        var added = false;
        var engine = Engine((step, _) =>
        {
            if (step != CopyCheckpoint.BeforeBackupMove) return;
            try
            {
                using var stream = new FileStream(Target("old.txt") + ":late", FileMode.CreateNew, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                stream.Write("late data"u8);
                added = true;
            }
            catch (IOException) { }
        });
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        if (added)
        {
            Assert.Equal(RunStatus.RecompareRequired, Assert.Single(report.Results));
            Assert.Equal("late data", File.ReadAllText(Target("old.txt") + ":late"));
            Assert.False(File.Exists(Target("new.txt")));
        }
        else
            Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
    }

    [Fact]
    public void Changed_backup_parent_identity_requires_a_new_comparison()
    {
        Pair(@"Old\old.txt", @"New\new.txt");
        var session = Compare();
        var plan = Plan(session, Match(session));
        Directory.Move(Target("Old"), Target("Other"));
        Directory.CreateDirectory(Target("Old"));
        File.Copy(Target(@"Other\old.txt"), Target(@"Old\old.txt"));
        var report = Engine().Execute(plan.Approve(session), control, new(plan));
        Assert.Contains(RunStatus.RecompareRequired, report.Results);
        Assert.False(report.HasRetryCandidates());
        Assert.True(File.Exists(Target(@"Other\old.txt")));
        Assert.True(File.Exists(Target(@"Old\old.txt")));
        Assert.False(File.Exists(Target(@"New\new.txt")));
        Assert.Empty(state.Recovery.Review());
    }

    [Fact]
    public void A_new_directory_appearing_after_approval_is_kept()
    {
        Pair("old.txt", @"New\new.txt");
        var session = Compare();
        var plan = Plan(session, Match(session));
        Directory.CreateDirectory(Target("New"));
        File.WriteAllText(Target(@"New\new.txt"), "external");
        var report = Engine().Execute(plan.Approve(session), control, new(plan));
        Assert.Equal(RunStatus.RecompareRequired, report.Results[0]);
        Assert.False(report.HasRetryCandidates());
        Assert.Equal("external", File.ReadAllText(Target(@"New\new.txt")));
        Assert.Equal("backup data", File.ReadAllText(Target("old.txt")));
    }

    [Fact]
    public void Changed_interrupted_move_is_retained_until_explicit_review()
    {
        Pair("old.txt", "new.txt", "AAAA");
        var session = Compare();
        var plan = Plan(session, Match(session));
        var engine = Engine((step, _) =>
        {
            if (step == CopyCheckpoint.Renamed)
                throw new SimulatedInterruption();
        });
        Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        var time = File.GetLastWriteTimeUtc(Target("new.txt"));
        File.WriteAllText(Target("new.txt"), "BBBB");
        File.SetLastWriteTimeUtc(Target("new.txt"), time);
        var outcome = state.Recovery.Reconcile();
        Assert.Equal(0, outcome.Resolved);
        Assert.Single(outcome.Warnings);
        var review = Assert.Single(state.Recovery.Review());
        Assert.True(review.IsMove);
        Assert.Contains(RecoveryReviewAction.Complete, review.AvailableActions);
        Assert.Throws<SafetyException>(() => Engine().CheckBeforeApproval(plan));
        File.WriteAllText(Target("old.txt"), "external");
        Assert.Throws<StaleDataException>(() => state.Recovery.Resolve(review, RecoveryReviewAction.Complete));
        review = Assert.Single(state.Recovery.Review());
        Assert.True(state.Recovery.Resolve(review, RecoveryReviewAction.Complete).Resolved);
        Assert.Equal("BBBB", File.ReadAllText(Target("new.txt")));
        Assert.Equal("external", File.ReadAllText(Target("old.txt")));
        Assert.Equal("AAAA", File.ReadAllText(Source("new.txt")));
        Assert.Empty(state.Recovery.Review());
    }

    [Fact]
    public void Backup_moves_are_rejected_on_unsupported_filesystems()
    {
        Pair("old.txt", "new.txt");
        var session = Compare();
        var candidate = Match(session);
        foreach (var fileSystem in new[] { "FAT32", "exFAT" })
        {
            var unsupported = new ComparisonSession(original,
                backup with { Volume = backup.Volume with { FileSystem = fileSystem } }, new());
            Assert.Throws<SafetyException>(() => PlanBuilder.BuildMoves(unsupported, Guid.Empty,
                new(), [candidate], 4096));
        }
    }

    [Fact]
    public void Parallel_moves_and_a_retry_keep_unresolved_paths_and_the_original_plan()
    {
        for (var i = 0; i < 16; i++)
            Pair($"old-{i:D2}.txt", $"new-{i:D2}.txt", $"file {i:D2}");
        var session = Compare();
        var moves = Analyze(session).Groups.Select(group => group.Move).OfType<BackupMoveCandidate>().ToArray();
        Assert.Equal(16, moves.Length);
        var plan = PlanBuilder.BuildMoves(session, Guid.NewGuid(), new() { Workers = 4, Retries = 0 }, moves, 4096);
        // One move cannot be retried, another is temporarily locked.
        File.WriteAllText(Target("new-00.txt"), "external");
        RunReport first;
        using (File.Open(Target("old-01.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            first = Engine().Execute(plan.Approve(session), control, new(plan));
        Assert.Contains(RunStatus.RecompareRequired, first.Results);
        Assert.Contains(RunStatus.Failed, first.Results);
        Assert.Equal(14, first.Results.Count(status => status == RunStatus.Completed));
        var retry = PlanBuilder.Retry(plan,
            Enumerable.Range(0, first.Results.Length).Where(first.IsRetryable).ToHashSet(), 4096, first.CreatedDirectories);
        Assert.Equal("old-01.txt", Assert.Single(retry.Operations).PreviousPath);
        var final = first.WithRetry(Engine().Execute(retry.Approve(session), control, new(retry)));
        Assert.True(final.RetrySucceeded);
        Assert.False(final.Successful);
        Assert.Equal(15, final.Results.Count(status => status == RunStatus.Completed));
        Assert.Contains("new-00.txt", Assert.Single(final.Issues).Path);
        Assert.Equal("external", File.ReadAllText(Target("new-00.txt")));
        Assert.Equal("file 00", File.ReadAllText(Target("old-00.txt")));
        Assert.Equal("file 01", File.ReadAllText(Target("new-01.txt")));
        Assert.Empty(state.Recovery.Review());
        var exportFolder = disk.Identify(Directory.CreateDirectory(Path.Combine(root, "Reports")).FullName);
        ReportWriter.Run(exportFolder, "moves.json", ReportFormat.Json, final, default);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(exportFolder.DisplayPath, "moves.json")));
        Assert.Contains("15 of 16 files moved", document.RootElement.GetProperty("summary").GetString());
        var rows = document.RootElement.GetProperty("entries");
        Assert.Equal(16, rows.GetArrayLength());
        var changed = Assert.Single(rows.EnumerateArray(), row => row.GetProperty("Path").GetString() == "new-00.txt");
        Assert.Equal("old-00.txt", changed.GetProperty("Previous path").GetString());
        Assert.Equal("RecompareRequired", changed.GetProperty("Result").GetString());
        Assert.Contains("Compare again", changed.GetProperty("Detail").GetString());
    }


    [Fact]
    public void Limited_depth_does_not_discover_undisclosed_move_candidates()
    {
        Pair(@"Old\Folder\old.txt", @"New\Folder\new.txt");
        Assert.Empty(Analyze(Compare(new() { Depth = 1 })).Groups);
        Assert.NotNull(Assert.Single(Analyze(Compare()).Groups).Move);
    }

    [Fact]
    public void Unread_same_size_candidate_prevents_guessing_a_unique_match()
    {
        Pair("old.txt", "new.txt", "AAAA");
        File.WriteAllText(Target("locked.txt"), "BBBB");
        var session = Compare();
        using var locked = File.Open(Target("locked.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        var result = Analyze(session);
        Assert.Single(result.Errors);
        var match = Assert.Single(result.Groups);
        Assert.Null(match.Move);
        Assert.Contains("could not be checked", match.MoveNote);
    }

    [Fact]
    public void Reparse_redirection_of_destination_parent_cannot_move_files_outside_backup()
    {
        Pair("old.txt", @"New\new.txt");
        Directory.CreateDirectory(Target("New"));
        var outside = Directory.CreateDirectory(Path.Combine(root, "Outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "existing.txt"), "outside");
        var session = Compare();
        var plan = Plan(session, Match(session));
        Directory.Delete(Target("New"));
        SymbolicLinkTests.GiveLink(backup, "New", SymbolicLinkStamp.WindowsTag, @"..\Outside", directory: true);
        var report = Engine().Execute(plan.Approve(session), control, new(plan));
        Assert.False(report.Successful);
        Assert.True(File.Exists(Target("old.txt")));
        Assert.False(File.Exists(Path.Combine(outside, "new.txt")));
        Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "existing.txt")));
        Assert.Empty(state.Recovery.Review());
    }

    [Fact]
    public void Locked_moved_file_can_still_be_located_in_recovery_review()
    {
        Pair("old.txt", "new.txt");
        var session = Compare();
        var plan = Plan(session, Match(session));
        var engine = Engine((step, _) =>
        {
            if (step == CopyCheckpoint.Renamed)
                throw new SimulatedInterruption();
        });
        Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        using (File.Open(Target("new.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var review = Assert.Single(state.Recovery.Review());
            Assert.True(review.CanOpenDirectory);
            Assert.Equal(backup.DisplayPath, state.Recovery.GetRecoveryDirectory(review));
            Assert.DoesNotContain(RecoveryReviewAction.Complete, review.AvailableActions);
        }
        Assert.Equal(1, state.Recovery.Reconcile().Resolved);
    }

    private sealed class SimulatedInterruption : Exception;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, nint reserved);

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
