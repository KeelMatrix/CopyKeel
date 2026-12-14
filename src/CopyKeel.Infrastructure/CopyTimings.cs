namespace CopyKeel.Infrastructure;

public enum CopyStage
{
    Validation, Handles, Inspect, RecoveryWrites, Staging, Transfer, Verification,
    Metadata, Flush, Version, Commit, RecoveryCleanup
}

public readonly record struct CopyTiming(CopyStage Stage, long Count, TimeSpan WorkerTime, long Bytes);

/// <summary>Optional benchmark counters. Durations sum across workers and can exceed wall time.</summary>
public sealed class CopyTimings
{
    private readonly long[] counts = new long[Enum.GetValues<CopyStage>().Length];
    private readonly long[] ticks = new long[Enum.GetValues<CopyStage>().Length];
    private readonly long[] bytes = new long[Enum.GetValues<CopyStage>().Length];

    public void Record(CopyStage stage, double elapsedSeconds, long byteCount = 0)
    {
        var index = (int)stage;
        Interlocked.Increment(ref counts[index]);
        Interlocked.Add(ref ticks[index], TimeSpan.FromSeconds(elapsedSeconds).Ticks);
        Interlocked.Add(ref bytes[index], byteCount);
    }

    public IEnumerable<CopyTiming> Snapshot()
    {
        foreach (var stage in Enum.GetValues<CopyStage>())
        {
            var index = (int)stage;
            yield return new(stage, Interlocked.Read(ref counts[index]),
                TimeSpan.FromTicks(Interlocked.Read(ref ticks[index])), Interlocked.Read(ref bytes[index]));
        }
    }
}
