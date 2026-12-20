using System.Security.Cryptography;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

// A move has exactly two ordinary names and no staging or rollback file.
// Recovery only identifies which name holds the recorded file. It never
// finishes an unexecuted move, deletes a file or overwrites a competing name.
internal sealed record RecordedBackupMove(string PreviousPath, FileIdentity PreviousParent, RecoveryFile Before);

public sealed partial class RecoveryStore
{
    private static void ValidateMove(ActiveMutation record)
    {
        var move = record.Move!;
        PlanBuilder.RequireSafe(record.RelativePath);
        PlanBuilder.RequireSafe(move.PreviousPath);
        RelativePath.Validate(record.Backup.RelativeRoot, allowEmpty: true);
        if (record.Backup.RelativeRoot.Split('\\').Any(Exclusions.IsReservedName) ||
            record.Backup.Volume.FileSystem != "NTFS" ||
            record.RelativePath.Equals(move.PreviousPath, StringComparison.OrdinalIgnoreCase) ||
            move.PreviousParent.Id == 0 || move.Before.Identity.Id == 0 ||
            move.Before.Stamp.Size < 0 || move.Before.Links != 1 ||
            record.Stage is not (MutationStage.Prepared or MutationStage.Installed) ||
            record.Prior is not null || record.Temporary is not null || record.Displaced is not null ||
            record.Version is not null || record.LinkSource is not null || record.RestoreSource is not null ||
            record.Manual is not null || record.Sha256 is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) ||
            record.StreamsSha256 is { } streams && (streams.Length != 64 || !streams.All(char.IsAsciiHexDigit)) ||
            (record.Stage == MutationStage.Installed) != record.Installed.HasValue ||
            record.Installed is { } final && !SameMovedFile(move.Before, final))
            throw new SafetyException("The backup move recovery record has invalid identity or verification evidence.");
        BackupMoveChecks.RequireCompatible(move.Before.Stamp, move.Before.Stamp);
    }

    private RecoveryDisposition ReconcileMove(ActiveMutation record, CancellationToken cancellationToken)
    {
        var move = record.Move!;
        using var destination = MoveLocation.Open(record.Backup, record.RelativePath, record.Parent);
        using var previous = MoveLocation.Open(record.Backup, move.PreviousPath, move.PreviousParent);
        cancellationToken.ThrowIfCancellationRequested();
        var oldInfo = previous.Observation.File;
        var newInfo = destination.Observation.File;
        var atOldName = oldInfo is { } old && move.Before.Identity == old.Identity &&
            SameMovedFile(move.Before, old);
        var atNewName = newInfo is { } current && (record.Installed is { } installed
            ? installed == current : SameMovedFile(move.Before, current));

        // A competing name may contain unrelated user data. It stays untouched.
        if (atOldName && newInfo?.Identity.Id != move.Before.Identity.Id)
        {
            RequireMoveDigest(previous, record, oldInfo!.Value, cancellationToken);
            Forget(record.Id);
            return RecoveryDisposition.Aborted;
        }
        if (atNewName && oldInfo?.Identity.Id != move.Before.Identity.Id)
        {
            RequireMoveDigest(destination, record, newInfo!.Value, cancellationToken);
            Forget(record.Id);
            return RecoveryDisposition.Installed;
        }
        throw new SafetyException("CopyKeel could not identify the moved backup file at exactly one of its recorded names. Both locations were kept for review.");
    }

    private static void RequireMoveDigest(MoveLocation location, ActiveMutation record,
        RecoveryFile expected, CancellationToken cancellationToken)
    {
        var file = location.File!;
        using var borrowed = new SafeFileHandle(file.DangerousGetHandle(), ownsHandle: false);
        using var stream = new FileStream(borrowed, FileAccess.Read, 1);
        var control = new OperationControl(cancellationToken);
        var digest = WindowsFileSystem.HashStream(stream, control, null, out var length);
        if (length != expected.Stamp.Size ||
            !CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(record.Sha256!)) ||
            NtfsStreams.Digest(new(location.Parent!, RelativePath.Name(location.Relative), expected.Identity), control) != record.StreamsSha256 ||
            !expected.Matches(WindowsNative.Inspect(file)))
            throw new SafetyException("The recorded move file failed verification or changed after the interruption. CopyKeel kept both locations for review.");
    }

    private sealed class MoveLocation : IDisposable
    {
        private MoveLocation(string relative, WindowsFileSystem.DirectoryLease? parent, SafeFileHandle? file,
            RecoveryObservation observation)
        {
            Relative = relative;
            Parent = parent;
            File = file;
            Observation = observation;
        }

        public string Relative { get; }
        public WindowsFileSystem.DirectoryLease? Parent { get; }
        public SafeFileHandle? File { get; }
        public RecoveryObservation Observation { get; }

        public static MoveLocation Open(Endpoint backup, string relative, FileIdentity parentIdentity, bool reviewing = false)
        {
            var path = Path.Combine(backup.CanonicalPath, relative);
            WindowsFileSystem.DirectoryLease parent;
            try
            {
                parent = WindowsFileSystem.Pin(backup, RelativePath.Parent(relative));
            }
            catch (DirectoryNotFoundException)
            {
                // Pin already verified the recorded root before looking for the parent.
                return new(relative, null, null, new(path, null));
            }

            SafeFileHandle? file = null;
            try
            {
                if (WindowsNative.Inspect(parent.Handle).Identity != parentIdentity)
                    throw new SafetyException("A folder involved in the move was replaced. Check both recorded locations.");
                try
                {
                    var name = RelativePath.Name(relative);
                    file = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.GenericRead, FileShare.Read,
                        exactCase: WindowsFileSystem.CheckCase(parent, name));
                    return new(relative, parent, file, new(path,
                        file is null ? null : RecoveryFile.Capture(WindowsNative.Inspect(file))));
                }
                catch (Exception failure) when (reviewing && IsReviewFailure(failure))
                {
                    file?.Dispose();
                    // The directory itself was identified even if its file is
                    // locked or inaccessible. The user can still open it.
                    return new(relative, parent, null, new(path, null, failure.Message));
                }
            }
            catch
            {
                file?.Dispose();
                parent.Dispose();
                throw;
            }
        }

        public static MoveLocation ForReview(Endpoint backup, string relative, FileIdentity parentIdentity)
        {
            try
            {
                return Open(backup, relative, parentIdentity, reviewing: true);
            }
            catch (Exception failure) when (IsReviewFailure(failure))
            {
                return new(relative, null, null, new(Path.Combine(backup.CanonicalPath, relative), null, failure.Message));
            }
        }

        public void Dispose()
        {
            File?.Dispose();
            Parent?.Dispose();
        }
    }

    private RecoveryReviewItem ReviewMove(ActiveMutation record)
    {
        var move = record.Move!;
        using var target = MoveLocation.ForReview(record.Backup, record.RelativePath, record.Parent);
        using var old = MoveLocation.ForReview(record.Backup, move.PreviousPath, move.PreviousParent);
        var observations = new[] { target.Observation, old.Observation };
        var actions = MoveReviewActions(observations);
        return new(record.Id, target.Observation.Location,
            $"{record.Backup.Volume.Id} · serial {record.Backup.Volume.Serial:X8} · {record.Backup.Volume.FileSystem}",
            $"Backup move · {record.Stage}", Describe(target.Observation, record.Installed ?? move.Before),
            Describe(old.Observation, move.Before), new("No temporary file", "A move uses the existing backup file.", RecoveryFileState.Absent),
            DescribeVerification(record), GetReviewReason(record.Id) ??
                observations.FirstOrDefault(observation => observation.Error is not null)?.Error ??
                "Check the new and previous names. Automatic review identifies the verified file and leaves it where it is.",
            [], actions, target.Parent is not null || old.Parent is not null)
        {
            IsMove = true,
            MoveSourceLocation = Path.Combine(record.Backup.DisplayPath, move.PreviousPath),
            OriginalLocation = Path.Combine(record.Backup.DisplayPath, record.RelativePath),
            RecordToken = ReviewToken(record),
            Observations = observations
        };
    }

    private static IReadOnlyList<RecoveryReviewAction> MoveReviewActions(RecoveryObservation[] observations) =>
        observations.All(observation => observation.Error is null)
            ? [RecoveryReviewAction.RetryAutomatic, RecoveryReviewAction.Complete]
            : [RecoveryReviewAction.RetryAutomatic];

    private RecoveryReviewOutcome ResolveMoveReview(ActiveMutation record, RecoveryReviewItem review,
        RecoveryReviewAction action, CancellationToken cancellationToken)
    {
        var move = record.Move!;
        try
        {
            using (var target = MoveLocation.ForReview(record.Backup, record.RelativePath, record.Parent))
            using (var old = MoveLocation.ForReview(record.Backup, move.PreviousPath, move.PreviousParent))
            {
                var observations = new[] { target.Observation, old.Observation };
                if (!review.Observations.SequenceEqual(observations) || !MoveReviewActions(observations).Contains(action))
                    throw new StaleDataException("The backup move locations changed. Refresh and review both names.");
                if (action == RecoveryReviewAction.Complete)
                {
                    // No owned artifacts exist. The user explicitly accounts for
                    // both visible names (including a file they have saved elsewhere).
                    cancellationToken.ThrowIfCancellationRequested();
                    Forget(record.Id);
                    ClearReviewEvidence(record.Id, includeRejectedFinal: true);
                    return new(true, "The move record was resolved. Both locations were left as they are.");
                }
            }
            if (action != RecoveryReviewAction.RetryAutomatic)
                throw new SafetyException("Only checking or explicitly resolving a move record is available.");
            ResolveOne(record, cancellationToken);
            ClearReviewEvidence(record.Id, includeRejectedFinal: true);
            return new(true, "The verified backup file was accounted for. Compare again before making more changes.");
        }
        catch (Exception failure) when (IsReviewFailure(failure))
        {
            RememberReviewReason(record.Id, failure.Message);
            throw;
        }
    }

    private static string MoveRecoveryDirectory(ActiveMutation record)
    {
        var move = record.Move!;
        using var target = MoveLocation.ForReview(record.Backup, record.RelativePath, record.Parent);
        using var old = MoveLocation.ForReview(record.Backup, move.PreviousPath, move.PreviousParent);
        var relative = old.Parent is not null && old.Observation.File?.Identity.Id == move.Before.Identity.Id
            ? move.PreviousPath : target.Parent is not null ? record.RelativePath :
            old.Parent is not null ? move.PreviousPath :
            throw new SafetyException("Reconnect the backup drive and check access to the recorded folders.");
        var mounted = new WindowsFileSystem().Resolve(record.Backup.Binding);
        if (mounted.RootId != record.Backup.RootId)
            throw new SafetyException("The mounted path is not the recorded backup folder.");
        return Path.Combine(mounted.DisplayPath, RelativePath.Parent(relative));
    }
}
