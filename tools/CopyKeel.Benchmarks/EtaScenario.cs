using System.Collections.Immutable;
using System.IO;
using CopyKeel.Core;

namespace CopyKeel.Benchmarks;

internal static class EtaScenario
{
    private sealed class ManualClock : IMonotonicClock
    {
        public double Seconds { get; set; }
    }

    public static void Run()
    {
        const int count = 12_000;
        const double setup = 0.0025;
        const double metadata = 0.001;
        const double commit = 0.002;
        var durations = new double[count];
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>(count);
        var backup = SyntheticData.Backup;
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
        var plan = new SyncPlan(Guid.Empty, 0, Guid.Empty, SyntheticData.Original, backup, options,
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
        if (observations.Count > 0)
            Console.WriteLine($"ETA simulated cache slowdown: first estimate {first:N1} s; stabilized {stabilized:N1} s after slowdown; median absolute midpoint error " +
                $"{observations[observations.Count / 2]:P1}; range coverage {(double)hit / observations.Count:P1}; {observations.Count} observations");
    }

    private static double Throughput(int index) => index < 1500 ? 320d * 1_048_576 : 54d * 1_048_576;
    private static double Flush(int index) => index < 1500 ? 0.004 : 0.011 + (index % 91 == 0 ? 0.058 : 0);
}
