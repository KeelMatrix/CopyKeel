using System.Security.Cryptography;
using System.Text;
using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed class ComparisonTests
{
    private static readonly long Now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
    private static readonly FileStamp File = new(10, Now, FileAttributes.Normal);
    private static readonly FileStamp Folder = new(0, Now, FileAttributes.Directory);
    private static readonly Endpoint Source = new(@"C:\Original", "", new("source", 1, "NTFS"), "Original", 100);
    private static readonly Endpoint Target = new(@"D:\Backup", "", new("backup", 2, "NTFS"), "Backup", 200);
    private static readonly OperationControl Control = new(CancellationToken.None);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    public void New_files_are_staged_once_even_with_idle_workers(int workers)
    {
        const long size = 10L << 30;
        var disk = new TestDisk();
        disk.Put(Source, "", new DiskEntry("image", File with { Size = size }));
        var session = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        var summary = PlanBuilder.Build(session, Guid.NewGuid(), new() { Workers = workers }, 4096,
            availableBytes: 11L << 30).Summary;
        Assert.Equal(11L << 30, summary.AvailableBytes);
        Assert.Equal(size, summary.Space.Incoming);
        Assert.Equal(size, summary.Space.Growth);
        Assert.Equal(size, summary.Space.Peak - summary.Space.Margin);
        Assert.Equal(size / 100, summary.Space.Margin);
    }

    [Fact]
    public void Parallel_peak_combines_growth_with_concurrent_replacement_overlap_and_directory_space()
    {
        const int cluster = 4096;
        static FileStamp Size(long bytes) => File with { Size = bytes };
        static FileStamp Prior(long bytes) => File with { Size = bytes, LastWriteTicks = Now - TimeSpan.TicksPerMinute };
        var disk = new TestDisk();
        disk.Put(Source, "", new("new", Size(1)), new("larger", Size(5 * cluster)), new("smaller", Size(2 * cluster)),
            new("review", Size(4 * cluster)), new("directory", Folder));
        disk.Put(Target, "", new("larger", Prior(1)), new("smaller", Prior(5 * cluster)), new("review", Size(3 * cluster)));
        var session = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        session.ApproveReview(Entry(session, "review").Id);

        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { Workers = 2 }, cluster);
        var summary = plan.Summary;
        Assert.Equal(4, summary.Files);
        Assert.Equal(3, summary.Replacements);
        Assert.Equal(1, summary.Reviewed);
        Assert.Equal(1, summary.Directories);
        Assert.Equal(4 * cluster, summary.Space.Growth);
        // Growth 1 + 4 + 0 + 1, plus 1 folder and 3 + 2 clusters in concurrent staging.
        Assert.Equal(12 * cluster, summary.Space.Peak - summary.Space.Margin);
        var versions = PlanBuilder.Build(session, Guid.NewGuid(), new() { Workers = 8, PreserveVersions = true }, cluster);
        var space = versions.Summary.Space;
        Assert.Equal((1 + 5 + 2 + 4 + 1 + 3 * 3) * cluster, space.Growth);
        Assert.Equal(space.Growth, space.Peak - space.Margin);
    }

    [Fact]
    public void Replacing_compressed_or_sparse_files_does_not_assume_full_size_will_be_freed()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new DiskEntry("sparse", File with { Attributes = FileAttributes.SparseFile, Size = 1L << 30 }));
        disk.Put(Target, "", new DiskEntry("sparse", File with
        {
            Attributes = FileAttributes.Compressed, Size = 1L << 30, LastWriteTicks = Now - TimeSpan.TicksPerMinute
        }));
        var session = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        var summary = PlanBuilder.Build(session, Guid.NewGuid(), new() { Workers = 2 }, 4096).Summary;
        Assert.Equal(1L << 30, summary.Space.Growth);
        Assert.Empty(summary.Warnings);
        Assert.Contains(summary.Notes, note => note.Contains("alternate streams", StringComparison.Ordinal));
    }

    [Fact]
    public void Classifications_distinguish_metadata_from_SHA256_and_protect_newer_backups()
    {
        Assert.Equal(ComparisonStatus.New, ComparisonResult.Classify(File, null, 0).Status);
        Assert.Equal(ComparisonStatus.NewDirectory, ComparisonResult.Classify(Folder, null, 0).Status);
        Assert.Equal(ComparisonStatus.BackupOnly, ComparisonResult.Classify(null, File, 0).Status);
        Assert.Equal(ComparisonStatus.MatchedDirectory, ComparisonResult.Classify(Folder, Folder, 0).Status);
        Assert.Equal(ProposedAction.Block, ComparisonResult.Classify(File, Folder, 0).Action);
        Assert.Equal(ComparisonStatus.ProbablyIdentical, ComparisonResult.Classify(File, File, 0).Status);
        Assert.Equal(VerificationState.Metadata, ComparisonResult.Classify(File, File, 0).Verification);
        Assert.Equal(ComparisonStatus.ContentIdentical, ComparisonResult.Classify(File, File, 0, true).Status);
        Assert.Equal(ComparisonStatus.Different, ComparisonResult.Classify(File, File, 0, false).Status);
        Assert.Equal(ComparisonStatus.Different, ComparisonResult.Classify(File, File with { Size = 99 }, 0).Status);
        Assert.Equal(ComparisonStatus.Modified, ComparisonResult.Classify(File, File with { LastWriteTicks = Now - 5 }, 0).Status);
        Assert.Equal(ProposedAction.Review, ComparisonResult.Classify(File, File with { Size = 99, LastWriteTicks = Now + 8 }, 5).Action);
        Assert.Equal(ComparisonStatus.ProbablyIdentical, ComparisonResult.Classify(File, File with { LastWriteTicks = Now + 5 }, 5).Status);
    }

    [Theory]
    [InlineData(ComparisonMode.Fast, ComparisonStatus.Modified, ComparisonStatus.ProbablyIdentical, 0)]
    [InlineData(ComparisonMode.Smart, ComparisonStatus.ContentIdentical, ComparisonStatus.ProbablyIdentical, 2)]
    [InlineData(ComparisonMode.Strict, ComparisonStatus.ContentIdentical, ComparisonStatus.Different, 4)]
    public void Modes_have_distinct_content_checks(ComparisonMode mode, ComparisonStatus metadataDiff, ComparisonStatus contentDiff, int hashes)
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("clock", File with { LastWriteTicks = Now + TimeSpan.TicksPerMinute }), new("edit", File));
        disk.Put(Target, "", new("clock", File), new("edit", File));
        disk.Content[(Target.RootId, "edit")] = "different";
        var result = new ComparisonService(disk).Compare(Source, Target, new() { Mode = mode, HashWorkers = 2 }, Control, new());
        Assert.Equal(metadataDiff, Entry(result, "clock").Result.Status);
        Assert.Equal(contentDiff, Entry(result, "edit").Result.Status);
        Assert.Equal(hashes, disk.HashCount);
    }

    [Theory]
    [InlineData("FAT32")]
    [InlineData("exFAT")]
    public void Unsupported_writes_are_blocked_before_selection_but_equal_content_still_matches(string format)
    {
        var disk = new TestDisk();
        var target = Target with { Volume = Target.Volume with { FileSystem = format } };
        var changed = File with { LastWriteTicks = Now + TimeSpan.TicksPerMinute };
        disk.Put(Source, "", new("allowed", File), new("archive", File with { Size = 1L << 32 }),
            new("encrypted", File with { Attributes = FileAttributes.Encrypted }), new("update", changed), new("same", changed));
        disk.Put(target, "", new("update", File), new("same", File));
        disk.Content[(target.RootId, "update")] = "other";
        var session = new ComparisonService(disk).Compare(Source, target, new() { Mode = ComparisonMode.Smart }, Control, new());
        Assert.Equal(ComparisonStatus.ContentIdentical, Entry(session, "same").Result.Status);
        Assert.Equal(VerificationState.Sha256Different, Entry(session, "update").Result.Verification);
        foreach (var name in new[] { "update", "encrypted" })
        {
            var item = Entry(session, name);
            Assert.Equal(ProposedAction.Block, item.Result.Action);
            Assert.StartsWith(format, item.Detail, StringComparison.Ordinal);
            Assert.Throws<InvalidOperationException>(() => session.ApproveReview(item.Id));
        }
        Assert.Equal(format == "exFAT", Entry(session, "archive").Eligible);
        session.SelectAll(session.Traverse(), true);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.Equal(format == "exFAT" ? 2 : 1, plan.Operations.Length);
        Assert.All(plan.Operations, item => Assert.Equal(OperationType.CopyFile, item.Type));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interrupted_file_verification_revokes_approval_and_keeps_unrelated_operations(bool originalNewer)
    {
        var disk = new TestDisk();
        var source = originalNewer ? File with { LastWriteTicks = Now + TimeSpan.TicksPerMinute } : File;
        disk.Put(Source, "", new("changed", source), new("other", File));
        disk.Put(Target, "", new DiskEntry("changed", File));
        disk.Content[(Target.RootId, "changed")] = "old";
        var service = new ComparisonService(disk);
        var session = service.Compare(Source, Target, new() { Mode = ComparisonMode.Strict }, Control, new());
        var id = Entry(session, "changed").Id;
        if (!originalNewer)
            session.ApproveReview(id);
        var old = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.Equal(2, old.Operations.Length);
        using var cancellation = new CancellationTokenSource();
        disk.OnHash = cancellation.Cancel;
        Assert.ThrowsAny<OperationCanceledException>(() =>
            service.Verify(session, [id], new(cancellation.Token), new()));
        var row = session.Get(id);
        Assert.Equal(VerificationState.Revalidate, row.Result.Verification);
        Assert.False(row.Approved || row.Selected || row.Eligible);
        Assert.False(old.Matches(session));
        var summary = session.Summarize();
        Assert.False(summary.Complete);
        Assert.Equal(0, summary.ApprovedReviews);
        Assert.Equal(1, summary[ComparisonStatus.Unscanned]);
        Assert.Equal(CopyKeel.App.ComparisonTone.Yellow, CopyKeel.App.ComparisonBanner.FromSummary(summary).Tone);
        var remaining = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.Equal("other", Assert.Single(remaining.Operations).RelativePath);
        Assert.True(remaining.Summary.Partial);
        Assert.NotEmpty(remaining.Summary.Warnings);
        disk.OnHash = null;
        service.Verify(session, [id], Control, new());
        Assert.True(session.Summarize().Complete);
        Assert.False(session.Get(id).Approved);
        if (!originalNewer)
            session.ApproveReview(id);
        Assert.Equal(2, PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations.Length);
    }

    [Fact]
    public void Changed_content_on_reverification_requires_a_new_decision_even_if_metadata_matches()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new DiskEntry("changed", File));
        disk.Put(Target, "", new DiskEntry("changed", File));
        disk.Content[(Target.RootId, "changed")] = "old";
        var service = new ComparisonService(disk);
        var session = service.Compare(Source, Target, new(), Control, new());
        var id = Assert.Single(session.Traverse());
        service.Verify(session, [id], Control, new());
        session.ApproveReview(id);
        service.Verify(session, [id], Control, new());
        Assert.True(session.Get(id).Approved);
        disk.Content[(Source.RootId, "changed")] = "new contents";
        service.Verify(session, [id], Control, new());
        Assert.False(session.Get(id).Approved);
        Assert.Empty(PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations);
    }

    [Fact]
    public void A_sibling_rescan_cannot_turn_a_verified_match_into_an_unchecked_replacement()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("matched", File with { LastWriteTicks = Now + TimeSpan.TicksPerMinute }), new("other", File));
        disk.Put(Target, "", new DiskEntry("matched", File));
        var service = new ComparisonService(disk);
        var session = service.Compare(Source, Target, new(), Control, new());
        var matched = Entry(session, "matched").Id;
        service.Verify(session, [matched], Control, new());
        Assert.Equal(VerificationState.Sha256Match, session.Get(matched).Result.Verification);
        service.Rescan(session, Entry(session, "other").Id, Control, new());
        Assert.Equal(2, disk.HashCount);
        Assert.Equal(VerificationState.Sha256Match, session.Get(matched).Result.Verification);
        Assert.Equal("other", Assert.Single(PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations).RelativePath);
    }

    [Fact]
    public void A_metadata_rescan_cannot_drop_verified_evidence_or_reuse_it_for_another_entry()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("changed", File), new("same", File), new("other", File));
        disk.Put(Target, "", new("changed", File), new("same", File));
        disk.Content[(Target.RootId, "changed")] = "old";
        var service = new ComparisonService(disk);
        var session = service.Compare(Source, Target, new(), Control, new());
        Assert.Equal(0, disk.HashCount);
        var id = Entry(session, "changed").Id;
        service.Verify(session, [id, Entry(session, "same").Id], Control, new());
        session.ApproveReview(id);
        Assert.Null(session.GetEvidence(Entry(session, "same").Id));
        var evidence = Assert.IsType<ComparisonDigests>(session.GetEvidence(id));
        service.Rescan(session, Entry(session, "other").Id, Control, new());
        Assert.Equal(4, disk.HashCount);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.Same(evidence, plan.Operations.Single(op => op.RelativePath == "changed").Evidence);
        disk.Put(Source, "", new("changed", File with { Size = 14 }), new("same", File));
        service.Rescan(session, id, Control, new());
        Assert.Null(session.GetEvidence(id));
        Assert.False(session.Get(id).Approved);
        Assert.NotNull(plan.Operations.Single(op => op.RelativePath == "changed").Evidence);
    }

    [Theory]
    [InlineData("FAT32")]
    [InlineData("exFAT")]
    public void Read_only_verification_does_not_bypass_other_restrictions(string format)
    {
        var disk = new TestDisk();
        var target = Target with { Volume = Target.Volume with { FileSystem = format } };
        var changed = File with { LastWriteTicks = Now + TimeSpan.TicksPerMinute };
        disk.Put(Source, "", new("allowed", changed), new("encrypted", changed with { Attributes = FileAttributes.Encrypted }),
            new("CON", changed), new("link", changed with { Attributes = FileAttributes.ReparsePoint }), new("folder", Folder));
        disk.Put(target, "", new("allowed", File), new("encrypted", File), new("CON", File), new("link", File), new("folder", File));
        var service = new ComparisonService(disk);
        var session = service.Compare(Source, target, new(), Control, new());
        Assert.Equal("allowed", Assert.Single(session.Traverse().Select(session.Get), item => item.CanVerifyFile).Name);
        service.Verify(session, session.Traverse(), Control, new());
        Assert.Equal(2, disk.HashCount);
        Assert.Equal(ComparisonStatus.ContentIdentical, Entry(session, "allowed").Result.Status);
        Assert.Equal(4, session.Summarize()[ComparisonStatus.Conflict]);
        Assert.Empty(PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations);
    }

    [Fact]
    public void Verifying_a_size_difference_rechecks_stamps_without_claiming_a_digest()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new DiskEntry("changed", File));
        disk.Put(Target, "", new DiskEntry("changed", File with { Size = 9 }));
        var service = new ComparisonService(disk);
        var session = service.Compare(Source, Target, new() { Mode = ComparisonMode.Strict }, Control, new());
        var id = Assert.Single(session.Traverse());
        Assert.Equal(VerificationState.SizeDifferent, session.Get(id).Result.Verification);
        service.Verify(session, [id], Control, new());
        Assert.Equal(VerificationState.SizeDifferent, session.Get(id).Result.Verification);
        disk.Put(Target, "", new DiskEntry("changed", File with { Size = 8 }));
        service.Verify(session, [id], Control, new());
        Assert.Equal(VerificationState.Revalidate, session.Get(id).Result.Verification);
        Assert.Equal(0, disk.HashCount);
    }

    [Fact]
    public void Depth_and_on_demand_merge_preserve_selection_and_revoke_plan_approval()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("Photos", Folder), new("note.txt", File));
        disk.Put(Source, "Photos", new DiskEntry("2025", Folder));
        disk.Put(Source, @"Photos\2025", new DiskEntry("日本語.png", File));
        var scanner = new ComparisonService(disk);
        var result = scanner.Compare(Source, Target, new() { Depth = 2 }, Control, new());
        var note = Entry(result, "note.txt");
        result.Select([note.Id], false);
        var oldPlan = PlanBuilder.Build(result, Guid.NewGuid(), new(), 4096);
        Assert.Equal(ScanState.Unscanned, Entry(result, "2025").Scan);
        Assert.False(result.Summarize().Complete);
        Assert.DoesNotContain((Source.RootId, @"Photos\2025"), disk.Listed);
        scanner.Extend(result, Entry(result, "Photos").Id, Control, new());
        Assert.True(result.Summarize().Complete);
        Assert.False(result.Get(note.Id).Selected);
        Assert.Equal(ComparisonStatus.New, Entry(result, "日本語.png").Result.Status);
        Assert.Equal(1, disk.Listed.Count(read => read == (Source.RootId, "")));
        Assert.Throws<StaleDataException>(() => oldPlan.Approve(result));
    }

    [Fact]
    public void Exclusions_prune_both_sides_and_failures_are_never_new_items()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("repo", Folder), new("local.log", File), new("lost", Folder));
        disk.Put(Target, "", new("repo", Folder), new("lost", Folder));
        disk.Put(Source, "repo", new DiskEntry(".git", Folder), new DiskEntry("settings.ini", File with { Attributes = FileAttributes.Hidden }));
        disk.Put(Target, "repo", new DiskEntry(".git", Folder));
        disk.Put(Source, "lost", new DiskEntry("valuable.bin", File));
        disk.BadDirectories.Add((Target.RootId, "lost"));
        var result = new ComparisonService(disk).Compare(Source, Target,
            new() { Depth = null, Exclusions = ["**/.git/**", "*.log"], ExcludeHidden = true }, Control, new());
        Assert.Equal(3, result.Summarize()[ComparisonStatus.Excluded]);
        Assert.Equal(ComparisonStatus.Error, Entry(result, "lost").Result.Status);
        Assert.False(result.Summarize().Complete);
        Assert.DoesNotContain(result.Traverse(), id => result.Get(id).Name == "valuable.bin");
        Assert.All(disk.Listed, item => Assert.False(item.Path.EndsWith(".git", StringComparison.Ordinal)));
    }

    [Fact]
    public void Case_collisions_type_conflicts_and_reparse_points_are_blocked()
    {
        var disk = new TestDisk { CaseSensitive = true };
        disk.Put(Source, "", new("Résumé", File), new("RÉSUMÉ", File), new("folder", Folder), new("mount", Folder with { Attributes = Folder.Attributes | FileAttributes.ReparsePoint }));
        disk.Put(Target, "", new DiskEntry("folder", File));
        var result = new ComparisonService(disk).Compare(Source, Target, new() { Depth = null }, Control, new());
        Assert.Equal(4, result.Summarize()[ComparisonStatus.Conflict]);
        Assert.All(result.Traverse(), id => Assert.Equal(ProposedAction.Block, result.Get(id).Result.Action));
        Assert.Empty(PlanBuilder.Build(result, Guid.NewGuid(), new(), 4096).Operations);
    }

    [Fact]
    public void Review_requires_explicit_permission_and_backup_only_stays_unselected()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new DiskEntry("newer", File));
        disk.Put(Target, "", new("newer", File with { LastWriteTicks = Now + TimeSpan.TicksPerMinute }), new("extra", File));
        var result = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        result.SelectAll(result.Traverse(), true);
        Assert.Empty(PlanBuilder.Build(result, Guid.NewGuid(), new(), 512).Operations);
        result.ApproveReview(Entry(result, "newer").Id);
        var operation = Assert.Single(PlanBuilder.Build(result, Guid.NewGuid(), new(), 512).Operations);
        Assert.True(operation.ConflictApproved);
        Assert.Equal("newer", operation.RelativePath);
        result.Exclude(Entry(result, "newer").Id);
        var summary = result.Summarize();
        Assert.Equal(0, summary.ApprovedReviews);
        Assert.Equal(0, summary.SelectedReviews);
        Assert.Equal(1, summary[ComparisonStatus.Excluded]);
        Assert.Equal("No changes in checked items", App.ComparisonBanner.FromSummary(summary).Title);
    }

    [Fact]
    public void Selection_keeps_implicit_parents_review_counts_and_cached_summaries_in_sync()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("new", Folder), new("review", File));
        disk.Put(Source, "new", new DiskEntry("nested", Folder));
        disk.Put(Source, @"new\nested", new("one", File), new("two", File));
        disk.Put(Target, "", new DiskEntry("review", File with { Size = 2 }));
        var service = new ComparisonService(disk);
        var session = service.Compare(Source, Target, new(), Control, new());
        var initial = session.Summarize();
        var review = Entry(session, "review").Id;
        session.SelectAll(session.Traverse(), false);
        session.Select([Entry(session, "one").Id], true);
        Assert.Equal(1, session.SelectedCount);
        Assert.Equal(new SelectionTotals(1, 2, File.Size), session.Selection);
        Assert.Equal(2, PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations.Count(item => item.Implicit));
        session.ApproveReview(review);
        session.ApproveReview(review);
        var approved = session.Summarize();
        Assert.Equal(0, initial.ApprovedReviews);
        Assert.Equal(1, approved.ApprovedReviews);
        Assert.Equal(1, approved.SelectedReviews);
        Assert.Equal(new SelectionTotals(2, 2, 2 * File.Size), session.Selection);
        session.Select([review], false);
        Assert.Equal(0, session.Summarize().SelectedReviews);
        Assert.Equal(1, approved.SelectedReviews);
        session.Select([Entry(session, "new").Id, Entry(session, "nested").Id], false, subtree: true);
        Assert.Equal(default, session.Selection);
        Assert.Equal(0, session.SelectedCount);
        session.SelectAll(session.Traverse(), true);
        Assert.Equal(new SelectionTotals(3, 2, 3 * File.Size), session.Selection);
        Assert.Equal(1, session.Summarize().SelectedReviews);
        disk.Put(Target, "", new DiskEntry("review", File));
        service.Rescan(session, review, Control, new());
        Assert.Equal(0, session.Summarize().ApprovedReviews);
        Assert.Equal(0, session.Summarize().SelectedReviews);
        Assert.Equal(1, session.Summarize().Unchanged);
    }

    [Fact]
    public void Sort_fields_distinguish_missing_sides_from_empty_files_and_keep_stable_ties()
    {
        var disk = new TestDisk();
        var empty = File with { Size = 0, LastWriteTicks = 0 };
        disk.Put(Source, "", new("both", File), new("one", empty), new("two", empty));
        disk.Put(Target, "", new("both", empty), new("extra", File));
        var session = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        foreach (var field in Enum.GetValues<ResultField>())
        {
            var query = new ResultQuery("", null, true, field, false);
            var ids = query.Build(session, new HashSet<int>());
            var ascending = ids.Select(id => session.Get(id).Name).ToArray();
            Assert.Equal(4, ids.Length);
            if (field is ResultField.OriginalSize or ResultField.OriginalTime)
                Assert.Equal(["extra", "one", "two", "both"], ascending);
            if (field is ResultField.BackupSize or ResultField.BackupTime)
                Assert.Equal(["one", "two", "both", "extra"], ascending);
            Assert.Equal(ids.Reverse(), (query with { Descending = true }).Build(session, new HashSet<int>()));
        }
    }

    [Fact]
    public void Matching_entries_use_the_same_predicate_without_sorting_or_changing_hidden_children()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("docs", Folder), new("note2", File), new("note3", File));
        disk.Put(Source, "docs", new("note1", File), new("hidden", File));
        var session = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        var query = new ResultQuery("note", ComparisonStatus.New, false, ResultField.Path, true);
        Assert.True(query.IsFlat);
        var result = query.Build(session, new HashSet<int>());
        Assert.Equal(result.Reverse(), query.MatchingIds(session));
        session.SelectAll(query.MatchingIds(session), false);
        Assert.Equal(2, session.SelectedCount);
        Assert.True(Entry(session, "hidden").Selected);
        Assert.True(Entry(session, "docs").Selected);
        Assert.All(result, id => Assert.False(session.Get(id).Selected));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => session.SelectAll(query.MatchingIds(session, cancellation.Token), true));
        Assert.Equal(2, session.SelectedCount);
    }

    [Fact]
    public void A_changed_file_is_reported_and_never_claimed_as_verified()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new DiskEntry("file", File));
        disk.Put(Target, "", new DiskEntry("file", File));
        disk.ChangeWhenHashing = true;
        var result = new ComparisonService(disk).Compare(Source, Target, new() { Mode = ComparisonMode.Strict }, Control, new());
        var entry = Entry(result, "file");
        Assert.Equal(ComparisonStatus.Error, entry.Result.Status);
        Assert.Equal(VerificationState.Revalidate, entry.Result.Verification);
        Assert.False(entry.Eligible);
    }

    [Fact]
    public void Advisory_confirmation_groups_by_content_without_selecting_changes()
    {
        var disk = new TestDisk();
        disk.Put(Source, "", new("new name.txt", File), new("same contents.txt", File));
        disk.Put(Target, "", new DiskEntry("old name.txt", File));
        var result = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        var revision = result.Revision;
        var detections = new FileAdvisories(disk);
        var group = Assert.Single(detections.Analyze(result, false, true, Control, new()).Groups);
        Assert.Equal(2, group.OriginalCount);
        Assert.Equal(1, group.BackupCount);
        Assert.Single(detections.Analyze(result, true, true, Control, new()).Groups);
        Assert.Equal(revision, result.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bounded_rename_examples_always_include_both_sides(bool verify)
    {
        var disk = new TestDisk();
        disk.Put(Source, "", Enumerable.Range(0, 40).Select(index => new DiskEntry($"new-{index}", File)).ToArray());
        disk.Put(Target, "", new DiskEntry("old", File));
        var session = new ComparisonService(disk).Compare(Source, Target, new(), Control, new());
        var advice = new FileAdvisories(disk).Analyze(session, false, verify, Control, new());
        var group = Assert.Single(advice.Groups);
        Assert.Equal(40, group.OriginalCount);
        Assert.Equal(1, group.BackupCount);
        Assert.Equal(12, group.Examples.Count);
        Assert.Contains("Backup · old", group.Examples);
        Assert.Equal(verify ? 41 : 0, disk.HashCount);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("folder\\..\\escape")]
    [InlineData("CON.txt")]
    [InlineData("COM¹.bin")]
    [InlineData("name:stream")]
    [InlineData("trailing.")]
    [InlineData("C:\\exit")]
    public void Unsafe_paths_are_rejected(string name) => Assert.Throws<ArgumentException>(() => RelativePath.Validate(name));

    [Fact]
    public void Glob_rules_match_segments_and_exact_relative_paths()
    {
        var exclusions = new Exclusions(["**/node_modules/**", "cache?.bin", "one/exact", "*.tmp"]);
        Assert.True(exclusions.Matches(@"node_modules", FileAttributes.Directory));
        Assert.True(exclusions.Matches(@"src\node_modules\data", FileAttributes.Normal));
        Assert.True(exclusions.Matches(@"Src\CACHE2.BIN", FileAttributes.Normal));
        Assert.True(exclusions.Matches(@"one\exact", FileAttributes.Directory));
        Assert.True(exclusions.Matches(@"src\a.tmp", FileAttributes.Normal));
        Assert.False(exclusions.Matches(@"unrelated\one\exact", FileAttributes.Directory));
        Assert.False(exclusions.Matches(@"src\my_node_modules\other", FileAttributes.Normal));
    }

    private static ComparisonEntry Entry(ComparisonSession session, string name) =>
        session.Traverse().Select(session.Get).Single(item => item.Name == name);

    private sealed class TestDisk : IScanFileSystem
    {
        private readonly Dictionary<(ulong Root, string Path), DiskEntry[]> directories = [];
        public List<(ulong Root, string Path)> Listed { get; } = [];
        public HashSet<(ulong Root, string Path)> BadDirectories { get; } = [];
        public Dictionary<(ulong Root, string Path), string> Content { get; } = [];
        private int hashCount;
        public int HashCount => hashCount;
        public bool CaseSensitive { get; init; }
        public Action? OnHash { get; set; }
        public bool ChangeWhenHashing { get; set; }

        public void Put(Endpoint root, string relative, params DiskEntry[] entries) => directories[(root.RootId, relative)] = entries;

        public DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken)
        {
            var key = (root.RootId, relative);
            Listed.Add(key);
            if (BadDirectories.Contains(key))
                throw new UnauthorizedAccessException("Directory denied by fixture.");
            return new([.. directories.GetValueOrDefault(key, [])], CaseSensitive);
        }

        public FileStamp ReadStamp(Endpoint root, string relative) =>
            directories[(root.RootId, RelativePath.Parent(relative))].Single(item => item.Name == RelativePath.Name(relative)).Stamp;

        public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null)
        {
            Interlocked.Increment(ref hashCount);
            OnHash?.Invoke();
            control.Checkpoint();
            if (ChangeWhenHashing)
                throw new StaleDataException("The fixture changed during hashing.");
            bytes?.Invoke((int)expected.Size);
            return SHA256.HashData(Encoding.UTF8.GetBytes(Content.GetValueOrDefault((root.RootId, relative), "same")));
        }
    }
}
