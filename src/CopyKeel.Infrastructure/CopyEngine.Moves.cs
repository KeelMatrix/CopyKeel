using CopyKeel.Core;

namespace CopyKeel.Infrastructure;

public sealed partial class CopyEngine
{
    private static void ValidateMoveReadOnly(SyncPlan plan, PlannedOperation operation, OperationControl control,
        ProgressTracker? progress)
    {
        var evidence = BackupMoveChecks.RequirePlan(plan, operation);
        using var files = PinnedMoveFiles.Open(plan.Original, plan.Backup, operation.RelativePath,
            operation.OriginalParent!.Value, operation.Original, evidence, moving: true);
        using var destination = operation.ParentOperation >= 0 ? null :
            BackupMoveChecks.PinDestination(plan.Backup, operation.RelativePath, operation.BackupParent);
        using var oldOriginal = BackupMoveChecks.RequireOldOriginalAbsent(plan.Original, evidence.PreviousPath);
        Action<int>? verified = progress is null ? null : progress.AddVerified;
        files.VerifyContents(control, verified, verified);
    }

    private (RunStatus Status, string? Message) MoveOne(SyncPlan plan, PlannedOperation operation, int index,
        OperationControl control, Run run)
    {
        var evidence = BackupMoveChecks.RequirePlan(plan, operation);
        var progress = run.Progress;
        ActiveMutation? record = null;
        var renameAttempted = false;
        var installed = false;
        try
        {
            var started = progress.ActiveSeconds;
            using var files = PinnedMoveFiles.Open(plan.Original, plan.Backup, operation.RelativePath,
                operation.OriginalParent!.Value, operation.Original, evidence, moving: true);
            using var destination = BackupMoveChecks.PinDestination(plan.Backup, operation.RelativePath, operation.BackupParent);
            CheckSpace(plan.Backup, 0);
            progress.Record(OperationPhase.Setup, operation.Size, progress.ActiveSeconds - started);

            progress.Stage(index, OperationPhase.Verifying);
            started = progress.ActiveSeconds;
            files.VerifyContents(control, bytes => progress.VerifyBytes(index, bytes), progress.AddVerified);
            progress.Record(OperationPhase.Verifying, operation.Size, progress.ActiveSeconds - started,
                checked(operation.Size * 2), index);
            Checkpoint?.Invoke(CopyCheckpoint.Verified, operation.RelativePath);
            control.Checkpoint();

            progress.Stage(index, OperationPhase.Committing);
            started = progress.ActiveSeconds;
            var before = RecoveryFile.Capture(files.PreviousInfo);
            var parent = WindowsNative.Inspect(destination.Handle).Identity;
            record = new(Guid.NewGuid(), plan.Backup, operation.RelativePath, parent, null,
                Stage: MutationStage.Prepared, Sha256: evidence.Digest.Hex(), StreamsSha256: evidence.StreamsSha256,
                Move: new(evidence.PreviousPath, new(evidence.PreviousParent.FileId, evidence.PreviousParent.CreationTime), before));
            recovery.Save(record);
            Checkpoint?.Invoke(CopyCheckpoint.Prepared, operation.RelativePath);
            control.Checkpoint();

            // Both files are still pinned against writes and deletion. One
            // non-overwriting, same-volume NTFS rename is the only data mutation.
            lock (run.CommitGate)
            {
                run.RequireSafe();
                BackupMoveChecks.RequireDestinationParent(destination, operation.BackupParent, operation.RelativePath);
                BackupMoveChecks.RequireVacant(destination, operation.RelativePath);
                Checkpoint?.Invoke(CopyCheckpoint.BeforeBackupMove, operation.RelativePath);
                files.RequireUnchanged();
                using var oldOriginal = BackupMoveChecks.RequireOldOriginalAbsent(plan.Original, evidence.PreviousPath);
                renameAttempted = true;
                try
                {
                    WindowsNative.Rename(files.Previous, destination.Handle, RelativePath.Name(operation.RelativePath));
                    installed = true;
                }
                catch (StorageException failure) when (failure.Code is 80 or 183)
                {
                    throw new RenameChangedException("The new backup name appeared before the move. Both files were kept. Compare again.");
                }

                Checkpoint?.Invoke(CopyCheckpoint.Renamed, operation.RelativePath);
                var final = RecoveryFile.Capture(WindowsNative.Inspect(files.Previous));
                using var named = WindowsFileSystem.OpenFile(destination, RelativePath.Name(operation.RelativePath),
                    WindowsNative.ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
                if (named is null || !final.Matches(WindowsNative.Inspect(named)) ||
                    before.Identity.Id != final.Identity.Id || before.Stamp != final.Stamp || before.Links != final.Links)
                    throw new SafetyException("The moved file could not be identified at its new name. Review the interrupted move.");
                record = record with { Stage = MutationStage.Installed, Installed = final };
                if (final.Identity.Created != before.Identity.Created)
                    run.Issue(operation.RelativePath, OperationPhase.Metadata,
                        "The file was moved. NTFS changed its creation timestamp at the new name.", warning: true);
            }
            recovery.Save(record);
            Checkpoint?.Invoke(CopyCheckpoint.InstalledRecorded, operation.RelativePath);
            progress.Record(OperationPhase.Committing, operation.Size, progress.ActiveSeconds - started);
            // Streams can be opened independently of the main file. Verify their
            // actual names and contents under the installed name before retiring intent.
            files.VerifyInstalledStreams(destination, RelativePath.Name(operation.RelativePath),
                record.Installed!.Value, control, progress.AddVerified);

            progress.Stage(index, OperationPhase.Cleanup);
            started = progress.ActiveSeconds;
            Checkpoint?.Invoke(CopyCheckpoint.BeforeRecordRemoval, operation.RelativePath);
            recovery.Forget(record.Id);
            progress.Record(OperationPhase.Cleanup, operation.Size, progress.ActiveSeconds - started);
            return (RunStatus.Completed, null);
        }
        catch (Exception failure) when (Expected(failure) || failure is OperationCanceledException)
        {
            if (Critical(failure))
                run.Stop();
            if (record is not null)
            {
                // A cancelled additional-stream check must not start another long
                // read. Keep the installed record for explicit recovery instead.
                if (installed && failure is OperationCanceledException)
                    return (RunStatus.CompletedRecoveryPending,
                        "The backup file moved, but its final stream check was interrupted. Review interrupted changes.");
                try
                {
                    // If the rename was never attempted, no filesystem change
                    // needs recovery. Otherwise reconcile the two known names.
                    if (!renameAttempted)
                        recovery.Forget(record.Id);
                    else if (recovery.ResolveOne(record) == RecoveryDisposition.Installed)
                    {
                        run.Issue(operation.RelativePath, OperationPhase.Committing,
                            $"The move succeeded and its file was verified during recovery. {failure.Message}", warning: true);
                        return (RunStatus.Completed, null);
                    }
                }
                catch (Exception cleanup) when (Expected(cleanup))
                {
                    run.Stop();
                    return (installed ? RunStatus.CompletedRecoveryPending : RunStatus.RecoveryRequired,
                        $"{failure.Message} Move recovery record {record.Id:N} was retained. {cleanup.Message}");
                }
            }
            if (installed)
                throw new RenameChangedException("The move was interrupted and the file is back at its previous name. Compare again.");
            throw;
        }
    }
}
