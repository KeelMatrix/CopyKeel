using CopyKeel.Core;
using CopyKeel.Infrastructure;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CopyKeel.Tests;

public sealed class BackupTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"CopyKeel-tests-{Guid.NewGuid():N}");
    private readonly WindowsFileSystem disk = new();
    private readonly OperationControl control = new(CancellationToken.None);

    private (Endpoint Original, Endpoint Backup, LocalState State) Prepare()
    {
        Directory.CreateDirectory(Path.Combine(root, "Original"));
        Directory.CreateDirectory(Path.Combine(root, "Backup"));
        return (disk.Identify(Path.Combine(root, "Original")), disk.Identify(Path.Combine(root, "Backup")),
            new LocalState(Path.Combine(root, "Local")));
    }

    [Theory]
    [InlineData(VerificationMode.Basic)]
    [InlineData(VerificationMode.Size)]
    [InlineData(VerificationMode.Sha256)]
    public void Existing_backup_is_replaced_without_touching_original_or_backup_only_files(VerificationMode verification)
    {
        var (original, backup, state) = Prepare();
        File.WriteAllText(Path.Combine(original.DisplayPath, "résumé.txt"), "the new contents");
        File.WriteAllText(Path.Combine(backup.DisplayPath, "résumé.txt"), "old");
        File.SetLastWriteTimeUtc(Path.Combine(backup.DisplayPath, "résumé.txt"), DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(Path.Combine(backup.DisplayPath, "keep.txt"), "backup-only");
        var profile = Guid.NewGuid();
        var session = new ComparisonService(disk).Compare(original, backup, new() { Depth = null }, control, new());
        Assert.Equal(1, session.Summarize()[ComparisonStatus.Modified]);
        var plan = PlanBuilder.Build(session, profile, new() { Verification = verification, PreserveVersions = false },
            disk.Details(backup).AllocationUnit);
        var result = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));

        Assert.True(result.Successful, string.Join(Environment.NewLine, result.Issues));
        Assert.Equal("the new contents", File.ReadAllText(Path.Combine(backup.DisplayPath, "résumé.txt")));
        Assert.Equal("the new contents", File.ReadAllText(Path.Combine(original.DisplayPath, "résumé.txt")));
        Assert.Equal("backup-only", File.ReadAllText(Path.Combine(backup.DisplayPath, "keep.txt")));
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Theory]
    [InlineData(false, ComparisonMode.Fast, VerificationMode.Basic)]
    [InlineData(true, ComparisonMode.Strict, VerificationMode.Size)]
    [InlineData(false, ComparisonMode.Smart, VerificationMode.Sha256)]
    [InlineData(true, ComparisonMode.Fast, VerificationMode.Basic)]
    public void Verified_replacement_refuses_same_stamp_edits_and_requires_recomparison(
        bool changeSource, ComparisonMode mode, VerificationMode verification)
    {
        var (original, backup, state) = Prepare();
        var source = Path.Combine(original.DisplayPath, "item");
        var prior = Path.Combine(backup.DisplayPath, "item");
        var time = DateTime.UtcNow.AddDays(-1);
        File.WriteAllText(source, "AAAA");
        File.WriteAllText(prior, "BBBB");
        File.SetLastWriteTimeUtc(source, time);
        File.SetLastWriteTimeUtc(prior, mode == ComparisonMode.Smart ? time.AddMinutes(-1) : time);
        var service = new ComparisonService(disk);
        var engine = new CopyEngine(disk, state.Recovery);
        var profile = Guid.NewGuid();
        var options = new CopyOptions { Verification = verification };
        (ComparisonSession Session, SyncPlan Plan) Compare()
        {
            var session = service.Compare(original, backup, new() { Mode = mode }, control, new());
            var id = Assert.Single(session.Traverse());
            if (mode == ComparisonMode.Fast)
                service.Verify(session, [id], control, new());
            Assert.Equal(VerificationState.Sha256Different, session.Get(id).Result.Verification);
            if (session.Get(id).Result.Action == ProposedAction.Review)
                session.ApproveReview(id);
            return (session, PlanBuilder.Build(session, profile, options, 4096));
        }

        var (session, plan) = Compare();
        var changed = changeSource ? source : prior;
        var timestamp = File.GetLastWriteTimeUtc(changed);
        File.WriteAllText(changed, "CCCC");
        File.SetLastWriteTimeUtc(changed, timestamp);
        var expectedBackup = File.ReadAllText(prior);
        var retry = PlanBuilder.Retry(plan, new HashSet<int> { 0 }, 4096);
        foreach (var stale in new[] { plan, retry })
        {
            var report = engine.Execute(stale.Approve(session), control, new(stale));
            Assert.False(report.Successful);
            Assert.False(report.IsRetryable(0));
            Assert.Contains("compare", Assert.Single(report.Issues).Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(expectedBackup, File.ReadAllText(prior));
            Assert.Single(Directory.GetFileSystemEntries(backup.DisplayPath));
            Assert.Empty(state.Recovery.Reconcile().Warnings);
        }
        var (fresh, renewed) = Compare();
        var result = engine.Execute(renewed.Approve(fresh), control, new(renewed));
        Assert.True(result.Successful, string.Join(Environment.NewLine, result.Issues));
        Assert.Equal(File.ReadAllText(source), File.ReadAllText(prior));
    }

    [Fact]
    public void Cancelling_the_prior_content_check_preserves_the_backup_and_retry_evidence()
    {
        var (original, backup, state) = Prepare();
        var source = Path.Combine(original.DisplayPath, "item");
        var prior = Path.Combine(backup.DisplayPath, "item");
        var data = new byte[4 << 20];
        File.WriteAllBytes(prior, data);
        data[0]++;
        File.WriteAllBytes(source, data);
        var time = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(prior, time);
        var session = new ComparisonService(disk).Compare(original, backup, new() { Mode = ComparisonMode.Strict }, control, new());
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var engine = new CopyEngine(disk, state.Recovery);
        using var cancel = new CancellationTokenSource();
        var clock = new CallbackClock();
        var tracker = new ProgressTracker(plan, clock);
        clock.OnRead = Check;
        void Check()
        {
            clock.OnRead = null;
            if (tracker.Snapshot().VerifiedBytes > 0)
                cancel.Cancel();
            else
                clock.OnRead = Check;
        }
        var report = engine.Execute(plan.Approve(session), new(cancel.Token), tracker);
        Assert.True(report.Interrupted);
        Assert.True(report.IsRetryable(0));
        Assert.Equal(0, tracker.Snapshot().TransferredBytes);
        Assert.Equal(0, File.ReadAllBytes(prior)[0]);
        Assert.Single(Directory.GetFiles(backup.DisplayPath));
        Assert.Empty(state.Recovery.Reconcile().Warnings);
        data[0]++;
        File.WriteAllBytes(prior, data);
        File.SetLastWriteTimeUtc(prior, time);
        var retry = PlanBuilder.Retry(plan, new HashSet<int> { 0 }, 4096);
        Assert.Same(plan.Operations[0].Evidence, retry.Operations[0].Evidence);
        var changed = engine.Execute(retry.Approve(session), control, new(retry));
        Assert.Equal(RunStatus.RecompareRequired, Assert.Single(changed.Results));
        Assert.Equal(data, File.ReadAllBytes(prior));
    }

    [Fact]
    public void New_nested_files_and_empty_directories_are_installed()
    {
        var (original, backup, state) = Prepare();
        Directory.CreateDirectory(Path.Combine(original.DisplayPath, "nested", "empty"));
        File.WriteAllText(Path.Combine(original.DisplayPath, "nested", "data.bin"), "data");
        var session = new ComparisonService(disk).Compare(original, backup, new() { Depth = null }, control, new());
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), disk.Details(backup).AllocationUnit);
        var report = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.True(Directory.Exists(Path.Combine(backup.DisplayPath, "nested", "empty")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(backup.DisplayPath, "nested", "data.bin")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fresh_backup_copies_only_the_selected_item_and_rejects_existing_destination(bool folder)
    {
        var (original, backup, state) = Prepare();
        var source = Path.Combine(original.DisplayPath, "item");
        if (folder)
        {
            Directory.CreateDirectory(Path.Combine(source, "empty"));
            File.WriteAllText(Path.Combine(source, "data.txt"), "contents");
        }
        else
            File.WriteAllText(source, "contents");
        File.WriteAllText(Path.Combine(original.DisplayPath, "unrelated.txt"), "never copy");
        File.WriteAllText(Path.Combine(backup.DisplayPath, "keep.txt"), "keep");
        var comparison = new ComparisonService(disk);
        var session = comparison.CompareNewItem(original, backup, "item", new(), control, new());
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.All(plan.Operations, entry => Assert.True(entry.RelativePath == "item" || entry.RelativePath.StartsWith("item\\")));
        Assert.True(plan.Operations.Length > 0);
        var engine = new CopyEngine(disk, state.Recovery);
        Assert.True(engine.DryRun(plan, control, new(plan)).Successful);
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        var target = Path.Combine(backup.DisplayPath, "item");
        Assert.Equal("contents", File.ReadAllText(folder ? Path.Combine(target, "data.txt") : target));
        if (folder)
            Assert.True(Directory.Exists(Path.Combine(target, "empty")));
        Assert.False(File.Exists(Path.Combine(backup.DisplayPath, "unrelated.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(backup.DisplayPath, "keep.txt")));
        Assert.Throws<SafetyException>(() => comparison.CompareNewItem(original, backup, "item", new(), control, new()));
    }

    [Fact]
    public void Fresh_backup_does_not_overwrite_an_item_created_after_preparation()
    {
        var (original, backup, state) = Prepare();
        File.WriteAllText(Path.Combine(original.DisplayPath, "item"), "original");
        var session = new ComparisonService(disk).CompareNewItem(original, backup, "item", new(), control, new());
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var target = Path.Combine(backup.DisplayPath, "item");
        File.WriteAllText(target, "appeared after preparation");
        Assert.False(new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan)).Successful);
        Assert.Equal("appeared after preparation", File.ReadAllText(target));
    }

    [Fact]
    public void Previous_version_can_be_browsed_restored_and_cleaned_from_managed_storage()
    {
        var (original, backup, state) = Prepare();
        var oldPath = Path.Combine(backup.DisplayPath, "document.txt");
        File.WriteAllText(oldPath, "original backup");
        File.SetLastWriteTimeUtc(oldPath, DateTime.UtcNow.AddDays(-2));
        File.WriteAllText(Path.Combine(original.DisplayPath, "document.txt"), "replacement");
        var profile = Guid.NewGuid();
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, profile, new() { PreserveVersions = true }, 4096);
        var engine = new CopyEngine(disk, state.Recovery);
        var applied = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.True(applied.Successful, string.Join("\n", applied.Issues));
        Assert.Equal("replacement", File.ReadAllText(oldPath));

        var saved = new VersionVault();
        var inventory = saved.List(backup, profile);
        Assert.Empty(inventory.Warnings);
        var oldVersion = Assert.Single(inventory.Versions);
        Assert.Equal("document.txt", oldVersion.RelativePath);
        var restore = saved.PrepareTransfer(backup, oldVersion, backup, oldVersion.RelativePath, true,
            new() { Verification = VerificationMode.Sha256 });
        var restored = engine.Execute(restore.ApproveArchiveTransfer(), control, new(restore));
        Assert.True(restored.Successful, string.Join("\n", restored.Issues));
        Assert.Equal("original backup", File.ReadAllText(oldPath));
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(original.DisplayPath, "document.txt")));
        Assert.Equal(2, saved.List(backup, profile).Versions.Count);
        saved.Remove(backup, oldVersion);
        Assert.Single(saved.List(backup, profile).Versions);
    }

    [Fact]
    public void Dry_run_and_cancelled_approval_do_not_create_files()
    {
        var (original, backup, state) = Prepare();
        File.WriteAllText(Path.Combine(original.DisplayPath, "data"), "keep");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var engine = new CopyEngine(disk, state.Recovery);
        var dry = engine.DryRun(plan, control, new());
        Assert.True(dry.Successful);
        Assert.Empty(Directory.EnumerateFileSystemEntries(backup.DisplayPath));
        using var token = new CancellationTokenSource();
        token.Cancel();
        var approval = plan.Approve(session);
        var cancelled = engine.Execute(approval, new(token.Token), new(plan));
        Assert.True(cancelled.Interrupted);
        Assert.Empty(Directory.EnumerateFileSystemEntries(backup.DisplayPath));
        Assert.Throws<InvalidOperationException>(() => engine.Execute(approval, control, new(plan)));
    }

    [Fact]
    public void Mid_transfer_cancellation_keeps_the_previous_backup_and_cleans_staging()
    {
        var (original, backup, state) = Prepare();
        var destination = Path.Combine(backup.DisplayPath, "large");
        File.WriteAllText(destination, "previous");
        File.SetLastWriteTimeUtc(destination, DateTime.UtcNow.AddDays(-1));
        File.WriteAllBytes(Path.Combine(original.DisplayPath, "large"), new byte[8 << 20]);
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        using var cancellation = new CancellationTokenSource();
        var clock = new CallbackClock();
        var tracker = new ProgressTracker(plan, clock);
        clock.OnRead = () =>
        {
            if (tracker.PhaseOf(0) == OperationPhase.Copying &&
                Directory.EnumerateFiles(backup.DisplayPath, ".copykeel-tmp-*").Any(path => new FileInfo(path).Length >= (1 << 20)))
            {
                clock.OnRead = null;
                cancellation.Cancel();
            }
        };
        var result = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), new(cancellation.Token), tracker);
        Assert.True(result.Interrupted);
        Assert.True(tracker.Snapshot().TransferredBytes > 0);
        Assert.Equal("previous", File.ReadAllText(destination));
        Assert.Single(Directory.EnumerateFiles(backup.DisplayPath));
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Fact]
    public void Backup_preserves_ntfs_streams_compression_and_sparse_contents()
    {
        var (original, backup, state) = Prepare();
        var compressedPath = Path.Combine(original.DisplayPath, "compressed.txt");
        File.WriteAllText(compressedPath, new string('x', 32_768));
        File.WriteAllText(compressedPath + ":Zone.Identifier", "download zone");
        File.WriteAllText(compressedPath + ":notes", "independent stream");
        File.WriteAllBytes(compressedPath + ":empty", []);
        using (var parent = WindowsFileSystem.Pin(original))
        {
            using (var compressed = WindowsFileSystem.OpenFile(parent, "compressed.txt",
                WindowsNative.GenericRead | WindowsNative.GenericWrite, FileShare.Read)!)
                WindowsNative.SetCompression(compressed);
            using var sparse = WindowsFileSystem.OpenFile(parent, "sparse.bin",
                WindowsNative.GenericRead | WindowsNative.GenericWrite, FileShare.Read, WindowsNative.CreateNew)!;
            WindowsNative.SetSparse(sparse);
            using var output = new FileStream(sparse, FileAccess.Write);
            output.WriteByte(1);
            output.Position = 2L << 20;
            output.WriteByte(2);
            output.SetLength(5L << 20);
        }

        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { Verification = VerificationMode.Sha256 }, 4096);
        var progress = new ProgressTracker(plan);
        var result = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, progress);

        Assert.True(result.Successful, string.Join(Environment.NewLine, result.Issues));
        var compressedBackup = Path.Combine(backup.DisplayPath, "compressed.txt");
        Assert.True(File.GetAttributes(compressedBackup).HasFlag(FileAttributes.Compressed));
        Assert.Equal("download zone", File.ReadAllText(compressedBackup + ":Zone.Identifier"));
        Assert.Equal("independent stream", File.ReadAllText(compressedBackup + ":notes"));
        Assert.Empty(File.ReadAllBytes(compressedBackup + ":empty"));
        var sparseBackup = Path.Combine(backup.DisplayPath, "sparse.bin");
        Assert.True(File.GetAttributes(sparseBackup).HasFlag(FileAttributes.SparseFile));
        var sparseBytes = File.ReadAllBytes(sparseBackup);
        Assert.Equal(5 << 20, sparseBytes.Length);
        Assert.Equal(1, sparseBytes[0]);
        Assert.Equal(2, sparseBytes[2 << 20]);
        Assert.Equal(0, sparseBytes[^1]);
        var allocated = GetCompressedFileSizeW(sparseBackup, out var highSize);
        Assert.Equal(0u, highSize);
        Assert.InRange(allocated, 1u, (1u << 20) - 1);
        Assert.InRange(progress.Snapshot().TransferredBytes, 1, (1 << 20) - 1);
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Fact]
    public void Efs_source_requires_encrypted_staging()
    {
        var (original, backup, state) = Prepare();
        var source = Path.Combine(original.DisplayPath, "protected.txt");
        var target = Path.Combine(backup.DisplayPath, "protected.txt");
        File.WriteAllText(source, "protected content");
        try
        {
            File.Encrypt(source);
        }
        catch (IOException failure) when ((failure.HResult & 0xffff) is 1 or 50 or 6004 or 6014 or 6015)
        {
            return; // The test volume or Windows policy does not provide EFS.
        }

        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var engine = new CopyEngine(disk, state.Recovery);
        var blocked = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.False(blocked.Successful);
        Assert.Contains(blocked.Issues, issue => issue.Message.Contains("EFS-encrypted destination folder", StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(backup.DisplayPath));

        File.Encrypt(backup.DisplayPath);
        session = Compare(original, backup);
        plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var applied = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.True(applied.Successful, string.Join(Environment.NewLine, applied.Issues));
        Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.Encrypted));
        Assert.Equal("protected content", File.ReadAllText(target));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint highSize);

    [Fact]
    public void Backup_with_an_alternate_stream_requires_version_preservation()
    {
        var (original, backup, state) = Prepare();
        var overwritten = Path.Combine(backup.DisplayPath, "stream.txt");
        File.WriteAllText(overwritten, "backup");
        File.WriteAllText(overwritten + ":tag", "extra stream");
        File.SetLastWriteTimeUtc(overwritten, DateTime.UtcNow.AddDays(-1));
        File.WriteAllText(Path.Combine(original.DisplayPath, "stream.txt"), "incoming");
        var session = Compare(original, backup);
        var engine = new CopyEngine(disk, state.Recovery);
        var profile = Guid.NewGuid();
        var standard = PlanBuilder.Build(session, profile, new(), 4096);
        var blocked = engine.Execute(standard.Approve(session), control, new(standard));
        Assert.False(blocked.Successful);
        Assert.Contains(blocked.Issues, issue => issue.Message.Contains("alternate data streams", StringComparison.Ordinal));
        Assert.Equal("backup", File.ReadAllText(overwritten));
        Assert.Equal("extra stream", File.ReadAllText(overwritten + ":tag"));

        var versioned = PlanBuilder.Build(session, profile, new() { PreserveVersions = true }, 4096);
        var applied = engine.Execute(versioned.Approve(session), control, new(versioned));
        Assert.True(applied.Successful, string.Join("\n", applied.Issues));
        var saved = Assert.Single(new VersionVault().List(backup, profile).Versions);
        using var archive = VersionVault.PinExisting(backup, saved.Key);
        using var archivedData = WindowsFileSystem.OpenFile(archive, VersionVault.DataName, WindowsNative.GenericRead, FileShare.Read)!;
        Assert.True(WindowsNative.HasNamedStreams(WindowsNative.CanonicalPath(archivedData)));
        Assert.Equal("incoming", File.ReadAllText(overwritten));
    }

    [Fact]
    public async Task Locked_source_is_retried_and_a_stale_destination_is_kept()
    {
        var (original, backup, state) = Prepare();
        var file = Path.Combine(original.DisplayPath, "copy");
        File.WriteAllText(file, "original");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { Retries = 3 }, 4096);
        var handle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        var unlock = Task.Run(async () => { await Task.Delay(230); handle.Dispose(); });
        var copied = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        await unlock;
        Assert.True(copied.Successful, string.Join("\n", copied.Issues));

        File.SetLastWriteTimeUtc(Path.Combine(backup.DisplayPath, "copy"), DateTime.UtcNow.AddDays(-1));
        session = Compare(original, backup);
        plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        File.WriteAllText(Path.Combine(backup.DisplayPath, "copy"), "changed by another application");
        copied = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.False(copied.Successful);
        Assert.Equal("changed by another application", File.ReadAllText(Path.Combine(backup.DisplayPath, "copy")));
    }

    [Fact]
    public void Long_unicode_paths_remain_ordinary_files()
    {
        var (original, backup, state) = Prepare();
        var longPath = string.Join('\\', Enumerable.Repeat("documents-非常に長いパス", 16));
        Directory.CreateDirectory(Path.Combine(original.DisplayPath, longPath));
        var relative = Path.Combine(longPath, "примеры.txt");
        File.WriteAllText(Path.Combine(original.DisplayPath, relative), "long path");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var report = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join("\n", report.Issues));
        Assert.Equal("long path", File.ReadAllText(Path.Combine(backup.DisplayPath, relative)));
    }

    [Fact]
    public void Replaced_destination_root_wrong_volume_and_overlaps_are_rejected()
    {
        var (original, backup, state) = Prepare();
        Directory.CreateDirectory(Path.Combine(original.DisplayPath, "inside"));
        Assert.Throws<SafetyException>(() => WindowsFileSystem.ValidateRoots(original, disk.Identify(Path.Combine(original.DisplayPath, "inside"))));
        Assert.Throws<SafetyException>(() => WindowsFileSystem.ValidateRoots(original, original));
        Assert.Throws<SafetyException>(() => disk.Resolve(backup.Binding with
            { Volume = backup.Volume with { Serial = unchecked(backup.Volume.Serial + 1) } }));
        File.WriteAllText(Path.Combine(original.DisplayPath, "copy"), "contents");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Directory.Move(backup.DisplayPath, backup.DisplayPath + "-original");
        Directory.CreateDirectory(backup.DisplayPath);
        var result = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(result.Interrupted);
        Assert.Empty(Directory.EnumerateFileSystemEntries(backup.DisplayPath));
    }

    [Fact]
    public async Task Junctions_are_reported_and_a_substituted_destination_parent_is_never_followed()
    {
        var (original, backup, state) = Prepare();
        var outside = Path.Combine(root, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "sentinel"), "untouched");
        var originFolder = Path.Combine(original.DisplayPath, "folder");
        Directory.CreateDirectory(originFolder);
        File.WriteAllText(Path.Combine(originFolder, "candidate"), "new");
        var destinationFolder = Path.Combine(backup.DisplayPath, "folder");
        Directory.CreateDirectory(destinationFolder);
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Directory.Delete(destinationFolder);

        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", destinationFolder, outside })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, output);

        var scan = Compare(original, backup);
        Assert.Equal(1, scan.Summarize()[ComparisonStatus.Conflict]);
        Assert.DoesNotContain(scan.Traverse(), id => scan.Get(id).Name == "sentinel");
        var run = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.False(run.Successful);
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(outside, "sentinel")));
        Assert.False(File.Exists(Path.Combine(outside, "candidate")));
        Directory.Delete(destinationFolder);
    }

    [Fact]
    public void Space_preflight_fails_safely_for_an_impossible_plan()
    {
        var (original, backup, state) = Prepare();
        File.WriteAllText(Path.Combine(original.DisplayPath, "copy"), "contents");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var oversized = PlanBuilder.ArchiveTransfer(plan.Original, plan.Backup, plan.ProfileId, "copy", "copy",
            plan.Operations[0].Original with { Size = disk.Details(backup).AvailableBytes + (1L << 30) }, null, [], new(), 4096);
        var result = new CopyEngine(disk, state.Recovery).Execute(oversized.ApproveArchiveTransfer(), control, new(oversized));
        Assert.True(result.Interrupted);
        Assert.Contains(result.Issues, issue => issue.Message.Contains("at peak", StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(backup.DisplayPath));
    }

    [Fact]
    public void Corrupted_payload_fails_independent_verification()
    {
        using var wrong = new MemoryStream("wrong"u8.ToArray());
        using var truncated = new MemoryStream("right"u8.ToArray());
        Assert.Throws<IOException>(() => CopyEngine.VerifyPayload(wrong, 5, SHA256.HashData("right"u8), control));
        Assert.Throws<IOException>(() => CopyEngine.VerifyPayload(truncated, 6, SHA256.HashData("right"u8), control));
    }

    [Fact]
    public void Recovery_restores_displaced_backup_and_is_idempotent()
    {
        var (_, backup, state) = Prepare();
        var operation = Guid.NewGuid();
        var old = Path.Combine(backup.DisplayPath, "data");
        File.WriteAllText(old, "prior valid backup");
        var record = SimulateInterruptedRename(backup, state, operation);
        Assert.False(File.Exists(old));
        Assert.Equal(1, state.Recovery.Reconcile().Resolved);
        Assert.Equal("prior valid backup", File.ReadAllText(old));
        Assert.False(File.Exists(Path.Combine(backup.DisplayPath, record.TempName)));
        Assert.Equal(0, state.Recovery.Reconcile().Resolved);
    }

    [Fact]
    public void Recovery_preserves_an_unrelated_destination_and_the_displaced_backup()
    {
        var (_, backup, state) = Prepare();
        var old = Path.Combine(backup.DisplayPath, "data");
        File.WriteAllText(old, "prior");
        var record = SimulateInterruptedRename(backup, state, Guid.NewGuid());
        File.WriteAllText(old, "external");
        Assert.Single(state.Recovery.Reconcile().Warnings);
        Assert.Equal("external", File.ReadAllText(old));
        Assert.Equal("prior", File.ReadAllText(Path.Combine(backup.DisplayPath, record.RollbackName)));
        Assert.Single(state.Recovery.Reconcile().Warnings);
    }

    [Fact]
    public void JSON_profile_validation_and_formula_safe_report_exports()
    {
        var (original, backup, state) = Prepare();
        var profile = new Profile { OriginalPath = original.DisplayPath, Destination = backup.Binding, Name = "Saved" };
        state.SaveProfiles([profile]);
        Assert.Equal(profile.Id, Assert.Single(state.LoadProfiles().Value).Id);
        state.SaveSettings(new() { Theme = AppTheme.Dark, PageSize = 250 });
        Assert.Equal(AppTheme.Dark, state.LoadSettings().Value.Theme);
        Assert.Throws<ArgumentException>(() => state.SaveSettings(new() { PageSize = 9999 }));
        var export = Path.Combine(root, "profile.json");
        LocalState.Export(export, profile);
        Assert.NotEqual(profile.Id, LocalState.Import(export).Id);
        File.WriteAllText(Path.Combine(state.DirectoryPath, "profiles.json"), "{ junk");
        Assert.NotNull(state.LoadProfiles().Warning);
        Assert.Empty(state.LoadProfiles().Value);
        Assert.StartsWith("\"'", ReportWriter.EscapeCsv(" =1+2"), StringComparison.Ordinal);
        Assert.Equal("\"a\"\"b\"", ReportWriter.EscapeCsv("a\"b"));
        var data = Path.Combine(original.DisplayPath, "=danger");
        File.WriteAllText(data, "analysis only");
        var session = Compare(original, backup);
        var target = disk.Identify(root);
        ReportWriter.Comparison(target, "export.csv", ReportFormat.Csv, session, CancellationToken.None);
        Assert.Contains("'=danger", File.ReadAllText(Path.Combine(root, "export.csv")), StringComparison.Ordinal);
        Assert.ThrowsAny<IOException>(() => ReportWriter.Comparison(target, "export.csv", ReportFormat.Csv, session, CancellationToken.None));
    }

    private ComparisonSession Compare(Endpoint original, Endpoint backup) =>
        new ComparisonService(disk).Compare(original, backup, new() { Depth = null }, control, new());

    private static ActiveMutation SimulateInterruptedRename(Endpoint backup, LocalState state, Guid operation)
    {
        using var parent = WindowsFileSystem.Pin(backup);
        using var prior = WindowsFileSystem.OpenFile(parent, "data", WindowsNative.GenericRead | WindowsNative.Delete, FileShare.Read)!;
        var record = new ActiveMutation(operation, backup, "data", WindowsNative.Inspect(parent.Handle).Identity,
            RecoveryFile.Capture(WindowsNative.Inspect(prior)));
        File.WriteAllText(Path.Combine(backup.DisplayPath, record.TempName), "staged");
        using var temp = WindowsFileSystem.OpenFile(parent, record.TempName, WindowsNative.GenericRead, FileShare.Read)!;
        record = record with { Stage = MutationStage.Prepared, Temporary = RecoveryFile.Capture(WindowsNative.Inspect(temp)) };
        state.Recovery.Save(record);
        WindowsNative.Rename(prior, parent.Handle, record.RollbackName);
        return record;
    }

    private sealed class CallbackClock : IMonotonicClock
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        public Action? OnRead { get; set; }

        public double Seconds
        {
            get
            {
                OnRead?.Invoke();
                return clock.Elapsed.TotalSeconds;
            }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
