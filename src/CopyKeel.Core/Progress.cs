using System.Diagnostics;

namespace CopyKeel.Core;

public enum OperationPhase
{
    Discovering, Enumerating, Comparing, Hashing, Planning, DirectoryCreation, Setup, Copying, Verifying,
    Metadata, Flushing, PreservingVersion, Committing, Finalizing, Paused, Cancelling, Finished, Error, PauseRequested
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
    bool Stalled, double VerifyBytesPerSecond, long CachePendingBytes);

public sealed class ProgressTracker
{
    private readonly record struct BucketLoad(long Count, long Bytes, long Versions)
    {
        public BucketLoad Add(PlannedOperation operation, int count) =>
            new(Count + count, Bytes + count * operation.Size, Versions + (operation.ExpectedBackup.HasValue ? count : 0));
    }

    private sealed class Work(PlannedOperation operation)
    {
        public PlannedOperation Operation { get; } = operation;
        public long Transfer;
        public long Written;
        public long Verify;
        public bool Flushed;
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
        private long sampledBytes;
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
            Instant = bytes / wall;
            // A zero-byte window is a stall, not a made-up bandwidth sample.
            if (bytes > 0)
            {
                WorkerCost.Add(now, worker / bytes);
                WallCost.Add(now, wall / bytes);
            }
            sampledBytes = Bytes;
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
        OperationPhase.Committing];
    private const int AllSizes = 8;
    private readonly System.Threading.Lock sync = new();
    private readonly IMonotonicClock clock;
    private readonly OperationControl? control;
    private readonly double started;
    private readonly Performance?[,] stats = new Performance?[Enum.GetValues<OperationPhase>().Length, 9];
    private readonly LiveRate copying = new();
    private readonly LiveRate verifying = new();
    private readonly Occupancy occupied = new();
    private readonly BucketLoad[] workload = new BucketLoad[8];
    private readonly BucketLoad[] initialWorkload = new BucketLoad[8];
    private readonly Dictionary<int, Work> active = [];
    private readonly bool exactTotal;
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
        verification = plan.Options.Verification;
        preserve = plan.Options.PreserveVersions;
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
            active[index] = new Work(operation) { Phase = initial, StageSince = now, LastActivity = now };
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
            work.Verify += bytes;
            verified += bytes;
            verifying.Bytes += bytes;
            current = index;
            work.LastActivity = ActiveTime();
            SetActivity(OperationPhase.Verifying, work.Operation.RelativePath, work.LastActivity);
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
            SetStage(work, OperationPhase.Setup, now);
        }
    }

    public void Record(OperationPhase stage, long fileSize, double seconds, long bytes = 0)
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
            }
            switch (outcome)
            {
                case OperationOutcome.Completed when operation.Type == OperationType.CreateDirectory:
                    directories++;
                    break;
                case OperationOutcome.Completed or OperationOutcome.CommittedWithIssues:
                    committed++;
                    committedBytes += operation.Size;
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
            foreach (var entry in active.Values)
            {
                if (!entry.Flushed)
                    awaitingFlush += entry.Written;
                if (entry.Phase is OperationPhase.Copying or OperationPhase.Verifying or OperationPhase.Flushing)
                    idle = Math.Max(idle, now - entry.LastActivity);
            }
            if (exactTotal && !terminalAt.HasValue && phase is not OperationPhase.Cancelling && now - lastEtaAt >= 1)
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
                errors, skipped, pending, transferred, plannedBytes, committedBytes, verified, work?.Transfer ?? 0,
                work?.Operation.Size ?? 0, copying.Instant, copying.WallCost.Value > 0 ? 1 / copying.WallCost.Value : 0,
                now > 0 ? transferred / now : 0, now > 0 ? committed / now : 0, now > 0 ? directories / now : 0,
                TimeSpan.FromSeconds(now), TimeSpan.FromSeconds(wall), TimeSpan.FromSeconds(Math.Max(0, wall - now)),
                TimeSpan.FromSeconds(idle), finished ? 1 : estimatedProgress, eta,
                !terminalAt.HasValue && !pauseStart.HasValue && operationIdle >= 4,
                verifying.Instant, awaitingFlush);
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
                (bucket >= 4 && (stats[(int)OperationPhase.Copying, bucket]?.Samples ?? 0) >= 2))
                modeledOperations += load.Count;
        }

        double liveAdjustment = 0;
        double retryDelay = 0;
        foreach (var work in active.Values)
        {
            if (work.Operation.Type == OperationType.CreateDirectory)
                continue;
            var bucket = Bucket(work.Operation.Size);
            foreach (var factored in Stages)
            {
                if (factored >= work.Phase)
                    break;
                if (factored == OperationPhase.PreservingVersion && !work.Operation.ExpectedBackup.HasValue)
                    continue;
                remainingFileCost -= StageCost(factored, bucket, 1, work.Operation.Size);
            }
            retryDelay += Math.Max(0, work.RetryUntil - now);
            if (work.Phase == OperationPhase.Copying)
                AdjustLiveWork(work, bucket, work.Transfer, copying);
            if (work.Phase == OperationPhase.Verifying && verification == VerificationMode.Sha256)
                AdjustLiveWork(work, bucket, work.Verify, verifying);
        }

        // Costs are measured in worker-seconds. Observed occupancy converts them to wall time.
        var overlap = Math.Clamp(occupied.WorkerSeconds / Math.Max(occupied.OccupiedSeconds, 0.001), 1,
            Math.Max(1, Math.Min(workers, pending - pendingDirectories)));
        var totalRemaining = remainingDirectoryCost + Math.Max(0, remainingFileCost + liveAdjustment + retryDelay) / overlap + 0.15;
        var accountedWork = plannedDirectoryCost - remainingDirectoryCost +
            Math.Max(0, plannedFileCost - remainingFileCost) / overlap;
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
        if (plannedBytes == 0 || transferred == 0)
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
            Math.Clamp(accountedWork / (accountedWork + totalRemaining), 0, 0.995));

        void AdjustLiveWork(Work work, int bucket, long moved, LiveRate live)
        {
            var historical = Rate(work.Phase, bucket);
            var activeRate = live.WorkerCost;
            remainingFileCost -= moved * historical;
            if (activeRate.Samples >= 3 && moved > 0 && now - work.StageSince >= 1.5)
                liveAdjustment += Math.Max(0, work.Operation.Size - moved) * (activeRate.Value - historical);
        }
    }

    private double LoadCost(BucketLoad load, int bucket)
    {
        if (load.Count == 0)
            return 0;
        double total = 0;
        foreach (var stage in Stages)
            total += StageCost(stage, bucket, stage == OperationPhase.PreservingVersion ? load.Versions : load.Count, load.Bytes);
        return total;
    }

    private double StageCost(OperationPhase stage, int bucket, long count, long bytes) => stage switch
    {
        OperationPhase.Copying => bytes * Rate(stage, bucket),
        OperationPhase.Verifying when verification == VerificationMode.Basic => 0,
        OperationPhase.Verifying => verification == VerificationMode.Sha256
            ? count * 0.001 + bytes * Rate(stage, bucket) : count * Cost(stage, bucket, 0.0004),
        OperationPhase.Setup => count * Cost(stage, bucket, 0.004),
        OperationPhase.Flushing => count * Cost(stage, bucket, 0.008),
        OperationPhase.Metadata => count * Cost(stage, bucket, 0.002),
        OperationPhase.PreservingVersion => count * Cost(stage, bucket, preserve ? 0.012 : 0.003),
        _ => count * Cost(stage, bucket, 0.004)
    };

    private double Rate(OperationPhase stage, int bucket)
    {
        var nominal = 1 / (stage == OperationPhase.Copying ? 70d * 1_048_576 : 100d * 1_048_576);
        var live = RateFor(stage)?.WorkerCost;
        return Cost(stage, bucket, live is { Samples: >= 4 } ? live.Value : nominal);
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

    private Performance GetPerformance(OperationPhase stage, int bucket) => stats[(int)stage, bucket] ??= new Performance();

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
