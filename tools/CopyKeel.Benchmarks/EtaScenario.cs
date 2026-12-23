using System.Collections.Immutable;
using System.IO;
using CopyKeel.App;
using CopyKeel.Core;

namespace CopyKeel.Benchmarks;

internal static class EtaScenario
{
    private sealed class ManualClock : IMonotonicClock
    {
        public double Seconds { get; set; }
    }

    public static void Run(Endpoint original, Endpoint backup)
    {
        var result = MixedSlowdown(original, backup);
        Console.WriteLine($"ETA simulated cache slowdown: first estimate {result.First:N1} s; stabilized {result.Stabilized:N1} s after slowdown; median absolute midpoint error " +
            $"{result.MedianError:P1}; range coverage {result.Coverage:P1}; {result.Observations} observations");
        RunInFlightSlowdown(original, backup);
        var phases = VerifiedQueue(original, backup);
        Console.WriteLine($"ETA verified queue after slowdown: median error {phases.MedianError:P1}, " +
            $"worst error {phases.WorstError:P1}, largest consecutive forecast ratio {phases.Jump:N2}x, " +
            $"{phases.Dropouts} seconds without a displayed estimate");
        Console.WriteLine($"ETA tiny-file size shift: error {TinyFileShift(original, backup):P1}");
    }

    internal readonly record struct QueueResult(double MedianError, double WorstError, double Jump, int Dropouts);

    // Switch from cached to sustained writes. Verification keeps its own steady pace.
    // Observe every second, including transitions between files and between writes and reads.
    internal static QueueResult VerifiedQueue(Endpoint original, Endpoint backup)
    {
        const int count = 80;
        const int cached = 8;
        const int size = 1_600_000_000;
        const int writeSeconds = 20;
        const int verifySeconds = 4;
        var op = new PlannedOperation(OperationType.CopyFile, "fixture", new(size, 0, FileAttributes.Normal),
            null, false, -1, false);
        var plan = new SyncPlan(Guid.Empty, 0, Guid.Empty, original, backup,
            new() { Verification = VerificationMode.Sha256 }, Enumerable.Repeat(op, count).ToImmutableArray(),
            new(count, 0, 0, new((long)count * size, 0, 0, 0), false, []));
        var clock = new ManualClock();
        var tracker = new ProgressTracker(plan, clock);
        var display = new CopyProgressDisplay("Backing up files");
        var errors = new List<double>();
        double previous = 0, jump = 1;
        var dropouts = 0;
        var end = cached * (2 + verifySeconds) + (count - cached) * (writeSeconds + verifySeconds);
        for (var i = 0; i < cached + 12; i++)
        {
            tracker.Begin(i, op);
            tracker.Record(OperationPhase.Setup, size, 0.001);
            Transfer(OperationPhase.Copying, i < cached ? 2 : writeSeconds);
            Transfer(OperationPhase.Verifying, verifySeconds);
            tracker.Complete(i, OperationOutcome.Completed);

            void Transfer(OperationPhase stage, int duration)
            {
                tracker.Stage(i, stage);
                for (var second = 1; second <= duration; second++)
                {
                    clock.Seconds++;
                    if (stage == OperationPhase.Copying) tracker.Transfer(i, size / duration);
                    else tracker.VerifyBytes(i, size / duration);
                    var sample = tracker.Snapshot();
                    var text = display.Update(sample).Timing;
                    if (i < cached) continue;
                    if (!text.StartsWith("About ", StringComparison.Ordinal)) dropouts++;
                    // Allow the first few measurements to confirm a new speed.
                    if (i == cached && stage == OperationPhase.Copying && second < 8) continue;
                    var prediction = (sample.Eta.Minimum!.Value.TotalSeconds + sample.Eta.Maximum!.Value.TotalSeconds) / 2;
                    var remaining = end - clock.Seconds;
                    errors.Add(Math.Abs(prediction - remaining) / remaining);
                    if (previous > 0)
                        jump = Math.Max(jump, Math.Max(prediction / previous, previous / prediction));
                    previous = prediction;
                }
                tracker.Record(stage, size, duration, size);
            }
        }
        errors.Sort();
        return new(errors[errors.Count / 2], errors[^1], jump, dropouts);
    }

    internal static double TinyFileShift(Endpoint original, Endpoint backup)
    {
        const int small = 100;
        const int queued = 10_000;
        const double rate = 80 * 1_048_576;
        const double overhead = 0.02;
        const double open = 0.0005;
        var operations = Enumerable.Range(0, small + queued).Select(i =>
            new PlannedOperation(OperationType.CopyFile, "fixture", new(i < small ? 1 : 4096, 0, FileAttributes.Normal),
                null, false, -1, false)).ToImmutableArray();
        var plan = new SyncPlan(Guid.Empty, 0, Guid.Empty, original, backup, new() { Verification = VerificationMode.Basic },
            operations, new(operations.Length, 0, 0, new(small + queued * 4096, 0, 0, 0), false, []));
        var clock = new ManualClock();
        var tracker = new ProgressTracker(plan, clock);
        for (var i = 0; i < small; i++)
        {
            tracker.Begin(i, operations[i]);
            clock.Seconds += overhead;
            tracker.Record(OperationPhase.Setup, 1, overhead);
            tracker.Stage(i, OperationPhase.Copying);
            clock.Seconds += open + 1 / rate;
            tracker.Transfer(i, 1);
            tracker.Record(OperationPhase.Copying, 1, open + 1 / rate, 1);
            tracker.Complete(i, OperationOutcome.Completed);
        }
        var estimate = tracker.Snapshot().Eta;
        var predicted = (estimate.Minimum!.Value.TotalSeconds + estimate.Maximum!.Value.TotalSeconds) / 2;
        var actual = queued * (overhead + open + 4096 / rate);
        return Math.Abs(predicted - actual) / actual;
    }

    internal readonly record struct MixedResult(double? First, double? Stabilized, double MedianError, double Coverage, int Observations);

    internal static MixedResult MixedSlowdown(Endpoint original, Endpoint backup)
    {
        const int count = 12_000;
        const double setup = 0.0025;
        const double metadata = 0.001;
        const double commit = 0.002;
        var durations = new double[count];
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>(count);
        var timestamp = DateTime.UtcNow.Ticks;
        long total = 0;
        for (var index = 0; index < count; index++)
        {
            var size = index % 40 == 0 ? 16L << 20 : index % 9 == 0 ? 0 : 1L << (index % 8 + 10);
            operations.Add(new(OperationType.CopyFile, "fixture", new(size, timestamp, FileAttributes.Normal), null, false, -1, false));
            total += size;
            durations[index] = setup + metadata + commit + Flush(index) + (size / Throughput(index));
        }
        var options = new CopyOptions();
        var plan = new SyncPlan(Guid.Empty, 0, Guid.Empty, original, backup, options,
            operations.MoveToImmutable(), new(count, 0, 0, new(total, total, total, 0), false, []));
        var clock = new ManualClock();
        var tracker = new ProgressTracker(plan, clock);
        var totalSeconds = durations.Sum();
        var observations = new List<double>();
        var hit = 0;
        double? first = null;
        double? stabilized = null;
        double? slowerStart = null;
        var consecutive = 0;
        for (var index = 0; index < count; index++)
        {
            if (index == 1500)
                slowerStart = clock.Seconds;
            var op = plan.Operations[index];
            tracker.Begin(index, op);
            Stage(OperationPhase.Setup, setup);
            tracker.Stage(index, OperationPhase.Copying);
            if (op.Size > 0)
            {
                tracker.Transfer(index, checked((int)op.Size));
                Stage(OperationPhase.Copying, op.Size / Throughput(index), op.Size);
            }
            Stage(OperationPhase.Metadata, metadata);
            Stage(OperationPhase.Flushing, Flush(index));
            Stage(OperationPhase.Committing, commit);
            tracker.Complete(index, OperationOutcome.Completed);

            if (index % 80 == 0 && tracker.Snapshot().Eta is { Minimum: { } low, Maximum: { } high })
            {
                first ??= clock.Seconds;
                var remaining = totalSeconds - clock.Seconds;
                var midpoint = (low.TotalSeconds + high.TotalSeconds) / 2;
                var relativeError = Math.Abs(midpoint - remaining) / remaining;
                observations.Add(relativeError);
                if (remaining >= low.TotalSeconds && remaining <= high.TotalSeconds)
                    hit++;
                if (slowerStart is { } began && stabilized is null)
                {
                    consecutive = relativeError < 0.2 ? consecutive + 1 : 0;
                    if (consecutive >= 3)
                        stabilized = clock.Seconds - began;
                }
            }

            void Stage(OperationPhase stage, double seconds, long bytes = 0)
            {
                tracker.Stage(index, stage);
                clock.Seconds += seconds;
                tracker.Record(stage, op.Size, seconds, bytes);
            }
        }
        observations.Sort();
        return observations.Count == 0 ? default :
            new(first, stabilized, observations[observations.Count / 2], (double)hit / observations.Count, observations.Count);
    }

    private static void RunInFlightSlowdown(Endpoint original, Endpoint backup)
    {
        const int history = 24;
        const long finalSize = 8_000_000_000;
        const long earlierSize = 1_500_000_000;
        const int fast = 500_000_000;
        const int slow = 80_000_000;
        const int fastSeconds = 8;
        var operations = Enumerable.Range(0, history + 1).Select(index =>
            new PlannedOperation(OperationType.CopyFile, "fixture",
                new(index == history ? finalSize : earlierSize, 0, FileAttributes.Normal), null, false, -1, false))
            .ToImmutableArray();
        var volume = new SpaceEstimate(finalSize + history * earlierSize, 0, 0, 0);
        var plan = new SyncPlan(Guid.Empty, 0, Guid.Empty, original, backup,
            new() { Verification = VerificationMode.Basic }, operations, new(history + 1, 0, 0, volume, false, []));
        var clock = new ManualClock();
        var tracker = new ProgressTracker(plan, clock);
        for (var index = 0; index < history; index++)
        {
            tracker.Begin(index, operations[index]);
            clock.Seconds += 0.01;
            tracker.Record(OperationPhase.Setup, earlierSize, 0.01);
            tracker.Stage(index, OperationPhase.Copying);
            clock.Seconds += (double)earlierSize / fast;
            tracker.Transfer(index, (int)earlierSize);
            tracker.Record(OperationPhase.Copying, earlierSize, (double)earlierSize / fast, earlierSize);
            tracker.Complete(index, OperationOutcome.Completed);
            _ = tracker.Snapshot();
        }
        tracker.Begin(history, operations[history]);
        tracker.Stage(history, OperationPhase.Copying);
        for (var second = 0; second < fastSeconds; second++)
        {
            clock.Seconds++;
            tracker.Transfer(history, fast);
            _ = tracker.Snapshot();
        }
        var errors = new List<double>();
        var inside = 0;
        var stable = 0;
        int? stableAfter = null;
        double? afterTen = null;
        var slowSeconds = (finalSize - (long)fast * fastSeconds) / slow;
        for (var second = 1; second < slowSeconds; second++)
        {
            clock.Seconds++;
            tracker.Transfer(history, slow);
            var estimate = tracker.Snapshot().Eta;
            if (estimate is not { Minimum: { } low, Maximum: { } high })
                continue;
            var actual = slowSeconds - second;
            var midpoint = (low.TotalSeconds + high.TotalSeconds) / 2;
            var error = Math.Abs(midpoint - actual) / actual;
            errors.Add(error);
            if (second == 10)
                afterTen = error;
            if (actual >= low.TotalSeconds && actual <= high.TotalSeconds)
                inside++;
            stable = error < 0.20 ? stable + 1 : 0;
            if (stable == 3)
                stableAfter ??= second;
        }
        errors.Sort();
        if (errors.Count > 0)
            Console.WriteLine($"ETA simulated in-file slowdown after {history} fast files: stabilized {stableAfter?.ToString() ?? "outside trace"} s; " +
                $"error at 10 s {afterTen:P1}; median midpoint error {errors[errors.Count / 2]:P1}; range coverage {(double)inside / errors.Count:P1}");
    }

    private static double Throughput(int index) => index < 1500 ? 320d * 1_048_576 : 54d * 1_048_576;
    private static double Flush(int index) => index < 1500 ? 0.004 : 0.011 + (index % 91 == 0 ? 0.058 : 0);
}
