using System.Globalization;
using System.Text.Json;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

public enum RecoveryReviewAction { RetryAutomatic, RestorePrevious, PreserveConflicts, Complete }
public enum RecoveryFileState { Unavailable, Absent, Present }
public sealed record RecoveryReviewFile(string Location, string Evidence, RecoveryFileState State = RecoveryFileState.Unavailable);
public sealed record RecoveryReviewOutcome(bool Resolved, string Message);
public sealed record RecoveryReviewItem(
    Guid Id, string DestinationPath, string ExpectedVolume, string Stage,
    RecoveryReviewFile Installed, RecoveryReviewFile Previous, RecoveryReviewFile Temporary,
    string VerificationEvidence, string Reason, IReadOnlyList<string> PreservedFiles,
    IReadOnlyList<RecoveryReviewAction> AvailableActions, bool CanOpenDirectory)
{
    public bool IsRestore { get; init; }
    public bool IsMove { get; init; }
    public string? MoveSourceLocation { get; init; }
    public string OriginalLocation { get; init; } = DestinationPath;
    internal string? RecordToken { get; init; }
    internal RecoveryObservation[] Observations { get; init; } = [];
}

internal enum RecoveryPart { Installed, Previous, Temporary, Restore }
internal sealed record RecoveryMove(RecoveryPart Part, Guid NameId, RecoveryFile Before, RecoveryFile? After = null)
{
    public string Name(string finalName) => Part == RecoveryPart.Restore
        ? finalName
        : $"CopyKeel-recovered-{NameId:N}-{Part.ToString().ToLowerInvariant()}";
}

internal sealed record ManualRecovery(RecoveryMove[] Moves);
internal sealed record RecoveryObservation(string Location, RecoveryFile? File, string? Error = null)
{
    public bool IsAbsent => File is null && Error is null;
}

public sealed partial class RecoveryStore
{
    private readonly System.Threading.Lock reviewCacheGate = new();
    private readonly Dictionary<Guid, string> reviewReasons = [];
    private readonly Dictionary<Guid, RecoveryFile> rejectedFinals = [];

    private void RememberRejectedFinal(Guid id, RecoveryFile observed)
    {
        lock (reviewCacheGate)
        {
            if (rejectedFinals.Count >= RecordLimit)
                rejectedFinals.Clear();
            rejectedFinals[id] = observed;
        }
    }

    private bool IsRejectedFinal(ActiveMutation record, RecoveryObservation[] observations)
    {
        lock (reviewCacheGate)
            return rejectedFinals.TryGetValue(record.Id, out var observed) && observations[0].File == observed;
    }

    private void RememberReviewReason(Guid id, string reason)
    {
        lock (reviewCacheGate)
        {
            if (reviewReasons.Count >= RecordLimit)
                reviewReasons.Clear();
            reviewReasons[id] = reason;
        }
    }

    private string? GetReviewReason(Guid id)
    {
        lock (reviewCacheGate)
            return reviewReasons.GetValueOrDefault(id);
    }

    private void ClearReviewEvidence(Guid id, bool includeRejectedFinal = false)
    {
        lock (reviewCacheGate)
        {
            reviewReasons.Remove(id);
            if (includeRejectedFinal)
                rejectedFinals.Remove(id);
        }
    }

    public IReadOnlyList<RecoveryReviewItem> Review(CancellationToken cancellationToken = default)
    {
        using var exclusive = Lock();
        var results = new List<RecoveryReviewItem>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Take(RecordLimit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                    throw new SafetyException("The recovery record name is invalid.");
                var record = ReadReviewRecord(id);
                results.Add(ReviewOne(record));
            }
            catch (Exception failure) when (IsReviewFailure(failure))
            {
                var unknown = new RecoveryReviewFile("Unknown", "The record could not be authenticated.");
                results.Add(new(Guid.Empty, $"Recovery record {Path.GetFileName(path)}", "Unknown", "Unreadable",
                    unknown, unknown, unknown, "Unavailable", failure.Message, [], [], false));
            }
        }
        return results;
    }

    public RecoveryReviewOutcome Resolve(RecoveryReviewItem review, RecoveryReviewAction action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        using var exclusive = Lock();
        cancellationToken.ThrowIfCancellationRequested();
        var record = ReadReviewRecord(review.Id);
        RequireRecordToken(review, record);
        if (!review.AvailableActions.Contains(action))
            throw new SafetyException("This recovery action was not available in the displayed review.");
        if (record.Move is not null)
            return ResolveMoveReview(record, review, action, cancellationToken);
        if (action == RecoveryReviewAction.RetryAutomatic && record.Manual is not null)
            throw new SafetyException("Finish reviewing the confirmed manual moves before retrying automatic recovery.");
        using var parent = PinReviewParent(record);
        using var version = PinReviewVersion(record);
        var current = Observe(record, parent, version);
        if (!review.Observations.SequenceEqual(current))
            throw new StaleDataException("The recovery files changed. Review the updated evidence before confirming.");
        if (!GetActions(record, current).Contains(action))
            throw new SafetyException("This action is no longer safe. Review the updated evidence.");

        try
        {
            switch (action)
            {
                case RecoveryReviewAction.RetryAutomatic:
                    ResolveOne(record, cancellationToken);
                    ClearReviewEvidence(record.Id, includeRejectedFinal: true);
                    return new(true, "Automatic recovery resolved the record.");
                case RecoveryReviewAction.RestorePrevious:
                    record = RecordMoves(record, current, [RecoveryPart.Restore]);
                    ApplyMoves(record, parent, version, RecoveryPart.Restore, cancellationToken);
                    ClearReviewEvidence(record.Id);
                    return new(false, "The identified previous file was restored. Review any remaining files before resolving the record.");
                case RecoveryReviewAction.PreserveConflicts:
                    record = RecordMoves(record, current, Conflicts(record, current));
                    ApplyMoves(record, parent, version, null, cancellationToken);
                    ClearReviewEvidence(record.Id);
                    return new(false, "The conflicting files were preserved under separate names. Review the recorded locations.");
                case RecoveryReviewAction.Complete:
                    CompleteManual(record, parent, version, current, cancellationToken);
                    ClearReviewEvidence(record.Id, includeRejectedFinal: true);
                    return new(true, "The relevant files are accounted for and the recovery record was resolved.");
                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
        }
        catch (Exception failure) when (IsReviewFailure(failure))
        {
            RememberReviewReason(record.Id, failure.Message);
            throw;
        }
    }

    public string GetRecoveryDirectory(RecoveryReviewItem review)
    {
        ArgumentNullException.ThrowIfNull(review);
        using var exclusive = Lock();
        var record = ReadReviewRecord(review.Id);
        RequireRecordToken(review, record);
        if (record.Move is not null)
            return MoveRecoveryDirectory(record);
        using var parent = PinReviewParent(record);
        var mounted = new WindowsFileSystem().Resolve(record.Backup.Binding);
        if (mounted.RootId != record.Backup.RootId)
            throw new SafetyException("The mounted path is not the recorded destination folder.");
        return Path.Combine(mounted.DisplayPath, RelativePath.Parent(record.RelativePath));
    }

    private RecoveryReviewItem ReviewOne(ActiveMutation record)
    {
        if (record.Move is not null)
            return ReviewMove(record);
        var parentPath = Path.Combine(record.Backup.CanonicalPath, RelativePath.Parent(record.RelativePath));
        var observations = new[]
        {
            new RecoveryObservation(Path.Combine(parentPath, RelativePath.Name(record.RelativePath)), null, "Unavailable."),
            new RecoveryObservation(PreviousLocation(record), null, "Unavailable."),
            new RecoveryObservation(Path.Combine(parentPath, record.TempName), null, "Unavailable.")
        };
        var canOpen = false;
        string? issue = null;
        try
        {
            using var parent = PinReviewParent(record);
            canOpen = true;
            WindowsFileSystem.DirectoryLease? version = null;
            try
            {
                version = PinReviewVersion(record);
            }
            catch (Exception failure) when (IsReviewFailure(failure))
            {
                issue = failure.Message;
            }
            using (version)
                observations = Observe(record, parent, version, issue);
        }
        catch (Exception failure) when (IsReviewFailure(failure))
        {
            issue = failure.Message;
        }

        var moves = record.Manual?.Moves ?? [];
        var preserved = moves.Select((move, index) => (move, observation: observations.ElementAtOrDefault(index + 3)))
            .Where(item => item.move.Part != RecoveryPart.Restore && item.observation is { File: { } file } &&
                MatchesMove(item.move, file))
            .Select(item => item.observation!.Location)
            .ToArray();
        return new RecoveryReviewItem(record.Id, observations[0].Location,
            $"{record.Backup.Volume.Id} · serial {record.Backup.Volume.Serial:X8} · {record.Backup.Volume.FileSystem}",
            record.RestoreSource is null ? record.Stage.ToString() : $"Restore · {record.Stage}",
            Describe(observations[0], record.Installed ?? record.Temporary ?? record.Prior),
            Describe(observations[1], record.Displaced ?? record.Prior), Describe(observations[2], record.Temporary),
            DescribeVerification(record),
            issue ?? GetReviewReason(record.Id) ?? Explain(record, observations), preserved,
            GetActions(record, observations), canOpen)
        {
            IsRestore = record.RestoreSource is not null,
            OriginalLocation = Path.Combine(record.Backup.DisplayPath, record.RelativePath),
            RecordToken = ReviewToken(record),
            Observations = observations
        };
    }

    private static string DescribeVerification(ActiveMutation record)
    {
        if (record.LinkSource?.Link is { } link)
            return $"Recorded link SHA-256 · {link.Sha256}";
        if (record.Sha256 is not { } digest)
            return "No content digest was recorded.";
        var contents = $"Recorded SHA-256 · {digest}";
        return record.StreamsSha256 is { } streams ? $"{contents}\nAlternate data streams SHA-256 · {streams}" : contents;
    }

    private ActiveMutation ReadReviewRecord(Guid id)
    {
        if (id == Guid.Empty)
            throw new SafetyException("The active recovery record cannot be identified.");
        var record = LocalState.ReadJson<ActiveMutation>(PathFor(id));
        Validate(record);
        if (record.Id != id)
            throw new SafetyException("The recovery record name does not match its contents.");
        ValidateManual(record);
        return record;
    }

    private static void ValidateManual(ActiveMutation record)
    {
        if (record.Manual is not { } manual)
            return;
        if (manual.Moves is not { Length: > 0 and <= 4 } || manual.Moves.Any(move => move is null ||
            !Enum.IsDefined(move.Part) || move.NameId == Guid.Empty || move.Before.Identity.Id == 0 ||
            (move.After is { } after && !SameMovedFile(move.Before, after))) ||
            manual.Moves.Select(move => move.Part).Distinct().Count() != manual.Moves.Length ||
            manual.Moves.Select(move => move.NameId).Distinct().Count() != manual.Moves.Length ||
            manual.Moves.Any(move => move.Part == RecoveryPart.Previous) &&
            manual.Moves.Any(move => move.Part == RecoveryPart.Restore))
            throw new SafetyException("The manual recovery record has invalid move evidence.");
    }

    private static string ReviewToken(ActiveMutation record) => JsonSerializer.Serialize(record, LocalState.Json);

    private static void RequireRecordToken(RecoveryReviewItem review, ActiveMutation record)
    {
        if (review.RecordToken != ReviewToken(record))
            throw new StaleDataException("The recovery record changed. Refresh the review before confirming.");
    }

    private static WindowsFileSystem.DirectoryLease PinReviewParent(ActiveMutation record)
    {
        var lease = WindowsFileSystem.Pin(record.Backup, RelativePath.Parent(record.RelativePath));
        try
        {
            if (WindowsNative.Inspect(lease.Handle).Identity != record.Parent)
                throw new SafetyException("The affected directory is not the directory recorded when copying.");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static WindowsFileSystem.DirectoryLease? PinReviewVersion(ActiveMutation record) =>
        record.Version is { } key ? VersionVault.PinExisting(record.Backup, key) : null;

    private static string PreviousLocation(ActiveMutation record)
    {
        if (record.Version is not { } version)
            return Path.Combine(record.Backup.CanonicalPath, RelativePath.Parent(record.RelativePath), record.RollbackName);
        var vaultRoot = version.InsideBackup ? record.Backup.CanonicalPath :
            Path.Combine(record.Backup.Volume.Id + "\\", RelativePath.Parent(record.Backup.RelativeRoot));
        return Path.Combine(vaultRoot, ".CopyKeel", "Versions", $"{version.Profile:N}",
            version.Digest, version.Stamp, VersionVault.DataName);
    }

    private static RecoveryObservation[] Observe(ActiveMutation record, WindowsFileSystem.DirectoryLease parent,
        WindowsFileSystem.DirectoryLease? version, string? versionError = null, List<SafeFileHandle>? pinned = null)
    {
        var parentPath = parent.Canonical;
        var finalName = RelativePath.Name(record.RelativePath);
        var result = new List<RecoveryObservation>
        {
            ObserveFile(parent, parentPath, finalName, pinned, record.LinkSource.HasValue),
            record.Version is null ? ObserveFile(parent, parentPath, record.RollbackName, pinned, record.KeepsBoth) :
                version is not null ? ObserveFile(version, version.Canonical, VersionVault.DataName, pinned) :
                new(PreviousLocation(record), null, versionError ?? "Version storage is unavailable."),
            ObserveFile(parent, parentPath, record.TempName, pinned, record.LinkSource.HasValue)
        };
        foreach (var move in record.Manual?.Moves ?? [])
            result.Add(move.Part == RecoveryPart.Restore ? result[0] :
                ObserveFile(parent, parentPath, move.Name(finalName), pinned, record.LinkSource.HasValue));
        return result.ToArray();
    }

    private static RecoveryObservation ObserveFile(WindowsFileSystem.DirectoryLease parent, string parentPath, string name,
        List<SafeFileHandle>? pinned, bool linkCopy = false)
    {
        var path = Path.Combine(parentPath, name);
        try
        {
            var file = OpenRecoveryItem(parent, name, WindowsNative.GenericRead, linkCopy);
            if (file is null)
                return new(path, null);
            try
            {
                var evidence = RecoveryFile.Capture(InspectRecoveryItem(file, linkCopy));
                if (pinned is not null)
                    pinned.Add(file);
                return new(path, evidence);
            }
            finally
            {
                if (pinned is null || !pinned.Contains(file))
                    file.Dispose();
            }
        }
        catch (Exception failure) when (IsReviewFailure(failure))
        {
            return new(path, null, failure.Message);
        }
    }

    private static RecoveryReviewFile Describe(RecoveryObservation observation, RecoveryFile? recorded)
    {
        var recordedEvidence = recorded is { } known ? $" Recorded: {Evidence(known)}." : " No identity recorded.";
        if (observation.Error is { } error)
            return new(observation.Location, error + recordedEvidence);
        if (observation.File is not { } file)
            return new(observation.Location, "Absent." + recordedEvidence, RecoveryFileState.Absent);
        return new(observation.Location, $"Observed: {Evidence(file)}." + recordedEvidence, RecoveryFileState.Present);
    }

    private static string Evidence(RecoveryFile file) =>
        $"ID {file.Identity.Id:X}, creation FILETIME {file.Identity.Created}, {file.Stamp.Size:N0} bytes, " +
        $"modified {new DateTime(file.Stamp.LastWriteTicks, DateTimeKind.Utc).ToString("u", CultureInfo.InvariantCulture)}, " +
        $"attributes {file.Stamp.Attributes}, change FILETIME {file.Changed}, links {file.Links}";

    private static string Explain(ActiveMutation record, RecoveryObservation[] observations)
    {
        if (observations.FirstOrDefault(observation => observation.Error is not null) is { Error: { } error })
            return error;
        if (record.Manual is not null)
            return "Manual recovery is in progress. Confirm the remaining action after reviewing the files.";
        if (record.Backup.Volume.FileSystem != "NTFS")
            return "Manual recovery renames require the verified NTFS recovery behavior.";
        if (observations[2].File is { } temp && temp != record.Temporary)
            return "The temporary file has changed or its identity was never recorded.";
        if (observations[1].File is not null && !IsPreviousArtifact(record, observations[1].File))
            return "The previous file does not match the recorded previous copy.";
        if (observations[0].File is not null && !IsFinalPrevious(record, observations[0].File) &&
            !IsInstalled(record, observations[0].File))
            return "The destination file is changed or unidentified.";
        if (observations[0].File is not null && observations[1].File is not null &&
            record.Version is null && !record.KeepsBoth && (record.Sha256 is null || record.Displaced is null))
            return "There is insufficient recorded evidence to remove the previous copy automatically.";
        return "Automatic reconciliation needs another attempt or the files need explicit review.";
    }

    private IReadOnlyList<RecoveryReviewAction> GetActions(ActiveMutation record, RecoveryObservation[] observations)
    {
        var result = new List<RecoveryReviewAction>();
        if (record.Manual is null)
            result.Add(RecoveryReviewAction.RetryAutomatic);
        if (observations.Any(observation => observation.Error is not null) || record.Backup.Volume.FileSystem != "NTFS")
            return result;
        var moves = record.Manual?.Moves ?? [];
        var pendingRestore = Array.FindIndex(moves, move => move.Part == RecoveryPart.Restore && move.After is null);
        var pendingPreserve = Array.FindIndex(moves, move => move.Part != RecoveryPart.Restore && move.After is null) >= 0;
        if (pendingRestore >= 0 || pendingPreserve)
        {
            if (pendingRestore >= 0 && CanContinueMove(moves[pendingRestore], observations, pendingRestore))
                result.Add(RecoveryReviewAction.RestorePrevious);
            if (pendingPreserve && moves.Select((move, index) => (move, index))
                .All(item => item.move.After is not null || item.move.Part == RecoveryPart.Restore ||
                    CanContinueMove(item.move, observations, item.index)))
                result.Add(RecoveryReviewAction.PreserveConflicts);
            return result;
        }
        if (observations[0].IsAbsent && IsPreviousArtifact(record, observations[1].File) &&
            !moves.Any(move => move.Part is RecoveryPart.Previous or RecoveryPart.Restore))
            result.Add(RecoveryReviewAction.RestorePrevious);
        if (Conflicts(record, observations).Any())
            result.Add(RecoveryReviewAction.PreserveConflicts);
        if (CanComplete(record, observations))
            result.Add(RecoveryReviewAction.Complete);
        return result;
    }

    private static bool CanContinueMove(RecoveryMove move, RecoveryObservation[] observations, int index)
    {
        var from = observations[SourceIndex(move.Part)];
        var to = observations[index + 3];
        return (to.IsAbsent && from.File == move.Before) ||
            (from.IsAbsent && to.File is { } saved && MatchesMove(move, saved));
    }

    private IReadOnlyList<RecoveryPart> Conflicts(ActiveMutation record, RecoveryObservation[] observations)
    {
        var moves = record.Manual?.Moves ?? [];
        var selected = new List<RecoveryPart>();
        var final = observations[0].File;
        var previous = observations[1].File;
        var finalRejected = IsRejectedFinal(record, observations);
        if (final is not null && !IsFinalPrevious(record, final) && (finalRejected || !IsInstalled(record, final)) &&
            !moves.Any(move => move.Part == RecoveryPart.Installed))
            selected.Add(RecoveryPart.Installed);
        if (previous is not null && (!IsPreviousArtifact(record, previous) ||
                (record.Version is null && !record.KeepsBoth && !finalRejected && IsInstalled(record, final))) &&
            !moves.Any(move => move.Part is RecoveryPart.Previous or RecoveryPart.Restore))
            selected.Add(RecoveryPart.Previous);
        if (observations[2].File is not null && !moves.Any(move => move.Part == RecoveryPart.Temporary))
            selected.Add(RecoveryPart.Temporary);
        return selected;
    }

    private bool CanComplete(ActiveMutation record, RecoveryObservation[] observations)
    {
        var moves = record.Manual?.Moves ?? [];
        var final = observations[0].File;
        var previous = observations[1].File;
        if (IsRejectedFinal(record, observations) || !observations[2].IsAbsent ||
            (previous is not null && ((record.Version is null && !record.KeepsBoth) || !IsPreviousArtifact(record, previous))) ||
            (final is not null && !IsFinalPrevious(record, final) && !IsInstalled(record, final)) ||
            moves.Select((move, index) => (move, index)).Any(item => item.move.After is null ||
                observations[item.index + 3].File != item.move.After))
            return false;
        if (record.Prior is not { } prior)
            return true;
        return IsFinalPrevious(record, final) || IsPreviousArtifact(record, previous) ||
            moves.Any(move => move.Part == RecoveryPart.Previous && move.Before.Identity.Id == prior.Identity.Id);
    }

    private static bool IsPrevious(ActiveMutation record, RecoveryFile? actual) =>
        actual is { } file && record.Prior is { } prior && SameFile(file, prior);

    private static bool IsFinalPrevious(ActiveMutation record, RecoveryFile? actual) =>
        IsPrevious(record, actual) || (actual is { } file &&
            record.Manual?.Moves.Any(move => move.Part == RecoveryPart.Restore && move.After == file) == true);

    private static bool IsPreviousArtifact(ActiveMutation record, RecoveryFile? actual) =>
        record.Displaced is { } displaced ? actual == displaced : IsPrevious(record, actual);

    private static bool IsInstalled(ActiveMutation record, RecoveryFile? actual) =>
        actual is { } file && record.Stage >= MutationStage.Prepared &&
        (record.Installed is { } installed ? installed == file :
            (record.Sha256 is not null || record.LinkSource.HasValue) && record.MatchesPrepared(file));

    private static bool SameFile(RecoveryFile left, RecoveryFile right) =>
        left.Identity == right.Identity && left.Stamp == right.Stamp && left.Links == right.Links;

    // NTFS can tunnel a creation timestamp from a recently vacated destination name.
    // Check the source fully before moving it, then recognize the renamed file by its stable ID.
    private static bool SameMovedFile(RecoveryFile before, RecoveryFile moved) =>
        before.Identity.Id == moved.Identity.Id && before.Stamp == moved.Stamp && before.Links == moved.Links;

    private static bool MatchesMove(RecoveryMove move, RecoveryFile file) =>
        move.After is { } after ? after == file : SameMovedFile(move.Before, file);

    private ActiveMutation RecordMoves(ActiveMutation record, RecoveryObservation[] observations,
        IReadOnlyList<RecoveryPart> parts)
    {
        var moves = record.Manual?.Moves ?? [];
        if (moves.Any(move => move.After is null))
            return record;
        var additions = parts.Select(part => new RecoveryMove(part, Guid.NewGuid(),
            observations[SourceIndex(part)].File ?? throw new StaleDataException("A selected recovery file is missing.")));
        var updated = record with { Manual = new([.. moves, .. additions]) };
        ValidateManual(updated);
        Save(updated);
        return updated;
    }

    private void ApplyMoves(ActiveMutation record, WindowsFileSystem.DirectoryLease parent,
        WindowsFileSystem.DirectoryLease? version, RecoveryPart? part, CancellationToken cancellationToken)
    {
        var moves = record.Manual!.Moves;
        var finalName = RelativePath.Name(record.RelativePath);
        for (var index = 0; index < moves.Length; index++)
        {
            var move = moves[index];
            if (move.After is not null || (part.HasValue ? move.Part != part : move.Part == RecoveryPart.Restore))
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            var target = move.Name(finalName);
            var sourceParent = (move.Part is RecoveryPart.Previous or RecoveryPart.Restore) && record.Version is not null
                ? version!
                : parent;
            var sourceName = move.Part switch
            {
                RecoveryPart.Installed => finalName,
                RecoveryPart.Temporary => record.TempName,
                _ => record.Version is null ? record.RollbackName : VersionVault.DataName
            };
            var linkCopy = record.LinkSource.HasValue;
            using var source = OpenRecoveryItem(sourceParent, sourceName, WindowsNative.GenericRead | WindowsNative.Delete, linkCopy);
            using var existing = OpenRecoveryItem(parent, target, WindowsNative.GenericRead, linkCopy);
            RecoveryFile moved;
            if (source is null && existing is not null)
            {
                moved = RecoveryFile.Capture(InspectRecoveryItem(existing, linkCopy));
                if (!MatchesMove(move, moved))
                    throw new SafetyException("The preservation location contains a different file.");
            }
            else if (existing is null && source is not null && move.Before.Matches(InspectRecoveryItem(source, linkCopy)))
            {
                WindowsNative.Rename(source, parent.Handle, target);
                moved = RecoveryFile.Capture(InspectRecoveryItem(source, linkCopy));
                if (!SameMovedFile(move.Before, moved))
                    throw new SafetyException("The moved file changed identity or metadata.");
            }
            else
                throw new SafetyException("Recovery files changed or the preservation location is occupied.");

            var progress = (RecoveryMove[])moves.Clone();
            progress[index] = move with { After = moved };
            record = record with { Manual = new(progress) };
            Save(record);
            moves = progress;
        }
    }

    private void CompleteManual(ActiveMutation record, WindowsFileSystem.DirectoryLease parent,
        WindowsFileSystem.DirectoryLease? version, RecoveryObservation[] observations, CancellationToken cancellationToken)
    {
        using var final = OpenRecoveryItem(parent, RelativePath.Name(record.RelativePath),
            WindowsNative.GenericRead, record.LinkSource.HasValue);
        var files = new List<SafeFileHandle>();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var current = Observe(record, parent, version, pinned: files);
            if (!observations.SequenceEqual(current) || !CanComplete(record, current))
                throw new StaleDataException("Recovery evidence changed before the record could be resolved.");
            if (current[0].File is { } installed && !IsFinalPrevious(record, installed))
            {
                if (final is null)
                    throw new StaleDataException("The destination changed before the record could be resolved.");
                RequireInstalled(parent, RelativePath.Name(record.RelativePath), final,
                    InspectRecoveryItem(final, record.LinkSource.HasValue), record, cancellationToken);
            }
            Forget(record.Id);
        }
        finally
        {
            foreach (var file in files)
                file.Dispose();
        }
    }

    private static int SourceIndex(RecoveryPart part) => part switch
    {
        RecoveryPart.Installed => 0,
        RecoveryPart.Temporary => 2,
        _ => 1
    };

    private static bool IsReviewFailure(Exception failure) =>
        failure is IOException or UnauthorizedAccessException or JsonException or ArgumentException;
}
