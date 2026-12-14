using System.Text.Json;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

internal sealed record ActiveMutation(
    Guid Id, Endpoint Backup, string RelativePath, ulong ParentId, FileIdentity? Temporary,
    FileIdentity? Prior, VersionKey? Version)
{
    public string TempName => $".copykeel-tmp-{Id:N}";
    public string RollbackName => $".copykeel-rollback-{Id:N}";
}

public sealed record RecoveryResult(int Resolved, IReadOnlyList<string> Warnings);

public sealed class RecoveryStore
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
            throw new SafetyException("CopyKeel recovery or backup execution is already active in another window.");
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

    internal void CheckCapacity(Endpoint destination)
    {
        var records = Directory.EnumerateFiles(directory, "*.json").Take(RecordLimit - 8).ToArray();
        if (records.Length >= RecordLimit - 8)
            throw new SafetyException("Resolve existing recovery records before starting another backup.");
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
            if (record.Backup.Volume == destination.Volume &&
                (record.Backup.RootId == destination.RootId || Covers(record.Backup.RelativeRoot, destination.RelativeRoot) ||
                 Covers(destination.RelativeRoot, record.Backup.RelativeRoot)))
                throw new SafetyException("Resolve the interrupted changes for this backup location before writing to it again.");
        }

        static bool Covers(string ancestor, string path) => ancestor.Length == 0 ||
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
                ResolveOne(record);
                resolved++;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
            {
                warnings.Add($"{Path.GetFileName(path)}. {failure.Message}");
            }
        }
        return new(resolved, warnings);
    }

    internal void ResolveOne(ActiveMutation record)
    {
        Validate(record);
        var relativeParent = RelativePath.Parent(record.RelativePath);
        var name = RelativePath.Name(record.RelativePath);
        using var parent = WindowsFileSystem.Pin(record.Backup, relativeParent);
        if (WindowsNative.Inspect(parent.Handle).Identity.Id != record.ParentId)
            throw new SafetyException($"Recovery needs the original backup directory for {record.RelativePath}.");

        using var final = WindowsFileSystem.OpenFile(parent, name, WindowsNative.GenericRead, FileShare.Read);
        using var temp = OpenArtifact(parent, record.TempName, record.Temporary);
        using var versionParent = record.Version is null ? null : VersionVault.PinExisting(record.Backup, record.Version);
        using var previous = record.Version is null
            ? OpenArtifact(parent, record.RollbackName, record.Prior)
            : OpenArtifact(versionParent!, VersionVault.DataName, record.Prior);

        var finalIdentity = final is null ? null : (FileIdentity?)WindowsNative.Inspect(final).Identity;
        if (previous is not null)
        {
            if (finalIdentity is null)
            {
                WindowsNative.Rename(previous, parent.Handle, name);
            }
            else if (finalIdentity == record.Temporary)
            {
                if (record.Version is null)
                    WindowsNative.DeleteOwned(previous);
            }
            else
            {
                throw new SafetyException($"Recovery retained the previous backup and staging files for {record.RelativePath}. The destination now contains another file.");
            }
        }
        else if (record.Prior.HasValue && finalIdentity != record.Prior && finalIdentity != record.Temporary)
        {
            throw new SafetyException($"Recovery could not identify the previous backup for {record.RelativePath}.");
        }
        if (temp is not null)
            WindowsNative.DeleteOwned(temp);
        Forget(record.Id);
    }

    private static SafeFileHandle? OpenArtifact(WindowsFileSystem.DirectoryLease directory, string name, FileIdentity? expected)
    {
        var handle = WindowsFileSystem.OpenFile(directory, name, WindowsNative.GenericRead | WindowsNative.Delete, FileShare.Read);
        if (handle is null)
            return null;
        try
        {
            if (!expected.HasValue || WindowsNative.Inspect(handle).Identity != expected)
                throw new SafetyException($"Recovery retained an unidentified artifact: {name}");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void Validate(ActiveMutation record)
    {
        if (record.Id == Guid.Empty || record.Backup is null || record.Backup.Volume?.Id is null ||
            !record.Backup.Volume.Id.StartsWith(@"\\?\VOLUME{", StringComparison.OrdinalIgnoreCase) ||
            !record.Backup.Volume.Id.EndsWith('}') ||
            !Guid.TryParse(record.Backup.Volume.Id[10..], out _))
            throw new SafetyException("The recovery record has an invalid volume or operation ID.");
        RelativePath.Validate(record.RelativePath);
        if (record.RelativePath.Split('\\').Any(Exclusions.IsOwned))
            throw new SafetyException("An approved recovery target cannot be a CopyKeel artifact.");
        if (record.Version is { } version)
            VersionVault.Validate(version, record.RelativePath);
    }

    private string PathFor(Guid id) => Path.Combine(directory, $"{id:N}.json");
}
