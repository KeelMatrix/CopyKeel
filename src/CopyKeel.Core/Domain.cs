using System.Text.Json.Serialization;

namespace CopyKeel.Core;

public enum RestoreMode { MissingOnly, ReviewAll }
public enum ComparisonMode { Fast, Smart, Strict }
public enum VerificationMode { Basic, Size, Sha256 }
public enum ComparisonStatus : byte
{
    MatchedDirectory, New, NewDirectory, Modified, Different, ProbablyIdentical,
    ContentIdentical, MatchingLink, Conflict, BackupOnly, Unscanned, Error, Excluded, AlreadyExists, MatchingFolderIcon
}

public enum ScanState : byte { Complete, Partial, Unscanned, Excluded, Failed }
public enum ProposedAction : byte { Skip, Copy, Update, Prepare, Review, Keep, Block, Inspect, Report }
public enum VerificationState : byte
{
    None, Metadata, SizeDifferent, LinkMatch, Sha256Match, Sha256Different, Revalidate, FolderIconMatch, FolderIconDifferent
}
public enum OperationType : byte { CreateDirectory, CopyFile, UpdateFile, MoveFile, FolderIconMetadata }
public enum AppTheme { System, Light, Dark }

public sealed record ComparisonOptions
{
    public int? Depth { get; init; }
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
public sealed record VolumeBinding(VolumeKey Volume, string RelativeRoot)
{
    public bool Overlaps(VolumeBinding other)
    {
        return Volume.Id.Equals(other.Volume.Id, StringComparison.OrdinalIgnoreCase) &&
            (Contains(RelativeRoot, other.RelativeRoot) || Contains(other.RelativeRoot, RelativeRoot));

        static bool Contains(string ancestor, string child) => ancestor.Length == 0 ||
            ancestor.Equals(child, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(ancestor + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
public sealed record Endpoint(string DisplayPath, string CanonicalPath, VolumeKey Volume, string RelativeRoot, ulong RootId)
{
    public VolumeBinding Binding => new(Volume, RelativeRoot);

    public bool Overlaps(Endpoint other) =>
        RootId == other.RootId && Volume.Id.Equals(other.Volume.Id, StringComparison.OrdinalIgnoreCase) ||
        Binding.Overlaps(other.Binding);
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

public sealed record SymbolicLinkStamp(uint Tag, string Sha256)
{
    public const uint WindowsTag = 0xA000000C;
    public const uint WslTag = 0xA000001D;
}

public readonly record struct FileStamp(long Size, long LastWriteTicks, FileAttributes Attributes, SymbolicLinkStamp? Link = null)
{
    public bool IsDirectory => IsDirectoryObject && Link is null;
    public bool IsDirectoryObject => Attributes.HasFlag(FileAttributes.Directory);
    public bool Reparse => Attributes.HasFlag(FileAttributes.ReparsePoint);
    public DateTime LastWriteUtc => new(LastWriteTicks, DateTimeKind.Utc);
}

public readonly record struct DiskEntry(string Name, FileStamp Stamp);
public readonly record struct DirectoryIdentity(ulong FileId, long CreationTime);
public sealed record DirectoryListing(List<DiskEntry> Entries, bool CaseSensitive, DirectoryIdentity? Identity = null);
public readonly record struct PathObservation(FileStamp Stamp, DirectoryIdentity? Identity = null)
{
    // Windows reports this independently of the user-settable last-write time.
    public long? Changed { get; init; }
}

public readonly record struct ObservedHash(byte[] Digest, PathObservation Observation);

public interface IScanFileSystem
{
    DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken);
    DirectoryIdentity? RootIdentity(Endpoint root, OperationControl control) => List(root, "", control.Token).Identity;
    DirectoryListing List(Endpoint root, string relative, OperationControl control, Action<int> discovered)
    {
        control.Checkpoint();
        var listing = List(root, relative, control.Token);
        discovered(listing.Entries.Count);
        return listing;
    }

    PathObservation? Probe(Endpoint root, string relative, OperationControl control)
    {
        var entries = List(root, RelativePath.Parent(relative), control.Token);
        var name = RelativePath.Name(relative);
        var matches = entries.Entries.Where(item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, name)).Take(2).ToArray();
        if (matches.Length > 1 || (entries.CaseSensitive && matches.Length == 1 && matches[0].Name != name))
            throw new SafetyException($"The directory contains a colliding name: {relative}");
        return matches.Length == 0 ? null : new(matches[0].Stamp);
    }

    FolderIconFile? ReadFolderIconFile(Endpoint root, string relative, FileStamp expected,
        DirectoryIdentity? parent, OperationControl control) => null;

    bool IsManagedArtifact(Endpoint root, string relative, FileStamp stamp) => false;
    FileStamp ReadStamp(Endpoint root, string relative);
    FileStamp ReadStamp(Endpoint root, string relative, DirectoryIdentity? parent) => ReadStamp(root, relative);
    byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null);
    byte[] Hash(Endpoint root, string relative, FileStamp expected, DirectoryIdentity? parent, OperationControl control,
        Action<int>? bytes = null) => Hash(root, relative, expected, control, bytes);

    // Implementations with pinned file handles can additionally bind the digest
    // to identity and change-time evidence. A plain digest is advisory only.
    ObservedHash HashObserved(Endpoint root, string relative, FileStamp expected, DirectoryIdentity? parent,
        OperationControl control, Action<int>? bytes = null) =>
        new(Hash(root, relative, expected, parent, control, bytes), default);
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
    private readonly Dictionary<int, int> workers = [];
    private readonly HashSet<int> waitingWorkers = [];
    private TaskCompletionSource? pause;
    private volatile PauseState state;

    [JsonIgnore]
    public CancellationToken Token { get; } = cancellationToken;
    public bool IsPaused => state != PauseState.Running;
    internal event Action<PauseState>? PauseChanged;

    public WorkerScope EnterWorker()
    {
        var thread = Environment.CurrentManagedThreadId;
        lock (sync)
        {
            workers[thread] = workers.GetValueOrDefault(thread) + 1;
            UpdatePauseState();
        }
        return new(this, thread, 0);
    }

    // The calling thread performs no work while a parallel group owns the operation.
    public WorkerScope SuspendWorker()
    {
        var thread = Environment.CurrentManagedThreadId;
        lock (sync)
        {
            if (!workers.Remove(thread, out var count))
                return default;
            UpdatePauseState();
            return new(this, thread, count);
        }
    }

    public readonly struct WorkerScope : IDisposable
    {
        private readonly OperationControl? control;
        private readonly int thread;
        private readonly int suspended;

        internal WorkerScope(OperationControl control, int thread, int suspended) =>
            (this.control, this.thread, this.suspended) = (control, thread, suspended);

        public void Dispose() => control?.LeaveWorker(thread, suspended);
    }

    public void Pause()
    {
        lock (sync)
        {
            pause ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            UpdatePauseState();
        }
    }

    public void Resume()
    {
        lock (sync)
        {
            var previous = pause;
            pause = null;
            waitingWorkers.Clear();
            UpdatePauseState();
            previous?.TrySetResult();
        }
    }

    public void Checkpoint()
    {
        var thread = Environment.CurrentManagedThreadId;
        while (true)
        {
            Token.ThrowIfCancellationRequested();
            if (state == PauseState.Running)
                return;
            TaskCompletionSource? requested;
            lock (sync)
            {
                requested = pause;
                if (requested is null)
                    return;
                if (workers.ContainsKey(thread))
                    waitingWorkers.Add(thread);
                UpdatePauseState();
            }
            try
            {
                requested.Task.Wait(Token);
            }
            finally
            {
                lock (sync)
                {
                    if (ReferenceEquals(requested, pause))
                    {
                        waitingWorkers.Remove(thread);
                        UpdatePauseState();
                    }
                }
            }
        }
    }

    private void LeaveWorker(int thread, int suspended)
    {
        lock (sync)
        {
            if (suspended != 0)
                workers[thread] = workers.GetValueOrDefault(thread) + suspended;
            else if (workers[thread] == 1)
                workers.Remove(thread);
            else
                workers[thread]--;
            UpdatePauseState();
        }
    }

    private void UpdatePauseState()
    {
        var next = pause is null ? PauseState.Running :
            workers.Count != 0 && waitingWorkers.Count == workers.Count ? PauseState.Paused : PauseState.Requested;
        if (state == next)
            return;
        state = next;
        PauseChanged?.Invoke(next);
    }
}

internal enum PauseState { Running, Requested, Paused }

public readonly record struct ComparisonResult(ComparisonStatus Status, ProposedAction Action, VerificationState Verification = VerificationState.None)
{
    // Only an otherwise ordinary pair on a volume that forbids replacement
    // can be read for comparison while blocked.
    public bool ReplacementRestricted { get; init; }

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
        if (source.Size == destination.Size && verified == true)
            return new(ComparisonStatus.ContentIdentical, ProposedAction.Skip, VerificationState.Sha256Match);
        var verification = source.Size != destination.Size ? VerificationState.SizeDifferent :
            verified == false ? VerificationState.Sha256Different : VerificationState.Metadata;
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
