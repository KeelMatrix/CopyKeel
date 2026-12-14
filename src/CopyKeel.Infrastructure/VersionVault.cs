using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CopyKeel.Core;

namespace CopyKeel.Infrastructure;

internal sealed record VersionKey(Guid Profile, string Digest, string Stamp, bool InsideBackup);
public sealed record SavedVersion(string RelativePath, DateTimeOffset SavedUtc, long Bytes)
{
    internal VersionKey Key { get; init; } = null!;
    internal FileIdentity Identity { get; init; }
}

public sealed record VersionInventory(IReadOnlyList<SavedVersion> Versions, IReadOnlyList<string> Warnings);

public sealed class VersionVault
{
    private sealed record Metadata(int Schema, string RelativePath, DateTimeOffset SavedUtc);
    private const string Managed = ".CopyKeel";
    private const string Versions = "Versions";
    private const string Marker = "owner.v1";
    private const string MetadataName = "version.json";
    internal const string DataName = "data";
    private static readonly System.Threading.Lock initialization = new();

    internal static (VersionKey Key, WindowsFileSystem.DirectoryLease Parent) Prepare(
        Endpoint backup, Guid profile, string relative, Guid operation)
    {
        var saved = DateTimeOffset.UtcNow;
        var digest = Digest(relative);
        var stamp = $"{saved:yyyyMMddTHHmmssfffffff}-{operation:N}";
        WindowsFileSystem.DirectoryLease parent;
        var inside = false;
        try
        {
            lock (initialization)
                parent = OpenStorage(backup, inside, create: true);
        }
        catch (Exception failure) when (failure is UnauthorizedAccessException or StorageException { Code: 5 or 19 })
        {
            inside = true;
            lock (initialization)
                parent = OpenStorage(backup, inside, create: true);
        }

        try
        {
            WindowsFileSystem.Walk(parent, $"{profile:N}\\{digest}", create: true);
            var exact = WindowsFileSystem.CheckCase(parent, stamp);
            parent.Push(WindowsNative.OpenChild(parent.Handle, stamp, WindowsFileSystem.DirectoryAccess, FileShare.ReadWrite,
                WindowsNative.CreateNew, directory: true, exactCase: exact)
                ?? throw new IOException("Cannot create the version directory."));
            Write(parent, MetadataName, new Metadata(1, relative, saved));
            return (new VersionKey(profile, digest, stamp, inside), parent);
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    public VersionInventory List(Endpoint backup, Guid profile, CancellationToken cancellationToken = default)
    {
        var versions = new List<SavedVersion>();
        var warnings = new List<string>();
        if (profile == Guid.Empty)
            throw new ArgumentException("A saved profile is required for version browsing.");
        foreach (var inside in new[] { false, true })
        {
            if (inside && backup.RelativeRoot.Length == 0)
                continue;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var storage = OpenStorage(backup, inside, create: false);
                WindowsFileSystem.Walk(storage, profile.ToString("N"), create: false);
                foreach (var group in WindowsFileSystem.Enumerate(storage.Canonical))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!group.Stamp.IsDirectory || group.Stamp.Reparse || !IsDigest(group.Name))
                        continue;
                    using var groupDirectory = OpenStorage(backup, inside, create: false);
                    WindowsFileSystem.Walk(groupDirectory, $"{profile:N}\\{group.Name}", create: false);
                    foreach (var item in WindowsFileSystem.Enumerate(groupDirectory.Canonical))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!item.Stamp.IsDirectory || item.Stamp.Reparse || !IsStamp(item.Name))
                            continue;
                        var key = new VersionKey(profile, group.Name, item.Name, inside);
                        try
                        {
                            using var folder = PinExisting(backup, key);
                            using var data = WindowsFileSystem.OpenFile(folder, DataName, WindowsNative.GenericRead, FileShare.Read);
                            if (data is null)
                                continue;
                            var meta = Read<Metadata>(folder, MetadataName);
                            Validate(key, meta.RelativePath);
                            if (meta.Schema != 1)
                                throw new SafetyException("Unknown version metadata schema.");
                            var info = WindowsNative.Inspect(data);
                            versions.Add(new SavedVersion(meta.RelativePath, meta.SavedUtc, info.Stamp.Size)
                                { Key = key, Identity = info.Identity });
                        }
                        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                        {
                            warnings.Add($"Version {key.Stamp}. {failure.Message}");
                        }
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                // This location has no version directories for the profile.
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                warnings.Add(failure.Message);
            }
        }
        versions.Sort((left, right) => right.SavedUtc.CompareTo(left.SavedUtc));
        return new(versions, warnings);
    }

    public void Remove(Endpoint backup, SavedVersion version)
    {
        Validate(version.Key, version.RelativePath);
        using var folder = PinExisting(backup, version.Key);
        using var file = WindowsFileSystem.OpenFile(folder, DataName,
            WindowsNative.GenericRead | WindowsNative.Delete, FileShare.Read);
        if (file is null || WindowsNative.Inspect(file).Identity != version.Identity)
            throw new StaleDataException("The saved version has changed. Refresh the version browser.");
        WindowsNative.DeleteOwned(file);
        using var metadata = WindowsFileSystem.OpenFile(folder, MetadataName,
            WindowsNative.GenericRead | WindowsNative.Delete, FileShare.Read);
        if (metadata is not null)
            WindowsNative.DeleteOwned(metadata);
    }

    public SyncPlan PrepareTransfer(Endpoint backup, SavedVersion version, Endpoint target, string relativeTarget,
        bool restore, CopyOptions options)
    {
        Validate(version.Key, version.RelativePath);
        RelativePath.Validate(relativeTarget);
        if (restore && (target.Volume != backup.Volume || target.RootId != backup.RootId ||
            !string.Equals(relativeTarget, version.RelativePath, StringComparison.Ordinal)))
            throw new SafetyException("A version can only be restored to its relative path in the approved backup.");
        if (relativeTarget.Split('\\').Any(Exclusions.IsOwned))
            throw new SafetyException("Version transfers cannot target CopyKeel-managed storage.");
        using var folder = PinExisting(backup, version.Key);
        using var file = WindowsFileSystem.OpenFile(folder, DataName, WindowsNative.GenericRead, FileShare.Read);
        if (file is null)
            throw new StaleDataException("The selected version is no longer present.");
        var stamp = WindowsNative.Inspect(file);
        if (stamp.Identity != version.Identity)
            throw new StaleDataException("The selected version changed. Refresh the version browser.");
        var canonical = folder.Canonical;
        var input = new Endpoint(canonical, canonical, backup.Volume, canonical[(backup.Volume.Id.Length + 1)..],
            WindowsNative.Inspect(folder.Handle).Identity.Id);

        var missing = new List<string>();
        var parent = RelativePath.Parent(relativeTarget);
        FileStamp? expected = null;
        while (true)
        {
            try
            {
                using var directory = WindowsFileSystem.Pin(target, parent);
                if (missing.Count == 0)
                {
                    using var existing = WindowsFileSystem.OpenFile(directory, RelativePath.Name(relativeTarget),
                        WindowsNative.GenericRead, FileShare.Read);
                    if (existing is not null)
                        expected = WindowsNative.Inspect(existing).Stamp;
                }
                break;
            }
            catch (DirectoryNotFoundException) when (restore && parent.Length != 0)
            {
                missing.Add(parent);
                parent = RelativePath.Parent(parent);
            }
        }
        if (!restore && expected.HasValue)
            throw new SafetyException("Choose a new filename for the exported version.");
        missing.Reverse();
        var allocation = new WindowsFileSystem().Details(target).AllocationUnit;
        return PlanBuilder.ArchiveTransfer(input, target, version.Key.Profile, DataName, relativeTarget,
            stamp.Stamp, expected, missing, options with { PreserveVersions = restore && expected.HasValue }, allocation);
    }

    internal static WindowsFileSystem.DirectoryLease PinExisting(Endpoint backup, VersionKey key)
    {
        var lease = OpenStorage(backup, key.InsideBackup, create: false);
        try
        {
            WindowsFileSystem.Walk(lease, $"{key.Profile:N}\\{key.Digest}\\{key.Stamp}", create: false);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void Validate(VersionKey key, string relative)
    {
        RelativePath.Validate(relative);
        if (key.Profile == Guid.Empty || !IsDigest(key.Digest) || key.Digest != Digest(relative) || !IsStamp(key.Stamp))
            throw new SafetyException("Invalid version storage identity.");
    }

    private static WindowsFileSystem.DirectoryLease OpenStorage(Endpoint backup, bool inside, bool create)
    {
        using var approvedBackup = WindowsFileSystem.Pin(backup);
        var lease = inside ? WindowsFileSystem.Pin(backup) :
            WindowsFileSystem.OpenVolume(backup.Volume.Id + "\\", backup.Volume);
        try
        {
            if (!inside)
                WindowsFileSystem.Walk(lease, RelativePath.Parent(backup.RelativeRoot), create: false);
            var handle = WindowsNative.OpenChild(lease.Handle, Managed, WindowsFileSystem.DirectoryAccess,
                FileShare.ReadWrite, directory: true, exactCase: WindowsFileSystem.CheckCase(lease, Managed));
            var made = handle is null && create;
            if (made)
                handle = WindowsNative.OpenChild(lease.Handle, Managed, WindowsFileSystem.DirectoryAccess, FileShare.ReadWrite,
                    WindowsNative.CreateNew, directory: true);
            lease.Push(handle ?? throw new DirectoryNotFoundException("No managed version directory."));
            WindowsNative.RequireOrdinary(WindowsNative.Inspect(lease.Handle), directory: true);
            if (made)
                Write(lease, Marker, new MarkerDocument(1, "CopyKeel"));
            MarkerDocument description;
            try
            {
                description = Read<MarkerDocument>(lease, Marker);
            }
            catch (Exception failure) when (failure is FileNotFoundException or JsonException)
            {
                throw new SafetyException("The existing .CopyKeel directory has no valid ownership marker.");
            }
            if (description != new MarkerDocument(1, "CopyKeel"))
                throw new SafetyException("The existing .CopyKeel directory belongs to another application or schema.");
            WindowsFileSystem.Walk(lease, Versions, create);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private sealed record MarkerDocument(int Schema, string Owner);

    private static T Read<T>(WindowsFileSystem.DirectoryLease directory, string name)
    {
        using var file = WindowsFileSystem.OpenFile(directory, name, WindowsNative.GenericRead, FileShare.Read)
            ?? throw new FileNotFoundException($"Missing version metadata: {name}");
        using var stream = new FileStream(file, FileAccess.Read, 4096);
        if (stream.Length > 262_144)
            throw new SafetyException("The version metadata exceeds the size limit.");
        return JsonSerializer.Deserialize<T>(stream, LocalState.Json) ?? throw new JsonException("Missing version metadata.");
    }

    private static void Write<T>(WindowsFileSystem.DirectoryLease directory, string name, T value)
    {
        using var file = WindowsFileSystem.OpenFile(directory, name, WindowsNative.GenericWrite, FileShare.None, WindowsNative.CreateNew)
            ?? throw new IOException("Cannot create version metadata.");
        using var stream = new FileStream(file, FileAccess.Write, 4096);
        JsonSerializer.Serialize(stream, value, LocalState.Json);
        stream.Flush(flushToDisk: true);
    }

    private static string Digest(string path) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
    private static bool IsDigest(string name) => name is { Length: 64 } && name.All(char.IsAsciiHexDigit);
    private static bool IsStamp(string name) => name is { Length: 55 } && name[22] == '-' &&
        Guid.TryParseExact(name[23..], "N", out _) && RelativePath.IsSafeName(name);
}
