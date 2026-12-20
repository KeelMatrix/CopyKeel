using System.Security.Cryptography;
using System.Text.Json;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

internal enum MutationStage { Reserved, Staging, Prepared, Installed }
internal enum RecoveryDisposition { Aborted, Installed }

internal readonly record struct RecoveryFile(FileIdentity Identity, FileStamp Stamp, long Changed, uint Links)
{
    public static RecoveryFile Capture(HandleInfo info) => new(info.Identity, info.Stamp, info.Changed, info.Links);

    public bool Matches(HandleInfo info, bool allowRename = false) =>
        Identity == info.Identity && Stamp == info.Stamp && Links == info.Links &&
        (allowRename || Changed == info.Changed);
}

internal sealed record ActiveMutation(
    Guid Id, Endpoint Backup, string RelativePath, FileIdentity Parent, RecoveryFile? Prior,
    MutationStage Stage = MutationStage.Reserved, RecoveryFile? Temporary = null, VersionKey? Version = null,
    string? Sha256 = null, RecoveryFile? Installed = null, RecoveryFile? Displaced = null,
    ManualRecovery? Manual = null, string? StreamsSha256 = null, FileStamp? LinkSource = null,
    Endpoint? RestoreSource = null, RecordedBackupMove? Move = null)
{
    public string TempName => $".copykeel-tmp-{Id:N}";
    public bool KeepsBoth => LinkSource.HasValue && Prior.HasValue;
    public string RollbackName => KeepsBoth ? KeptBackup.Name(RelativePath, Id) : $".copykeel-rollback-{Id:N}";

    public bool MatchesPrepared(RecoveryFile final, bool verifiedArchive = false)
    {
        if (Temporary is not { } prepared || final.Identity.Id != prepared.Identity.Id ||
            final.Stamp != prepared.Stamp || final.Links != prepared.Links)
            return false;
        if (final.Identity.Created == prepared.Identity.Created)
            return true;
        // NTFS can attach the just-vacated name's creation time to a renamed item.
        // Only recognize the exact prior time when the old item is accounted for and stays on disk.
        if (Prior is not { } prior || final.Identity.Created != prior.Identity.Created || final.Identity.Id == prior.Identity.Id)
            return false;
        return KeepsBoth && Displaced.HasValue ||
            verifiedArchive && Version is not null && Stage == MutationStage.Prepared && Sha256 is not null;
    }
}

public sealed record RecoveryResult(int Resolved, IReadOnlyList<string> Warnings);

public sealed partial class RecoveryStore
{
    private readonly string directory;
    private const int RecordLimit = 64;
    private readonly System.Threading.Lock sync = new();

    public RecoveryStore(string directory)
    {
        this.directory = directory;
        Directory.CreateDirectory(directory);
    }

    internal FileStream Lock()
    {
        try
        {
            return new(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new SafetyException("A copy, restore or recovery operation is already active in another window.");
        }
    }

    public IDisposable LockForUserAction(Endpoint destination)
    {
        var claim = Lock();
        try
        {
            CheckCapacity(destination);
            return claim;
        }
        catch
        {
            claim.Dispose();
            throw;
        }
    }

    internal void CheckCapacity(Endpoint destination, Endpoint? restoreSource = null)
    {
        var records = Directory.EnumerateFiles(directory, "*.json").Take(RecordLimit - 8).ToArray();
        if (records.Length >= RecordLimit - 8)
            throw new SafetyException("Resolve existing recovery records before starting another copy or restore.");
        foreach (var path in records)
        {
            ActiveMutation record;
            try
            {
                record = LocalState.ReadJson<ActiveMutation>(path);
                Validate(record);
            }
            catch (Exception failure) when (failure is JsonException or ArgumentException or IOException)
            {
                throw new SafetyException($"An active recovery record needs attention. {Path.GetFileName(path)}. {failure.Message}");
            }
            // Once names can move, a displaced folder or an unconfirmed install
            // can look exactly like ordinary user data. Do not restore either.
            if (restoreSource is not null && record.Backup.Overlaps(restoreSource) &&
                (record.Stage >= MutationStage.Prepared || record.Manual is not null))
                throw new SafetyException("This backup contains interrupted changes. Review them in Tools before restoring.");
            if (record.Backup.Volume == destination.Volume &&
                (record.Backup.RootId == destination.RootId || Covers(record.Backup.RelativeRoot, destination.RelativeRoot) ||
                 Covers(destination.RelativeRoot, record.Backup.RelativeRoot)))
                throw new SafetyException("Resolve the interrupted changes for this destination before writing to it again.");
        }

        static bool Covers(string ancestor, string path) => ancestor.Length == 0 ||
            string.Equals(ancestor, path, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(ancestor + "\\", StringComparison.OrdinalIgnoreCase);
    }

    internal void Save(ActiveMutation state)
    {
        lock (sync)
            LocalState.WriteAtomic(PathFor(state.Id), state);
    }

    internal void Forget(Guid id)
    {
        lock (sync)
            File.Delete(PathFor(id));
    }

    internal bool IsOwnedArtifact(Endpoint root, string relative, DirectoryIdentity parent, HandleInfo info)
    {
        const string staging = ".copykeel-tmp-";
        const string rollback = ".copykeel-rollback-";
        var name = RelativePath.Name(relative);
        var temporary = name.StartsWith(staging, StringComparison.OrdinalIgnoreCase);
        if (!temporary && !name.StartsWith(rollback, StringComparison.OrdinalIgnoreCase))
            return false;
        var prefix = temporary ? staging : rollback;
        if (!Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out var id))
            return false;

        try
        {
            var record = LocalState.ReadJson<ActiveMutation>(PathFor(id));
            Validate(record);
            var expectedName = temporary ? record.TempName : record.RollbackName;
            var expectedFile = temporary ? record.Temporary : record.Displaced;
            return record.Id == id && record.Backup.Volume == root.Volume && record.Backup.RootId == root.RootId &&
                record.Parent == new FileIdentity(parent.FileId, parent.CreationTime) &&
                string.Equals(relative, RelativePath.Join(RelativePath.Parent(record.RelativePath), expectedName),
                    StringComparison.OrdinalIgnoreCase) && expectedFile?.Matches(info) == true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return false;
        }
    }

    public RecoveryResult Reconcile(CancellationToken cancellationToken = default)
    {
        using var exclusive = Lock();
        var warnings = new List<string>();
        var resolved = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Take(RecordLimit))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var record = LocalState.ReadJson<ActiveMutation>(path);
                if (!string.Equals(PathFor(record.Id), path, StringComparison.OrdinalIgnoreCase))
                    throw new SafetyException("The active recovery record name is invalid.");
                ResolveOne(record, cancellationToken);
                resolved++;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
            {
                warnings.Add($"{Path.GetFileName(path)}. {failure.Message}");
            }
        }
        return new(resolved, warnings);
    }

    internal RecoveryDisposition ResolveOne(ActiveMutation record, CancellationToken cancellationToken = default)
    {
        try
        {
            return ReconcileMutation(record, cancellationToken);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            RememberReviewReason(record.Id, failure.Message);
            throw;
        }
    }

    private RecoveryDisposition ReconcileMutation(ActiveMutation record, CancellationToken cancellationToken)
    {
        Validate(record);
        if (record.Move is not null)
            return ReconcileMove(record, cancellationToken);
        if (record.Manual is not null)
            throw new SafetyException("This record has a recovery move in progress. Continue from the recovery review.");
        if (record.Prior.HasValue && record.Backup.Volume.FileSystem != "NTFS")
            throw new SafetyException("Recovery cannot replace or restore a previous file on this filesystem.");
        var relativeParent = RelativePath.Parent(record.RelativePath);
        var name = RelativePath.Name(record.RelativePath);
        using var parent = WindowsFileSystem.Pin(record.Backup, relativeParent);
        if (WindowsNative.Inspect(parent.Handle).Identity != record.Parent)
            throw new SafetyException($"Recovery needs the recorded destination folder for {record.RelativePath}.");

        using var final = OpenRecoveryItem(parent, name, WindowsNative.GenericRead, record.LinkSource.HasValue);
        using var versionParent = record.Version is null ? null : VersionVault.PinExisting(record.Backup, record.Version);
        using var previous = record.Version is null
            ? OpenArtifact(parent, record.RollbackName, record.Displaced ?? record.Prior, record.Displaced is null, record.KeepsBoth)
            : OpenArtifact(versionParent!, VersionVault.DataName, record.Displaced ?? record.Prior, record.Displaced is null);

        var disposition = RecoveryDisposition.Aborted;
        var finalInfo = final is null ? null : (HandleInfo?)InspectRecoveryItem(final, record.LinkSource.HasValue);
        // Restoring the identified old file into an empty name is independent of staging cleanup.
        // A changed temporary artifact can still block retirement of the record below.
        if (previous is not null && finalInfo is null)
        {
            var move = new RecoveryMove(RecoveryPart.Restore, Guid.NewGuid(), RecoveryFile.Capture(InspectRecoveryItem(previous, record.KeepsBoth)));
            Save(record with { Manual = new([move]) });
            cancellationToken.ThrowIfCancellationRequested();
            WindowsFileSystem.CheckCase(parent, name);
            WindowsNative.Rename(previous, parent.Handle, name);
            var restored = RecoveryFile.Capture(InspectRecoveryItem(previous, record.KeepsBoth));
            if (!SameMovedFile(move.Before, restored))
                throw new SafetyException("The restored file's identity or metadata changed. Review the recovery evidence.");
            Save(record with { Manual = new([move with { After = restored }]) });
        }

        using var temp = OpenArtifact(parent, record.TempName, record.Temporary, allowRename: false, linkCopy: record.LinkSource.HasValue);
        if (previous is not null)
        {
            if (finalInfo is { } installedInfo)
            {
                // OpenArtifact has matched and pinned the prior file in the approved vault directory.
                // A versioned install still has to pass independent content and stream verification below.
                RequireInstalled(parent, name, final!, installedInfo, record, cancellationToken,
                    verifiedArchive: record.Version is not null);
                if (temp is not null)
                    throw new SafetyException($"Recovery retained an unexpected staging file for {record.RelativePath}.");
                if (record.Version is null && !record.KeepsBoth)
                {
                    // A valid-looking identity and file length cannot prove payload integrity after an interruption.
                    // Only strong evidence for both copies authorizes destructive rollback cleanup.
                    if (record.Sha256 is null || record.Displaced is null)
                        throw new SafetyException($"Recovery retained the previous copy for {record.RelativePath}. The record cannot establish the safety of deleting it.");
                    if (WindowsNative.HasNamedStreams(WindowsNative.CanonicalPath(previous)))
                        throw new SafetyException($"Recovery retained previous file streams for {record.RelativePath}.");
                    cancellationToken.ThrowIfCancellationRequested();
                    WindowsNative.DeleteOwned(previous);
                    previous.Dispose();
                }
                disposition = RecoveryDisposition.Installed;
            }
        }
        else if (finalInfo is { } info && record.Prior?.Matches(info, allowRename: true) != true)
        {
            if (record.Prior.HasValue && (record.Stage != MutationStage.Installed || record.Version is not null || record.KeepsBoth))
                throw new SafetyException($"Recovery could not identify the previous copy for {record.RelativePath}.");
            RequireInstalled(parent, name, final!, info, record, cancellationToken);
            disposition = RecoveryDisposition.Installed;
        }
        else if (record.Prior.HasValue && finalInfo is null)
        {
            throw new SafetyException($"Recovery could not identify the previous copy for {record.RelativePath}.");
        }
        if (disposition == RecoveryDisposition.Installed && temp is not null)
            throw new SafetyException($"Recovery retained an unexpected staging file for {record.RelativePath}.");
        if (temp is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WindowsNative.DeleteOwned(temp);
            temp.Dispose();
        }
        Forget(record.Id);
        return disposition;
    }

    private void RequireInstalled(WindowsFileSystem.DirectoryLease parent, string name, SafeFileHandle final, HandleInfo info,
        ActiveMutation record, CancellationToken token, bool verifiedArchive = false)
    {
        if (record.Stage < MutationStage.Prepared ||
            !(record.Installed?.Matches(info) ??
              ((record.Sha256 is not null || record.LinkSource.HasValue) && record.MatchesPrepared(RecoveryFile.Capture(info), verifiedArchive))))
            throw new SafetyException($"Recovery retained destination data for {record.RelativePath}. The installed file is changed, unidentified, or lacks verification evidence.");
        if (record.LinkSource is { } source &&
            (source.Link != info.Stamp.Link || source.IsDirectoryObject != info.Stamp.IsDirectoryObject))
            throw new SafetyException("The installed link no longer matches the approved link. Review the interrupted backup.");
        if (record.Sha256 is { } hex)
        {
            using var borrowed = new SafeFileHandle(final.DangerousGetHandle(), ownsHandle: false);
            using var input = new FileStream(borrowed, FileAccess.Read, 1);
            var digest = WindowsFileSystem.HashStream(input, new OperationControl(token), null, out var length);
            if (length != info.Stamp.Size || !CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(hex)) ||
                !RecoveryFile.Capture(info).Matches(WindowsNative.Inspect(final)))
            {
                RememberRejectedFinal(record.Id, RecoveryFile.Capture(info));
                throw new SafetyException($"Recovery retained destination data for {record.RelativePath}. The installed file failed its recorded SHA-256 verification.");
            }
        }
        if (record.StreamsSha256 is { } streamDigest &&
            (NtfsStreams.Digest(new(parent, name, info.Identity), new OperationControl(token)) != streamDigest ||
             !RecoveryFile.Capture(info).Matches(WindowsNative.Inspect(final))))
        {
            RememberRejectedFinal(record.Id, RecoveryFile.Capture(info));
            throw new SafetyException($"Recovery retained destination data for {record.RelativePath}. The installed alternate data streams failed verification.");
        }
    }

    private static SafeFileHandle? OpenArtifact(WindowsFileSystem.DirectoryLease directory, string name,
        RecoveryFile? expected, bool allowRename, bool linkCopy = false)
    {
        var handle = OpenRecoveryItem(directory, name, WindowsNative.GenericRead | WindowsNative.Delete, linkCopy);
        if (handle is null)
            return null;
        try
        {
            if (expected?.Matches(InspectRecoveryItem(handle, linkCopy), allowRename) != true)
                throw new SafetyException($"Recovery retained a changed or unidentified artifact: {name}");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle? OpenRecoveryItem(WindowsFileSystem.DirectoryLease directory, string name, uint access, bool linkCopy) =>
        linkCopy ? WindowsNative.OpenChild(directory.Handle, name, access, FileShare.Read,
            exactCase: WindowsFileSystem.CheckCase(directory, name))
            : WindowsFileSystem.OpenFile(directory, name, access, FileShare.Read);

    private static HandleInfo InspectRecoveryItem(SafeFileHandle file, bool linkCopy) =>
        linkCopy ? WindowsNative.InspectLinkAware(file) : WindowsNative.Inspect(file);

    private static void Validate(ActiveMutation record)
    {
        if (record.Id == Guid.Empty || record.Parent.Id == 0 || record.Backup is null || record.Backup.Volume?.Id is null ||
            !record.Backup.Volume.Id.StartsWith(@"\\?\VOLUME{", StringComparison.OrdinalIgnoreCase) ||
            !record.Backup.Volume.Id.EndsWith('}') ||
            !Guid.TryParse(record.Backup.Volume.Id[10..], out _))
            throw new SafetyException("The recovery record has an invalid volume or operation ID.");
        RelativePath.Validate(record.RelativePath);
        if (record.Move is not null)
        {
            ValidateMove(record);
            return;
        }
        if (record.RestoreSource is { } sourceRoot)
        {
            // Recovery needs only the pinned restore destination. Never resolve,
            // reopen or require the drive that supplied the restored contents.
            RelativePath.Validate(sourceRoot.RelativeRoot, allowEmpty: true);
            RelativePath.Validate(record.Backup.RelativeRoot, allowEmpty: true);
            if (sourceRoot.Volume?.Id is null || sourceRoot.Overlaps(record.Backup) ||
                record.Version is not null || record.LinkSource.HasValue ||
                record.Stage >= MutationStage.Prepared && record.Sha256 is null ||
                record.Backup.RelativeRoot.Split('\\').Any(Exclusions.IsReservedName) ||
                RestoreLocations.ContainsArtifact(record.RelativePath, directory: false))
                throw new SafetyException("Recovery could not confirm a separate, approved restore destination.");
        }
        else if (record.RelativePath.Split('\\').Any(Exclusions.IsReservedName))
            throw new SafetyException("An approved recovery target cannot be a CopyKeel artifact.");
        if (!Enum.IsDefined(record.Stage) ||
            (record.Stage >= MutationStage.Staging && record.Temporary is null) ||
            (record.Stage == MutationStage.Installed && record.Installed is null) ||
            (record.Sha256 is { } hex && (hex.Length != 64 || !hex.All(char.IsAsciiHexDigit))) ||
            (record.StreamsSha256 is { } streams && (streams.Length != 64 || !streams.All(char.IsAsciiHexDigit) ||
                record.Stage < MutationStage.Prepared || record.Sha256 is null || record.Backup.Volume.FileSystem != "NTFS")))
            throw new SafetyException("The recovery record has invalid stage or verification evidence.");
        if (record.Version is { } version)
            VersionVault.Validate(version, record.RelativePath);
        if (record.LinkSource is { } source &&
            (record.Prior is { Stamp: { Reparse: true, Link: null } } || record.Version is not null || record.Backup.Volume.FileSystem != "NTFS" ||
             record.Sha256 is not null || !source.Reparse ||
             (record.Displaced is { } saved && (record.Stage < MutationStage.Prepared ||
                 record.Prior is not { } prior || !SameMovedFile(prior, saved))) ||
             (record.KeepsBoth && record.Stage == MutationStage.Installed && record.Displaced is null) ||
             source.Link is not { Tag: SymbolicLinkStamp.WindowsTag or SymbolicLinkStamp.WslTag, Sha256.Length: 64 } link ||
             !link.Sha256.All(char.IsAsciiHexDigit) ||
             (record.Stage >= MutationStage.Prepared &&
                 (record.Temporary?.Stamp.Link != link || record.Temporary.Value.Stamp.IsDirectoryObject != source.IsDirectoryObject)) ||
             (record.Installed is { } installed && (installed.Stamp.Link != link || installed.Stamp.IsDirectoryObject != source.IsDirectoryObject))))
            throw new SafetyException("The recovery record has invalid symbolic link evidence.");
    }

    private string PathFor(Guid id) => Path.Combine(directory, $"{id:N}.json");
}
