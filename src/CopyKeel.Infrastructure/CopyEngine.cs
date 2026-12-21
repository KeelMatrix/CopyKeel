using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

public enum RunStatus : byte { Pending, Completed, Failed, Skipped, IncompleteMetadata, CompletedRecoveryPending, RecoveryRequired, CompletedCleanupPending, RecompareRequired }
public sealed record RunIssue(string Path, OperationPhase Phase, string Message, bool Warning);
public sealed record RunReport(SyncPlan Plan, ImmutableArray<RunStatus> Results, IReadOnlyList<RunIssue> Issues,
    long OmittedIssues, long ErrorCount, bool Interrupted, bool DryRun,
    IReadOnlyDictionary<int, DirectoryIdentity> CreatedDirectories)
{
    internal const int IssueLimit = 10_000;
    internal const string FolderAdvice = "The folder was created. Check its dates and attributes manually. Retrying files will not update them.";

    internal static string Guidance(RunStatus status) => status switch
    {
        RunStatus.IncompleteMetadata => FolderAdvice,
        RunStatus.RecompareRequired => "An item changed. Compare again before copying.",
        RunStatus.CompletedCleanupPending => "The link was installed. Check the saved item before removing it.",
        RunStatus.RecoveryRequired or RunStatus.CompletedRecoveryPending => "Review interrupted changes before copying again.",
        RunStatus.Failed or RunStatus.Pending or RunStatus.Skipped => "Check both locations and compare again.",
        _ => ""
    };

    public TimeSpan Elapsed { get; init; }
    public bool RetrySucceeded { get; private init; }

    // Both workflows retry every eligible index in plan order. Keep a single outcome per
    // original operation, including the original index for each newly pinned parent.
    public RunReport WithRetry(RunReport retry)
    {
        if (DryRun || retry.DryRun || Plan.IsArchiveTransfer || retry.Plan.IsArchiveTransfer ||
            Plan.SessionIdentity != retry.Plan.SessionIdentity || Plan.Revision != retry.Plan.Revision ||
            Plan.Original != retry.Plan.Original || Plan.Backup != retry.Plan.Backup ||
            Plan.ProfileId != retry.Plan.ProfileId || Plan.Restore != retry.Plan.Restore ||
            retry.Results.Length != retry.Plan.Operations.Length || retry.Results.IsEmpty)
            throw new ArgumentException("The retry does not match this report.", nameof(retry));

        var results = Results.ToArray();
        var directories = new Dictionary<int, DirectoryIdentity>(CreatedDirectories);
        var retained = Issues.Select(issue => issue.Path).ToHashSet(StringComparer.Ordinal);
        retained.Remove(""); // Run-level interruptions describe only the latest attempt.
        var knownErrors = OmittedIssues == 0 ? null :
            Issues.Where(issue => !issue.Warning).Select(issue => issue.Path).ToHashSet(StringComparer.Ordinal);
        var recovered = new List<RunIssue>();
        var next = 0;
        long errors = retry.ErrorCount;
        for (var i = 0; i < results.Length; i++)
        {
            if (!IsRetryable(i))
            {
                if (results[i] != RunStatus.Completed)
                {
                    errors++;
                    // A retry can free slots for earlier errors beyond the message limit.
                    if (knownErrors is not null && recovered.Count < IssueLimit &&
                        !knownErrors.Contains(Plan.Operations[i].RelativePath))
                        recovered.Add(new(Plan.Operations[i].RelativePath, OperationPhase.Error, Guidance(results[i]), false));
                }
                continue;
            }
            var operation = Plan.Operations[i];
            if (next >= retry.Results.Length || retry.Plan.Operations[next].RelativePath != operation.RelativePath ||
                retry.Plan.Operations[next].Type != operation.Type)
                throw new ArgumentException("Unexpected retry operation.", nameof(retry));

            // Cancellation before an item starts leaves its last known problem unresolved.
            if (retry.Results[next] != RunStatus.Pending)
            {
                retained.Remove(operation.RelativePath);
                results[i] = retry.Results[next];
            }
            else if (results[i] is RunStatus.Failed or RunStatus.Skipped) errors++;
            if (retry.CreatedDirectories.TryGetValue(next, out var identity)) directories[i] = identity;
            next++;
        }
        if (next != retry.Results.Length)
            throw new ArgumentException("Unexpected extra retry operations.", nameof(retry));

        var kept = Issues.Where(issue => retained.Contains(issue.Path)).Concat(recovered).ToArray();
        var missingErrors = Math.Max(0, errors - retry.ErrorCount - kept.LongCount(issue => !issue.Warning));
        var messages = kept.Concat(retry.Issues).OrderBy(issue => issue.Warning).ToArray();
        return new(Plan, ImmutableCollectionsMarshal.AsImmutableArray(results), messages.Take(IssueLimit).ToArray(),
            missingErrors + retry.OmittedIssues + Math.Max(0, messages.Length - IssueLimit), errors, retry.Interrupted, false, directories)
        {
            RetrySucceeded = retry.Successful,
            Elapsed = Elapsed + retry.Elapsed
        };
    }

    public bool Successful => !Interrupted && Results.All(result => result == RunStatus.Completed) &&
        ErrorCount == 0;

    public bool IsRetryable(int index) => !DryRun && !Plan.IsArchiveTransfer &&
        Results[index] is RunStatus.Pending or RunStatus.Failed or RunStatus.Skipped;

    // Evaluate once on the worker. Command requery must never walk a large result set.
    public bool HasRetryCandidates()
    {
        var found = false;
        for (var index = 0; index < Results.Length; index++)
        {
            if (Results[index] is RunStatus.RecoveryRequired or RunStatus.CompletedRecoveryPending)
                return false;
            if (!IsRetryable(index))
                continue;
            var parent = Plan.Operations[index].ParentOperation;
            if (parent >= 0 && !IsRetryable(parent) && !CreatedDirectories.ContainsKey(parent))
                return false;
            found = true;
        }
        return found;
    }

    public string Outcome => Results.Any(status => status is RunStatus.CompletedRecoveryPending or RunStatus.RecoveryRequired)
        ? "Recovery required" : Interrupted ? "Interrupted" : Successful ? "Completed" :
        Results.All(status => status is RunStatus.Completed or RunStatus.CompletedCleanupPending)
            ? "Completed with old items remaining" : "Completed with failures or incomplete metadata";
}

internal enum CopyCheckpoint
{
    DirectoryCreated, BeforeDirectoryMetadata, Reserved, StagingCreated, Copying, Verified, MetadataApplied,
    Prepared, PreviousMoved, Renamed, InstalledRecorded, RollbackDeleted, BeforeRecordRemoval, BeforePreservedRemoval, BeforeBackupMove
}

public sealed partial class CopyEngine(WindowsFileSystem fileSystem, RecoveryStore recovery, CopyTimings? timings = null,
    RestoreLocations? restoration = null)
{
    private const uint WriteAttributes = 0x100;
    internal Action<CopyCheckpoint, string>? Checkpoint { get; init; }

    public RunReport DryRun(SyncPlan plan, OperationControl control, ProgressTracker progress)
    {
        using var worker = control.EnterWorker();
        var run = new Run(plan, progress, dryRun: true);
        var interrupted = false;
        try
        {
            using var restoreRoots = PinRestore(plan, control);
            CheckPlan(plan);
            CheckRecovery(plan);
            for (var index = 0; index < plan.Operations.Length; index++)
            {
                control.Checkpoint();
                var operation = plan.Operations[index];
                run.Start(index);
                try
                {
                    if (operation.ParentOperation >= 0 && run.Results[operation.ParentOperation] != RunStatus.Completed)
                    {
                        run.End(index, RunStatus.Skipped, "A required parent directory failed its check.");
                        continue;
                    }
                    ValidateReadOnly(plan, operation, control, progress);
                    run.End(index, RunStatus.Completed);
                }
                catch (Exception failure) when (Expected(failure))
                {
                    run.End(index, RunStatus.Failed, failure.Message);
                    if (failure is SafetyException)
                    {
                        interrupted = true;
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
        }
        catch (Exception failure) when (Expected(failure))
        {
            interrupted = true;
            run.Issue("", OperationPhase.Planning, failure.Message);
        }
        return Finish(run, interrupted);
    }

    public RunReport Execute(ApprovedPlan approval, OperationControl control, ProgressTracker progress)
    {
        using var worker = control.EnterWorker();
        var plan = approval.Consume();
        var run = new Run(plan, progress, dryRun: false);
        var created = new Dictionary<int, (DirectoryIdentity Identity, HandleInfo? Source)>();
        var interrupted = false;
        try
        {
            control.Checkpoint();
            using var restoreRoots = PinRestore(plan, control);
            using var exclusive = recovery.Lock();
            CheckRecovery(plan);
            CheckPlan(plan);
            for (var index = 0; index < plan.Operations.Length; index++)
            {
                var operation = plan.Operations[index];
                if (operation.Type != OperationType.CreateDirectory)
                    continue;
                control.Checkpoint();
                run.Start(index);
                try
                {
                    if (ParentFailed(operation, run))
                    {
                        run.End(index, RunStatus.Skipped, "A required parent directory was not created.");
                        continue;
                    }
                    var start = progress.ActiveSeconds;
                    created.Add(index, CreateDirectory(plan, BindParent(operation, created)));
                    progress.Record(OperationPhase.DirectoryCreation, 0, progress.ActiveSeconds - start);
                    run.End(index, RunStatus.Completed);
                    Checkpoint?.Invoke(CopyCheckpoint.DirectoryCreated, operation.RelativePath);
                }
                catch (Exception failure) when (Expected(failure))
                {
                    var staleMoveParent = plan.Summary.Moves > 0 && failure is StorageException { Code: 80 or 183 };
                    run.End(index, staleMoveParent ? RunStatus.RecompareRequired : RunStatus.Failed,
                        staleMoveParent ? "The planned backup folder appeared after comparison. Compare again." : failure.Message);
                    if (Critical(failure))
                        throw;
                }
            }

            using (control.SuspendWorker())
            Parallel.For(0, plan.Operations.Length, new ParallelOptions
            {
                CancellationToken = control.Token,
                MaxDegreeOfParallelism = plan.Options.Workers
            }, (index, loop) =>
            {
                if (run.Stopped)
                {
                    loop.Stop();
                    return;
                }
                var operation = plan.Operations[index];
                if (operation.Type == OperationType.CreateDirectory)
                    return;
                using var copyWorker = control.EnterWorker();
                control.Checkpoint();
                run.Start(index);
                if (ParentFailed(operation, run))
                {
                    run.End(index, RunStatus.Skipped, "A required parent directory was not created.");
                    return;
                }
                try
                {
                    for (var attempt = 0; ; attempt++)
                    {
                        try
                        {
                            var result = CopyOne(plan, BindParent(operation, created), index, control, run);
                            run.End(index, result.Status, result.Message);
                            if (result.Status is RunStatus.CompletedRecoveryPending or RunStatus.RecoveryRequired)
                            {
                                run.Stop();
                                loop.Stop();
                            }
                            break;
                        }
                        catch (Exception failure) when (!run.Stopped && attempt < plan.Options.Retries && Transient(failure))
                        {
                            var delay = TimeSpan.FromMilliseconds(150 * (1 << attempt));
                            progress.Retrying(index, delay);
                            if (control.Token.WaitHandle.WaitOne(delay))
                                control.Token.ThrowIfCancellationRequested();
                            control.Checkpoint();
                        }
                    }
                }
                catch (IOException failure) when (failure is ComparisonChangedException or RenameChangedException ||
                    operation.Type == OperationType.MoveFile && failure is (StaleDataException or DirectoryNotFoundException))
                {
                    run.End(index, RunStatus.RecompareRequired, failure.Message);
                }
                catch (OperationCanceledException)
                {
                    run.End(index, RunStatus.Skipped, "Cancelled before this file finished.");
                    throw;
                }
                catch (Exception failure) when (Expected(failure))
                {
                    run.End(index, RunStatus.Failed, failure.Message);
                    if (Critical(failure))
                    {
                        run.Stop();
                        loop.Stop();
                    }
                }
            });

            interrupted = run.Stopped;
            if (!interrupted)
                FinalizeDirectories(plan, created, run, control);
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
        }
        catch (Exception failure) when (Expected(failure))
        {
            interrupted = true;
            run.Issue("", OperationPhase.Finalizing, failure.Message);
        }
        foreach (var (index, directory) in created)
        {
            if (directory.Source is not null && run.Results[index] == RunStatus.Completed)
            {
                run.Results[index] = RunStatus.IncompleteMetadata;
                run.Issue(plan.Operations[index].RelativePath, OperationPhase.Metadata, RunReport.FolderAdvice);
            }
        }
        NotifyIconFolders(plan, run);
        return Finish(run, interrupted, created.ToDictionary(pair => pair.Key, pair => pair.Value.Identity));
    }

    private static RunReport Finish(Run run, bool interrupted, IReadOnlyDictionary<int, DirectoryIdentity>? created = null)
    {
        var result = run.Report(interrupted, created);
        run.Progress.Finish(result.Successful);
        return result;
    }

    private void CheckRecovery(SyncPlan plan) =>
        recovery.CheckCapacity(plan.Backup, plan.Restore.HasValue ? plan.Original : null);

    private RestoreLocations.RootLease? PinRestore(SyncPlan plan, OperationControl control)
    {
        if (plan.Restore is null && restoration is null)
            return null;
        if (restoration is null || plan.Restore is null)
            throw new SafetyException("Open Restore from backup to check both folders before restoring.");
        RestoreLocations.RequirePlan(plan, control);
        return restoration.Pin(plan.Original, plan.Backup, recovery);
    }

    public void CheckBeforeApproval(SyncPlan plan, OperationControl? control = null)
    {
        control ??= new OperationControl(CancellationToken.None);
        using var restoreRoots = PinRestore(plan, control);
        CheckRecovery(plan);
        // The approval dialog shows the plan's space snapshot and disables
        // approval when insufficient. Dry runs and execution check live space.
        CheckPlan(plan, beforeApproval: true);
        if (plan.Restore == RestoreMode.ReviewAll && plan.Summary.Replacements != 0)
            foreach (var item in plan.Operations)
            {
                control.Checkpoint();
                if (item.Type == OperationType.UpdateFile)
                    ValidateReadOnly(plan, item, control);
            }
    }

    public bool CanRetry(RunReport report)
    {
        if (!report.HasRetryCandidates())
            return false;
        try
        {
            CheckRecovery(report.Plan);
            return true;
        }
        catch (Exception failure) when (Expected(failure))
        {
            return false;
        }
    }

    private void CheckPlan(SyncPlan plan, bool beforeApproval = false)
    {
        if (plan.Operations.IsDefaultOrEmpty)
            throw new ArgumentException("Select at least one operation.");
        if (!plan.IsArchiveTransfer)
            WindowsFileSystem.ValidateRoots(plan.Original, plan.Backup);
        using var source = WindowsFileSystem.Pin(plan.Original);
        using var destination = WindowsFileSystem.Pin(plan.Backup);
        if (WindowsNative.IsReadOnlyVolume(destination.Handle))
            throw new SafetyException(plan.Restore.HasValue ? "The restore drive is read-only." : "The backup volume is read-only.");
        if (beforeApproval)
            return;
        var details = fileSystem.Details(plan.Backup);
        if (details.AvailableBytes < plan.Summary.Space.Peak)
            throw new IOException($"The destination needs {plan.Summary.Space.Peak:N0} bytes at peak. {details.AvailableBytes:N0} bytes are available.");
    }

    private static bool ParentFailed(PlannedOperation operation, Run run) =>
        operation.ParentOperation >= 0 && run.Results[operation.ParentOperation] != RunStatus.Completed;

    private static PlannedOperation BindParent(PlannedOperation operation,
        IReadOnlyDictionary<int, (DirectoryIdentity Identity, HandleInfo? Source)> created) =>
        operation.ParentOperation < 0 ? operation : operation with
        {
            BackupParent = created[operation.ParentOperation].Identity
        };

    private static void ValidateReadOnly(SyncPlan plan, PlannedOperation operation, OperationControl control,
        ProgressTracker? progress = null)
    {
        if (operation.Type == OperationType.MoveFile)
        {
            ValidateMoveReadOnly(plan, operation, control, progress);
            return;
        }
        if (operation.Type == OperationType.FolderIconMetadata)
        {
            _ = RepairFolderIcon(plan, operation, control, run: null);
            return;
        }
        CheckFileSize(plan, operation);
        if (operation.Type == OperationType.CreateDirectory && !plan.IsArchiveTransfer)
        {
            using var originalParent = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
            PlannedPaths.Require(originalParent, operation.OriginalParent, operation.RelativePath);
            using var original = WindowsFileSystem.Pin(plan.Original, operation.InputPath);
            PlannedPaths.Require(original, operation.OriginalDirectory, operation.RelativePath);
            WindowsNative.RequireOrdinary(WindowsNative.Inspect(original.Handle), directory: true);
        }
        else if (operation.Type != OperationType.CreateDirectory)
        {
            using var original = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
            PlannedPaths.Require(original, operation.OriginalParent, operation.RelativePath);
            if (operation.Original.Link is not null)
            {
                using var link = OpenPlannedLink(plan, operation, original);
                _ = ReadPlannedLink(link, operation);
            }
            else
            {
                using var handle = OpenSource(original, operation.InputPath);
                var source = WindowsNative.Inspect(handle);
                RequireRestoreFile(operation.RestoreSource, source, "backup source");
                WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.Original, source.Stamp);
                if (operation.Icon is not null)
                    ValidateIconSource(plan, operation, WindowsNative.Inspect(original.Handle), handle, control);
            }
        }
        if (operation.ParentOperation >= 0)
            return; // Expected to be absent until the planned parent is created.
        using var dest = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        PlannedPaths.Require(dest, operation.BackupParent, operation.RelativePath);
        var name = RelativePath.Name(operation.RelativePath);
        if (operation.Original.Link is not null)
        {
            using var existing = OpenLinkDestination(dest, operation);
            return;
        }
        using var current = operation.Type == OperationType.CreateDirectory
            ? WindowsNative.OpenChild(dest.Handle, name, WindowsNative.ReadAttributes, FileShare.Read,
                exactCase: WindowsFileSystem.CheckCase(dest, name))
            : WindowsFileSystem.OpenFile(dest, name, WindowsNative.GenericRead |
                (operation.ExpectedBackup.HasValue ? WindowsNative.Delete : 0), FileShare.Read);
        var actual = current is null ? null : (HandleInfo?)WindowsNative.Inspect(current);
        RequireRestoreFile(operation.RestoreTarget, actual, "destination");
        if (operation.Icon?.Target is { } iconTarget && operation.ExpectedBackup is { } iconStamp)
            RequireRestoreFile(iconTarget.Observe(iconStamp), actual, "backup");
        WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.ExpectedBackup, actual?.Stamp);
        ValidateReplacement(plan, dest, name, actual);
        if (operation.Icon is not null && current is not null && operation.Evidence is { } evidence)
            RequireIconDigest(current, evidence.Backup, operation.ExpectedBackup!.Value.Size, control, "backup");
        RequireEncryptedDestination(plan.Backup, operation.Original, actual?.Stamp, WindowsNative.Inspect(dest.Handle).Stamp);
    }

    private static (DirectoryIdentity Identity, HandleInfo? Source) CreateDirectory(SyncPlan plan, PlannedOperation operation)
    {
        HandleInfo? source = null;
        if (!plan.IsArchiveTransfer)
        {
            using var sourceParent = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
            PlannedPaths.Require(sourceParent, operation.OriginalParent, operation.RelativePath);
            using var sourceDirectory = WindowsFileSystem.Pin(plan.Original, operation.InputPath);
            PlannedPaths.Require(sourceDirectory, operation.OriginalDirectory, operation.RelativePath);
            source = WindowsNative.Inspect(sourceDirectory.Handle);
            WindowsNative.RequireOrdinary(source.Value, directory: true);
        }
        using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        PlannedPaths.Require(parent, operation.BackupParent, operation.RelativePath);
        var name = RelativePath.Name(operation.RelativePath);
        var exact = WindowsFileSystem.CheckCase(parent, name);
        using var directory = WindowsNative.OpenChild(parent.Handle, name, WindowsFileSystem.DirectoryAccess,
            FileShare.ReadWrite, WindowsNative.CreateNew, directory: true, exactCase: exact) ??
            throw new IOException("Could not create the planned directory.");
        var info = WindowsNative.Inspect(directory);
        WindowsNative.RequireOrdinary(info, directory: true);
        return (PlannedPaths.Capture(info), source);
    }

    private void FinalizeDirectories(SyncPlan plan, Dictionary<int, (DirectoryIdentity Identity, HandleInfo? Source)> created,
        Run run, OperationControl control)
    {
        for (var index = plan.Operations.Length - 1; index >= 0; index--)
        {
            if (!created.TryGetValue(index, out var info) || info.Source is not { } source)
                continue;
            control.Checkpoint();
            var operation = BindParent(plan.Operations[index], created);
            run.Progress.Observe(OperationPhase.Finalizing, operation.RelativePath);
            var started = run.Progress.ActiveSeconds;
            var succeeded = false;
            try
            {
                Checkpoint?.Invoke(CopyCheckpoint.BeforeDirectoryMetadata, operation.RelativePath);
                using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
                PlannedPaths.Require(parent, operation.BackupParent, operation.RelativePath);
                var name = RelativePath.Name(operation.RelativePath);
                using var directory = WindowsNative.OpenChild(parent.Handle, name,
                    WindowsFileSystem.DirectoryAccess | WriteAttributes, FileShare.ReadWrite,
                    directory: true, exactCase: WindowsFileSystem.CheckCase(parent, name)) ??
                    throw new DirectoryNotFoundException(operation.RelativePath);
                var actual = WindowsNative.Inspect(directory);
                WindowsNative.RequireOrdinary(actual, directory: true);
                if (PlannedPaths.Capture(actual) != info.Identity)
                    throw new SafetyException("The new destination folder changed before its details could be applied.");
                try
                {
                    WindowsNative.SetMetadata(directory, source, directory: true);
                }
                finally
                {
                    created[index] = (PlannedPaths.Capture(WindowsNative.Inspect(directory)), null);
                }
                succeeded = true;
                run.Progress.Record(OperationPhase.Finalizing, 0, run.Progress.ActiveSeconds - started);
            }
            catch (Exception failure) when (Expected(failure))
            {
                run.Results[index] = RunStatus.IncompleteMetadata;
                run.Issue(operation.RelativePath, OperationPhase.Metadata, $"{RunReport.FolderAdvice} {failure.Message}");
                if (Critical(failure))
                    throw;
            }
            finally
            {
                run.Progress.CompleteDirectoryMetadata(succeeded);
            }
        }
    }

    private (RunStatus Status, string? Message) CopyOne(SyncPlan plan, PlannedOperation operation, int index,
        OperationControl control, Run run)
    {
        if (operation.Type == OperationType.MoveFile)
            return MoveOne(plan, operation, index, control, run);
        if (operation.Type == OperationType.FolderIconMetadata)
        {
            run.Progress.Stage(index, OperationPhase.Metadata);
            return RepairFolderIcon(plan, operation, control, run);
        }
        ActiveMutation? record = null;
        var installed = false;
        try
        {
            if (operation.Original.Link is not null)
                StageLink(plan, operation, index, control, run, Save, state => record = state, () => installed = true);
            else
                StageAndInstall(plan, operation, index, control, run, Save, state => record = state, () => installed = true);
            if (record is not null)
            {
                run.Progress.Stage(index, OperationPhase.Cleanup);
                var started = run.Progress.ActiveSeconds;
                Checkpoint?.Invoke(CopyCheckpoint.BeforeRecordRemoval, operation.RelativePath);
                var cleanup = StartTiming();
                recovery.Forget(record.Id);
                RecordTiming(CopyStage.RecoveryCleanup, cleanup);
                var committed = record;
                record = null;
                // Do not learn the cost of a potentially unbounded folder walk as ordinary file cleanup.
                run.Progress.Record(OperationPhase.Cleanup, operation.Size, run.Progress.ActiveSeconds - started);
                if (operation.Icon is not null)
                    return ActivateInstalledIcon(plan, operation, committed, control, run);
                if (operation.Keep?.RemoveAfterInstall == true)
                {
                    try
                    {
                        Checkpoint?.Invoke(CopyCheckpoint.BeforePreservedRemoval, operation.RelativePath);
                        run.Progress.CleanupActivity(index, removed: false);
                        RemoveDisplacedLinkItem(plan, operation, committed, control, run.Progress, index);
                    }
                    catch (Exception failure) when (Expected(failure) || failure is OperationCanceledException)
                    {
                        if (Critical(failure))
                            run.Stop();
                        return (RunStatus.CompletedCleanupPending,
                            $"The link was installed, but the old item could not be completely removed. Check {committed.RollbackName} in the backup folder. {failure.Message}");
                    }
                }
            }
            return (RunStatus.Completed, null);
        }
        catch (Exception failure) when (Expected(failure) || failure is OperationCanceledException)
        {
            if (Critical(failure))
                run.Stop();
            if (record is not null)
            {
                try
                {
                    var cleanup = StartTiming();
                    var recovered = recovery.ResolveOne(record);
                    RecordTiming(CopyStage.RecoveryCleanup, cleanup);
                    if (recovered == RecoveryDisposition.Installed)
                    {
                        if (operation.Keep?.RemoveAfterInstall == true)
                            return (RunStatus.CompletedCleanupPending,
                                $"The link was installed. Recovery kept the old item at {record.RollbackName}. You can remove it after checking its contents.");
                        run.Issue(operation.RelativePath, OperationPhase.Committing,
                            $"Installation succeeded and cleanup was reconciled. {failure.Message}", warning: true);
                        if (operation.Icon is not null)
                            return ActivateInstalledIcon(plan, operation, record, control, run);
                        return (RunStatus.Completed, null);
                    }
                }
                catch (Exception cleanup) when (Expected(cleanup))
                {
                    run.Stop();
                    return (installed ? RunStatus.CompletedRecoveryPending : RunStatus.RecoveryRequired,
                        $"{failure.Message} Recovery record {record.Id:N} was retained. {cleanup.Message}");
                }
            }
            if (installed)
                return (RunStatus.CompletedRecoveryPending, failure.Message);
            throw;
        }

        void Save(ActiveMutation state)
        {
            var started = StartTiming();
            recovery.Save(state);
            record = state;
            RecordTiming(CopyStage.RecoveryWrites, started);
        }
    }

    private void StageLink(SyncPlan plan, PlannedOperation operation, int index, OperationControl control, Run run,
        Action<ActiveMutation> save, Action<ActiveMutation> remember, Action onInstalled)
    {
        var started = SetPhase(OperationPhase.Setup);
        using var sourceParent = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
        PlannedPaths.Require(sourceParent, operation.OriginalParent, operation.RelativePath);
        using var source = OpenPlannedLink(plan, operation, sourceParent);
        var data = ReadPlannedLink(source, operation);
        using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        var parentInfo = WindowsNative.Inspect(parent.Handle);
        PlannedPaths.Require(parentInfo, operation.BackupParent, operation.RelativePath);
        var name = RelativePath.Name(operation.RelativePath);
        using var existing = OpenLinkDestination(parent, operation);
        RecoveryFile? prior = existing is null ? null : RecoveryFile.Capture(WindowsNative.InspectLinkAware(existing));
        if (prior?.Stamp != operation.ExpectedBackup)
            throw new StaleDataException("The backup item changed. Compare the folders again.");
        CheckSpace(plan.Backup, data.Length);

        var record = new ActiveMutation(operation.Keep?.Id ?? Guid.NewGuid(), plan.Backup, operation.RelativePath, parentInfo.Identity, prior,
            LinkSource: operation.Original);
        run.RequireSafe();
        control.Checkpoint();
        save(record);
        Checkpoint?.Invoke(CopyCheckpoint.Reserved, operation.RelativePath);
        using var stage = WindowsNative.OpenChild(parent.Handle, record.TempName,
            WindowsNative.GenericRead | WindowsNative.GenericWrite | WindowsNative.Delete, FileShare.Read,
            WindowsNative.CreateNew, operation.Original.IsDirectoryObject, exactCase: WindowsFileSystem.CheckCase(parent, record.TempName))
            ?? throw new IOException("Cannot create a temporary location for the link.");
        var renamed = false;
        try
        {
            record = record with { Stage = MutationStage.Staging, Temporary = RecoveryFile.Capture(WindowsNative.Inspect(stage)) };
            save(record);
            Checkpoint?.Invoke(CopyCheckpoint.StagingCreated, operation.RelativePath);
            control.Checkpoint();
            Measure(OperationPhase.Setup, started);
            started = SetPhase(OperationPhase.Metadata);
            try
            {
                WindowsNative.WriteLink(stage, data);
            }
            catch (StorageException failure) when (failure.Code is 1 or 5 or 50 or 1314)
            {
                throw new IOException(operation.Original.Link?.Tag == SymbolicLinkStamp.WslTag
                    ? "Windows could not create the Linux link. Back up the project from WSL, or exclude the Python virtual environment and recreate it later."
                    : "Windows could not create the link. Use a local NTFS backup folder. If it is already on NTFS, enable Windows Developer Mode or ask your administrator for permission to create symbolic links.", failure);
            }
            WindowsNative.SetMetadata(stage, WindowsNative.Inspect(source), operation.Original.IsDirectoryObject);
            Measure(OperationPhase.Metadata, started);
            started = SetPhase(OperationPhase.Flushing);
            WindowsNative.Flush(stage);
            var prepared = WindowsNative.InspectLinkAware(stage);
            if (prepared.Stamp.Link != operation.Original.Link ||
                prepared.Stamp.IsDirectoryObject != operation.Original.IsDirectoryObject || prepared.Links != 1)
                throw new SafetyException("The temporary link did not match the original link. The backup location was left unchanged.");
            Measure(OperationPhase.Flushing, started);
            started = SetPhase(OperationPhase.Committing);
            record = record with { Stage = MutationStage.Prepared, Temporary = RecoveryFile.Capture(prepared) };
            save(record);
            Checkpoint?.Invoke(CopyCheckpoint.Prepared, operation.RelativePath);
            control.Checkpoint();
            lock (run.CommitGate)
            {
                run.RequireSafe();
                PlannedPaths.Require(parent, PlannedPaths.Capture(parentInfo), operation.RelativePath);
                _ = ReadPlannedLink(source, operation);
                if (!record.Temporary.Value.Matches(WindowsNative.InspectLinkAware(stage)))
                    throw new SafetyException("The temporary link changed before it could be installed.");
                if (existing is not null && prior is { } before)
                {
                    if (!before.Matches(WindowsNative.InspectLinkAware(existing)))
                        throw new StaleDataException("The backup item changed. Compare the folders again.");
                    RequireEmptyLinkName(parent, record.RollbackName);
                    WindowsNative.Rename(existing, parent.Handle, record.RollbackName);
                    Checkpoint?.Invoke(CopyCheckpoint.PreviousMoved, operation.RelativePath);
                    var saved = WindowsNative.InspectLinkAware(existing);
                    if (!before.Matches(saved, allowRename: true))
                        throw new SafetyException("The saved backup item changed. Review the interrupted backup.");
                    record = record with { Displaced = RecoveryFile.Capture(saved) };
                    save(record);
                }
                RequireEmptyLinkName(parent, name);
                WindowsNative.Rename(stage, parent.Handle, name);
                renamed = true;
                onInstalled();
                Checkpoint?.Invoke(CopyCheckpoint.Renamed, operation.RelativePath);
                using var final = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes,
                    FileShare.ReadWrite | FileShare.Delete, exactCase: WindowsFileSystem.CheckCase(parent, name));
                var installed = final is null ? null : (HandleInfo?)WindowsNative.InspectLinkAware(final);
                if (installed is null || installed.Value.Identity != WindowsNative.Inspect(stage).Identity ||
                    !record.MatchesPrepared(RecoveryFile.Capture(installed.Value)))
                    throw new SafetyException("The installed link could not be confirmed. Review the interrupted backup.");
                record = record with { Stage = MutationStage.Installed, Installed = RecoveryFile.Capture(installed.Value) };
            }
            save(record);
            Checkpoint?.Invoke(CopyCheckpoint.InstalledRecorded, operation.RelativePath);
            if (record.KeepsBoth && operation.Keep?.RemoveAfterInstall != true)
                run.Issue(operation.RelativePath, OperationPhase.Committing,
                    $"Copied the link. The previous backup item was kept beside it as {record.RollbackName}.", warning: true);
            Measure(OperationPhase.Committing, started);
        }
        catch (Exception failure) when (Expected(failure) || failure is OperationCanceledException)
        {
            if (renamed || Critical(failure))
                run.Stop();
            if (!renamed && record.Stage == MutationStage.Staging)
            {
                try
                {
                    remember(record with { Temporary = RecoveryFile.Capture(WindowsNative.InspectLinkAware(stage)) });
                }
                catch (Exception inspection) when (Expected(inspection))
                {
                    // Startup recovery can inspect the last saved staging evidence.
                }
            }
            throw;
        }

        double SetPhase(OperationPhase phase)
        {
            run.Progress.Stage(index, phase);
            return run.Progress.ActiveSeconds;
        }

        void Measure(OperationPhase phase, double from) =>
            run.Progress.Record(phase, operation.Size, run.Progress.ActiveSeconds - from);
    }

    private static void RemoveDisplacedLinkItem(SyncPlan plan, PlannedOperation operation, ActiveMutation record,
        OperationControl control, ProgressTracker progress, int index)
    {
        // The installation and both identities are already durable. Cleanup is deliberately
        // performed only during this approved run; recovery never resumes recursive deletion.
        if (!record.KeepsBoth || record.Stage != MutationStage.Installed ||
            record.Displaced is not { } displaced || record.Installed is not { } installed)
            throw new SafetyException("The previous item could not be identified for removal.");
        using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        PlannedPaths.Require(parent, operation.BackupParent, operation.RelativePath);
        var name = RelativePath.Name(operation.RelativePath);
        using var final = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes, FileShare.Read,
            exactCase: WindowsFileSystem.CheckCase(parent, name));
        if (final is null || !installed.Matches(WindowsNative.InspectLinkAware(final)))
            throw new StaleDataException("The installed link changed.");
        using var old = WindowsNative.OpenChild(parent.Handle, record.RollbackName,
            WindowsNative.GenericRead | WindowsNative.Delete, FileShare.Read,
            exactCase: WindowsFileSystem.CheckCase(parent, record.RollbackName));
        if (old is null || !displaced.Matches(WindowsNative.InspectLinkAware(old)))
            throw new StaleDataException("The previous backup item changed.");
        DeleteTree(old, control, progress, index);
    }

    private static void DeleteTree(SafeFileHandle root, OperationControl control, ProgressTracker progress, int index)
    {
        // Open every child relative to the held directory, with OPEN_REPARSE_POINT.
        // A link, junction or placeholder is a leaf, even if Windows reports it as a directory.
        var stack = new Stack<(SafeFileHandle Handle, IEnumerator<DiskEntry> Entries)>();
        var current = root;
        try
        {
            while (true)
            {
                control.Checkpoint();
                var stamp = WindowsNative.Inspect(current).Stamp;
                if (stamp.IsDirectoryObject && !stamp.Reparse)
                {
                    var entries = WindowsFileSystem.Enumerate(WindowsNative.CanonicalPath(current)).GetEnumerator();
                    stack.Push((current, entries));
                    progress.CleanupActivity(index, removed: false);
                }
                else
                {
                    WindowsNative.DeleteOwned(current);
                    progress.CleanupActivity(index, removed: true);
                    if (current != root)
                        current.Dispose();
                }
                while (stack.TryPeek(out var frame))
                {
                    control.Checkpoint();
                    if (frame.Entries.MoveNext())
                    {
                        var entry = frame.Entries.Current;
                        if (Exclusions.IsReservedName(entry.Name))
                            throw new SafetyException("The old folder contains CopyKeel recovery or version files.");
                        current = WindowsNative.OpenChild(frame.Handle, entry.Name,
                            WindowsNative.GenericRead | WindowsNative.Delete, FileShare.Read, exactCase: true)
                            ?? throw new StaleDataException("An item in the old folder changed during removal.");
                        break;
                    }
                    frame.Entries.Dispose();
                    WindowsNative.DeleteOwned(frame.Handle);
                    progress.CleanupActivity(index, removed: true);
                    stack.Pop();
                    if (frame.Handle != root)
                        frame.Handle.Dispose();
                }
                if (stack.Count == 0)
                    return;
            }
        }
        finally
        {
            if (current != root)
                current.Dispose();
            while (stack.TryPop(out var frame))
            {
                frame.Entries.Dispose();
                if (frame.Handle != root)
                    frame.Handle.Dispose();
            }
        }
    }

    private static SafeFileHandle OpenPlannedLink(SyncPlan plan, PlannedOperation operation,
        WindowsFileSystem.DirectoryLease sourceParent)
    {
        var validDestination = operation.Keep is null
            ? operation.Type == OperationType.CopyFile && operation.ExpectedBackup is null
            : operation.Type == OperationType.UpdateFile && operation.ExpectedBackup is { } prior &&
                (!prior.Reparse || prior.Link is not null) && operation.BackupParent.HasValue && operation.Keep.Id != Guid.Empty;
        if (plan.Backup.Volume.FileSystem != "NTFS" || !validDestination || plan.IsArchiveTransfer)
            throw new SafetyException("Choose an NTFS backup folder and compare again before copying this link.");
        var name = RelativePath.Name(operation.InputPath);
        return WindowsNative.OpenChild(sourceParent.Handle, name, WindowsNative.ReadAttributes, FileShare.Read,
            exactCase: WindowsFileSystem.CheckCase(sourceParent, name))
            ?? throw new StaleDataException("The original link is missing. Compare the folders again.");
    }

    private static byte[] ReadPlannedLink(SafeFileHandle source, PlannedOperation operation)
    {
        var observed = WindowsNative.Inspect(source).Stamp;
        if (observed.Reparse && WindowsNative.ReadLink(source) is { } link)
        {
            WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.Original, observed with { Link = link.Stamp });
            return link.Data;
        }
        throw new StaleDataException("The original link changed. Compare the folders again.");
    }

    private static SafeFileHandle? OpenLinkDestination(WindowsFileSystem.DirectoryLease parent, PlannedOperation operation)
    {
        var name = RelativePath.Name(operation.RelativePath);
        if (operation.Keep is not { } keep)
        {
            RequireEmptyLinkName(parent, name);
            return null;
        }
        RequireEmptyLinkName(parent, KeptBackup.Name(operation.RelativePath, keep.Id));
        var existing = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.GenericRead | WindowsNative.Delete,
            FileShare.Read, exactCase: WindowsFileSystem.CheckCase(parent, name))
            ?? throw new StaleDataException("The existing backup item disappeared. Compare again.");
        try
        {
            var info = WindowsNative.InspectLinkAware(existing);
            if (PlannedPaths.Capture(info) != keep.Identity || info.Stamp != operation.ExpectedBackup)
                throw new StaleDataException("The existing backup item changed. Compare again.");
            return existing;
        }
        catch
        {
            existing.Dispose();
            throw;
        }
    }

    private static void RequireEmptyLinkName(WindowsFileSystem.DirectoryLease parent, string name)
    {
        using var present = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes,
            FileShare.ReadWrite, exactCase: WindowsFileSystem.CheckCase(parent, name));
        if (present is not null)
            throw new StaleDataException("Another item appeared in the backup. Compare again to choose a fresh name.");
    }

    private sealed class ComparisonChangedException(string side, bool appeared = false)
        : IOException(appeared ? "An item appeared in the restore folder. CopyKeel kept it. Compare again." :
            $"The {side} file changed since comparison. Compare again before copying.");

    private static void RequireRestoreFile(PathObservation? expected, HandleInfo? observed, string side)
    {
        if (expected is { } prior && (observed is not { } info ||
            prior.Identity != PlannedPaths.Capture(info) || prior.Changed != info.Changed || prior.Stamp != info.Stamp))
            throw new ComparisonChangedException(side);
    }

    private void StageAndInstall(SyncPlan plan, PlannedOperation operation, int index, OperationControl control,
        Run run, Action<ActiveMutation> save, Action<ActiveMutation?> remember, Action onInstalled)
    {
        var progress = run.Progress;
        var started = SetPhase(OperationPhase.Setup);
        CheckFileSize(plan, operation);
        var native = StartTiming();
        using var sourceParent = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
        var sourceParentInfo = WindowsNative.Inspect(sourceParent.Handle);
        PlannedPaths.Require(sourceParentInfo, operation.OriginalParent, operation.RelativePath);
        var expectedOriginalParent = PlannedPaths.Capture(sourceParentInfo);
        var name = RelativePath.Name(operation.RelativePath);
        using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        var parentInfo = WindowsNative.Inspect(parent.Handle);
        PlannedPaths.Require(parentInfo, operation.BackupParent, operation.RelativePath);
        var parentIdentity = parentInfo.Identity;
        var expectedBackupParent = PlannedPaths.Capture(parentInfo);
        RecordTiming(CopyStage.Validation, native);
        native = StartTiming();
        using var source = OpenSource(sourceParent, operation.InputPath);
        using var prior = WindowsFileSystem.OpenFile(parent, name,
            WindowsNative.GenericRead | (operation.ExpectedBackup.HasValue ? WindowsNative.Delete : 0), FileShare.Read);
        RecordTiming(CopyStage.Handles, native);
        native = StartTiming();
        var original = WindowsNative.Inspect(source);
        RequireRestoreFile(operation.RestoreSource, original, "backup source");
        if (operation.Icon is { } folderIcon)
        {
            RequireIconFolder(sourceParentInfo, folderIcon);
            RequireRestoreFile(folderIcon.Source.Observe(operation.Original), original, plan.Restore.HasValue ? "backup source" : "original");
        }
        WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.Original, original.Stamp);
        var previous = prior is null ? null : (HandleInfo?)WindowsNative.Inspect(prior);
        RequireRestoreFile(operation.RestoreTarget, previous, "destination");
        if (operation.Icon?.Target is { } iconTarget && operation.ExpectedBackup is { } iconStamp)
            RequireRestoreFile(iconTarget.Observe(iconStamp), previous, plan.Restore.HasValue ? "destination" : "backup");
        if (plan.Restore.HasValue && !operation.ExpectedBackup.HasValue && previous.HasValue)
            throw new ComparisonChangedException("destination", appeared: true);
        WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.ExpectedBackup, previous?.Stamp);
        ValidateReplacement(plan, parent, name, previous);
        var sourceFile = new StreamFile(sourceParent, RelativePath.Name(operation.InputPath), original.Identity);
        var streams = plan.Original.Volume.FileSystem == "NTFS" ? sourceFile.List() : [];
        var ntfs = plan.Backup.Volume.FileSystem == "NTFS";
        var compressed = original.Stamp.Attributes.HasFlag(FileAttributes.Compressed);
        var sparse = original.Stamp.Attributes.HasFlag(FileAttributes.SparseFile);
        var encrypted = RequireEncryptedDestination(plan.Backup, original.Stamp, previous?.Stamp, parentInfo.Stamp);
        if (original.Links > 1)
            run.Issue(operation.RelativePath, OperationPhase.Setup,
                plan.Restore.HasValue
                    ? "The backup file has several hard links. The restored file is an independent copy."
                    : "The original has multiple hard links. This backup stores an independent copy.",
                warning: true);
        if (!ntfs && (compressed || sparse || streams.Length > 0))
        {
            var unsupported = new List<string>();
            if (streams.Length > 0)
                unsupported.Add("alternate data streams");
            if (compressed)
                unsupported.Add("NTFS compression");
            if (sparse)
                unsupported.Add("sparse layout");
            run.Issue(operation.RelativePath, OperationPhase.Setup,
                $"The destination volume cannot preserve {string.Join(", ", unsupported)}. The main contents will be copied.",
                warning: true);
        }
        RecordTiming(CopyStage.Inspect, native);
        native = StartTiming();
        CheckSpace(plan.Backup, checked(operation.Size + (ntfs ? streams.Sum(stream => stream.Size) : 0)));
        RecordTiming(CopyStage.Validation, native);

        if (operation.Evidence is { } evidence && (operation.Icon is null || operation.ExpectedBackup.HasValue))
        {
            // Read the very handle retained through displacement. Its share mode
            // excludes writes and renames, including during the source transfer.
            if (prior is null)
                throw new ComparisonChangedException(plan.Restore.HasValue ? "destination" : "backup");
            // This read belongs to replacement setup, separate from verification
            // of the staged copy. Count activity without advancing staged bytes.
            native = StartTiming();
            using var borrowed = new SafeFileHandle(prior.DangerousGetHandle(), ownsHandle: false);
            using var reader = new FileStream(borrowed, FileAccess.Read, 1);
            var digest = WindowsFileSystem.HashStream(reader, control, progress.AddVerified, out var length);
            if (length != operation.ExpectedBackup?.Size || FileDigest.From(digest) != evidence.Backup)
                throw new ComparisonChangedException(plan.Restore.HasValue ? "destination" : "backup");
            RecordTiming(CopyStage.Verification, native, length);
        }

        var record = new ActiveMutation(Guid.NewGuid(), plan.Backup, operation.RelativePath, parentIdentity,
            previous is { } priorInfo ? RecoveryFile.Capture(priorInfo) : null,
            RestoreSource: plan.Restore.HasValue ? plan.Original : null);
        run.RequireSafe();
        save(record);
        Checkpoint?.Invoke(CopyCheckpoint.Reserved, operation.RelativePath);
        native = StartTiming();
        using var staging = WindowsFileSystem.OpenFile(parent, record.TempName,
            WindowsNative.GenericRead | WindowsNative.GenericWrite | WindowsNative.Delete, FileShare.Read, WindowsNative.CreateNew)
            ?? throw new IOException("Cannot create a unique staging file.");
        record = record with { Stage = MutationStage.Staging, Temporary = RecoveryFile.Capture(WindowsNative.Inspect(staging)) };
        RecordTiming(CopyStage.Staging, native);
        var renamed = false;
        WindowsFileSystem.DirectoryLease? versionFolder = null;
        try
        {
            save(record);
            Checkpoint?.Invoke(CopyCheckpoint.StagingCreated, operation.RelativePath);
            var stagedInfo = WindowsNative.Inspect(staging);
            if (encrypted && !stagedInfo.Stamp.Attributes.HasFlag(FileAttributes.Encrypted))
                throw new IOException("The staging file did not inherit EFS encryption. The file was left unchanged.");
            if (ntfs && compressed && !stagedInfo.Stamp.Attributes.HasFlag(FileAttributes.Compressed))
                WindowsNative.SetCompression(staging);
            if (ntfs && sparse)
                WindowsNative.SetSparse(staging);
            using var input = new FileStream(source, FileAccess.Read, 1);
            // Keep the original, write-denying staging handle live through error handling.
            using var borrowedStage = new SafeFileHandle(staging.DangerousGetHandle(), ownsHandle: false);
            using var output = new FileStream(borrowedStage, FileAccess.ReadWrite, 1);
            Measure(OperationPhase.Setup, started);

            started = SetPhase(OperationPhase.Copying);
            native = StartTiming();
            var verification = operation.Icon is null ? plan.Options.Verification : VerificationMode.Sha256;
            var verifyContents = verification == VerificationMode.Sha256;
            // A replacement needs recovery evidence even when the selected mode skips a staged-file reread.
            using var originalHash = operation.Icon is null && (verifyContents || prior is not null || (ntfs && streams.Length > 0))
                ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            var copyCheckpoint = Checkpoint;
            var reportedCopy = false;
            long copied;
            byte[]? sourceDigest;
            if (operation.Icon is { } icon)
            {
                var contents = ReadPreparedIcon(input, plan, operation, icon, control);
                Revalidate(contents.Length);
                output.Write(contents);
                progress.Transfer(index, contents.Length, contents.Length);
                copyCheckpoint?.Invoke(CopyCheckpoint.Copying, operation.RelativePath);
                copied = contents.Length;
                sourceDigest = SHA256.HashData(contents);
            }
            else
            {
                copied = Transfer(input, output, originalHash, operation.Size, control, (processed, written) =>
                {
                    progress.Transfer(index, processed, written);
                    if (copyCheckpoint is not null && !reportedCopy)
                    {
                        reportedCopy = true;
                        copyCheckpoint(CopyCheckpoint.Copying, operation.RelativePath);
                    }
                }, Revalidate, preserveSparse: ntfs && sparse);
                sourceDigest = originalHash?.GetHashAndReset();
                if ((operation.Evidence?.Original ?? operation.RestoreDigest) is { } expected &&
                    (sourceDigest is null || FileDigest.From(sourceDigest) != expected))
                    throw new ComparisonChangedException(plan.Restore.HasValue ? "backup source" : "original");
            }
            if (copied != operation.Size || input.Position != operation.Original.Size || output.Position != copied)
                throw new StaleDataException("The transfer length differs from the approved source length.");
            if (output.Length < copied && ntfs && sparse)
                output.SetLength(copied);
            var stagingFile = new StreamFile(parent, record.TempName, stagedInfo.Identity);
            var streamDigest = ntfs ? NtfsStreams.Copy(sourceFile, stagingFile, streams, control,
                bytes => progress.Transfer(index, 0, bytes), Revalidate) : null;
            Measure(OperationPhase.Copying, started, copied);
            RecordTiming(CopyStage.Transfer, native, copied);

            if (verification != VerificationMode.Basic)
            {
                started = SetPhase(OperationPhase.Verifying);
                native = StartTiming();
                if (output.Length != operation.Size)
                    throw new IOException("Staging file length verification failed.");
                if (verifyContents && sourceDigest is not null)
                {
                    using var independent = WindowsFileSystem.OpenFile(parent, record.TempName,
                        WindowsNative.GenericRead, FileShare.ReadWrite | FileShare.Delete) ??
                        throw new IOException("The staged file vanished before SHA-256 verification.");
                    using var reread = new FileStream(independent, FileAccess.Read, 1);
                    VerifyPayload(reread, operation.Size, sourceDigest, control, bytes => progress.VerifyBytes(index, bytes));
                }
                Measure(OperationPhase.Verifying, started, verifyContents ? copied : 0);
                RecordTiming(CopyStage.Verification, native, verifyContents ? copied : 0);
            }
            Checkpoint?.Invoke(CopyCheckpoint.Verified, operation.RelativePath);

            control.Checkpoint();
            if (!WindowsFileSystem.Stable(original, WindowsNative.Inspect(source)))
                throw new StaleDataException("The source file changed during transfer.");

            started = SetPhase(OperationPhase.Metadata);
            native = StartTiming();
            WindowsNative.SetMetadata(staging, original);
            Checkpoint?.Invoke(CopyCheckpoint.MetadataApplied, operation.RelativePath);
            RecordTiming(CopyStage.Metadata, native);
            Measure(OperationPhase.Metadata, started);

            started = SetPhase(OperationPhase.Flushing);
            native = StartTiming();
            output.Flush(flushToDisk: true);
            progress.MarkFlushed(index);
            RecordTiming(CopyStage.Flush, native);
            var prepared = WindowsNative.Inspect(staging);
            if (prepared.Stamp.Size != operation.Size)
                throw new IOException("The staged file size changed before installation.");
            Measure(OperationPhase.Flushing, started);
            if ((encrypted && !prepared.Stamp.Attributes.HasFlag(FileAttributes.Encrypted)) ||
                (ntfs && compressed && !prepared.Stamp.Attributes.HasFlag(FileAttributes.Compressed)) ||
                (ntfs && sparse && !prepared.Stamp.Attributes.HasFlag(FileAttributes.SparseFile)))
                throw new IOException("The staging file did not retain the required encryption, compression, or sparse attribute.");
            if (streamDigest is not null)
            {
                progress.Stage(index, OperationPhase.Verifying);
                if (NtfsStreams.Digest(stagingFile with { Identity = prepared.Identity }, control,
                    bytes => progress.VerifyBytes(index, bytes)) != streamDigest ||
                    !WindowsFileSystem.Stable(prepared, WindowsNative.Inspect(staging)))
                    throw new IOException("Staged alternate data stream verification failed.");
            }

            if (prior is not null && plan.Options.PreserveVersions)
            {
                var versionStarted = SetPhase(OperationPhase.PreservingVersion);
                native = StartTiming();
                var version = VersionVault.Prepare(plan.Backup, plan.ProfileId, operation.RelativePath, record.Id);
                versionFolder = version.Parent;
                record = record with { Version = version.Key };
                RecordTiming(CopyStage.Version, native);
                Measure(OperationPhase.PreservingVersion, versionStarted);
            }

            started = SetPhase(OperationPhase.Committing);
            record = record with
            {
                Stage = MutationStage.Prepared,
                Temporary = RecoveryFile.Capture(prepared),
                Sha256 = sourceDigest is null ? null : Convert.ToHexString(sourceDigest),
                StreamsSha256 = streamDigest
            };
            save(record);
            Checkpoint?.Invoke(CopyCheckpoint.Prepared, operation.RelativePath);
            control.Checkpoint();

            // Short namespace change only. Do not observe a pause/cancel between moving the old name and installing the new one.
            lock (run.CommitGate)
            {
                try
                {
                    run.RequireSafe();
                    Revalidate(0);
                    PlannedPaths.Require(sourceParent, expectedOriginalParent, operation.RelativePath);
                    if (operation.Icon is { } committingIcon)
                    {
                        RequireIconFolder(WindowsNative.Inspect(sourceParent.Handle), committingIcon);
                        if (!WindowsFileSystem.Stable(original, WindowsNative.Inspect(source)))
                            throw new ComparisonChangedException(plan.Restore.HasValue ? "backup source" : "original");
                    }
                    if (plan.Restore.HasValue)
                        RequireRestoreFile(operation.RestoreSource, WindowsNative.Inspect(source), "backup source");
                    if (streamDigest is not null)
                    {
                        if (!WindowsFileSystem.Stable(original, WindowsNative.Inspect(source)))
                            throw new StaleDataException("The source file changed after alternate data stream verification.");
                        if (!WindowsFileSystem.Stable(prepared, WindowsNative.Inspect(staging)))
                            throw new SafetyException("The staged file changed after alternate data stream verification.");
                    }
                    if (prior is not null)
                    {
                        if (!WindowsFileSystem.Stable(previous!.Value, WindowsNative.Inspect(prior)))
                            throw new StaleDataException("The destination file changed during transfer.");
                        native = StartTiming();
                        WindowsNative.Rename(prior, (versionFolder ?? parent).Handle,
                            versionFolder is null ? record.RollbackName : VersionVault.DataName);
                        Checkpoint?.Invoke(CopyCheckpoint.PreviousMoved, operation.RelativePath);
                        record = record with { Displaced = RecoveryFile.Capture(WindowsNative.Inspect(prior)) };
                        RecordTiming(CopyStage.Version, native);
                    }
                    native = StartTiming();
                    WindowsFileSystem.CheckCase(parent, name);
                    WindowsNative.Rename(staging, parent.Handle, name);
                    renamed = true;
                    onInstalled();
                    Checkpoint?.Invoke(CopyCheckpoint.Renamed, operation.RelativePath);
                    using var committed = WindowsFileSystem.OpenFile(parent, name,
                        WindowsNative.ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
                    var installed = committed is null ? null : (HandleInfo?)WindowsNative.Inspect(committed);
                    if (installed is null || installed.Value.Identity != WindowsNative.Inspect(staging).Identity ||
                        installed.Value.Stamp != prepared.Stamp || installed.Value.Links != prepared.Links)
                        throw new SafetyException("The destination name could not be verified after installation.");
                    record = record with { Stage = MutationStage.Installed, Installed = RecoveryFile.Capture(installed.Value) };
                    RecordTiming(CopyStage.Commit, native);
                }
                catch (Exception failure) when (Critical(failure))
                {
                    run.Stop();
                    throw;
                }
            }

            save(record);
            Checkpoint?.Invoke(CopyCheckpoint.InstalledRecorded, operation.RelativePath);
            if (prior is not null && versionFolder is null)
            {
                native = StartTiming();
                if (record.Displaced?.Matches(WindowsNative.Inspect(prior)) != true ||
                    WindowsNative.HasNamedStreams(WindowsNative.CanonicalPath(prior)))
                    throw new SafetyException("The previous file changed after it was displaced. Recovery retained it.");
                WindowsNative.DeleteOwned(prior);
                Checkpoint?.Invoke(CopyCheckpoint.RollbackDeleted, operation.RelativePath);
                RecordTiming(CopyStage.RecoveryCleanup, native);
            }
            Measure(OperationPhase.Committing, started);
        }
        catch (StorageException failure) when (plan.Restore.HasValue && prior is null && !renamed &&
            record.Stage == MutationStage.Prepared && failure.Code is 80 or 183 &&
            record.Temporary?.Matches(WindowsNative.Inspect(staging)) == true)
        {
            // The non-replacing rename lost a race. Nothing was displaced and
            // this is still our exact, exclusively held staging file.
            WindowsNative.DeleteOwned(staging);
            recovery.Forget(record.Id);
            remember(null);
            throw new ComparisonChangedException("destination", appeared: true);
        }
        catch (Exception failure) when (Expected(failure) || failure is OperationCanceledException)
        {
            if (Critical(failure) || renamed)
                run.Stop();
            if (!renamed)
            {
                try
                {
                    // In-process cleanup owns the original handle continuously. Across a crash, arbitrary
                    // edits since the last durable staging snapshot are instead left for inspection.
                    remember(record with { Temporary = RecoveryFile.Capture(WindowsNative.Inspect(staging)) });
                }
                catch (Exception inspection) when (Expected(inspection))
                {
                    // The last durable record remains available on reconnect or restart.
                }
            }
            throw;
        }
        finally
        {
            versionFolder?.Dispose();
        }

        void Revalidate(long remaining)
        {
            var validation = StartTiming();
            run.RequireSafe();
            // Parent leases deny replacement and volume GUID queries do not follow reused drive letters.
            PlannedPaths.Require(parent, expectedBackupParent, operation.RelativePath);
            CheckSpace(plan.Backup, remaining);
            RecordTiming(CopyStage.Validation, validation);
        }

        double SetPhase(OperationPhase stage)
        {
            progress.Stage(index, stage);
            return progress.ActiveSeconds;
        }

        void Measure(OperationPhase stage, double from, long bytes = 0) =>
            progress.Record(stage, operation.Size, progress.ActiveSeconds - from, bytes, index);
    }

    private long StartTiming() => timings is null ? 0 : Stopwatch.GetTimestamp();

    private void RecordTiming(CopyStage stage, long started, long bytes = 0) =>
        timings?.Record(stage, Stopwatch.GetElapsedTime(started).TotalSeconds, bytes);

    internal static long Transfer(Stream input, Stream output, IncrementalHash? hash, long expected, OperationControl control,
        Action<int, int> progress, Action<long> validate, bool preserveSparse = false)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(WindowsFileSystem.BufferSize);
        try
        {
            long total = 0;
            long lastCheck = 0;
            var lastCheckedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            while (true)
            {
                control.Checkpoint();
                var read = input.Read(buffer, 0, WindowsFileSystem.BufferSize);
                if (read == 0)
                    return total;
                if (total > expected - read)
                    throw new StaleDataException("The original file grew during copying.");
                var written = read;
                if (preserveSparse)
                    written = WriteSparse(output, buffer.AsSpan(0, read));
                else
                    output.Write(buffer, 0, read);
                hash?.AppendData(buffer, 0, read);
                total += read;
                progress(read, written);
                if (total - lastCheck >= (64L << 20) || System.Diagnostics.Stopwatch.GetElapsedTime(lastCheckedAt).TotalSeconds >= 4)
                {
                    validate(expected - total);
                    lastCheck = total;
                    lastCheckedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int WriteSparse(Stream output, ReadOnlySpan<byte> data)
    {
        const int blockSize = 64 * 1024;
        var start = output.Position;
        var written = 0;
        for (var offset = 0; offset < data.Length; offset += blockSize)
        {
            var block = data.Slice(offset, Math.Min(blockSize, data.Length - offset));
            if (!block.ContainsAnyExcept((byte)0))
                continue;
            if (output.Position != start + offset)
                output.Position = start + offset;
            output.Write(block);
            written += block.Length;
        }
        if (output.Position != start + data.Length)
            output.Position = start + data.Length;
        return written;
    }

    private static SafeFileHandle OpenSource(WindowsFileSystem.DirectoryLease parent, string path) =>
        WindowsFileSystem.OpenFile(parent, RelativePath.Name(path), WindowsNative.GenericRead, FileShare.Read) ??
        throw new FileNotFoundException("The approved original file is missing.", path);

    internal static void VerifyPayload(Stream staging, long expected, byte[] sourceDigest, OperationControl control, Action<int>? read = null)
    {
        var digest = WindowsFileSystem.HashStream(staging, control, read, out var length);
        if (length != expected || !CryptographicOperations.FixedTimeEquals(sourceDigest, digest))
            throw new IOException("Staging SHA-256 verification failed.");
    }

    private static void ValidateReplacement(SyncPlan plan, WindowsFileSystem.DirectoryLease parent, string name,
        HandleInfo? previous)
    {
        if (previous is not { } info)
            return;
        if (plan.Backup.Volume.FileSystem != "NTFS")
            throw new IOException($"CopyKeel leaves existing files on {plan.Backup.Volume.FileSystem} intact because replacement recovery requires stable file identities across renames.");
        if (info.Links != 1)
            throw new IOException(plan.Restore.HasValue
                ? $"The destination file {name} has multiple or unknown hard links. Keep it and restore to another folder."
                : "The backup file has multiple or unknown hard links. CopyKeel leaves linked backup files in place.");
        if (!plan.Options.PreserveVersions &&
            WindowsNative.HasNamedStreams(RelativePath.Join(parent.Canonical.TrimEnd('\\'), name)))
            throw new IOException(plan.Restore.HasValue
                ? $"The destination file {name} contains additional data streams. Keep it and restore to a different folder."
                : "The existing backup has alternate data streams. Enable version preservation to retain those streams before replacement.");
    }

    private static void CheckSpace(Endpoint backup, long bytes)
    {
        var space = WindowsNative.FreeBytes(backup.Volume.Id + "\\");
        if (space < checked(bytes + (4L << 20)))
            throw new IOException($"Insufficient free space on {backup.DisplayPath} for this transfer.");
    }

    private static void CheckFileSize(SyncPlan plan, PlannedOperation operation)
    {
        if (plan.Backup.Volume.FileSystem == "FAT32" && operation.Size > uint.MaxValue)
            throw new IOException("FAT32 cannot hold a file larger than 4 GiB minus one byte.");
    }

    private static bool RequireEncryptedDestination(Endpoint backup, FileStamp? source, FileStamp? previous, FileStamp parent)
    {
        var encrypted = source?.Attributes.HasFlag(FileAttributes.Encrypted) == true ||
            previous?.Attributes.HasFlag(FileAttributes.Encrypted) == true;
        if (encrypted && (backup.Volume.FileSystem != "NTFS" || !parent.Attributes.HasFlag(FileAttributes.Encrypted)))
            throw new IOException("This backup requires an EFS-encrypted destination folder to keep the file encrypted.");
        return encrypted;
    }

    private static bool Expected(Exception failure) => failure is IOException or UnauthorizedAccessException or ArgumentException;
    private static bool Transient(Exception failure) => Code(failure) is 32 or 33 or 170 or 121 or 1237;
    private static bool Critical(Exception failure) => failure is SafetyException ||
        Code(failure) is 15 or 21 or 55 or 433 or 1006 or 1110 or 1167;
    private static int Code(Exception failure) => failure is StorageException storage ? storage.Code : failure.HResult & 0xffff;

    private sealed class Run(SyncPlan plan, ProgressTracker progress, bool dryRun)
    {
        private readonly ConcurrentQueue<RunIssue> issues = new();
        private long count;
        private long errors;
        private int stopped;
        public ProgressTracker Progress { get; } = progress;
        public RunStatus[] Results { get; } = new RunStatus[plan.Operations.Length];
        public System.Threading.Lock CommitGate { get; } = new();
        public bool Stopped => Volatile.Read(ref stopped) != 0;

        public void Stop() => Interlocked.Exchange(ref stopped, 1);

        public void RequireSafe()
        {
            if (Stopped)
                throw new SafetyException("A safety-critical issue blocked further backup changes. Review the run report.");
        }

        public void Start(int index)
        {
            if (dryRun)
                Progress.Observe(OperationPhase.Planning, plan.Operations[index].RelativePath);
            else
                Progress.Begin(index, plan.Operations[index]);
        }

        public void End(int index, RunStatus status, string? message = null)
        {
            var phase = dryRun ? OperationPhase.Planning : Progress.PhaseOf(index);
            Results[index] = status;
            if (dryRun)
                Progress.AddCompared(1);
            else
                Progress.Complete(index, status switch
                {
                    RunStatus.Completed => OperationOutcome.Completed,
                    RunStatus.CompletedRecoveryPending or RunStatus.CompletedCleanupPending => OperationOutcome.CommittedWithIssues,
                    RunStatus.Failed or RunStatus.RecompareRequired or RunStatus.RecoveryRequired => OperationOutcome.Failed,
                    _ => OperationOutcome.Skipped
                });
            if (message is not null)
            {
                var operation = plan.Operations[index];
                if (operation.PreviousPath is { } previous)
                    message = $"Previous backup name: {previous}. {message}";
                Issue(operation.RelativePath, phase, message);
            }
        }

        public void Issue(string path, OperationPhase phase, string message, bool warning = false)
        {
            if (!warning)
                Interlocked.Increment(ref errors);
            if (Interlocked.Increment(ref count) <= RunReport.IssueLimit)
                issues.Enqueue(new(path, phase, message, warning));
        }

        public RunReport Report(bool interrupted, IReadOnlyDictionary<int, DirectoryIdentity>? created) =>
            new(plan, ImmutableCollectionsMarshal.AsImmutableArray(Results), issues.ToArray(),
                Math.Max(0, count - RunReport.IssueLimit), errors, interrupted, dryRun,
                created ?? ImmutableDictionary<int, DirectoryIdentity>.Empty);
    }
}
