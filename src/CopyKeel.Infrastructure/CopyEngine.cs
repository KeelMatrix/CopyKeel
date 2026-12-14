using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

public enum RunStatus : byte { Pending, Completed, Failed, Skipped }
public sealed record RunIssue(string Path, OperationPhase Phase, string Message, bool Warning);
public sealed record RunReport(SyncPlan Plan, ImmutableArray<RunStatus> Results, IReadOnlyList<RunIssue> Issues,
    long OmittedIssues, bool Interrupted, bool DryRun)
{
    public bool Successful => !Interrupted && Results.All(result => result == RunStatus.Completed) &&
        Issues.All(issue => issue.Warning);
}

public sealed class CopyEngine(WindowsFileSystem fileSystem, RecoveryStore recovery)
{
    private const int IssueLimit = 10_000;
    private const uint WriteAttributes = 0x100;

    public RunReport DryRun(SyncPlan plan, OperationControl control, ProgressTracker progress)
    {
        var run = new Run(plan, progress, dryRun: true);
        var interrupted = false;
        try
        {
            CheckPlan(plan);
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
                    ValidateReadOnly(plan, operation);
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
        progress.Finish(!interrupted);
        return run.Report(interrupted);
    }

    public RunReport Execute(ApprovedPlan approval, OperationControl control, ProgressTracker progress)
    {
        var plan = approval.Consume();
        var run = new Run(plan, progress, dryRun: false);
        var created = new Dictionary<int, (FileIdentity Identity, HandleInfo? Source)>();
        var stop = 0;
        var interrupted = false;
        try
        {
            control.Checkpoint();
            using var exclusive = recovery.Lock();
            recovery.CheckCapacity(plan.Backup);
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
                    created.Add(index, CreateDirectory(plan, operation));
                    progress.Record(OperationPhase.DirectoryCreation, 0, progress.ActiveSeconds - start);
                    run.End(index, RunStatus.Completed);
                }
                catch (Exception failure) when (Expected(failure))
                {
                    run.End(index, RunStatus.Failed, failure.Message);
                    if (Critical(failure))
                        throw;
                }
            }

            Parallel.For(0, plan.Operations.Length, new ParallelOptions
            {
                CancellationToken = control.Token,
                MaxDegreeOfParallelism = plan.Options.Workers
            }, (index, loop) =>
            {
                if (Volatile.Read(ref stop) != 0)
                {
                    loop.Stop();
                    return;
                }
                var operation = plan.Operations[index];
                if (operation.Type == OperationType.CreateDirectory)
                    return;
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
                            CopyOne(plan, operation, index, control, run);
                            run.End(index, RunStatus.Completed);
                            break;
                        }
                        catch (Exception failure) when (attempt < plan.Options.Retries && Transient(failure))
                        {
                            progress.Retrying(index);
                            if (control.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(150 * (1 << attempt))))
                                control.Token.ThrowIfCancellationRequested();
                        }
                    }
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
                        Interlocked.Exchange(ref stop, 1);
                        loop.Stop();
                    }
                }
            });

            interrupted = stop != 0;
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
        progress.Finish(!interrupted);
        return run.Report(interrupted);
    }

    private void CheckPlan(SyncPlan plan)
    {
        if (plan.Operations.IsDefaultOrEmpty)
            throw new ArgumentException("Select at least one operation.");
        if (!plan.IsArchiveTransfer)
            WindowsFileSystem.ValidateRoots(plan.Original, plan.Backup);
        using var source = WindowsFileSystem.Pin(plan.Original);
        var details = fileSystem.Details(plan.Backup);
        if (details.AvailableBytes < plan.Summary.Space.Peak)
            throw new IOException($"The backup needs {plan.Summary.Space.Peak:N0} bytes at peak. {details.AvailableBytes:N0} bytes are available.");
    }

    private static bool ParentFailed(PlannedOperation operation, Run run) =>
        operation.ParentOperation >= 0 && run.Results[operation.ParentOperation] != RunStatus.Completed;

    private static void ValidateReadOnly(SyncPlan plan, PlannedOperation operation)
    {
        CheckFileSize(plan, operation);
        if (operation.Type == OperationType.CreateDirectory && !plan.IsArchiveTransfer)
        {
            using var original = WindowsFileSystem.Pin(plan.Original, operation.InputPath);
            WindowsNative.RequireOrdinary(WindowsNative.Inspect(original.Handle), directory: true);
        }
        else if (operation.Type != OperationType.CreateDirectory)
        {
            using var original = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
            using var handle = OpenSource(original, operation.InputPath);
            WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.Original, WindowsNative.Inspect(handle).Stamp);
        }
        if (operation.ParentOperation >= 0)
            return; // Expected to be absent until the planned parent is created.
        using var dest = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        using var current = WindowsNative.OpenChild(dest.Handle, RelativePath.Name(operation.RelativePath),
            WindowsNative.ReadAttributes, FileShare.Read, exactCase: WindowsFileSystem.CheckCase(dest, RelativePath.Name(operation.RelativePath)));
        var actual = current is null ? null : (FileStamp?)WindowsNative.Inspect(current).Stamp;
        WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.ExpectedBackup, actual);
    }

    private static (FileIdentity Identity, HandleInfo? Source) CreateDirectory(SyncPlan plan, PlannedOperation operation)
    {
        HandleInfo? source = null;
        if (!plan.IsArchiveTransfer)
        {
            using var sourceDirectory = WindowsFileSystem.Pin(plan.Original, operation.InputPath);
            source = WindowsNative.Inspect(sourceDirectory.Handle);
            WindowsNative.RequireOrdinary(source.Value, directory: true);
        }
        using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        var name = RelativePath.Name(operation.RelativePath);
        var exact = WindowsFileSystem.CheckCase(parent, name);
        using var directory = WindowsNative.OpenChild(parent.Handle, name, WindowsFileSystem.DirectoryAccess,
            FileShare.ReadWrite, WindowsNative.CreateNew, directory: true, exactCase: exact) ??
            throw new IOException("Could not create the planned directory.");
        var info = WindowsNative.Inspect(directory);
        WindowsNative.RequireOrdinary(info, directory: true);
        return (info.Identity, source);
    }

    private static void FinalizeDirectories(SyncPlan plan, Dictionary<int, (FileIdentity Identity, HandleInfo? Source)> created,
        Run run, OperationControl control)
    {
        for (var index = plan.Operations.Length - 1; index >= 0; index--)
        {
            if (!created.TryGetValue(index, out var info) || info.Source is not { } source)
                continue;
            control.Checkpoint();
            var operation = plan.Operations[index];
            run.Progress.Observe(OperationPhase.Finalizing, operation.RelativePath);
            var started = run.Progress.ActiveSeconds;
            try
            {
                using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
                var name = RelativePath.Name(operation.RelativePath);
                using var directory = WindowsNative.OpenChild(parent.Handle, name,
                    WindowsFileSystem.DirectoryAccess | WriteAttributes, FileShare.ReadWrite,
                    directory: true, exactCase: WindowsFileSystem.CheckCase(parent, name)) ??
                    throw new DirectoryNotFoundException(operation.RelativePath);
                var actual = WindowsNative.Inspect(directory);
                WindowsNative.RequireOrdinary(actual, directory: true);
                if (actual.Identity != info.Identity)
                    throw new SafetyException("The new backup directory changed before metadata application.");
                WindowsNative.SetMetadata(directory, source, directory: true);
                run.Progress.Record(OperationPhase.Finalizing, 0, run.Progress.ActiveSeconds - started);
            }
            catch (Exception failure) when (Expected(failure))
            {
                run.Issue(operation.RelativePath, OperationPhase.Metadata, failure.Message);
                if (Critical(failure))
                    throw;
            }
            finally
            {
                run.Progress.CompleteDirectoryMetadata();
            }
        }
    }

    private void CopyOne(SyncPlan plan, PlannedOperation operation, int index, OperationControl control, Run run)
    {
        ActiveMutation? record = null;
        try
        {
            StageAndInstall(plan, operation, index, control, run, state =>
            {
                recovery.Save(state);
                record = state;
            });
            if (record is not null)
                recovery.Forget(record.Id);
        }
        catch (Exception failure) when (Expected(failure) || failure is OperationCanceledException)
        {
            if (record is not null)
            {
                try
                {
                    recovery.ResolveOne(record);
                }
                catch (Exception cleanup) when (Expected(cleanup))
                {
                    throw new SafetyException($"{failure.Message} Recovery record {record.Id:N} was retained. {cleanup.Message}");
                }
            }
            throw;
        }
    }

    private static void StageAndInstall(SyncPlan plan, PlannedOperation operation, int index, OperationControl control,
        Run run, Action<ActiveMutation> save)
    {
        var progress = run.Progress;
        var started = SetPhase(OperationPhase.Setup);
        CheckFileSize(plan, operation);
        using var sourceParent = WindowsFileSystem.Pin(plan.Original, RelativePath.Parent(operation.InputPath));
        using var source = OpenSource(sourceParent, operation.InputPath);
        var original = WindowsNative.Inspect(source);
        WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.Original, original.Stamp);
        var name = RelativePath.Name(operation.RelativePath);
        using var parent = WindowsFileSystem.Pin(plan.Backup, RelativePath.Parent(operation.RelativePath));
        var parentId = WindowsNative.Inspect(parent.Handle).Identity.Id;

        using var prior = WindowsFileSystem.OpenFile(parent, name,
            WindowsNative.GenericRead | (operation.ExpectedBackup.HasValue ? WindowsNative.Delete : 0), FileShare.Read);
        var previous = prior is null ? null : (HandleInfo?)WindowsNative.Inspect(prior);
        WindowsFileSystem.VerifyExpected(operation.RelativePath, operation.ExpectedBackup, previous?.Stamp);
        if (previous is { Links: > 1 })
            throw new IOException("The backup file has multiple hard links. CopyKeel leaves linked backup files in place.");
        if (previous.HasValue && !plan.Options.PreserveVersions && plan.Backup.Volume.FileSystem == "NTFS" &&
            WindowsNative.HasNamedStreams(RelativePath.Join(parent.Canonical.TrimEnd('\\'), name)))
            throw new IOException("The existing backup has alternate data streams. Enable version preservation to retain those streams before replacement.");
        if (original.Links > 1 || (original.Stamp.Attributes &
            (FileAttributes.Encrypted | FileAttributes.Compressed | FileAttributes.SparseFile)) != 0 ||
            (plan.Original.Volume.FileSystem == "NTFS" &&
                WindowsNative.HasNamedStreams(RelativePath.Join(sourceParent.Canonical.TrimEnd('\\'), RelativePath.Name(operation.InputPath)))))
            run.Issue(operation.RelativePath, OperationPhase.Setup,
                "The original has filesystem-specific data such as streams, hard links, compression, encryption, or sparseness. CopyKeel copies ordinary file data.",
                warning: true);
        CheckSpace(plan.Backup, operation.Size);

        var record = new ActiveMutation(Guid.NewGuid(), plan.Backup, operation.RelativePath, parentId, null, previous?.Identity, null);
        save(record);
        using var staging = WindowsFileSystem.OpenFile(parent, record.TempName,
            WindowsNative.GenericRead | WindowsNative.GenericWrite | WindowsNative.Delete, FileShare.Read, WindowsNative.CreateNew)
            ?? throw new IOException("Cannot create a unique staging file.");
        record = record with { Temporary = WindowsNative.Inspect(staging).Identity };
        save(record);
        using var input = new FileStream(source, FileAccess.Read, 1);
        using var output = new FileStream(staging, FileAccess.ReadWrite, 1);
        Measure(OperationPhase.Setup, started);

        started = SetPhase(OperationPhase.Copying);
        using var originalHash = plan.Options.Verification == VerificationMode.Sha256
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var copied = Transfer(input, output, originalHash, operation.Size, control, bytes => progress.Transfer(index, bytes),
            remaining => Revalidate(plan.Backup, operation.RelativePath, parentId, remaining));
        if (copied != operation.Size || input.Position != operation.Size || output.Position != copied)
            throw new StaleDataException("The transfer length differs from the approved source length.");
        Measure(OperationPhase.Copying, started, copied);

        if (plan.Options.Verification != VerificationMode.Basic)
        {
            started = SetPhase(OperationPhase.Verifying);
            if (output.Length != operation.Size)
                throw new IOException("Staging file length verification failed.");
            if (originalHash is not null)
            {
                using var independent = WindowsFileSystem.OpenFile(parent, record.TempName,
                    WindowsNative.GenericRead, FileShare.ReadWrite | FileShare.Delete) ??
                    throw new IOException("The staged file vanished before SHA-256 verification.");
                using var reread = new FileStream(independent, FileAccess.Read, 1);
                VerifyPayload(reread, operation.Size, originalHash.GetHashAndReset(), control, bytes => progress.VerifyBytes(index, bytes));
            }
            Measure(OperationPhase.Verifying, started, originalHash is not null ? copied : 0);
        }

        control.Checkpoint();
        if (!WindowsFileSystem.Stable(original, WindowsNative.Inspect(source)))
            throw new StaleDataException("The original file changed during transfer.");
        Revalidate(plan.Backup, operation.RelativePath, parentId, 0);
        if (prior is not null && !WindowsFileSystem.Stable(previous!.Value, WindowsNative.Inspect(prior)))
            throw new StaleDataException("The backup file changed during transfer.");

        started = SetPhase(OperationPhase.Metadata);
        WindowsNative.SetMetadata(staging, original);
        var prepared = WindowsNative.Inspect(staging);
        if (prepared.Stamp.Size != operation.Size)
            throw new IOException("The staged file size changed before installation.");
        record = record with { Temporary = prepared.Identity };
        save(record);
        Measure(OperationPhase.Metadata, started);
        started = SetPhase(OperationPhase.Flushing);
        output.Flush(flushToDisk: true);
        Measure(OperationPhase.Flushing, started);

        WindowsFileSystem.DirectoryLease? versionFolder = null;
        try
        {
            control.Checkpoint();
            if (prior is not null)
            {
                started = SetPhase(OperationPhase.PreservingVersion);
                if (plan.Options.PreserveVersions)
                {
                    var version = VersionVault.Prepare(plan.Backup, plan.ProfileId, operation.RelativePath, record.Id);
                    versionFolder = version.Parent;
                    record = record with { Version = version.Key };
                    save(record);
                }
                // After the old name moves, finish the short commit or reconcile before observing cancellation.
                WindowsNative.Rename(prior, (versionFolder ?? parent).Handle,
                    versionFolder is null ? record.RollbackName : VersionVault.DataName);
                Measure(OperationPhase.PreservingVersion, started);
            }
            started = SetPhase(OperationPhase.Committing);
            WindowsFileSystem.CheckCase(parent, name);
            WindowsNative.Rename(staging, parent.Handle, name);
            using var committed = WindowsFileSystem.OpenFile(parent, name,
                WindowsNative.ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
            var installed = committed is null ? null : (HandleInfo?)WindowsNative.Inspect(committed);
            if (installed is null || installed.Value.Identity != WindowsNative.Inspect(staging).Identity ||
                installed.Value.Stamp != prepared.Stamp)
                throw new SafetyException("The final backup name could not be verified after installation.");
            if (prior is not null && versionFolder is null)
                WindowsNative.DeleteOwned(prior);
            Measure(OperationPhase.Committing, started);
        }
        finally
        {
            versionFolder?.Dispose();
        }

        double SetPhase(OperationPhase stage)
        {
            progress.Stage(index, stage);
            return progress.ActiveSeconds;
        }

        void Measure(OperationPhase stage, double from, long bytes = 0) =>
            progress.Record(stage, operation.Size, progress.ActiveSeconds - from, bytes);
    }

    private static long Transfer(Stream input, Stream output, IncrementalHash? hash, long expected, OperationControl control,
        Action<int> progress, Action<long> validate)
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
                output.Write(buffer, 0, read);
                hash?.AppendData(buffer, 0, read);
                total += read;
                progress(read);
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

    private static SafeFileHandle OpenSource(WindowsFileSystem.DirectoryLease parent, string path) =>
        WindowsFileSystem.OpenFile(parent, RelativePath.Name(path), WindowsNative.GenericRead, FileShare.Read) ??
        throw new FileNotFoundException("The approved original file is missing.", path);

    internal static void VerifyPayload(Stream staging, long expected, byte[] sourceDigest, OperationControl control, Action<int>? read = null)
    {
        var digest = WindowsFileSystem.HashStream(staging, control, read, out var length);
        if (length != expected || !CryptographicOperations.FixedTimeEquals(sourceDigest, digest))
            throw new IOException("Staging SHA-256 verification failed.");
    }

    private static void Revalidate(Endpoint backup, string path, ulong parentId, long remaining)
    {
        using var current = WindowsFileSystem.Pin(backup, RelativePath.Parent(path));
        if (WindowsNative.Inspect(current.Handle).Identity.Id != parentId)
            throw new SafetyException("The backup directory changed during copying.");
        CheckSpace(backup, remaining);
    }

    private static void CheckSpace(Endpoint backup, long bytes)
    {
        var space = WindowsNative.Space(backup.Volume.Id + "\\");
        if (space.Free < checked(bytes + (4L << 20)))
            throw new IOException($"Insufficient free space on {backup.DisplayPath} for this transfer.");
    }

    private static void CheckFileSize(SyncPlan plan, PlannedOperation operation)
    {
        if (plan.Backup.Volume.FileSystem == "FAT32" && operation.Size > uint.MaxValue)
            throw new IOException("FAT32 cannot hold a file larger than 4 GiB minus one byte.");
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
        public ProgressTracker Progress { get; } = progress;
        public RunStatus[] Results { get; } = new RunStatus[plan.Operations.Length];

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
                    RunStatus.Failed => OperationOutcome.Failed,
                    _ => OperationOutcome.Skipped
                });
            if (message is not null)
                Issue(plan.Operations[index].RelativePath, phase, message);
        }

        public void Issue(string path, OperationPhase phase, string message, bool warning = false)
        {
            if (Interlocked.Increment(ref count) <= IssueLimit)
                issues.Enqueue(new(path, phase, message, warning));
        }

        public RunReport Report(bool interrupted) => new(plan, ImmutableCollectionsMarshal.AsImmutableArray(Results),
            issues.ToArray(), Math.Max(0, count - IssueLimit), interrupted, dryRun);
    }
}
