using System.Diagnostics;

namespace CopyKeel.Core;

public enum OperationPhase
{
    Discovering, Enumerating, Comparing, Hashing, Planning, DirectoryCreation, Setup, Copying, Verifying,
    Metadata, Flushing, PreservingVersion, Committing, Finalizing, Paused, Cancelling, Finished, Error, PauseRequested, Cleanup
}

public enum EtaConfidence { Unknown, Low, Medium, High }
public enum OperationOutcome { Completed, Failed, Skipped, CommittedWithIssues }

public interface IMonotonicClock { double Seconds { get; } }

public sealed class StopwatchClock : IMonotonicClock
{
    private readonly Stopwatch stopwatch = Stopwatch.StartNew();
    public double Seconds => stopwatch.Elapsed.TotalSeconds;
}

public readonly record struct EtaRange(TimeSpan? Minimum, TimeSpan? Maximum, EtaConfidence Confidence)
{
    public DateTimeOffset? EarliestFinish => Minimum.HasValue ? DateTimeOffset.Now + Minimum.Value : null;
    public DateTimeOffset? LatestFinish => Maximum.HasValue ? DateTimeOffset.Now + Maximum.Value : null;
}

public sealed record ProgressSnapshot(
    OperationPhase Phase, string Path, long Discovered, long Compared, long CommittedFiles, long Directories,
    long Failed, long Skipped, long Pending, long TransferredBytes, long PlannedBytes, long CommittedBytes,
    long VerifiedBytes, long CurrentBytes, long CurrentSize, double InstantBytesPerSecond, double SmoothedBytesPerSecond,
    double AverageBytesPerSecond, double FilesPerSecond, double DirectoriesPerSecond, TimeSpan ActiveElapsed,
    TimeSpan WallElapsed, TimeSpan Paused, TimeSpan SinceActivity, double? EstimatedWorkProgress, EtaRange Eta,
    bool Stalled, double VerifyBytesPerSecond, long CachePendingBytes, long PlannedFiles = 0, long PlannedDirectories = 0,
    long RemovedItems = 0, bool RemovingDisplacedItems = false, long PlannedMoves = 0);

public sealed class ProgressTracker
{
    private readonly record struct BucketLoad(long Count, long Bytes, long Versions, long ReplacementBytes)
    {
        public BucketLoad Add(PlannedOperation operation, int count) =>
            new(Count + count, Bytes + count * operation.Size, Versions + (operation.ExpectedBackup.HasValue ? count : 0),
                ReplacementBytes + (operation.ExpectedBackup.HasValue ? count * operation.Size : 0));
    }

    private readonly record struct DataCost(double FixedSeconds, double SecondsPerByte)
    {
        public double Total(long files, long bytes) => files * FixedSeconds + bytes * SecondsPerByte;
    }

    private sealed class DataObservation
    {
        public Performance Bytes { get; } = new();
        public Performance Seconds { get; } = new();
    }

    private struct CompletedObservation
    {
        public long Samples;
        public double AverageBytes;
        public double AverageOverhead;

        public void Add(long bytes, double overhead)
        {
            Samples++;
            // Retain the cost of occasional long disk operations instead of clipping them as outliers.
            var weight = 1d / Math.Min(Samples, 128);
            AverageBytes += (bytes - AverageBytes) * weight;
            AverageOverhead += (overhead - AverageOverhead) * weight;
        }
    }

    private sealed class Work(PlannedOperation operation)
    {
        public PlannedOperation Operation { get; } = operation;
        public long Transfer;
        public long Written;
        public long Verify;
        public bool Flushed;
        public double? RemovalStartedAt;
        public double StartedAt;
        public double MeasuredDataSeconds;
        public double StageSince;
        public double LastActivity;
        public double RetryUntil;
        public OperationPhase Phase = OperationPhase.Setup;
    }

    private sealed class Occupancy
    {
        private int workers;
        private double last;
        public double WorkerSeconds { get; private set; }
        public double OccupiedSeconds { get; private set; }

        public void Advance(double now)
        {
            var duration = now - last;
            if (workers > 0)
            {
                WorkerSeconds += duration * workers;
                OccupiedSeconds += duration;
            }
            last = now;
        }

        public void Change(double now, int delta)
        {
            Advance(now);
            workers += delta;
        }
    }

    private sealed class LiveRate
    {
        public Occupancy Time { get; } = new();
        public Performance WorkerCost { get; } = new(resetOnShift: true);
        public Performance WallCost { get; } = new(resetOnShift: true);
        public long Bytes;
        public long ModelBytes;
        private long sampledBytes, sampledModelBytes;
        private double sampledWorkerSeconds, sampledOccupiedSeconds, sampledAt;
        public double Instant { get; private set; }

        public void Sample(double now)
        {
            Time.Advance(now);
            var wall = Time.OccupiedSeconds - sampledOccupiedSeconds;
            // Short transfers can accumulate a useful pure-phase sample across several files.
            if (wall < 0.5 && (now - sampledAt < 0.5 || wall < 0.025))
                return;
            var worker = Time.WorkerSeconds - sampledWorkerSeconds;
            var bytes = Bytes - sampledBytes;
            var modelBytes = ModelBytes - sampledModelBytes;
            Instant = bytes / wall;
            // A zero-byte window is a stall, not a made-up bandwidth sample.
            if (modelBytes > 0)
                WorkerCost.Add(now, worker / modelBytes);
            if (bytes > 0)
                WallCost.Add(now, wall / bytes);
            sampledBytes = Bytes;
            sampledModelBytes = ModelBytes;
            sampledOccupiedSeconds = Time.OccupiedSeconds;
            sampledWorkerSeconds = Time.WorkerSeconds;
            sampledAt = now;
        }
    }

    private sealed class Performance(bool resetOnShift = false)
    {
        private readonly double[] recent = new double[13];
        private int next;
        private int sampleCount;
        private double last;
        private double mean;
        private double variance;
        private int streak;
        private int settling;
        private double previous, earlier;

        public int Samples { get; private set; }
        public double Value => mean;
        public double Variation => mean > 0 ? Math.Sqrt(variance) / mean : 1;
        public bool Changing => streak != 0 || settling != 0;

        public void Add(double time, double value)
        {
            if (!(value > 0) || !double.IsFinite(value))
                return;
            var observed = value;
            if (Samples == 0)
                mean = value;
            else
            {
                var ratio = value / mean;
                var direction = ratio > 1.7 ? 1 : ratio < 0.59 ? -1 : 0;
                streak = direction != 0 && Math.Sign(streak) == direction ? streak + direction : direction;
                if (resetOnShift && Math.Abs(streak) >= 3)
                {
                    // Three consecutive phase-specific windows established the new pace.
                    // Seed the filter from their median so older fast transfers cannot dominate it.
                    Span<double> shifted = stackalloc double[] { earlier, previous, value };
                    shifted.Sort();
                    mean = shifted[1];
                    variance = ((shifted[0] - mean) * (shifted[0] - mean) +
                        (shifted[2] - mean) * (shifted[2] - mean)) / 3;
                    sampleCount = next = streak = 0;
                    settling = 3;
                }
                else
                {
                    var weight = Math.Clamp(1 - Math.Exp(-(time - last) / 8), 0.05, 0.55);
                    if (Math.Abs(streak) >= 3)
                        weight = Math.Max(weight, 0.5);
                    else if (sampleCount >= 5)
                    {
                        // A single slow transfer also has a long sampling interval. Do not give
                        // it extra influence while waiting for confirmation from the next files.
                        if (resetOnShift && streak != 0)
                            weight = 0.05;
                        Span<double> ordered = stackalloc double[13];
                        recent.AsSpan(0, sampleCount).CopyTo(ordered);
                        ordered[..sampleCount].Sort();
                        var median = ordered[sampleCount / 2];
                        value = Math.Clamp(value, median * 0.28, median * 3.6);
                    }
                    var change = value - mean;
                    mean += weight * change;
                    variance = (1 - weight) * (variance + weight * change * change);
                    if (settling > 0)
                        settling--;
                }
            }
            earlier = previous;
            previous = observed;
            recent[next] = value;
            next = (next + 1) % recent.Length;
            sampleCount = Math.Min(sampleCount + 1, recent.Length);
            Samples++;
            last = time;
        }
    }

    private static readonly long[] Boundaries = [0, 4L << 10, 64L << 10, 1L << 20, 16L << 20, 256L << 20, 1L << 30];
    private static readonly OperationPhase[] Stages = [OperationPhase.Setup, OperationPhase.Copying,
        OperationPhase.Verifying, OperationPhase.Metadata, OperationPhase.Flushing, OperationPhase.PreservingVersion,
        OperationPhase.Committing, OperationPhase.Cleanup];
    private const int AllSizes = 8;
    private readonly System.Threading.Lock sync = new();
    private readonly IMonotonicClock clock;
    private readonly OperationControl? control;
    private readonly double started;
    private readonly Performance?[,] stats = new Performance?[Enum.GetValues<OperationPhase>().Length, 9];
    private readonly DataObservation?[,] dataObservations = new DataObservation?[2, 8];
    private readonly CompletedObservation[,] completedObservations = new CompletedObservation[2, 8];
    private readonly LiveRate copying = new();
    private readonly LiveRate verifying = new();
    private readonly Occupancy occupied = new();
    private readonly BucketLoad[] workload = new BucketLoad[8];
    private readonly BucketLoad[] initialWorkload = new BucketLoad[8];
    private readonly Dictionary<int, Work> active = [];
    private readonly bool exactTotal;
    private readonly bool moving;
    private readonly VerificationMode verification;
    private readonly bool preserve;
    private readonly int workers;
    private readonly long plannedBytes;
    private readonly long plannedFiles;
    private readonly long plannedDirectories;
    private readonly long plannedDirectoryMetadata;
    private long pending;
    private long pendingDirectories;
    private long pendingDirectoryMetadata;
    private long discovered, compared, committed, directories, errors, skipped, transferred, verified, committedBytes;
    private PauseState pauseState;
    private double? pauseStart;
    private double paused;
    private double lastActivity;
    private long removedItems;
    private double lastEtaAt = -10;
    private double? estimatedProgress;
    private EtaRange eta;
    private bool finished;
    private double? terminalAt;
    private ProgressSnapshot? terminalSnapshot;
    private OperationPhase phase = OperationPhase.Discovering;
    private string path = "";
    private int current = -1;

    public ProgressTracker(SyncPlan? plan = null, IMonotonicClock? clock = null, OperationControl? control = null)
    {
        this.clock = clock ?? new StopwatchClock();
        this.control = control;
        started = this.clock.Seconds;
        if (control is not null)
            control.PauseChanged += OnPauseChanged;
        if (plan is null)
            return;
        exactTotal = true;
        moving = plan.Summary.Moves > 0;
        verification = moving ? VerificationMode.Sha256 : plan.Options.Verification;
        preserve = !moving && plan.Options.PreserveVersions;
        workers = plan.Options.Workers;
        plannedBytes = plan.Summary.Space.Incoming;
        plannedFiles = plan.Summary.Files;
        pending = plan.Operations.Length;
        pendingDirectories = plannedDirectories = plan.Summary.Directories;
        pendingDirectoryMetadata = plannedDirectoryMetadata = plan.IsArchiveTransfer ? 0 : pendingDirectories;
        foreach (var operation in plan.Operations)
        {
            if (operation.Type == OperationType.CreateDirectory)
                continue;
            var bucket = Bucket(operation.Size);
            workload[bucket] = workload[bucket].Add(operation, 1);
        }
        workload.CopyTo(initialWorkload, 0);
    }

    public static int Bucket(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        for (var index = 0; index < Boundaries.Length; index++)
            if (bytes <= Boundaries[index])
                return index;
        return Boundaries.Length;
    }

    public double ActiveSeconds { get { lock (sync) return ActiveTime(); } }

    public void Observe(OperationPhase stage, string relative)
    {
        lock (sync)
            SetActivity(stage, relative, ActiveTime());
    }

    public void AddDiscovered(long count) { lock (sync) { discovered += count; lastActivity = ActiveTime(); } }
    public void AddCompared(long count) { lock (sync) { compared += count; lastActivity = ActiveTime(); } }
    public void AddVerified(int count) { lock (sync) { verified += count; lastActivity = ActiveTime(); } }

    public void Begin(int index, PlannedOperation operation)
    {
        lock (sync)
        {
            var initial = operation.Type == OperationType.CreateDirectory ? OperationPhase.DirectoryCreation : OperationPhase.Setup;
            var now = ActiveTime();
            active[index] = new Work(operation) { Phase = initial, StartedAt = now, StageSince = now, LastActivity = now };
            occupied.Change(now, 1);
            current = index;
            SetActivity(initial, operation.RelativePath, now);
        }
    }

    public void Stage(int index, OperationPhase stage)
    {
        lock (sync)
        {
            var work = active[index];
            current = index;
            var now = ActiveTime();
            SetStage(work, stage, now);
            SetActivity(stage, work.Operation.RelativePath, now);
        }
    }

    public void Transfer(int index, int bytes) => Transfer(index, bytes, bytes);

    public void Transfer(int index, int processedBytes, int writtenBytes)
    {
        lock (sync)
        {
            var work = active[index];
            copying.ModelBytes += Math.Clamp(processedBytes, 0, Math.Max(0, work.Operation.Size - work.Transfer));
            work.Transfer += processedBytes;
            work.Written += writtenBytes;
            transferred += writtenBytes;
            copying.Bytes += writtenBytes;
            current = index;
            work.LastActivity = ActiveTime();
            SetActivity(OperationPhase.Copying, work.Operation.RelativePath, work.LastActivity);
        }
    }

    public void VerifyBytes(int index, int bytes)
    {
        lock (sync)
        {
            var work = active[index];
            verifying.ModelBytes += Math.Clamp(bytes, 0, Math.Max(0, VerificationBytes(work.Operation.Size) - work.Verify));
            work.Verify += bytes;
            verified += bytes;
            verifying.Bytes += bytes;
            current = index;
            work.LastActivity = ActiveTime();
            SetActivity(OperationPhase.Verifying, work.Operation.RelativePath, work.LastActivity);
        }
    }

    // A displaced directory has no known size. Observe the approved walk itself, never pre-enumerate it.
    public void CleanupActivity(int index, bool removed)
    {
        lock (sync)
        {
            var work = active[index];
            current = index;
            if (removed)
                removedItems++;
            work.LastActivity = ActiveTime();
            work.RemovalStartedAt ??= work.LastActivity;
            SetActivity(OperationPhase.Cleanup, work.Operation.RelativePath, work.LastActivity);
            eta = default;
        }
    }

    public void MarkFlushed(int index)
    {
        lock (sync)
            active[index].Flushed = true;
    }

    public void Retrying(int index, TimeSpan delay = default)
    {
        lock (sync)
        {
            var work = active[index];
            work.Transfer = work.Written = work.Verify = 0;
            work.Flushed = false;
            var now = ActiveTime();
            work.RetryUntil = now + delay.TotalSeconds;
            work.StartedAt = work.RetryUntil;
            SetStage(work, OperationPhase.Setup, now);
            work.MeasuredDataSeconds = 0;
        }
    }

    public void Record(OperationPhase stage, long fileSize, double seconds, long bytes = 0, int? index = null)
    {
        if (seconds <= 0 || !double.IsFinite(seconds) ||
            (stage == OperationPhase.Copying && bytes == 0) ||
            (stage == OperationPhase.Verifying && verification == VerificationMode.Sha256 && bytes == 0))
            return;
        lock (sync)
        {
            var now = ActiveTime();
            var bucket = Bucket(fileSize);
            var rate = bytes > 0 ? seconds / bytes : seconds;
            GetPerformance(stage, bucket).Add(now, rate);
            GetPerformance(stage, AllSizes).Add(now, rate);
            if (bytes > 0 && RateFor(stage) is not null)
            {
                // Only measured transfer time is priced by byte. Keep time between phases,
                // including validation and recovery, in per-file overhead.
                if ((index.HasValue || active.Count == 1) && active.TryGetValue(index ?? current, out var work))
                    work.MeasuredDataSeconds += seconds;
                var series = dataObservations[stage == OperationPhase.Copying ? 0 : 1, bucket] ??= new();
                series.Bytes.Add(now, bytes);
                series.Seconds.Add(now, seconds);
            }
        }
    }

    public void Complete(int index, OperationOutcome outcome)
    {
        lock (sync)
        {
            if (!active.Remove(index, out var work))
                return;
            var now = ActiveTime();
            RateFor(work.Phase)?.Time.Change(now, -1);
            occupied.Change(now, -1);
            var operation = work.Operation;
            pending--;
            if (operation.Type == OperationType.CreateDirectory)
            {
                pendingDirectories--;
                if (outcome != OperationOutcome.Completed && pendingDirectoryMetadata > 0)
                    pendingDirectoryMetadata--;
            }
            else
            {
                var bucket = Bucket(operation.Size);
                workload[bucket] = workload[bucket].Add(operation, -1);
                // A successful link install can end with an unbounded walk of a displaced folder.
                // Only the work before that walk (including recovery-record cleanup) is repeatable.
                var normalSeconds = (work.RemovalStartedAt ?? now) - work.StartedAt;
                if (outcome == OperationOutcome.Completed && normalSeconds > 0)
                {
                    completedObservations[operation.ExpectedBackup.HasValue ? 1 : 0, bucket]
                        .Add(operation.Size, Math.Max(0, normalSeconds - work.MeasuredDataSeconds));
                }
            }
            switch (outcome)
            {
                case OperationOutcome.Completed when operation.Type == OperationType.CreateDirectory:
                    directories++;
                    break;
                case OperationOutcome.Completed or OperationOutcome.CommittedWithIssues:
                    committed++;
                    if (!moving) committedBytes += operation.Size;
                    if (outcome == OperationOutcome.CommittedWithIssues)
                        errors++;
                    break;
                case OperationOutcome.Failed:
                    errors++;
                    break;
                case OperationOutcome.Skipped:
                    skipped++;
                    break;
            }
            lastActivity = now;
        }
    }

    public OperationPhase PhaseOf(int index)
    {
        lock (sync)
            return active.TryGetValue(index, out var work) ? work.Phase : phase;
    }

    public void CompleteDirectoryMetadata(bool success = true)
    {
        lock (sync)
        {
            if (pendingDirectoryMetadata > 0)
                pendingDirectoryMetadata--;
            if (!success)
                errors++;
            lastActivity = ActiveTime();
        }
    }

    private void OnPauseChanged(PauseState next)
    {
        lock (sync)
        {
            if (terminalAt.HasValue)
                return;
            var now = WallTime();
            if (next == PauseState.Paused && pauseStart is null)
                pauseStart = now;
            if (next != PauseState.Paused && pauseStart is { } from)
            {
                paused += now - from;
                pauseStart = null;
            }
            pauseState = next;
        }
    }

    public void Finish(bool successful)
    {
        lock (sync)
        {
            if (terminalAt.HasValue)
                return;
            var now = WallTime();
            if (pauseStart is { } from)
                paused += now - from;
            pauseStart = null;
            pauseState = PauseState.Running;
            terminalAt = now;
            if (control is not null)
                control.PauseChanged -= OnPauseChanged;
            finished = successful && errors == 0 && skipped == 0 && pending == 0 && pendingDirectoryMetadata == 0;
            if (finished)
                phase = OperationPhase.Finished;
            else if (phase != OperationPhase.Cancelling)
                phase = OperationPhase.Error;
            eta = default;
            terminalSnapshot = Snapshot();
        }
    }

    public ProgressSnapshot Snapshot()
    {
        lock (sync)
        {
            if (terminalSnapshot is { } completed)
                return completed;
            var now = ActiveTime();
            copying.Sample(now);
            verifying.Sample(now);
            occupied.Advance(now);
            var operationIdle = Math.Max(0, now - lastActivity);
            var idle = operationIdle;
            long awaitingFlush = 0;
            var removingItems = false;
            foreach (var entry in active.Values)
            {
                removingItems |= entry.RemovalStartedAt.HasValue;
                if (!entry.Flushed)
                    awaitingFlush += entry.Written;
                if (entry.Phase is OperationPhase.Copying or OperationPhase.Verifying or OperationPhase.Flushing)
                    idle = Math.Max(idle, now - entry.LastActivity);
            }
            if (!removingItems && exactTotal && !terminalAt.HasValue && phase is not OperationPhase.Cancelling && now - lastEtaAt >= 1)
            {
                (eta, estimatedProgress) = Estimate(now, idle);
                lastEtaAt = now;
            }

            active.TryGetValue(current, out var work);
            var phaseLabel = phase == OperationPhase.Cancelling ? phase : pauseState switch
            {
                PauseState.Paused => OperationPhase.Paused,
                PauseState.Requested => OperationPhase.PauseRequested,
                _ => phase
            };
            var wall = WallTime();
            return new(phaseLabel, path, discovered, compared, committed, directories,
                errors, skipped, pending, transferred, plannedBytes, committedBytes, verified,
                moving ? work?.Verify ?? 0 : work?.Transfer ?? 0,
                moving ? VerificationBytes(work?.Operation.Size ?? 0) : work?.Operation.Size ?? 0, copying.Instant, copying.WallCost.Value > 0 ? 1 / copying.WallCost.Value : 0,
                now > 0 ? transferred / now : 0, now > 0 ? committed / now : 0, now > 0 ? directories / now : 0,
                TimeSpan.FromSeconds(now), TimeSpan.FromSeconds(wall), TimeSpan.FromSeconds(Math.Max(0, wall - now)),
                TimeSpan.FromSeconds(idle), finished ? 1 : estimatedProgress, eta,
                !terminalAt.HasValue && !pauseStart.HasValue && operationIdle >= 4,
                verifying.Instant, awaitingFlush, plannedFiles, plannedDirectories, removedItems, removingItems, moving ? plannedFiles : 0);
        }
    }

    private (EtaRange Range, double? Fraction) Estimate(double now, double idle)
    {
        var createCost = Cost(OperationPhase.DirectoryCreation, AllSizes, 0.008);
        var finalizeCost = Cost(OperationPhase.Finalizing, AllSizes, 0.003);
        var remainingDirectoryCost = pendingDirectories * createCost + pendingDirectoryMetadata * finalizeCost;
        var plannedDirectoryCost = plannedDirectories * createCost + plannedDirectoryMetadata * finalizeCost;
        double remainingFileCost = 0;
        double plannedFileCost = 0;
        double modeledOperations = 0;
        for (var bucket = 0; bucket < workload.Length; bucket++)
        {
            var load = workload[bucket];
            remainingFileCost += LoadCost(load, bucket);
            plannedFileCost += LoadCost(initialWorkload[bucket], bucket);
            if ((stats[(int)OperationPhase.Setup, bucket]?.Samples ?? 0) >= 4 ||
                (bucket >= 4 && (stats[(int)(moving ? OperationPhase.Verifying : OperationPhase.Copying), bucket]?.Samples ?? 0) >= 2))
                modeledOperations += load.Count;
        }

        double activeAdjustment = 0;
        double longestActiveFile = 0;
        Span<BucketLoad> queued = stackalloc BucketLoad[AllSizes];
        workload.AsSpan().CopyTo(queued);
        foreach (var work in active.Values)
        {
            if (work.Operation.Type == OperationType.CreateDirectory)
                continue;
            var bucket = Bucket(work.Operation.Size);
            queued[bucket] = queued[bucket].Add(work.Operation, -1);
            var originalCost = LoadCost(default(BucketLoad).Add(work.Operation, 1), bucket);
            var left = originalCost;
            foreach (var factored in Stages)
            {
                if (factored >= work.Phase)
                    break;
                if (factored == OperationPhase.PreservingVersion && (!preserve || !work.Operation.ExpectedBackup.HasValue))
                    continue;
                left -= StageCost(factored, bucket, 1, work.Operation.Size);
            }
            double adjustment = 0;
            if (work.Phase == OperationPhase.Copying)
                AdjustLiveWork(work, bucket, work.Transfer, copying);
            if (work.Phase == OperationPhase.Verifying && verification == VerificationMode.Sha256)
                AdjustLiveWork(work, bucket, work.Verify, verifying);
            left = Math.Max(0, left);
            remainingFileCost -= originalCost - left;
            var predicted = Math.Max(0, left + adjustment) + Math.Max(0, work.RetryUntil - now);
            activeAdjustment += predicted - left;
            longestActiveFile = Math.Max(longestActiveFile, predicted);

            void AdjustLiveWork(Work item, int sizeBucket, long moved, LiveRate live)
            {
                var totalBytes = item.Phase == OperationPhase.Verifying
                    ? VerificationBytes(item.Operation.Size) : item.Operation.Size;
                moved = Math.Clamp(moved, 0, totalBytes);
                var cost = TransferCost(item.Phase, sizeBucket);
                left -= moved * cost.SecondsPerByte;
                var activeRate = live.WorkerCost;
                if (activeRate.Samples >= 3 && moved > 0 && now - item.StageSince >= 1.5)
                    adjustment += (totalBytes - moved) * (activeRate.Value - cost.SecondsPerByte);
            }
        }

        double longestQueuedFile = 0;
        double queuedAdjustment = 0;
        for (var bucket = 0; bucket < queued.Length; bucket++)
        {
            var load = queued[bucket];
            if (load.Count > 0)
            {
                var phaseCost = LoadCost(load, bucket);
                var predicted = CalibratedQueueCost(load, bucket) + LiveQueueAdjustment(load, bucket, OperationPhase.Copying, now) +
                    (verification == VerificationMode.Sha256 ? LiveQueueAdjustment(load, bucket, OperationPhase.Verifying, now) : 0);
                predicted = Math.Max(0, predicted);
                queuedAdjustment += predicted - phaseCost;
                longestQueuedFile = Math.Max(longestQueuedFile, predicted / load.Count);
            }
        }
        // Costs are measured in worker-seconds. Observed occupancy converts them to wall time.
        var overlap = Math.Clamp(occupied.WorkerSeconds / Math.Max(occupied.OccupiedSeconds, 0.001), 1,
            Math.Max(1, Math.Min(workers, pending - pendingDirectories)));
        var totalRemaining = remainingDirectoryCost +
            Math.Max(Math.Max(longestActiveFile, longestQueuedFile),
                Math.Max(0, remainingFileCost + activeAdjustment + queuedAdjustment) / overlap) + 0.15;
        // Use completed work for the progress bar, independently of short-term bandwidth or retry delays.
        var accountedWork = plannedDirectoryCost - remainingDirectoryCost + Math.Max(0, plannedFileCost - remainingFileCost);
        var estimatedWork = plannedDirectoryCost + plannedFileCost;
        var samples = (stats[(int)OperationPhase.Setup, AllSizes]?.Samples ?? 0) +
            (stats[(int)OperationPhase.DirectoryCreation, AllSizes]?.Samples ?? 0);
        var liveSamples = Math.Max(copying.WorkerCost.Samples, verifying.WorkerCost.Samples);
        if (now < 1.5 || (samples < 4 && liveSamples < 4))
            return (default, null);
        var coverage = modeledOperations / Math.Max(1, pending - pendingDirectories);
        var variation = stats[(int)OperationPhase.Flushing, AllSizes]?.Variation ?? 0;
        if (copying.WorkerCost.Samples > 0)
            variation = Math.Max(variation, copying.WorkerCost.Variation);
        if (verifying.WorkerCost.Samples > 0)
            variation = Math.Max(variation, verifying.WorkerCost.Variation);
        if (!moving && (plannedBytes == 0 || transferred == 0))
            variation = stats[(int)OperationPhase.Setup, AllSizes]?.Variation ?? 0.5;
        var changing = copying.WorkerCost.Changing || verifying.WorkerCost.Changing ||
            (stats[(int)OperationPhase.Copying, AllSizes]?.Changing ?? false);
        var confidence = now >= 25 && coverage >= 0.8 && variation < 0.3 && !changing && idle < 2
            ? EtaConfidence.High
            : now >= 6 && (coverage >= 0.4 || liveSamples >= 10 || plannedFiles == 0) && variation < 0.8 && idle < 4
                ? EtaConfidence.Medium : EtaConfidence.Low;
        var uncertainty = Math.Clamp(0.13 + variation * 0.45 + (1 - Math.Min(coverage, 1)) * 0.2 +
            (changing ? 0.18 : 0) + Math.Min(0.4, idle / 30), 0.15, 0.85);
        var lower = Math.Clamp(totalRemaining * (1 - uncertainty), 0, TimeSpan.FromDays(3_650).TotalSeconds);
        var upper = Math.Clamp(totalRemaining * (1 + uncertainty) + Math.Max(0, idle - 3), lower, TimeSpan.FromDays(3_650).TotalSeconds);
        if (!double.IsFinite(lower) || !double.IsFinite(upper))
            return (default, null);
        return (new(TimeSpan.FromSeconds(lower), TimeSpan.FromSeconds(upper), confidence),
            estimatedWork > 0 ? Math.Clamp(accountedWork / estimatedWork, 0, 0.995) : 0);
    }

    private double LoadCost(BucketLoad load, int bucket)
    {
        if (load.Count == 0)
            return 0;
        double total = 0;
        foreach (var stage in Stages)
            total += StageCost(stage, bucket, stage == OperationPhase.PreservingVersion
                ? (preserve ? load.Versions : 0) : load.Count, load.Bytes);
        return total;
    }

    private double CalibratedQueueCost(BucketLoad load, int bucket)
    {
        var replacements = new BucketLoad(load.Versions, load.ReplacementBytes, load.Versions, load.ReplacementBytes);
        var newFiles = new BucketLoad(load.Count - load.Versions, load.Bytes - load.ReplacementBytes, 0, 0);
        return Calibrate(newFiles, completedObservations[0, bucket]) + Calibrate(replacements, completedObservations[1, bucket]);

        double Calibrate(BucketLoad group, CompletedObservation observed)
        {
            var modeled = LoadCost(group, bucket);
            if (group.Count == 0 || observed.Samples < 3)
                return modeled;
            var averageBytes = (double)group.Bytes / group.Count;
            if (averageBytes < observed.AverageBytes / 4 || averageBytes > observed.AverageBytes * 4)
                return modeled;

            // Learn fixed overhead from comparable files, but price all queued bytes at current
            // phase rates. Historical bandwidth must not dominate after a sustained speed change.
            var observedCost = group.Count * observed.AverageOverhead;
            if (group.Bytes > 0)
            {
                observedCost += StageCost(OperationPhase.Copying, bucket, group.Count, group.Bytes);
                if (verification == VerificationMode.Sha256)
                    observedCost += StageCost(OperationPhase.Verifying, bucket, group.Count, group.Bytes);
            }
            var weight = Math.Min(0.9, observed.Samples / 10d);
            return observedCost > 0 ? modeled + (observedCost - modeled) * weight : modeled;
        }
    }

    private double LiveQueueAdjustment(BucketLoad load, int bucket, OperationPhase stage, double now)
    {
        var live = RateFor(stage)?.WorkerCost;
        if (bucket < 4 || live is not { Samples: >= 4 })
            return 0;
        var comparable = false;
        foreach (var work in active.Values)
        {
            if (work.Phase != stage)
                continue;
            var activeBucket = Bucket(work.Operation.Size);
            if (activeBucket < 4)
                return 0; // Tiny-file latency would skew a bulk-transfer forecast.
            if (Math.Abs(activeBucket - bucket) <= 1 && now - work.StageSince >= 2)
                comparable = true;
        }
        var bytes = stage == OperationPhase.Verifying ? VerificationBytes(load.Bytes) : load.Bytes;
        return comparable ? bytes * (live.Value - TransferCost(stage, bucket).SecondsPerByte) * 0.75 : 0;
    }

    private long VerificationBytes(long bytes) => moving ? checked(bytes * 2) : bytes;

    private double StageCost(OperationPhase stage, int bucket, long count, long bytes) => stage switch
    {
        OperationPhase.Copying or OperationPhase.Metadata or OperationPhase.Flushing when moving => 0,
        OperationPhase.Copying => TransferCost(stage, bucket).Total(count, bytes),
        OperationPhase.Verifying when verification == VerificationMode.Basic => 0,
        OperationPhase.Verifying => verification == VerificationMode.Sha256
            ? TransferCost(stage, bucket).Total(count, VerificationBytes(bytes)) : count * Cost(stage, bucket, 0.0004),
        OperationPhase.Setup => count * Cost(stage, bucket, 0.004),
        OperationPhase.Flushing => count * Cost(stage, bucket, 0.008),
        OperationPhase.Metadata => count * Cost(stage, bucket, 0.002),
        OperationPhase.PreservingVersion => count * Cost(stage, bucket, preserve ? 0.012 : 0.003),
        OperationPhase.Cleanup => count * Cost(stage, bucket, 0),
        _ => count * Cost(stage, bucket, 0.004)
    };

    private DataCost TransferCost(OperationPhase stage, int bucket)
    {
        var nominal = 1 / (stage == OperationPhase.Copying ? 70d * 1_048_576 : 100d * 1_048_576);
        var own = stats[(int)stage, bucket];
        if (own is { Samples: >= 4 })
            return new(0, own.Value);

        var phase = stage == OperationPhase.Copying ? 0 : 1;
        DataObservation? small = null, large = null;
        for (var index = 0; index < workload.Length; index++)
        {
            if (dataObservations[phase, index] is not { Seconds.Samples: >= 2 } observation)
                continue;
            small ??= observation;
            large = observation;
        }

        var unit = nominal;
        var fixedTime = 0d;
        if (large is not null)
        {
            var bytes = large.Bytes.Value;
            var seconds = large.Seconds.Value;
            if (small is not null && bytes >= small.Bytes.Value * 2)
            {
                // Fit seconds = setup overhead + bytes * transfer cost using differently sized observations.
                var measuredRate = seconds / bytes;
                unit = Math.Clamp((seconds - small.Seconds.Value) / (bytes - small.Bytes.Value),
                    measuredRate * 0.1, measuredRate);
            }
            else if (bytes >= 1_048_576)
                unit = seconds / bytes;
            fixedTime = Math.Max(0, seconds - bytes * unit);
        }

        // Keep the nominal bulk rate if only tiny-file latency has been observed.
        var weight = (own?.Samples ?? 0) / 4d;
        return new(fixedTime * (1 - weight), unit * (1 - weight) + (own?.Value ?? 0) * weight);
    }

    private double Cost(OperationPhase stage, int bucket, double fallback)
    {
        var own = stats[(int)stage, bucket];
        var broad = stats[(int)stage, AllSizes];
        if (own is { Samples: >= 4 })
            return own.Value;
        return own is { Samples: > 0 }
            ? (own.Value * own.Samples + (broad?.Value ?? fallback) * (4 - own.Samples)) / 4
            : broad?.Value ?? fallback;
    }

    private Performance GetPerformance(OperationPhase stage, int bucket) =>
        stats[(int)stage, bucket] ??= new Performance(resetOnShift: bucket != AllSizes && RateFor(stage) is not null);

    private LiveRate? RateFor(OperationPhase stage) => stage switch
    {
        OperationPhase.Copying => copying,
        OperationPhase.Verifying when verification == VerificationMode.Sha256 => verifying,
        _ => null
    };

    private void SetStage(Work work, OperationPhase stage, double now)
    {
        if (work.Phase != stage)
        {
            RateFor(work.Phase)?.Time.Change(now, -1);
            RateFor(stage)?.Time.Change(now, 1);
            work.Phase = stage;
            work.StageSince = now;
        }
        work.LastActivity = now;
    }

    private void SetActivity(OperationPhase stage, string relative, double now)
    {
        if (phase != OperationPhase.Cancelling)
        {
            phase = stage;
            path = relative;
        }
        lastActivity = now;
    }

    private double WallTime() => terminalAt ?? Math.Max(0, clock.Seconds - started);
    private double ActiveTime() => Math.Max(0, (pauseStart ?? WallTime()) - paused);
}
