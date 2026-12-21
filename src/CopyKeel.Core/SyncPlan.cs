using System.Collections.Immutable;

namespace CopyKeel.Core;

public sealed record KeptBackup(Guid Id, DirectoryIdentity Identity, bool RemoveAfterInstall = false)
{
    public static string Name(string relativePath, Guid id)
    {
        var name = RelativePath.Name(relativePath);
        var suffix = $" (saved {id.ToString("N")[..12]})";
        var length = Math.Min(name.Length, 255 - suffix.Length);
        if (char.IsHighSurrogate(name[length - 1]))
            length--;
        return name[..length] + suffix;
    }
}

public readonly record struct PlannedOperation(
    OperationType Type, string RelativePath, FileStamp Original, FileStamp? ExpectedBackup,
    bool ConflictApproved, int ParentOperation, bool Implicit, string? ArchiveSource = null,
    DirectoryIdentity? OriginalParent = null, DirectoryIdentity? BackupParent = null,
    DirectoryIdentity? OriginalDirectory = null, KeptBackup? Keep = null)
{
    internal ComparisonDigests? Evidence { get; init; }
    internal RestoreEvidence? Restoration { get; init; }
    internal BackupMoveEvidence? Move { get; init; }
    internal FolderIconEvidence? Icon => Evidence?.Icon;
    internal PathObservation? RestoreSource => Restoration?.Source.Observe(Original);
    internal PathObservation? RestoreTarget => ExpectedBackup is { } prior ? Restoration?.Target?.Observe(prior) : null;
    internal FileDigest? RestoreDigest => Restoration?.SourceDigest;
    public long Size => Type is OperationType.CreateDirectory or OperationType.FolderIconMetadata ? 0 : Icon?.OutputLength ?? Original.Size;
    public string InputPath => ArchiveSource ?? RelativePath;
    public string? PreviousPath => Move?.PreviousPath;
}

public readonly record struct SpaceEstimate(long Incoming, long Growth, long Peak, long Margin);
public sealed record PlanSummary(long Files, long Directories, long Reviewed, SpaceEstimate Space, bool Partial,
    ImmutableArray<string> Warnings)
{
    public long Replacements { get; init; }
    public long Links { get; init; }
    public long Moves { get; init; }
    public long IconRepairs { get; init; }
    public long IconSettings { get; init; }
    public long ReusedBytes { get; init; }
    public int LinkConflicts => LinkIndexes.Length;
    public ImmutableArray<int> LinkIndexes { get; init; } = [];
    public long? AvailableBytes { get; init; }
    public ImmutableArray<string> Notes { get; init; } = [];
}

public sealed class SyncPlan
{
    internal SyncPlan(Guid sessionIdentity, long revision, Guid profileId, Endpoint original, Endpoint backup,
        CopyOptions options, ImmutableArray<PlannedOperation> operations, PlanSummary summary, bool archiveTransfer = false,
        RestoreMode? restore = null)
    {
        SessionIdentity = sessionIdentity;
        Revision = revision;
        ProfileId = profileId;
        Original = original;
        Backup = backup;
        Options = options;
        Operations = operations;
        Summary = summary;
        IsArchiveTransfer = archiveTransfer;
        Restore = restore;
    }

    internal Guid SessionIdentity { get; }
    internal long Revision { get; }
    public Guid ProfileId { get; }
    public Endpoint Original { get; }
    public Endpoint Backup { get; }
    public CopyOptions Options { get; }
    public ImmutableArray<PlannedOperation> Operations { get; }
    public PlanSummary Summary { get; }
    public bool IsArchiveTransfer { get; }
    public RestoreMode? Restore { get; }

    public bool Matches(ComparisonSession session) =>
        !IsArchiveTransfer && Restore == session.Restore && SessionIdentity == session.Identity && Revision == session.Revision;

    public ApprovedPlan Approve(ComparisonSession session)
    {
        if (Restore.HasValue)
            throw new InvalidOperationException("Use the restore approval for this plan.");
        return ApproveCurrent(session);
    }

    public ApprovedPlan ApproveRestore(ComparisonSession session)
    {
        if (!Restore.HasValue)
            throw new InvalidOperationException("Choose a restore plan.");
        if (Summary.AvailableBytes < Summary.Space.Peak)
            throw new SafetyException("The restore folder does not have enough free space.");
        return ApproveCurrent(session);
    }

    private ApprovedPlan ApproveCurrent(ComparisonSession session)
    {
        if (!Matches(session) || Operations.IsDefaultOrEmpty)
            throw new StaleDataException("The comparison or selection changed after this plan was prepared.");
        return new ApprovedPlan(this);
    }

    public SyncPlan WithLinkConflictRemoval(bool remove)
    {
        if (Restore.HasValue)
            throw new InvalidOperationException("Restoring never removes existing folders or links.");
        var operations = Operations.Select(operation => operation.Keep is { } keep
            ? operation with { Keep = keep with { RemoveAfterInstall = remove } }
            : operation).ToImmutableArray();
        // Keep the conservative space estimate. The old data still exists until the link is installed.
        return new(SessionIdentity, Revision, ProfileId, Original, Backup, Options, operations, Summary, IsArchiveTransfer);
    }

    public ApprovedPlan ApproveArchiveTransfer()
    {
        if (!IsArchiveTransfer || Operations.IsDefaultOrEmpty)
            throw new InvalidOperationException("An archive transfer plan is required.");
        return new ApprovedPlan(this);
    }
}

public sealed class ApprovedPlan
{
    private int used;
    internal ApprovedPlan(SyncPlan plan) => Plan = plan;
    public SyncPlan Plan { get; }

    public SyncPlan Consume()
    {
        if (Interlocked.Exchange(ref used, 1) != 0)
            throw new InvalidOperationException("This approval has already been used. Prepare a fresh plan.");
        return Plan;
    }
}

public static partial class PlanBuilder
{
    public static SyncPlan Build(ComparisonSession session, Guid profileId, CopyOptions options, int allocationUnit,
        CancellationToken cancellationToken = default, long? availableBytes = null,
        OperationControl? control = null, ProgressTracker? progress = null)
    {
        options.Validate();
        var revision = session.Revision;
        var restoring = session.Restore.HasValue;
        if (restoring)
        {
            profileId = Guid.Empty;
            options = options with { Verification = VerificationMode.Sha256, PreserveVersions = false };
            control ??= new OperationControl(cancellationToken);
        }
        using var worker = control?.EnterWorker();
        progress?.Observe(OperationPhase.Planning, "");
        var selected = session.Selection;
        var operations = restoring
            ? ImmutableArray.CreateBuilder<PlannedOperation>(checked((int)(selected.Files + selected.Directories)))
            : ImmutableArray.CreateBuilder<PlannedOperation>();
        var dependencies = new Dictionary<int, int>();
        HashSet<string>? iconReferences = null;

        foreach (var id in session.Traverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((id & 511) == 0)
                control?.Checkpoint();
            var entry = session.Get(id);
            var implicitParent = restoring && entry.Result.Status == ComparisonStatus.NewDirectory &&
                entry.Scan == ScanState.Partial && entry.SelectedCount > 0;
            if (entry.Original is not { } original || !(entry.Eligible || implicitParent))
                continue;
            if (!entry.Selected && (!entry.IsDirectory || entry.SelectedCount == 0 || entry.Backup.HasValue))
                continue;

            var relative = session.GetPath(id);
            progress?.Observe(OperationPhase.Planning, relative);
            RelativePath.Validate(relative);
            var dependency = dependencies.TryGetValue(entry.Parent, out var parent) ? parent : -1;
            var sourceParent = session.GetDirectoryIdentity(entry.Parent, backup: false);
            var backupParent = session.GetDirectoryIdentity(entry.Parent, backup: true);
            if (restoring && (original.Reparse || !sourceParent.HasValue || dependency < 0 && !backupParent.HasValue))
                throw new StaleDataException($"Check the containing folders again before restoring {relative}.");
            if (entry.IsDirectory)
            {
                if (restoring && (entry.Backup.HasValue || entry.Scan != ScanState.Complete && !implicitParent ||
                    !session.GetDirectoryIdentity(id, backup: false).HasValue))
                    throw new StaleDataException($"Scan the contents of {relative} before restoring it.");
                dependencies.Add(id, operations.Count);
                operations.Add(new(OperationType.CreateDirectory, relative, original, null, false, dependency, !entry.Selected,
                    OriginalParent: sourceParent, BackupParent: backupParent,
                    OriginalDirectory: session.GetDirectoryIdentity(id, backup: false)));
                continue;
            }

            var keep = entry.KeepsBoth ? new KeptBackup(Guid.NewGuid(), session.GetDirectoryIdentity(id, backup: true)
                ?? throw new StaleDataException("The backup item needs to be checked again. Compare the folders.")) : null;
            var checkedDifference = entry.Result.Verification is VerificationState.Sha256Different or VerificationState.FolderIconDifferent;
            var evidence = FolderIcons.IsSettings(entry.Name) || checkedDifference
                ? session.GetEvidence(id) : null;
            if (checkedDifference && evidence is null)
                throw new StaleDataException("Verify the changed file again before copying.");
            if (evidence?.Icon is { References.Length: > 0 } icon)
                (iconReferences ??= new(StringComparer.OrdinalIgnoreCase)).UnionWith(icon.References);
            operations.Add(new(evidence?.Icon?.MetadataOnly == true ? OperationType.FolderIconMetadata :
                    entry.Backup is null ? OperationType.CopyFile : OperationType.UpdateFile,
                relative, original, entry.Backup, entry.Approved, dependency, false,
                OriginalParent: sourceParent, BackupParent: backupParent, Keep: keep)
            {
                Restoration = restoring ? BindRestoreFile(session, entry, relative, control!, progress) : null,
                Evidence = evidence
            });
        }

        var partial = session.Get(0).Scan != ScanState.Complete;
        var approved = operations.DrainToImmutable();
        var missingIcons = iconReferences is not null && MissingIconReferences(session, approved, iconReferences,
            cancellationToken, control);
        if (session.Revision != revision)
            throw new StaleDataException("The selection changed while preparing the plan. Review it again.");
        return new(session.Identity, revision, profileId, session.Original, session.Backup, options, approved,
            Summarize(session.Backup, options, approved, partial, allocationUnit, availableBytes, cancellationToken, restoring,
                missingIcons),
            restore: session.Restore);
    }

    private static bool MissingIconReferences(ComparisonSession session, ImmutableArray<PlannedOperation> operations,
        HashSet<string> references, CancellationToken cancellationToken, OperationControl? control)
    {
        for (var index = 0; index < operations.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((index & 511) == 0) control?.Checkpoint();
            var operation = operations[index];
            if (!operation.Original.IsDirectory && !operation.Original.Reparse)
                references.Remove(operation.RelativePath);
        }
        if (references.Count == 0)
            return false;
        var names = references.Select(RelativePath.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in session.Traverse())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((id & 511) == 0) control?.Checkpoint();
            var entry = session.Get(id);
            if (names.Contains(entry.Name) && entry.Backup is { IsDirectory: false, Reparse: false } &&
                entry.Result.Action is ProposedAction.Skip or ProposedAction.Keep && entry.Scan == ScanState.Complete)
            {
                references.Remove(session.GetPath(id));
                if (references.Count == 0) return false;
            }
        }
        return true;
    }

    private static RestoreEvidence BindRestoreFile(ComparisonSession session, ComparisonEntry entry, string path,
        OperationControl control, ProgressTracker? progress)
    {
        if (entry.Backup.HasValue)
        {
            if (session.Restore != RestoreMode.ReviewAll || !entry.Approved || entry.Backup.Value.Reparse ||
                entry.Result is not { Action: ProposedAction.Review,
                    Verification: VerificationState.Sha256Different or VerificationState.FolderIconDifferent } ||
                session.GetEvidence(entry.Id)?.Restoration is not { Target: not null } evidence)
                throw new SafetyException($"Review the existing file before replacing {path}.");
            return evidence;
        }

        // Probe only selected missing files, once, when freezing the plan. Existing
        // files need neither a per-file open nor content reads in missing-only mode.
        var source = session.RestoreScanner!.Probe(session.Original, path, control);
        if (source is not { Identity: { } identity, Changed: { } changed } observed || observed.Stamp != entry.Original)
            throw new StaleDataException($"The backup file changed or is unavailable. Compare again before restoring {path}.");
        var file = new RestoreFile(identity, changed);
        // An edit and a timestamp reset can share a single NTFS clock tick.
        // FAT-family volumes do not supply independent NTFS change times.
        // Bind a digest only where the metadata cannot distinguish such edits.
        if (session.Original.Volume.FileSystem == "NTFS" && changed > 0 &&
            changed < DateTime.UtcNow.ToFileTimeUtc() - TimeSpan.TicksPerSecond)
            return new(file);

        var parent = session.GetDirectoryIdentity(entry.Parent, backup: false);
        var digest = session.RestoreScanner.Hash(session.Original, path, observed.Stamp, parent, control,
            progress is null ? null : progress.AddVerified);
        if (session.RestoreScanner.Probe(session.Original, path, control) != observed)
            throw new StaleDataException($"The backup file changed while preparing {path}. Compare again.");
        return new(file, SourceDigest: FileDigest.From(digest));
    }

    internal static SyncPlan ArchiveTransfer(Endpoint source, Endpoint destination, Guid profileId, string sourceName,
        string target, FileStamp sourceStamp, FileStamp? expected, IEnumerable<string> parents, CopyOptions options, int allocationUnit,
        DirectoryIdentity? existingTargetParent = null, long? availableBytes = null)
    {
        if (profileId == Guid.Empty || !RelativePath.IsSafeName(sourceName) || sourceStamp.IsDirectory ||
            sourceStamp.Reparse || expected is { IsDirectory: true } or { Reparse: true })
            throw new SafetyException("Invalid archived file or destination.");
        options.Validate();
        RelativePath.Validate(target);
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>();
        foreach (var parent in parents)
        {
            RelativePath.Validate(parent);
            if (!target.StartsWith(parent + "\\", StringComparison.Ordinal))
                throw new SafetyException("Archive transfer directory escapes the planned parents.");
            operations.Add(new(OperationType.CreateDirectory, parent, new(0, 0, FileAttributes.Directory), null,
                false, operations.Count - 1, true,
                BackupParent: operations.Count == 0 ? existingTargetParent : null));
        }
        operations.Add(new(expected.HasValue ? OperationType.UpdateFile : OperationType.CopyFile, target, sourceStamp,
            expected, expected.HasValue, operations.Count - 1, false, sourceName,
            BackupParent: operations.Count == 0 ? existingTargetParent : null));
        var list = operations.ToImmutable();
        return new(Guid.Empty, 0, profileId, source, destination, options, list,
            Summarize(destination, options, list, partial: false, allocationUnit, availableBytes), archiveTransfer: true);
    }

    public static SyncPlan Retry(SyncPlan plan, IReadOnlySet<int> retryIndices, int allocationUnit,
        IReadOnlyDictionary<int, DirectoryIdentity>? createdDirectories = null, long? availableBytes = null,
        CancellationToken cancellationToken = default)
    {
        var operations = ImmutableArray.CreateBuilder<PlannedOperation>();
        var indices = new Dictionary<int, int>();
        for (var index = 0; index < plan.Operations.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!retryIndices.Contains(index))
                continue;
            var operation = plan.Operations[index];
            var parent = indices.TryGetValue(operation.ParentOperation, out var previous) ? previous : -1;
            var backupParent = operation.BackupParent;
            if (operation.ParentOperation >= 0 && parent < 0)
            {
                if (createdDirectories is null || !createdDirectories.TryGetValue(operation.ParentOperation, out var created))
                    throw new StaleDataException("A retry cannot establish the identity of a required backup directory. Compare again.");
                backupParent = created;
            }
            indices[index] = operations.Count;
            // A retry is a new approval. Permanent removal was authorized only for the prior run.
            operations.Add(operation with
            {
                ParentOperation = parent,
                BackupParent = backupParent,
                Keep = operation.Keep is { } keep ? keep with { RemoveAfterInstall = false } : null
            });
        }
        var list = operations.ToImmutable();
        return new(plan.SessionIdentity, plan.Revision, plan.ProfileId, plan.Original, plan.Backup, plan.Options, list,
            Summarize(plan.Backup, plan.Options, list, plan.Summary.Partial, allocationUnit, availableBytes, cancellationToken,
                plan.Restore.HasValue, plan.Summary.Warnings.Contains(MissingIconWarning)), plan.IsArchiveTransfer, plan.Restore);
    }

    private const string MissingIconWarning = "Some referenced folder icon images are outside the discovered or checked items. Include those files as well if you want their icons to work.";

    private static PlanSummary Summarize(Endpoint backup, CopyOptions options, ImmutableArray<PlannedOperation> operations,
        bool partial, int allocationUnit, long? availableBytes, CancellationToken cancellationToken = default,
        bool restoring = false, bool missingIcons = false)
    {
        long files = 0, directories = 0, reviewed = 0, incoming = 0, growth = 0, peak = 0, reservedGrowth = 0;
        long replacements = 0, links = 0, versionSpace = 0, moves = 0, reused = 0, iconRepairs = 0, iconSettings = 0;
        var linkIndexes = ImmutableArray.CreateBuilder<int>();
        var transient = new PriorityQueue<long, long>();
        var special = false;
        var encrypted = false;
        var portableIcons = false;
        var externalIcons = false;
        var ntfs = backup.Volume.FileSystem == "NTFS";
        allocationUnit = Math.Max(allocationUnit, 512);
        for (var index = 0; index < operations.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = operations[index];
            if (operation.Type == OperationType.CreateDirectory)
            {
                directories++;
                continue;
            }
            var original = operation.Original;
            files++;
            if (operation.Icon is { } icon)
            {
                iconSettings++;
                portableIcons |= icon.Relocated;
                externalIcons |= icon.ExternalReference;
            }
            if (operation.Type == OperationType.FolderIconMetadata)
            {
                iconRepairs++;
                continue;
            }
            if (operation.Type == OperationType.MoveFile)
            {
                if (!ntfs || restoring || operation.Move is null)
                    throw new SafetyException("Backup moves require verified ordinary files on an NTFS backup.");
                moves++;
                reused = checked(reused + operation.Size);
                continue; // Same-volume rename requires no new allocation for the file contents.
            }
            reviewed += operation.ConflictApproved ? 1 : 0;
            links += original.Link is null ? 0 : 1;
            if (operation.Keep is not null)
                linkIndexes.Add(index);
            else if (operation.Type == OperationType.UpdateFile)
                replacements++;
            if (!ntfs && FileRestriction(backup.Volume.FileSystem, original, operation.ExpectedBackup) is { } problem)
                throw new SafetyException($"{operation.RelativePath} — {problem} Choose an NTFS destination drive.");
            special |= (original.Attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) != 0;
            encrypted |= original.Attributes.HasFlag(FileAttributes.Encrypted) ||
                (operation.Keep is null && operation.ExpectedBackup?.Attributes.HasFlag(FileAttributes.Encrypted) == true);
            checked
            {
                incoming += operation.Size;
                var allocation = original.Link is null ? Allocate(operation.Size, allocationUnit) : allocationUnit;
                var old = 0L;
                if (operation.ExpectedBackup is { } previous && operation.Keep is null)
                {
                    if (options.PreserveVersions)
                        // Path folder, dated folder and metadata. The old file stays on the same volume.
                        versionSpace += 2L * allocationUnit + Allocate(256L + operation.RelativePath.Length * 6L, allocationUnit);
                    else if ((previous.Attributes & (FileAttributes.SparseFile | FileAttributes.Compressed)) == 0)
                        old = Allocate(previous.Size, allocationUnit);
                }
                peak = Math.Max(peak, reservedGrowth + allocation);
                growth += allocation - old;
                var permanent = Math.Max(0, allocation - old);
                reservedGrowth += permanent;
                // Staging becomes the final file. Only the part overlapping the old file
                // needs temporary space beyond positive growth, at most once per worker.
                if (options.Workers > 1 && allocation > permanent)
                {
                    transient.Enqueue(allocation - permanent, allocation - permanent);
                    if (transient.Count > options.Workers)
                        transient.Dequeue();
                }
            }
        }

        var warnings = ImmutableArray.CreateBuilder<string>();
        var notes = ImmutableArray.CreateBuilder<string>();
        if (partial)
            warnings.Add(moves > 0
                ? "Only the selected, discovered matches will be moved. Other files and unscanned folders stay as they are."
                : restoring
                    ? "Only discovered, checked items will be restored. Some folders or files still need checking."
                    : "Only checked results are included. Unverified items may be missing and unscanned folders may be created empty.");
        if (links > 0)
            warnings.Add("Links keep their original targets. They may point outside the backup or require Windows Subsystem for Linux.");
        if (externalIcons)
            warnings.Add("Some custom folder icons refer to images or Windows resources outside the selected folders. Those references stay as written. Include a local icon image in the selected folders for a portable icon.");
        if (missingIcons)
            warnings.Add(MissingIconWarning);
        if (portableIcons)
            warnings.Add("CopyKeel writes relative image paths into the copied folder icon settings and verifies those settings with SHA-256.");
        else if (iconSettings != 0)
            notes.Add("CopyKeel checks custom folder icon settings with SHA-256 and applies the Windows attributes needed to show the icon.");
        if (encrypted)
            warnings.Add("Encrypted files need an encrypted destination folder. Its encryption settings control who can open these files.");
        if (special && !ntfs)
            warnings.Add("Compressed or sparse files use ordinary storage on this drive and may take more space.");
        if (moves > 0)
            notes.Add("Moved files retain their existing backup timestamps, permissions, ownership and storage attributes. Matching alternate data streams move with the file.");
        if (files - moves - iconRepairs > links && ntfs)
        {
            notes.Add("New files inherit destination folder permissions and ownership.");
            notes.Add("NTFS copies preserve alternate streams, compression and sparse storage. Space estimates use main file sizes. Extra streams can need more space.");
        }
        else if (files - moves - iconRepairs > links)
            notes.Add("This drive cannot store extra data streams. CopyKeel reports any it finds during copying.");
        var overhead = checked(directories * allocationUnit + versionSpace);
        if (options.Workers > 1)
            peak = checked(reservedGrowth + transient.UnorderedItems.Sum(item => item.Element));
        peak = checked(peak + overhead);
        var margin = operations.IsEmpty ? 0 : Math.Max(16L << 20, peak / 100);
        return new(files, directories, reviewed, new(incoming, checked(growth + overhead), checked(peak + margin), margin),
            partial, warnings.ToImmutable())
        {
            Replacements = replacements, Links = links, Moves = moves, ReusedBytes = reused, IconRepairs = iconRepairs, IconSettings = iconSettings,
            LinkIndexes = linkIndexes.ToImmutable(),
            AvailableBytes = availableBytes, Notes = notes.ToImmutable()
        };
    }

    internal static string? FileRestriction(string fileSystem, FileStamp original, FileStamp? backup)
    {
        if (fileSystem == "NTFS")
            return null;
        if (fileSystem == "FAT32" && original.Size > uint.MaxValue)
            return "FAT32 cannot store a file of 4 GiB or larger.";
        if (original.Attributes.HasFlag(FileAttributes.Encrypted))
            return $"{fileSystem} cannot preserve this file's encryption.";
        return backup.HasValue ? $"{fileSystem} destinations allow new files only. CopyKeel cannot safely recover a replacement on this drive." : null;
    }

    private static long Allocate(long bytes, int cluster) => checked((bytes + cluster - 1) / cluster * cluster);
}
