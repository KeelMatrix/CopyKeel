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
