using System.Diagnostics;

namespace CopyKeel.Core;

public enum OperationPhase
{
    Discovering, Enumerating, Comparing, Hashing, Planning, DirectoryCreation, Setup, Copying, Verifying,
    Metadata, Flushing, PreservingVersion, Committing, Finalizing, Paused, Cancelling, Finished, Error
}

public enum EtaConfidence { Unknown, Low, Medium, High }
public enum OperationOutcome { Completed, Failed, Skipped }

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
    bool Stalled);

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
        public long Verify;
        public OperationPhase Phase = OperationPhase.Setup;
    }

    private sealed class Performance
    {
        private readonly double[] recent = new double[13];
        private int next;
        private double last;
        private double mean;
        private double variance;
        private int streak;

        public int Samples { get; private set; }
        public double Value => mean;
        public double Variation => mean > 0 ? Math.Sqrt(variance) / mean : 1;
        public bool Changing => streak > 0;

        public void Add(double time, double value)
        {
            if (!(value > 0) || !double.IsFinite(value))
                return;
            if (Samples == 0)
                mean = value;
            else
            {
                var ratio = value / mean;
                streak = ratio is > 1.7 or < 0.59 ? streak + 1 : 0;
                var weight = Math.Clamp(1 - Math.Exp(-(time - last) / 8), 0.05, 0.55);
                if (streak >= 3)
                    weight = Math.Max(weight, 0.5);
                else if (Samples >= 5)
                {
                    Span<double> ordered = stackalloc double[13];
                    var count = Math.Min(Samples, recent.Length);
                    recent.AsSpan(0, count).CopyTo(ordered);
                    ordered[..count].Sort();
                    var median = ordered[count / 2];
                    value = Math.Clamp(value, median * 0.28, median * 3.6);
                }
                var change = value - mean;
                mean += weight * change;
                variance = (1 - weight) * (variance + weight * change * change);
            }
            recent[next] = value;
            next = (next + 1) % recent.Length;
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
    private readonly double started;
    private readonly Performance?[,] stats = new Performance?[19, 9];
    private readonly Performance transfers = new();
    private readonly BucketLoad[] workload = new BucketLoad[8];
    private readonly Dictionary<int, Work> active = [];
    private readonly bool exactTotal;
    private readonly VerificationMode verification;
    private readonly bool preserve;
    private readonly int workers;
    private readonly bool sameVolume;
    private readonly long plannedBytes;
    private readonly long plannedFiles;
    private long pending;
    private long pendingDirectories;
    private long pendingDirectoryMetadata;
    private long discovered, compared, committed, directories, errors, skipped, transferred, verified, committedBytes;
    private long sampledBytes;
    private double sampledAt;
    private double instant;
    private double? pauseStart;
    private double paused;
    private double lastActivity;
    private double lastEtaAt = -10;
    private double measuredWorkerSeconds;
    private double? estimatedProgress;
    private EtaRange eta;
    private bool finished;
    private bool ended;
    private OperationPhase phase = OperationPhase.Discovering;
    private string path = "";
    private int current = -1;

    public ProgressTracker(SyncPlan? plan = null, IMonotonicClock? clock = null)
    {
        this.clock = clock ?? new StopwatchClock();
        started = this.clock.Seconds;
        if (plan is null)
            return;
        exactTotal = true;
        verification = plan.Options.Verification;
        preserve = plan.Options.PreserveVersions;
        workers = plan.Options.Workers;
        sameVolume = plan.Original.Volume == plan.Backup.Volume;
        plannedBytes = plan.Summary.Space.Incoming;
        plannedFiles = plan.Summary.Files;
        pending = plan.Operations.Length;
        pendingDirectories = plan.Summary.Directories;
        pendingDirectoryMetadata = plan.IsArchiveTransfer ? 0 : pendingDirectories;
        foreach (var operation in plan.Operations)
        {
            if (operation.Type == OperationType.CreateDirectory)
                continue;
            var bucket = Bucket(operation.Size);
            workload[bucket] = workload[bucket].Add(operation, 1);
        }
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
        {
            phase = stage;
            path = relative;
            lastActivity = ActiveTime();
        }
    }

    public void AddDiscovered(long count) { lock (sync) { discovered += count; lastActivity = ActiveTime(); } }
    public void AddCompared(long count) { lock (sync) { compared += count; lastActivity = ActiveTime(); } }
    public void AddVerified(int count) { lock (sync) { verified += count; lastActivity = ActiveTime(); } }

    public void Begin(int index, PlannedOperation operation)
    {
        lock (sync)
        {
            var initial = operation.Type == OperationType.CreateDirectory ? OperationPhase.DirectoryCreation : OperationPhase.Setup;
            active[index] = new Work(operation) { Phase = initial };
            current = index;
            Observe(initial, operation.RelativePath);
        }
    }

    public void Stage(int index, OperationPhase stage)
    {
        lock (sync)
        {
            var work = active[index];
            current = index;
            work.Phase = stage;
            Observe(stage, work.Operation.RelativePath);
        }
    }

    public void Transfer(int index, int bytes)
    {
        lock (sync)
        {
            current = index;
            var work = active[index];
            phase = OperationPhase.Copying;
            path = work.Operation.RelativePath;
            work.Transfer += bytes;
            transferred += bytes;
            lastActivity = ActiveTime();
        }
    }

    public void VerifyBytes(int index, int bytes)
    {
        lock (sync)
        {
            active[index].Verify += bytes;
            verified += bytes;
            lastActivity = ActiveTime();
        }
    }

    public void Retrying(int index)
    {
        lock (sync)
        {
            var work = active[index];
            work.Transfer = work.Verify = 0;
            work.Phase = OperationPhase.Setup;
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
            measuredWorkerSeconds += seconds;
        }
    }

    public void Complete(int index, OperationOutcome outcome)
    {
        lock (sync)
        {
            if (!active.Remove(index, out var work))
                return;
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
                case OperationOutcome.Completed:
                    committed++;
                    committedBytes += operation.Size;
                    break;
                case OperationOutcome.Failed:
                    errors++;
                    break;
                case OperationOutcome.Skipped:
                    skipped++;
                    break;
            }
            lastActivity = ActiveTime();
        }
    }

    public OperationPhase PhaseOf(int index)
    {
        lock (sync)
            return active.TryGetValue(index, out var work) ? work.Phase : phase;
    }

    public void CompleteDirectoryMetadata()
    {
        lock (sync)
        {
            if (pendingDirectoryMetadata > 0)
                pendingDirectoryMetadata--;
            lastActivity = ActiveTime();
        }
    }

    public void SetPaused(bool isPaused)
    {
        lock (sync)
        {
            if (isPaused && pauseStart is null)
                pauseStart = WallTime();
            if (!isPaused && pauseStart is { } from)
            {
                paused += WallTime() - from;
                pauseStart = null;
            }
        }
    }

    public void Finish(bool finalized)
    {
        lock (sync)
        {
            SetPaused(false);
            ended = true;
            finished = finalized;
            if (finalized)
                phase = OperationPhase.Finished;
            else if (phase != OperationPhase.Cancelling)
                phase = OperationPhase.Error;
            eta = default;
        }
    }

    public ProgressSnapshot Snapshot()
    {
        lock (sync)
        {
            var now = ActiveTime();
            var sinceActivity = Math.Max(0, now - lastActivity);
            var sinceSample = now - sampledAt;
            if (sinceSample >= 0.5)
            {
                instant = (transferred - sampledBytes) / sinceSample;
                if (instant > 0)
                    transfers.Add(now, 1 / Math.Max(1, instant));
                sampledBytes = transferred;
                sampledAt = now;
            }
            if (exactTotal && !ended && phase is not OperationPhase.Cancelling && now - lastEtaAt >= 1)
            {
                (eta, estimatedProgress) = Estimate(now, sinceActivity);
                lastEtaAt = now;
            }

            active.TryGetValue(current, out var work);
            return new(pauseStart.HasValue ? OperationPhase.Paused : phase, path, discovered, compared, committed, directories,
                errors, skipped, pending, transferred, plannedBytes, committedBytes, verified, work?.Transfer ?? 0,
                work?.Operation.Size ?? 0, instant, transfers.Value > 0 ? 1 / transfers.Value : 0,
                now > 0 ? transferred / now : 0, now > 0 ? committed / now : 0, now > 0 ? directories / now : 0,
                TimeSpan.FromSeconds(now), TimeSpan.FromSeconds(WallTime()), TimeSpan.FromSeconds(WallTime() - now),
                TimeSpan.FromSeconds(sinceActivity), finished ? 1 : estimatedProgress, eta,
                !ended && !pauseStart.HasValue && sinceActivity >= 4);
        }
    }

    private (EtaRange Range, double? Fraction) Estimate(double now, double idle)
    {
        var totalRemaining = pendingDirectories * Cost(OperationPhase.DirectoryCreation, AllSizes, 0.008) +
            pendingDirectoryMetadata * Cost(OperationPhase.Finalizing, AllSizes, 0.003) + 0.15;
        double modeledOperations = 0;
        foreach (var (load, bucket) in workload.Select((load, index) => (load, index)))
        {
            if (load.Count == 0)
                continue;
            foreach (var stage in Stages)
            {
                var count = stage == OperationPhase.PreservingVersion ? load.Versions : load.Count;
                if (count == 0 || (stage == OperationPhase.Verifying && verification == VerificationMode.Basic))
                    continue;
                totalRemaining += StageCost(stage, bucket, count, load.Bytes);
            }

            if ((stats[(int)OperationPhase.Setup, bucket]?.Samples ?? 0) >= 4 ||
                (bucket >= 4 && (stats[(int)OperationPhase.Copying, bucket]?.Samples ?? 0) >= 2))
                modeledOperations += load.Count;
        }

        foreach (var work in active.Values)
        {
            if (work.Operation.Type == OperationType.CreateDirectory)
                continue;
            var bucket = Bucket(work.Operation.Size);
            foreach (var stage in Stages)
            {
                if (stage >= work.Phase)
                    break;
                if ((stage == OperationPhase.Verifying && verification == VerificationMode.Basic) ||
                    (stage == OperationPhase.PreservingVersion && !work.Operation.ExpectedBackup.HasValue))
                    continue;
                totalRemaining -= StageCost(stage, bucket, 1, work.Operation.Size);
            }
            if (work.Phase == OperationPhase.Copying)
                totalRemaining -= work.Transfer * Rate(OperationPhase.Copying, bucket);
            if (work.Phase == OperationPhase.Verifying && verification == VerificationMode.Sha256)
                totalRemaining -= work.Verify * Rate(OperationPhase.Verifying, bucket);
        }

        // Wall time and observed worker time bound how much overlap storage actually permits.
        var overlap = Math.Clamp(measuredWorkerSeconds / Math.Max(now, 0.001), 1,
            Math.Max(1, sameVolume ? Math.Min(workers, 1.35) : workers));
        totalRemaining = Math.Max(0.15, totalRemaining / overlap);
        var samples = (stats[(int)OperationPhase.Setup, AllSizes]?.Samples ?? 0) +
            (stats[(int)OperationPhase.DirectoryCreation, AllSizes]?.Samples ?? 0);
        if (now < 1.5 || (samples < 4 && transfers.Samples < 4))
            return (default, null);
        var coverage = modeledOperations / Math.Max(1, pending - pendingDirectories);
        var variation = Math.Max(transfers.Variation, stats[(int)OperationPhase.Flushing, AllSizes]?.Variation ?? 0);
        if (plannedBytes == 0 || transferred == 0)
            variation = stats[(int)OperationPhase.Setup, AllSizes]?.Variation ?? 0.5;
        var changing = transfers.Changing || (stats[(int)OperationPhase.Copying, AllSizes]?.Changing ?? false);
        var confidence = now >= 25 && coverage >= 0.8 && variation < 0.3 && !changing && idle < 2
            ? EtaConfidence.High
            : now >= 6 && (coverage >= 0.4 || transfers.Samples >= 10 || plannedFiles == 0) && variation < 0.8 && idle < 4
                ? EtaConfidence.Medium : EtaConfidence.Low;
        var uncertainty = Math.Clamp(0.13 + variation * 0.45 + (1 - Math.Min(coverage, 1)) * 0.2 +
            (changing ? 0.18 : 0) + Math.Min(0.4, idle / 30), 0.15, 0.85);
        var lower = Math.Clamp(totalRemaining * (1 - uncertainty), 0, TimeSpan.FromDays(3_650).TotalSeconds);
        var upper = Math.Clamp(totalRemaining * (1 + uncertainty) + Math.Max(0, idle - 3), lower, TimeSpan.FromDays(3_650).TotalSeconds);
        if (!double.IsFinite(lower) || !double.IsFinite(upper))
            return (default, null);
        return (new(TimeSpan.FromSeconds(lower), TimeSpan.FromSeconds(upper), confidence),
            Math.Clamp(now / (now + totalRemaining), 0, 0.995));
    }

    private double StageCost(OperationPhase stage, int bucket, long count, long bytes) => stage switch
    {
        OperationPhase.Copying => bytes * Rate(stage, bucket),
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
        if (stage == OperationPhase.Copying && transfers.Samples >= 4)
            nominal = Math.Max(nominal, transfers.Value);
        return Cost(stage, bucket, nominal);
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
    private double WallTime() => Math.Max(0, clock.Seconds - started);
    private double ActiveTime() => Math.Max(0, WallTime() - paused - (pauseStart is { } from ? WallTime() - from : 0));
}
