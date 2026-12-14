using System.Text.Json.Serialization;

namespace CopyKeel.Core;

public enum ComparisonMode { Fast, Smart, Strict }
public enum VerificationMode { Basic, Size, Sha256 }
public enum ComparisonStatus : byte
{
    MatchedDirectory, New, NewDirectory, Modified, Different, ProbablyIdentical,
    ContentIdentical, Conflict, BackupOnly, Unscanned, Error, Excluded
}

public enum ScanState : byte { Complete, Partial, Unscanned, Excluded, Failed }
public enum ProposedAction : byte { Skip, Copy, Update, Prepare, Review, Keep, Block, Inspect, Report }
public enum VerificationState : byte { None, Metadata, Sha256Match, Sha256Different, Revalidate }
public enum OperationType : byte { CreateDirectory, CopyFile, UpdateFile }
public enum AppTheme { System, Light, Dark }

public sealed record ComparisonOptions
{
    public int? Depth { get; init; } = 2;
    public ComparisonMode Mode { get; init; }
    public int ToleranceMilliseconds { get; init; } = 2_000;
    public string[] Exclusions { get; init; } = [];
    public bool ExcludeHidden { get; init; }
    public bool ExcludeSystem { get; init; }
    public int EnumerationWorkers { get; init; } = 1;
    public int HashWorkers { get; init; } = 1;

    public void Validate()
    {
        if (Depth is < 1 or > 32_767 || !Enum.IsDefined(Mode) || ToleranceMilliseconds is < 0 or > 60_000 ||
            EnumerationWorkers is < 1 or > 2 || HashWorkers is < 1 or > 8)
            throw new ArgumentException("Check depth, comparison mode, timestamp tolerance and worker limits.");
        _ = new Exclusions(Exclusions ?? throw new ArgumentException("Exclusions are missing."));
    }
}

public sealed record CopyOptions
{
    public VerificationMode Verification { get; init; } = VerificationMode.Size;
    public int Workers { get; init; } = 1;
    public int Retries { get; init; } = 2;
    public bool PreserveVersions { get; init; }

    public void Validate()
    {
        if (!Enum.IsDefined(Verification) || Workers is < 1 or > 8 || Retries is < 0 or > 5)
            throw new ArgumentException("Check verification, copy worker and retry settings.");
    }
}

public sealed record VolumeKey(string Id, uint Serial, string FileSystem);
public sealed record VolumeBinding(VolumeKey Volume, string RelativeRoot);
public sealed record Endpoint(string DisplayPath, string CanonicalPath, VolumeKey Volume, string RelativeRoot, ulong RootId)
{
    public VolumeBinding Binding => new(Volume, RelativeRoot);
}
public sealed record VolumeDetails(VolumeKey Key, string Label, long AvailableBytes, int AllocationUnit);

public sealed record Profile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "New profile";
    public string OriginalPath { get; init; } = "";
    public VolumeBinding? Destination { get; init; }
    public ComparisonOptions Comparison { get; init; } = new();
    public CopyOptions Copy { get; init; } = new();
    public DateTimeOffset? LastCompared { get; init; }
    public DateTimeOffset? LastSynchronized { get; init; }

    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 120 ||
            string.IsNullOrWhiteSpace(OriginalPath) || OriginalPath.Length > 32_767 || !Path.IsPathFullyQualified(OriginalPath))
            throw new ArgumentException("Enter a profile name and an absolute original path.");
        if (Destination is null || string.IsNullOrWhiteSpace(Destination.Volume?.Id) ||
            Destination.Volume.FileSystem is not ("NTFS" or "FAT32" or "exFAT"))
            throw new ArgumentException("The profile needs a supported backup volume.");
        RelativePath.Validate(Destination.RelativeRoot, allowEmpty: true);
        (Comparison ?? throw new ArgumentException("Comparison settings are missing.")).Validate();
        (Copy ?? throw new ArgumentException("Copy settings are missing.")).Validate();
    }
}

public readonly record struct FileStamp(long Size, long LastWriteTicks, FileAttributes Attributes)
{
    public bool IsDirectory => Attributes.HasFlag(FileAttributes.Directory);
    public bool Reparse => Attributes.HasFlag(FileAttributes.ReparsePoint);
    public DateTime LastWriteUtc => new(LastWriteTicks, DateTimeKind.Utc);
}

public readonly record struct DiskEntry(string Name, FileStamp Stamp);
public sealed record DirectoryListing(List<DiskEntry> Entries, bool CaseSensitive);

public interface IScanFileSystem
{
    DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken);
    FileStamp ReadStamp(Endpoint root, string relative);
    byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null);
}

public sealed class StaleDataException(string message) : IOException(message);
public sealed class SafetyException(string message) : IOException(message);

public static class RelativePath
{
    private static readonly char[] Invalid = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string Join(string directory, string name) => directory.Length == 0 ? name : directory + "\\" + name;

    public static string Parent(string relative)
    {
        var index = relative.LastIndexOf('\\');
        return index < 0 ? "" : relative[..index];
    }

    public static string Name(string relative) => relative[(relative.LastIndexOf('\\') + 1)..];

    public static void Validate(string relative, bool allowEmpty = false)
    {
        if (relative is null || relative.Length > 32_767 || (relative.Length == 0 && !allowEmpty))
            throw new ArgumentException("Invalid relative path.");
        if (relative.Length > 0)
        {
            foreach (var segment in relative.Split('\\'))
                if (!IsSafeName(segment))
                    throw new ArgumentException($"Invalid Windows path component: {segment}");
        }
    }

    public static bool IsSafeName(string name)
    {
        if (name.Length is 0 or > 255 || name.EndsWith('.') || name.EndsWith(' ') || name.IndexOfAny(Invalid) >= 0)
            return false;
        foreach (var character in name)
            if (character < 32)
                return false;

        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name.AsSpan() : name.AsSpan(0, dot)).TrimEnd(' ');
        return !stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase)
            && !(stem.Length == 4 && ("123456789¹²³".AsSpan().Contains(stem[3])) &&
                 (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) ||
                  stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)));
    }
}

public sealed class OperationControl(CancellationToken cancellationToken)
{
    private readonly System.Threading.Lock sync = new();
    private volatile TaskCompletionSource? paused;

    [JsonIgnore]
    public CancellationToken Token { get; } = cancellationToken;
    public bool IsPaused => paused is not null;

    public void Pause()
    {
        lock (sync)
            paused ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume()
    {
        lock (sync)
        {
            var previous = paused;
            paused = null;
            previous?.TrySetResult();
        }
    }

    public void Checkpoint()
    {
        Token.ThrowIfCancellationRequested();
        var waiting = paused;
        waiting?.Task.Wait(Token);
    }
}

public readonly record struct ComparisonResult(ComparisonStatus Status, ProposedAction Action, VerificationState Verification = VerificationState.None)
{
    public static ComparisonResult Classify(FileStamp? original, FileStamp? backup, long toleranceTicks, bool? verified = null)
    {
        if (original is null)
            return new(ComparisonStatus.BackupOnly, ProposedAction.Keep);
        if (backup is null)
            return original.Value.IsDirectory
                ? new(ComparisonStatus.NewDirectory, ProposedAction.Prepare)
                : new(ComparisonStatus.New, ProposedAction.Copy);
        var source = original.Value;
        var destination = backup.Value;
        if (source.IsDirectory != destination.IsDirectory)
            return new(ComparisonStatus.Conflict, ProposedAction.Block);
        if (source.IsDirectory)
            return new(ComparisonStatus.MatchedDirectory, ProposedAction.Skip);
        if (verified == true)
            return new(ComparisonStatus.ContentIdentical, ProposedAction.Skip, VerificationState.Sha256Match);
        var verification = verified == false ? VerificationState.Sha256Different : VerificationState.Metadata;
        var delta = source.LastWriteTicks - destination.LastWriteTicks;
        if (delta < -toleranceTicks)
            return new(ComparisonStatus.Conflict, ProposedAction.Review, verification);
        if (delta > toleranceTicks)
            return new(ComparisonStatus.Modified, ProposedAction.Update, verification);
        if (source.Size != destination.Size || verified == false)
            return new(ComparisonStatus.Different, ProposedAction.Review, verification);
        return new(ComparisonStatus.ProbablyIdentical, ProposedAction.Skip, verification);
    }
}
