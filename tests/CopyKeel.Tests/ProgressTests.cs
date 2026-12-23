using System.Collections.Immutable;
using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed class ProgressTests
{
    [Fact]
    public void Discovery_does_not_guess_workload_or_completion()
    {
        var clock = new Clock();
        var tracker = new ProgressTracker(clock: clock);
        tracker.Observe(OperationPhase.Enumerating, "Photos");
        tracker.AddDiscovered(156_000);
        tracker.AddCompared(120_000);
        clock.Advance(8);
        var result = tracker.Snapshot();
        Assert.Equal(156_000, result.Discovered);
        Assert.Null(result.EstimatedWorkProgress);
        Assert.Equal(EtaConfidence.Unknown, result.Eta.Confidence);
        Assert.True(result.Stalled);
    }

    [Fact]
    public void Cleanup_activity_keeps_the_run_live_without_assuming_a_directory_size()
    {
        var plan = Plan(50, _ => 4_000_000);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var i = 0; i < 10; i++)
            Work(plan, tracker, clock, i, 5_000_000, 0.01);
        Assert.NotNull(tracker.Snapshot().Eta.Maximum);
        tracker.Begin(10, plan.Operations[10]);
        tracker.Stage(10, OperationPhase.Cleanup);
        tracker.CleanupActivity(10, false);
        for (var i = 1; i <= 12; i++)
        {
            clock.Advance(2);
            tracker.CleanupActivity(10, true);
            var snapshot = tracker.Snapshot();
            Assert.True(snapshot.RemovingDisplacedItems);
            Assert.False(snapshot.Stalled);
            Assert.Null(snapshot.Eta.Maximum);
            Assert.Equal(i, snapshot.RemovedItems);
            Assert.Equal(10, snapshot.CommittedFiles);
        }
        clock.Advance(5);
        Assert.True(tracker.Snapshot().Stalled);
        tracker.Complete(10, OperationOutcome.CommittedWithIssues);
        Assert.False(tracker.Snapshot().RemovingDisplacedItems);
        Assert.Equal(11, tracker.Snapshot().CommittedFiles);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(4096, 1)]
    [InlineData(4097, 2)]
    [InlineData(65536, 2)]
    [InlineData(1048576, 3)]
    [InlineData(16777216, 4)]
    [InlineData(268435456, 5)]
    [InlineData(1073741824, 6)]
    [InlineData(1073741825, 7)]
    public void Buckets_are_non_overlapping(long bytes, int bucket) => Assert.Equal(bucket, ProgressTracker.Bucket(bytes));

    [Fact]
    public void Successful_displaced_folder_cleanup_does_not_inflate_following_replacements()
    {
        var basis = Plan(501, _ => 0);
        var operations = basis.Operations.Select((op, index) => index == 0
            ? op with
            {
                Type = OperationType.UpdateFile,
                Original = new(0, 0, FileAttributes.Directory | FileAttributes.ReparsePoint,
                    new(SymbolicLinkStamp.WindowsTag, new string('A', 64))),
                ExpectedBackup = new(0, 0, FileAttributes.Directory),
                Keep = new(Guid.NewGuid(), new(1, 2), RemoveAfterInstall: true)
            }
            : op with { Type = OperationType.UpdateFile, ExpectedBackup = op.Original }).ToImmutableArray();
        var plan = new SyncPlan(Guid.Empty, 1, Guid.Empty, basis.Original, basis.Backup, basis.Options,
            operations, basis.Summary);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        tracker.Begin(0, operations[0]);
        clock.Advance(0.02);
        tracker.Stage(0, OperationPhase.Cleanup);
        clock.Advance(0.03);
        tracker.Record(OperationPhase.Cleanup, 0, 0.03);
        tracker.CleanupActivity(0, false);
        for (var i = 0; i < 100; i++)
        {
            clock.Advance(2);
            tracker.CleanupActivity(0, true);
        }
        tracker.Complete(0, OperationOutcome.Completed);
        for (var i = 1; i <= 100; i++)
        {
            tracker.Begin(i, operations[i]);
            clock.Advance(0.02);
            tracker.Record(OperationPhase.Setup, 0, 0.02);
            tracker.Stage(i, OperationPhase.Cleanup);
            clock.Advance(0.03);
            tracker.Record(OperationPhase.Cleanup, 0, 0.03);
            tracker.Complete(i, OperationOutcome.Completed);
        }
        var result = tracker.Snapshot();
        Assert.Equal(101, result.CommittedFiles);
        Assert.Equal(100, result.RemovedItems);
        Assert.Equal(205.05, result.ActiveElapsed.TotalSeconds, 5);
        Assert.Equal(result.ActiveElapsed, result.WallElapsed);
        Assert.InRange(Midpoint(result), 18, 22);
    }

    [Fact]
    public void Mixed_cache_slowdown_stabilizes_within_fifteen_seconds_at_benchmark_cadence()
    {
        var plan = Plan(1, _ => 0);
        var result = Benchmarks.EtaScenario.MixedSlowdown(plan.Original, plan.Backup);
        Assert.Equal(148, result.Observations);
        Assert.InRange(result.First!.Value, 1.5, 2);
        Assert.InRange(result.MedianError, 0, 0.06);
        Assert.InRange(result.Coverage, 0.79, 1);
        Assert.InRange(result.Stabilized!.Value, 0, 15);
    }

    [Fact]
    public void A_change_in_tiny_file_sizes_does_not_scale_open_latency_by_each_byte()
    {
        var plan = Plan(1, _ => 0);
        Assert.InRange(Benchmarks.EtaScenario.TinyFileShift(plan.Original, plan.Backup), 0, 0.10);
    }

    [Fact]
    public void Verified_queue_retains_confirmed_throughput_between_copy_and_verification()
    {
        var plan = Plan(1, _ => 0);
        var result = Benchmarks.EtaScenario.VerifiedQueue(plan.Original, plan.Backup);
        Assert.InRange(result.WorstError, 0, 0.15);
        Assert.InRange(result.Jump, 1, 1.15);
        Assert.Equal(0, result.Dropouts);
    }

    [Fact]
    public void Serial_directory_preparation_does_not_predict_file_speed_or_reduce_parallelism()
    {
        var basis = Plan(24, _ => 800_000_000, VerificationMode.Basic, workers: 4);
        var operations = basis.Operations.Select((op, i) => i < 12 ? op with
        {
            Type = OperationType.CreateDirectory, Original = new(0, 0, FileAttributes.Directory)
        } : op).ToImmutableArray();
        var plan = new SyncPlan(Guid.Empty, 1, Guid.Empty, basis.Original, basis.Backup, basis.Options,
            operations, new(12, 12, 0, new(12 * 800_000_000L, 0, 0, 0), false, []));
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var i = 0; i < 12; i++)
        {
            tracker.Begin(i, operations[i]);
            clock.Advance(2);
            tracker.Record(OperationPhase.DirectoryCreation, 0, 2);
            tracker.Complete(i, OperationOutcome.Completed);
            Assert.Null(tracker.Snapshot().Eta.Expected);
        }
        for (var i = 12; i < 16; i++)
        {
            tracker.Begin(i, operations[i]);
            tracker.Stage(i, OperationPhase.Copying);
        }
        for (var second = 0; second < 8; second++)
        {
            clock.Advance(1);
            for (var i = 12; i < 16; i++)
                tracker.Transfer(i, 40_000_000);
            _ = tracker.Snapshot();
        }
        // Three groups of four 20-second transfers, eight seconds into the first group.
        Assert.InRange(Midpoint(tracker.Snapshot()), 48, 56);
    }

    [Fact]
    public void Long_flush_of_a_large_file_is_not_charged_to_every_unseen_small_file()
    {
        var plan = Plan(10008, i => i < 8 ? 1_500_000_000 : 4096, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var i = 0; i < 8; i++)
        {
            Work(plan, tracker, clock, i, 250_000_000, 4);
            _ = tracker.Snapshot();
        }
        // There is no small-file timing yet. A bulk cache drain cannot be used as a
        // per-file latency sample for 10,000 tiny files.
        Assert.InRange(Midpoint(tracker.Snapshot()), 1, 1000);
    }

    [Fact]
    public void Directory_only_work_has_a_remaining_estimate_until_metadata_finishes()
    {
        var basis = Plan(1000, _ => 0);
        var directories = basis.Operations.Select(op => op with
        {
            Type = OperationType.CreateDirectory, Original = new(0, 0, FileAttributes.Directory)
        }).ToImmutableArray();
        var plan = new SyncPlan(Guid.Empty, 1, Guid.Empty, basis.Original, basis.Backup, basis.Options,
            directories, new(0, 1000, 0, default, false, []));
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var i = 0; i < directories.Length; i++)
        {
            tracker.Begin(i, directories[i]);
            clock.Advance(0.02);
            tracker.Record(OperationPhase.DirectoryCreation, 0, 0.02);
            tracker.Complete(i, OperationOutcome.Completed);
            if (i == 499) Assert.InRange(Midpoint(tracker.Snapshot()), 12, 15);
        }
        tracker.Observe(OperationPhase.Finalizing, "folders");
        for (var i = 0; i < 500; i++)
        {
            clock.Advance(0.007);
            tracker.Record(OperationPhase.Finalizing, 0, 0.007);
            tracker.CompleteDirectoryMetadata();
        }
        Assert.InRange(Midpoint(tracker.Snapshot()), 3.5, 4);
    }

    [Fact]
    public void Isolated_flush_delay_does_not_multiply_a_one_off_wait_over_the_queue()
    {
        var plan = Plan(10_000, _ => 4096, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var i = 0; i < 200; i++)
            Work(plan, tracker, clock, i, 80_000_000, 0.010);
        var steady = Midpoint(tracker.Snapshot());
        Work(plan, tracker, clock, 200, 80_000_000, 8);
        Assert.InRange(Midpoint(tracker.Snapshot()), steady * 0.95, steady * 1.2);
    }

    [Fact]
    public void Sustained_change_in_per_file_overhead_is_reflected_in_both_directions()
    {
        var plan = Plan(10_000, _ => 4096, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var i = 0; i < 200; i++)
            Work(plan, tracker, clock, i, 80_000_000, 0.010);
        for (var i = 200; i < 224; i++)
            Work(plan, tracker, clock, i, 80_000_000, 0.240);
        var slow = (10_000 - 224) * 0.247;
        Assert.InRange(Midpoint(tracker.Snapshot()), slow * 0.8, slow * 1.2);
        for (var i = 224; i < 424; i++)
            Work(plan, tracker, clock, i, 80_000_000, 0.010);
        var fast = (10_000 - 424) * 0.017;
        Assert.InRange(Midpoint(tracker.Snapshot()), fast * 0.8, fast * 1.2);
    }

    [Fact]
    public void One_slow_transfer_among_many_fast_files_does_not_reprice_the_queue()
    {
        const int count = 500;
        const long size = 16L << 20;
        const int rate = 80 << 20;
        const double flush = 0.01;
        var plan = Plan(count, _ => size, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 64; index++)
            Work(plan, tracker, clock, index, rate, flush);
        var steady = Midpoint(tracker.Snapshot());
        Work(plan, tracker, clock, 64, rate / 25d, flush);
        Assert.InRange(Midpoint(tracker.Snapshot()), steady * 0.95, steady * 1.20);
        for (var index = 65; index < 75; index++)
            Work(plan, tracker, clock, index, rate, flush);
        Assert.InRange(Midpoint(tracker.Snapshot()), steady * 0.9, steady * 1.1);
    }

    [Fact]
    public void Queue_retains_overhead_between_measured_transfer_and_next_phase()
    {
        var plan = Plan(200, _ => 4096, VerificationMode.Basic, workers: 2);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 100; index += 2)
        {
            for (var i = index; i <= index + 1; i++)
            {
                tracker.Begin(i, plan.Operations[i]);
                tracker.Record(OperationPhase.Setup, 4096, 0.003);
            }
            clock.Advance(0.003);
            tracker.Stage(index, OperationPhase.Copying);
            tracker.Stage(index + 1, OperationPhase.Copying);
            clock.Advance(0.01);
            tracker.Transfer(index, 4096);
            tracker.Transfer(index + 1, 4096);
            tracker.Record(OperationPhase.Copying, 4096, 0.01, 4096, index);
            tracker.Record(OperationPhase.Copying, 4096, 0.01, 4096, index + 1);
            clock.Advance(0.04); // Unmeasured validation before entering the next stage.
            tracker.Complete(index, OperationOutcome.Completed);
            tracker.Complete(index + 1, OperationOutcome.Completed);
        }
        var remaining = 50 * 0.053;
        Assert.InRange(Midpoint(tracker.Snapshot()), remaining * 0.90, remaining * 1.15);
    }

    [Fact]
    public void Millions_of_small_files_are_estimated_by_per_file_cost()
    {
        const int total = 1_000_000;
        var plan = Plan(total, _ => 3072);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 500; index++)
            Work(plan, tracker, clock, index, 160 * 1024 * 1024, 0.020);
        var estimate = tracker.Snapshot().Eta;
        var expected = (total - 500) * 0.027;
        Assert.NotEqual(EtaConfidence.Unknown, estimate.Confidence);
        Assert.InRange(estimate.Maximum!.Value.TotalSeconds, expected * 0.85, expected * 1.8);
        Assert.True(estimate.Minimum!.Value.TotalSeconds < expected);
    }

    [Fact]
    public void Empty_and_mixed_files_keep_eta_finite_and_include_hashing()
    {
        const int count = 1_400;
        var sizes = (int i) => i % 5 == 0 ? 0 : i % 5 == 1 ? 256 : 6_000_000;
        var plan = Plan(count, i => sizes(i), VerificationMode.Sha256);
        var plain = Plan(count, i => sizes(i), VerificationMode.Basic);
        var a = new Clock();
        var b = new Clock();
        var hash = new ProgressTracker(plan, a);
        var basic = new ProgressTracker(plain, b);
        for (var index = 0; index < 200; index++)
        {
            Work(plan, hash, a, index, 45_000_000, 0.012);
            Work(plain, basic, b, index, 45_000_000, 0.012);
        }
        var verified = hash.Snapshot();
        Assert.True(verified.Eta.Maximum > basic.Snapshot().Eta.Maximum);
        Assert.Equal(Enumerable.Range(0, 200).Sum(i => (long)sizes(i)), verified.VerifiedBytes);
        Assert.True(verified.EstimatedWorkProgress is >= 0 and < 1);
    }

    [Fact]
    public void Sustained_slowdown_increases_the_remaining_estimate_then_converges()
    {
        var plan = Plan(35, _ => 150_000_000);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 8; index++)
        {
            Work(plan, tracker, clock, index, 500_000_000, 0.01);
            _ = tracker.Snapshot();
        }
        var fast = tracker.Snapshot().Eta.Maximum;
        Assert.NotNull(fast);
        for (var index = 8; index < 17; index++)
        {
            Work(plan, tracker, clock, index, 20_000_000 + (17 - index) * 750_000, 0.75);
            _ = tracker.Snapshot();
        }
        var slower = tracker.Snapshot().Eta;
        Assert.True(slower.Maximum > fast * 2);
        Assert.InRange(slower.Maximum!.Value.TotalSeconds, 120, 350);
        Assert.True(double.IsFinite(slower.Maximum.Value.TotalSeconds));
    }

    [Fact]
    public void Few_large_files_have_inflight_estimates_only_after_observations()
    {
        var plan = Plan(2, _ => 850_000_000);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        tracker.Begin(0, plan.Operations[0]);
        tracker.Stage(0, OperationPhase.Copying);
        Assert.Equal(EtaConfidence.Unknown, tracker.Snapshot().Eta.Confidence);
        for (var index = 0; index < 8; index++)
        {
            clock.Advance(0.55);
            tracker.Transfer(0, 34_000_000);
            _ = tracker.Snapshot();
        }
        Assert.NotEqual(EtaConfidence.Unknown, tracker.Snapshot().Eta.Confidence);
        Assert.InRange(tracker.Snapshot().Eta.Maximum!.Value.TotalSeconds, 12, 90);
        Assert.Equal(272_000_000, tracker.Snapshot().CurrentBytes);
    }

    [Fact]
    public void Stalls_and_retries_keep_exact_counters_and_finish_boundaries()
    {
        var plan = Plan(6, _ => 10_000_000, VerificationMode.Sha256);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 4; index++)
            Work(plan, tracker, clock, index, 12_000_000, 0.025);
        tracker.Begin(4, plan.Operations[4]);
        tracker.Stage(4, OperationPhase.Copying);
        tracker.Transfer(4, 5_000_000);
        clock.Advance(10);
        Assert.True(tracker.Snapshot().Stalled);
        tracker.Retrying(4, TimeSpan.FromMilliseconds(150));
        clock.Advance(0.15);
        tracker.Stage(4, OperationPhase.Copying);
        tracker.Transfer(4, 10_000_000);
        tracker.Complete(4, OperationOutcome.Completed);
        tracker.Begin(5, plan.Operations[5]);
        tracker.Complete(5, OperationOutcome.Failed);
        tracker.Observe(OperationPhase.Finalizing, "");
        Assert.True(tracker.Snapshot().EstimatedWorkProgress is null or < 1);
        tracker.Finish(true);
        var end = tracker.Snapshot();
        Assert.Equal(55_000_000, end.TransferredBytes);
        Assert.Equal(50_000_000, end.CommittedBytes);
        Assert.Equal(1, end.Failed);
        Assert.Equal(OperationPhase.Error, end.Phase);
        Assert.True(end.EstimatedWorkProgress is null or < 1);
        clock.Advance(10);
        tracker.Finish(true);
        Assert.Same(end, tracker.Snapshot());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(24)]
    public void Single_large_file_eta_tracks_a_mid_file_slowdown_after_fast_samples(int earlierFiles)
    {
        const long size = 8_000_000_000;
        var plan = Plan(earlierFiles + 1, index => index < earlierFiles ? 1_500_000_000 : size,
            VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < earlierFiles; index++)
        {
            Work(plan, tracker, clock, index, 500_000_000, 0.008);
            _ = tracker.Snapshot();
        }
        tracker.Begin(earlierFiles, plan.Operations[earlierFiles]);
        tracker.Stage(earlierFiles, OperationPhase.Copying);
        for (var index = 0; index < 8; index++)
            Transfer(500_000_000);
        var before = tracker.Snapshot();
        for (var index = 0; index < 9; index++)
            Transfer(80_000_000);
        var after = tracker.Snapshot();
        var actualRemaining = (size - after.CurrentBytes) / 80_000_000d;
        Assert.True(after.Eta.Maximum > before.Eta.Maximum * 2.5);
        Assert.InRange(actualRemaining, after.Eta.Minimum!.Value.TotalSeconds, after.Eta.Maximum!.Value.TotalSeconds);
        Assert.InRange(Midpoint(after), actualRemaining * 0.75, actualRemaining * 1.3);
        Assert.Equal(earlierFiles * 1_500_000_000L, after.CommittedBytes);
        Assert.Equal(after.CurrentBytes, after.CachePendingBytes);

        clock.Advance(25);
        var stalled = tracker.Snapshot();
        Assert.True(stalled.Stalled);
        Assert.Equal(0, stalled.InstantBytesPerSecond);
        Assert.True(stalled.Eta.Maximum > after.Eta.Maximum);
        Assert.Equal(after.CurrentBytes, stalled.CurrentBytes);
        Assert.Equal(after.EstimatedWorkProgress, stalled.EstimatedWorkProgress);

        void Transfer(int bytes)
        {
            clock.Advance(1);
            tracker.Transfer(earlierFiles, bytes);
            _ = tracker.Snapshot();
        }
    }

    [Fact]
    public void Verification_models_live_read_slowdown_separately_from_cached_writes_and_flush()
    {
        const long size = 6_000_000_000;
        var plan = Plan(1, _ => size, VerificationMode.Sha256);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        tracker.Begin(0, plan.Operations[0]);
        tracker.Stage(0, OperationPhase.Copying);
        for (var index = 0; index < 12; index++)
        {
            clock.Advance(1);
            tracker.Transfer(0, 500_000_000);
            _ = tracker.Snapshot();
        }
        tracker.Record(OperationPhase.Copying, size, 12, size);
        tracker.Stage(0, OperationPhase.Verifying);
        for (var index = 0; index < 7; index++)
            Verify(400_000_000);
        var before = tracker.Snapshot();
        for (var index = 0; index < 10; index++)
            Verify(70_000_000);
        var after = tracker.Snapshot();
        var actualRemaining = (size - after.VerifiedBytes) / 70_000_000d;
        Assert.Equal(70_000_000, after.VerifyBytesPerSecond);
        Assert.InRange(after.SmoothedBytesPerSecond, 495_000_000, 505_000_000);
        Assert.True(after.Eta.Maximum > before.Eta.Maximum * 2);
        Assert.InRange(actualRemaining, after.Eta.Minimum!.Value.TotalSeconds, after.Eta.Maximum!.Value.TotalSeconds);

        tracker.Stage(0, OperationPhase.Flushing);
        clock.Advance(20);
        var waiting = tracker.Snapshot();
        Assert.True(waiting.Stalled);
        Assert.Equal(size, waiting.CachePendingBytes);
        Assert.Equal(0, waiting.CommittedBytes);
        tracker.MarkFlushed(0);
        Assert.Equal(0, tracker.Snapshot().CachePendingBytes);
        tracker.Complete(0, OperationOutcome.CommittedWithIssues);
        tracker.Finish(false);
        Assert.Equal(size, tracker.Snapshot().CommittedBytes);
        Assert.Equal(OperationPhase.Error, tracker.Snapshot().Phase);

        void Verify(int bytes)
        {
            clock.Advance(1);
            tracker.VerifyBytes(0, bytes);
            _ = tracker.Snapshot();
        }
    }

    [Fact]
    public void Parallel_copy_uses_observed_aggregate_bandwidth_when_workers_share_storage()
    {
        const double bytesPerWorkerPerSecond = 60_000_000;
        const long size = 1_200_000_000;
        var plan = Plan(2, _ => size, VerificationMode.Basic, workers: 2);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 2; index++)
        {
            tracker.Begin(index, plan.Operations[index]);
            tracker.Stage(index, OperationPhase.Copying);
        }
        for (var second = 0; second < 8; second++)
        {
            clock.Advance(1);
            tracker.Transfer(0, (int)bytesPerWorkerPerSecond);
            tracker.Transfer(1, (int)bytesPerWorkerPerSecond);
            _ = tracker.Snapshot();
        }
        var result = tracker.Snapshot();
        var actual = (size - result.CurrentBytes) / bytesPerWorkerPerSecond;
        Assert.InRange(Midpoint(result), actual * 0.85, actual * 1.2);
        Assert.Equal(bytesPerWorkerPerSecond * 2, result.InstantBytesPerSecond);
    }

    [Fact]
    public void Mixed_sizes_learn_per_file_overhead_and_bulk_speed_for_unseen_large_files()
    {
        const long mib = 1_048_576;
        const double rate = 80 * mib;
        const int observed = 82;
        var plan = Plan(92, index => index < 80 ? 4096 : index < observed ? 8 * mib : 512 * mib, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < observed; index++)
        {
            var operation = plan.Operations[index];
            tracker.Begin(index, operation);
            Step(OperationPhase.Setup, 0.003);
            tracker.Stage(index, OperationPhase.Copying);
            tracker.Transfer(index, checked((int)operation.Size));
            Step(OperationPhase.Copying, 0.003 + operation.Size / rate, operation.Size);
            Step(OperationPhase.Metadata, 0.001);
            Step(OperationPhase.Flushing, 0.004);
            Step(OperationPhase.Committing, 0.003);
            Step(OperationPhase.Cleanup, 0.002);
            tracker.Complete(index, OperationOutcome.Completed);

            void Step(OperationPhase phase, double duration, long bytes = 0)
            {
                tracker.Stage(index, phase);
                clock.Advance(duration);
                tracker.Record(phase, operation.Size, duration, bytes);
            }
        }

        var actual = 10 * (512 * mib / rate + 0.016);
        // Substantial per-file I/O overhead on 4 KiB files must not be multiplied by each large file's bytes.
        Assert.InRange(Midpoint(tracker.Snapshot()), actual * 0.90, actual * 1.15);
    }

    [Fact]
    public void A_lone_large_file_sets_the_minimum_remaining_parallel_work()
    {
        const long size = 1_500_000_000;
        const int rate = 100_000_000;
        var plan = Plan(2, index => index == 0 ? size : 4096, VerificationMode.Basic, workers: 2);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        tracker.Begin(0, plan.Operations[0]);
        tracker.Stage(0, OperationPhase.Copying);
        tracker.Begin(1, plan.Operations[1]);
        tracker.Stage(1, OperationPhase.Flushing);
        for (var second = 0; second < 6; second++)
        {
            clock.Advance(1);
            tracker.Transfer(0, rate);
            _ = tracker.Snapshot();
        }
        var snapshot = tracker.Snapshot();
        var actual = (size - snapshot.CurrentBytes) / (double)rate;
        Assert.InRange(Midpoint(snapshot), actual, actual * 1.40);
    }

    [Fact]
    public void Waiting_large_files_inherit_a_confirmed_live_slowdown()
    {
        const long size = 1_500_000_000;
        const int fast = 500_000_000;
        const int slow = 80_000_000;
        var plan = Plan(29, _ => size, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 24; index++)
        {
            Work(plan, tracker, clock, index, fast, 0.008);
            _ = tracker.Snapshot();
        }
        tracker.Begin(24, plan.Operations[24]);
        tracker.Stage(24, OperationPhase.Copying);
        for (var second = 0; second < 9; second++)
        {
            clock.Advance(1);
            tracker.Transfer(24, slow);
            _ = tracker.Snapshot();
        }
        var snapshot = tracker.Snapshot();
        var actual = (5 * size - snapshot.CurrentBytes) / (double)slow;
        Assert.InRange(Midpoint(snapshot), actual * 0.72, actual * 1.25);
    }

    [Fact]
    public void Completed_file_times_adapt_to_overhead_missing_from_stage_measurements()
    {
        var plan = Plan(200, _ => 0, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 100; index++)
        {
            tracker.Begin(index, plan.Operations[index]);
            clock.Advance(0.003);
            tracker.Record(OperationPhase.Setup, 0, 0.003);
            tracker.Stage(index, OperationPhase.Committing);
            clock.Advance(0.047);
            tracker.Record(OperationPhase.Committing, 0, 0.003);
            tracker.Complete(index, OperationOutcome.Completed);
        }
        Assert.InRange(Midpoint(tracker.Snapshot()), 4.0, 5.5);
    }

    [Fact]
    public void Repeated_slow_disk_operations_contribute_their_full_cost_to_the_queue_estimate()
    {
        var plan = Plan(200, _ => 0, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 100; index++)
        {
            tracker.Begin(index, plan.Operations[index]);
            clock.Advance(0.002);
            tracker.Record(OperationPhase.Setup, 0, 0.002);
            tracker.Stage(index, OperationPhase.Flushing);
            var duration = index % 10 == 9 ? 0.22 : 0.003;
            clock.Advance(duration);
            tracker.Record(OperationPhase.Flushing, 0, duration);
            tracker.Complete(index, OperationOutcome.Completed);
        }
        var actual = 90 * 0.005 + 10 * 0.222;
        Assert.InRange(Midpoint(tracker.Snapshot()), actual * 0.80, actual * 1.2);
    }

    [Fact]
    public void Sparse_file_estimate_uses_processed_bytes_while_write_counters_stay_exact()
    {
        const long size = 1_000_000_000;
        const int rate = 100_000_000;
        var plan = Plan(1, _ => size, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        tracker.Begin(0, plan.Operations[0]);
        tracker.Stage(0, OperationPhase.Copying);
        for (var second = 0; second < 5; second++)
        {
            clock.Advance(1);
            tracker.Transfer(0, rate, 0);
            _ = tracker.Snapshot();
        }
        var snapshot = tracker.Snapshot();
        Assert.Equal(0, snapshot.TransferredBytes);
        Assert.Equal(0, snapshot.SmoothedBytesPerSecond);
        Assert.Equal(5L * rate, snapshot.CurrentBytes);
        Assert.InRange(Midpoint(snapshot), 4, 7);
    }

    [Fact]
    public void Durable_cleanup_cost_contributes_to_small_file_estimates()
    {
        var plan = Plan(200, _ => 0, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 100; index++)
        {
            tracker.Begin(index, plan.Operations[index]);
            Step(OperationPhase.Setup, 0.003);
            Step(OperationPhase.Metadata, 0.001);
            Step(OperationPhase.Flushing, 0.005);
            Step(OperationPhase.Committing, 0.003);
            Step(OperationPhase.Cleanup, 0.04);
            tracker.Complete(index, OperationOutcome.Completed);

            void Step(OperationPhase phase, double duration)
            {
                tracker.Stage(index, phase);
                clock.Advance(duration);
                tracker.Record(phase, 0, duration);
            }
        }
        Assert.InRange(Midpoint(tracker.Snapshot()), 5.1, 5.6);
    }

    [Fact]
    public void One_slow_worker_does_not_report_a_stall_while_another_worker_is_copying()
    {
        var plan = Plan(2, _ => 10_000_000, workers: 2);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        tracker.Begin(0, plan.Operations[0]);
        tracker.Stage(0, OperationPhase.Flushing);
        tracker.Begin(1, plan.Operations[1]);
        tracker.Stage(1, OperationPhase.Copying);

        clock.Advance(8);
        tracker.Transfer(1, 1_000_000);
        Assert.False(tracker.Snapshot().Stalled);

        clock.Advance(5);
        Assert.True(tracker.Snapshot().Stalled);
    }

    [Fact]
    public void Slow_flushes_increase_eta_without_reducing_measured_copy_bandwidth()
    {
        var plan = Plan(120, _ => 2_000_000, VerificationMode.Basic);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < 30; index++)
        {
            Work(plan, tracker, clock, index, 200_000_000, 0.06);
            _ = tracker.Snapshot();
        }
        var before = tracker.Snapshot();
        for (var index = 30; index < 45; index++)
        {
            Work(plan, tracker, clock, index, 200_000_000, 0.75);
            _ = tracker.Snapshot();
        }
        var after = tracker.Snapshot();
        Assert.True(after.Eta.Minimum > before.Eta.Maximum * 2);
        Assert.InRange(after.SmoothedBytesPerSecond, 195_000_000, 205_000_000);
    }

    [Fact]
    public async Task Pause_starts_only_after_the_last_worker_acknowledges_and_terminal_time_freezes()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var control = new OperationControl(cancel.Token);
        var clock = new Clock();
        var tracker = new ProgressTracker(clock: clock, control: control);
        using var firstReady = new ManualResetEventSlim();
        using var secondReady = new ManualResetEventSlim();
        using var firstCheckpoint = new ManualResetEventSlim();
        using var secondCheckpoint = new ManualResetEventSlim();
        var first = Worker(firstReady, firstCheckpoint);
        var second = Worker(secondReady, secondCheckpoint);
        Assert.True(firstReady.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(secondReady.Wait(TimeSpan.FromSeconds(5)));
        control.Pause();
        firstCheckpoint.Set();
        clock.Advance(7);
        Assert.Equal(OperationPhase.PauseRequested, tracker.Snapshot().Phase);
        Assert.Equal(TimeSpan.FromSeconds(7), tracker.Snapshot().ActiveElapsed);
        secondCheckpoint.Set();
        Assert.True(SpinWait.SpinUntil(() => tracker.Snapshot().Phase == OperationPhase.Paused, TimeSpan.FromSeconds(5)));
        clock.Advance(55);
        Assert.Equal(TimeSpan.FromSeconds(7), tracker.Snapshot().ActiveElapsed);
        Assert.Equal(TimeSpan.FromSeconds(55), tracker.Snapshot().Paused);
        control.Resume();
        await Task.WhenAll(first, second);
        clock.Advance(2);
        tracker.Finish(true);
        var ended = tracker.Snapshot();
        clock.Advance(600);
        Assert.Equal(TimeSpan.FromSeconds(9), ended.ActiveElapsed);
        Assert.Equal(TimeSpan.FromSeconds(64), ended.WallElapsed);
        Assert.Same(ended, tracker.Snapshot());

        Task Worker(ManualResetEventSlim ready, ManualResetEventSlim checkpoint) => Task.Run(() =>
        {
            using var worker = control.EnterWorker();
            ready.Set();
            checkpoint.Wait(cancel.Token);
            control.Checkpoint();
        }, cancel.Token);
    }

    [Fact]
    public void Interrupted_run_keeps_unattempted_work_pending()
    {
        var plan = Plan(20, _ => 1024);
        var clock = new Clock();
        var tracker = new ProgressTracker(plan, clock);
        Work(plan, tracker, clock, 0, 1_000_000, 0.02);
        tracker.Observe(OperationPhase.Cancelling, "");
        tracker.Finish(false);
        Assert.Equal(19, tracker.Snapshot().Pending);
        Assert.NotEqual(1, tracker.Snapshot().EstimatedWorkProgress);
        Assert.Equal(EtaConfidence.Unknown, tracker.Snapshot().Eta.Confidence);
    }

    internal static SyncPlan Plan(int count, Func<int, long> sizes, VerificationMode verification = VerificationMode.Size, int workers = 1)
    {
        var stamp = DateTime.UtcNow.Ticks;
        var source = new Endpoint("source", "source", new("source", 1, "NTFS"), "", 1);
        var target = new Endpoint("target", "target", new("target", 2, "NTFS"), "", 2);
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>(count);
        long bytes = 0;
        for (var index = 0; index < count; index++)
        {
            var size = sizes(index);
            operations.Add(new(OperationType.CopyFile, "test-file", new(size, stamp, FileAttributes.Normal), null, false, -1, false));
            bytes += size;
        }
        return new(Guid.NewGuid(), 1, Guid.NewGuid(), source, target, new() { Verification = verification, Workers = workers },
            operations.MoveToImmutable(), new(count, 0, 0, new(bytes, bytes, bytes, 0), false, []));
    }

    private static void Work(SyncPlan plan, ProgressTracker progress, Clock clock, int index, double rate, double flush)
    {
        var operation = plan.Operations[index];
        progress.Begin(index, operation);
        Step(OperationPhase.Setup, 0.003);
        if (operation.Size > 0)
        {
            progress.Stage(index, OperationPhase.Copying);
            progress.Transfer(index, checked((int)operation.Size));
            clock.Advance(operation.Size / rate);
            progress.Record(OperationPhase.Copying, operation.Size, operation.Size / rate, operation.Size);
            if (plan.Options.Verification == VerificationMode.Sha256)
            {
                Step(OperationPhase.Verifying, operation.Size / (rate * 0.8), operation.Size);
                progress.VerifyBytes(index, checked((int)operation.Size));
            }
        }
        Step(OperationPhase.Metadata, 0.001);
        Step(OperationPhase.Flushing, flush);
        Step(OperationPhase.Committing, 0.003);
        progress.Complete(index, OperationOutcome.Completed);

        void Step(OperationPhase phase, double duration, long bytes = 0)
        {
            progress.Stage(index, phase);
            clock.Advance(duration);
            progress.Record(phase, operation.Size, duration, bytes);
        }
    }

    private static double Midpoint(ProgressSnapshot snapshot) =>
        (snapshot.Eta.Minimum!.Value.TotalSeconds + snapshot.Eta.Maximum!.Value.TotalSeconds) / 2;

    private sealed class Clock : IMonotonicClock
    {
        private double seconds;
        public double Seconds => Volatile.Read(ref seconds);
        public void Advance(double delta) => Volatile.Write(ref seconds, Seconds + delta);
    }
}
