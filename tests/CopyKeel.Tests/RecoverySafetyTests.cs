using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class RecoverySafetyTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"CopyKeel-recovery-{Guid.NewGuid():N}");
    private readonly WindowsFileSystem disk = new();
    private readonly OperationControl control = new(CancellationToken.None);

    [Theory]
    [InlineData("Reserved", false, false)]
    [InlineData("StagingCreated", false, false)]
    [InlineData("Copying", true, false)]
    [InlineData("Verified", true, false)]
    [InlineData("MetadataApplied", true, false)]
    [InlineData("Prepared", false, false)]
    [InlineData("PreviousMoved", false, false)]
    [InlineData("Renamed", true, true)]
    [InlineData("InstalledRecorded", false, true)]
    [InlineData("RollbackDeleted", false, true)]
    [InlineData("BeforeRecordRemoval", false, true)]
    public void Interruption_at_each_replacement_boundary_is_safe(string stage, bool needsReview, bool installed)
    {
        var fixture = Setup();
        Interrupt(fixture, Enum.Parse<CopyCheckpoint>(stage), VerificationMode.Sha256);
        var first = fixture.State.Recovery.Reconcile();
        var second = fixture.State.Recovery.Reconcile();
        Assert.Equal(needsReview ? 0 : 1, first.Resolved);
        Assert.Equal(needsReview ? 1 : 0, first.Warnings.Count);
        Assert.Equal(0, second.Resolved);
        Assert.Equal(first.Warnings.Count, second.Warnings.Count);
        Assert.Equal(installed ? Fixture.Incoming : Fixture.Prior, File.ReadAllText(fixture.Target));
        if (installed && needsReview)
            Assert.Equal(Fixture.Prior, File.ReadAllText(Assert.Single(Directory.GetFiles(fixture.Backup.DisplayPath, ".copykeel-rollback-*"))));
        if (!needsReview)
            Assert.Single(Directory.GetFiles(fixture.Backup.DisplayPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Changed_or_truncated_installation_keeps_the_rollback(bool truncate)
    {
        var fixture = Setup();
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded, VerificationMode.Sha256);
        var changed = truncate ? "x" : new string('x', Fixture.Incoming.Length);
        var timestamp = File.GetLastWriteTimeUtc(fixture.Target);
        File.WriteAllText(fixture.Target, changed);
        File.SetLastWriteTimeUtc(fixture.Target, timestamp);
        Assert.Single(fixture.State.Recovery.Reconcile().Warnings);
        Assert.Equal(changed, File.ReadAllText(fixture.Target));
        Assert.Equal(Fixture.Prior, File.ReadAllText(Assert.Single(Directory.GetFiles(fixture.Backup.DisplayPath, ".copykeel-rollback-*"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_checks_named_streams_before_releasing_the_rollback(bool changeStream)
    {
        var fixture = Setup();
        File.WriteAllText(Path.Combine(fixture.Original.DisplayPath, "file.txt:notes"), "original stream");
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded, VerificationMode.Basic);
        var recordPath = Assert.Single(Directory.GetFiles(Path.Combine(root, "State", "Active"), "*.json"));
        var record = LocalState.ReadJson<ActiveMutation>(recordPath);
        Assert.NotNull(record.StreamsSha256);
        Assert.Equal("original stream", File.ReadAllText(fixture.Target + ":notes"));
        var rollback = Path.Combine(fixture.Backup.DisplayPath, record.RollbackName);
        if (changeStream)
        {
            File.WriteAllText(fixture.Target + ":notes", "modified stream");
            using var parent = WindowsFileSystem.Pin(fixture.Backup);
            using var final = WindowsFileSystem.OpenFile(parent, "file.txt", WindowsNative.GenericRead, FileShare.Read)!;
            fixture.State.Recovery.Save(record with { Installed = RecoveryFile.Capture(WindowsNative.Inspect(final)) });
        }

        var result = fixture.State.Recovery.Reconcile();
        if (changeStream)
        {
            Assert.Contains("alternate data streams failed verification", Assert.Single(result.Warnings), StringComparison.Ordinal);
            Assert.Equal(Fixture.Prior, File.ReadAllText(rollback));
        }
        else
        {
            Assert.Equal(1, result.Resolved);
            Assert.False(File.Exists(rollback));
        }
    }

    [Theory]
    [InlineData(VerificationMode.Basic)]
    [InlineData(VerificationMode.Size)]
    [InlineData(VerificationMode.Sha256)]
    public void Recorded_digest_is_required_even_if_installed_metadata_matches(VerificationMode mode)
    {
        var fixture = Setup();
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded, mode);
        var recordPath = Assert.Single(Directory.GetFiles(Path.Combine(root, "State", "Active"), "*.json"));
        var state = LocalState.ReadJson<ActiveMutation>(recordPath);
        File.WriteAllText(fixture.Target, new string('x', Fixture.Incoming.Length));
        using (var parent = WindowsFileSystem.Pin(fixture.Backup))
        using (var changed = WindowsFileSystem.OpenFile(parent, "file.txt", WindowsNative.GenericRead, FileShare.Read)!)
        {
            // Simulate damage without a detectable metadata difference by refreshing only that evidence.
            state = state with { Installed = RecoveryFile.Capture(WindowsNative.Inspect(changed)) };
            fixture.State.Recovery.Save(state);
        }
        Assert.Contains("SHA-256", Assert.Single(fixture.State.Recovery.Reconcile().Warnings), StringComparison.Ordinal);
        Assert.Equal(Fixture.Prior, File.ReadAllText(Path.Combine(fixture.Backup.DisplayPath, state.RollbackName)));
    }

    [Theory]
    [InlineData(VerificationMode.Basic, true)]
    [InlineData(VerificationMode.Size, true)]
    [InlineData(VerificationMode.Basic, false)]
    [InlineData(VerificationMode.Size, false)]
    [InlineData(VerificationMode.Sha256, false)]
    public void Interrupted_copy_records_sha256_for_replacement_or_full_verification_only(VerificationMode mode, bool replacement)
    {
        var fixture = Setup();
        if (!replacement)
            File.Delete(fixture.Target);
        var timings = new CopyTimings();
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded, mode, timings: timings);

        var recordPath = Assert.Single(Directory.GetFiles(Path.Combine(root, "State", "Active"), "*.json"));
        var state = LocalState.ReadJson<ActiveMutation>(recordPath);
        var original = File.ReadAllBytes(Path.Combine(fixture.Original.DisplayPath, "file.txt"));
        var fullVerification = mode == VerificationMode.Sha256;
        Assert.Equal(replacement || fullVerification ? Convert.ToHexString(SHA256.HashData(original)) : null, state.Sha256);
        var verification = Assert.Single(timings.Snapshot(), timing => timing.Stage == CopyStage.Verification);
        Assert.Equal(fullVerification ? original.LongLength : 0, verification.Bytes);
        Assert.Equal(mode == VerificationMode.Basic ? 0 : 1, verification.Count);

        var initial = fixture.State.Recovery.Reconcile();
        Assert.Equal(1, initial.Resolved);
        Assert.Empty(initial.Warnings);
        Assert.Equal(0, fixture.State.Recovery.Reconcile().Resolved);
        Assert.Equal(Fixture.Incoming, File.ReadAllText(fixture.Target));
        Assert.Single(Directory.GetFiles(fixture.Backup.DisplayPath));
    }

    [Fact]
    public void Installed_file_needing_cleanup_is_committed_and_excluded_from_retry()
    {
        var fixture = Setup();
        var (session, plan) = Plan(fixture, VerificationMode.Size);
        var engine = new CopyEngine(disk, fixture.State.Recovery)
        {
            Checkpoint = (stage, _) =>
            {
                if (stage == CopyCheckpoint.InstalledRecorded)
                {
                    var recordPath = Assert.Single(Directory.GetFiles(Path.Combine(root, "State", "Active"), "*.json"));
                    var state = LocalState.ReadJson<ActiveMutation>(recordPath);
                    File.WriteAllText(Path.Combine(fixture.Backup.DisplayPath, state.TempName), "unrelated staging data");
                    throw new IOException("Simulated cleanup I/O failure");
                }
            }
        };
        var progress = new ProgressTracker(plan);
        var run = engine.Execute(plan.Approve(session), control, progress);
        Assert.Equal(RunStatus.CompletedRecoveryPending, Assert.Single(run.Results));
        Assert.Equal("Recovery required", run.Outcome);
        Assert.False(run.IsRetryable(0));
        Assert.False(run.Successful);
        Assert.Equal((long)Fixture.Incoming.Length, progress.Snapshot().CommittedBytes);
        Assert.Equal(Fixture.Incoming, File.ReadAllText(fixture.Target));
        Assert.Single(fixture.State.Recovery.Reconcile().Warnings);
        Assert.Equal(Fixture.Prior, File.ReadAllText(Assert.Single(Directory.GetFiles(fixture.Backup.DisplayPath, ".copykeel-rollback-*"))));
        Assert.Equal("unrelated staging data", File.ReadAllText(Assert.Single(Directory.GetFiles(fixture.Backup.DisplayPath, ".copykeel-tmp-*"))));
    }

    [Fact]
    public void Simultaneous_copy_worker_recovery_failures_keep_records_and_backups_intact()
    {
        const int workers = 4;
        const string unrelated = "unrelated staging data";
        var fixture = Setup();
        for (var index = 1; index < workers; index++)
        {
            var name = $"file-{index}.txt";
            File.WriteAllText(Path.Combine(fixture.Original.DisplayPath, name), Fixture.Incoming);
            var target = Path.Combine(fixture.Backup.DisplayPath, name);
            File.WriteAllText(target, Fixture.Prior);
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddDays(-1));
        }

        var store = fixture.State.Recovery;
        var activeDirectory = Path.Combine(root, "State", "Active");
        var (session, plan) = Plan(fixture, VerificationMode.Size, workers: workers);
        var installedRecords = new ConcurrentDictionary<Guid, ActiveMutation>();
        using var checkpoint = new Barrier(workers);
        using var injected = new Barrier(workers);
        var engine = new CopyEngine(disk, store)
        {
            Checkpoint = (stage, relative) =>
            {
                if (stage != CopyCheckpoint.InstalledRecorded)
                    return;
                Assert.True(checkpoint.SignalAndWait(TimeSpan.FromSeconds(20)), "Copy workers did not all reach recovery.");
                var record = Assert.Single(ReadRecords(), record => record.RelativePath == relative);
                Assert.True(installedRecords.TryAdd(record.Id, record));
                File.WriteAllText(Path.Combine(fixture.Backup.DisplayPath, record.TempName), unrelated);
                Assert.True(injected.SignalAndWait(TimeSpan.FromSeconds(20)), "Copy workers did not all inject a failure.");
                throw new IOException("Simulated concurrent cleanup failure");
            }
        };

        var report = engine.Execute(plan.Approve(session), control, new ProgressTracker(plan));
        Assert.Equal(workers, report.Results.Length);
        Assert.All(report.Results, status => Assert.Equal(RunStatus.CompletedRecoveryPending, status));
        var retained = ReadRecords();
        Assert.Equal(workers, retained.Length);
        Assert.All(retained, record =>
        {
            Assert.Equal(installedRecords[record.Id], record);
            Assert.Equal(Fixture.Incoming, File.ReadAllText(Path.Combine(fixture.Backup.DisplayPath, record.RelativePath)));
            Assert.Equal(Fixture.Prior, File.ReadAllText(Path.Combine(fixture.Backup.DisplayPath, record.RollbackName)));
            Assert.Equal(unrelated, File.ReadAllText(Path.Combine(fixture.Backup.DisplayPath, record.TempName)));
        });

        // With staging out of the way, simultaneous digest rejections exercise both review caches.
        var rejected = retained.Select(record => record with { Sha256 = new string('0', 64) }).ToArray();
        foreach (var record in rejected)
        {
            File.Delete(Path.Combine(fixture.Backup.DisplayPath, record.TempName));
            store.Save(record);
        }
        using var retry = new Barrier(workers);
        Parallel.ForEach(rejected, new ParallelOptions { MaxDegreeOfParallelism = workers }, record =>
        {
            Assert.True(retry.SignalAndWait(TimeSpan.FromSeconds(20)), "Recovery attempts did not run together.");
            var failure = Assert.Throws<SafetyException>(() => store.ResolveOne(record));
            Assert.Contains("SHA-256", failure.Message, StringComparison.Ordinal);
        });
        Assert.Equal(rejected.OrderBy(record => record.Id), ReadRecords().OrderBy(record => record.Id));
        Assert.All(rejected, record =>
            Assert.Equal(Fixture.Prior, File.ReadAllText(Path.Combine(fixture.Backup.DisplayPath, record.RollbackName))));
        var review = store.Review();
        Assert.Equal(workers, review.Count);
        Assert.All(review, item =>
        {
            Assert.Contains("SHA-256", item.Reason, StringComparison.Ordinal);
            Assert.Contains(RecoveryReviewAction.PreserveConflicts, item.AvailableActions);
        });

        ActiveMutation[] ReadRecords() =>
            Directory.GetFiles(activeDirectory, "*.json").Select(path => LocalState.ReadJson<ActiveMutation>(path)).ToArray();
    }

    [Fact]
    public void Version_survives_interruption_and_in_place_edits_invalidate_selection()
    {
        var fixture = Setup();
        // Ensure distinct creation times even on hosts with a coarse system clock.
        File.SetCreationTimeUtc(fixture.Target, DateTime.UtcNow.AddYears(-1));
        var profile = Interrupt(fixture, CopyCheckpoint.Renamed, VerificationMode.Sha256, preserve: true);
        var recovery = fixture.State.Recovery.Reconcile();
        Assert.Empty(recovery.Warnings);
        Assert.Equal(1, recovery.Resolved);
        Assert.Equal(Fixture.Incoming, File.ReadAllText(fixture.Target));
        var vault = new VersionVault();
        var version = Assert.Single(vault.List(fixture.Backup, profile).Versions);
        using (var archive = VersionVault.PinExisting(fixture.Backup, version.Key))
        {
            var archived = Path.Combine(archive.Canonical, VersionVault.DataName);
            File.WriteAllText(archived, new string('x', Fixture.Prior.Length));
        }
        Assert.Throws<StaleDataException>(() => vault.Remove(fixture.Backup, version));
        Assert.Throws<StaleDataException>(() =>
            vault.PrepareTransfer(fixture.Backup, version, fixture.Backup, "file.txt", true, new()));
        Assert.Single(vault.List(fixture.Backup, profile).Versions);
    }

    [Theory]
    [InlineData("unrelated creation time")]
    [InlineData("unrelated file ID")]
    [InlineData("different contents")]
    public void Versioned_interruption_still_requires_the_prepared_file_and_digest(string change)
    {
        var fixture = Setup();
        var priorTime = DateTime.UtcNow.AddYears(-1);
        File.SetCreationTimeUtc(fixture.Target, priorTime);
        var profile = Interrupt(fixture, CopyCheckpoint.Renamed, VerificationMode.Size, preserve: true);
        var written = File.GetLastWriteTimeUtc(fixture.Target);
        var incoming = Fixture.Incoming;
        if (change == "unrelated file ID")
        {
            File.Move(fixture.Target, Path.Combine(fixture.Backup.DisplayPath, "installed.txt"));
            File.WriteAllText(fixture.Target, incoming);
        }
        if (change == "different contents")
        {
            incoming = new string('x', incoming.Length);
            File.WriteAllText(fixture.Target, incoming);
        }
        File.SetCreationTimeUtc(fixture.Target, change == "unrelated creation time" ? priorTime.AddDays(1) : priorTime);
        File.SetLastWriteTimeUtc(fixture.Target, written);
        var result = fixture.State.Recovery.Reconcile();
        var warning = Assert.Single(result.Warnings);
        if (change == "different contents")
            Assert.Contains("SHA-256", warning);
        Assert.Equal(0, result.Resolved);
        Assert.Equal(incoming, File.ReadAllText(fixture.Target));
        var version = Assert.Single(new VersionVault().List(fixture.Backup, profile).Versions);
        using var archive = VersionVault.PinExisting(fixture.Backup, version.Key);
        Assert.Equal(Fixture.Prior, File.ReadAllText(Path.Combine(archive.Canonical, VersionVault.DataName)));
        Assert.Single(fixture.State.Recovery.Review(CancellationToken.None));
    }

    [Fact]
    public void Directory_metadata_failure_does_not_hide_behind_success_or_become_a_creation_retry()
    {
        var fixture = Setup();
        Directory.CreateDirectory(Path.Combine(fixture.Original.DisplayPath, "new-directory"));
        var (session, plan) = Plan(fixture, VerificationMode.Basic);
        var engine = new CopyEngine(disk, fixture.State.Recovery)
        {
            Checkpoint = (stage, _) =>
            {
                if (stage == CopyCheckpoint.BeforeDirectoryMetadata)
                    throw new UnauthorizedAccessException("Simulated attribute denial");
            }
        };
        var report = engine.Execute(plan.Approve(session), control, new ProgressTracker(plan));
        Assert.False(report.Successful);
        var index = Assert.Single(report.CreatedDirectories).Key;
        Assert.Equal(RunStatus.IncompleteMetadata, report.Results[index]);
        Assert.False(report.IsRetryable(index));
        Assert.True(Directory.Exists(Path.Combine(fixture.Backup.DisplayPath, "new-directory")));
        var bounded = report with { Issues = ImmutableArray<RunIssue>.Empty, OmittedIssues = 1, Results = [RunStatus.Completed] };
        Assert.False(bounded.Successful);
    }

    [Fact]
    public void Dry_run_and_report_export_leave_original_and_backup_data_unchanged()
    {
        var fixture = Setup();
        File.WriteAllText(fixture.Target + ":tag", "private stream");
        File.SetLastWriteTimeUtc(fixture.Target, DateTime.UtcNow.AddDays(-1));
        var before = File.GetLastWriteTimeUtc(fixture.Target);
        var (session, plan) = Plan(fixture, VerificationMode.Basic);
        var result = new CopyEngine(disk, fixture.State.Recovery).DryRun(plan, control, new ProgressTracker());
        Assert.False(result.Successful);
        Assert.Contains(result.Issues, issue => issue.Message.Contains("alternate data streams", StringComparison.Ordinal));
        Assert.Equal(Fixture.Prior, File.ReadAllText(fixture.Target));
        Assert.Equal(before, File.GetLastWriteTimeUtc(fixture.Target));
        Assert.Equal("private stream", File.ReadAllText(fixture.Target + ":tag"));
        Assert.Single(Directory.GetFiles(fixture.Backup.DisplayPath));
        Assert.Throws<SafetyException>(() => ReportWriter.Comparison(fixture.Original, "report.csv",
            ReportFormat.Csv, session, CancellationToken.None));
    }

    private Fixture Setup()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "Original")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        File.WriteAllText(Path.Combine(source, "file.txt"), Fixture.Incoming);
        var path = Path.Combine(target, "file.txt");
        File.WriteAllText(path, Fixture.Prior);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        return new(disk.Identify(source), disk.Identify(target), new LocalState(Path.Combine(root, "State")), path);
    }

    private (ComparisonSession Session, SyncPlan Plan) Plan(Fixture fixture, VerificationMode mode, bool preserve = false,
        int workers = 1)
    {
        var session = new ComparisonService(disk).Compare(fixture.Original, fixture.Backup, new(), control, new());
        return (session, PlanBuilder.Build(session, Guid.NewGuid(), new()
        {
            Verification = mode, PreserveVersions = preserve, Workers = workers
        }, 4096));
    }

    private Guid Interrupt(Fixture fixture, CopyCheckpoint step, VerificationMode mode, bool preserve = false, CopyTimings? timings = null)
    {
        var (session, plan) = Plan(fixture, mode, preserve);
        var engine = new CopyEngine(disk, fixture.State.Recovery, timings)
        {
            Checkpoint = (stage, _) =>
            {
                if (stage == step)
                    throw new SimulatedInterruption();
            }
        };
        var failure = Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new ProgressTracker(plan)));
        Assert.IsType<SimulatedInterruption>(Assert.Single(failure.Flatten().InnerExceptions));
        return plan.ProfileId;
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed class SimulatedInterruption : Exception;

    private sealed record Fixture(Endpoint Original, Endpoint Backup, LocalState State, string Target)
    {
        internal const string Prior = "trusted file";
        internal const string Incoming = "updated file contents";
    }
}
