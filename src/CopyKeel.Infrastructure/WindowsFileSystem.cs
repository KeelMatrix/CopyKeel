using System.Buffers;
using System.IO.Enumeration;
using System.Security.Cryptography;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

public enum ExplorerEntry { Missing, File, Folder, Linked, AccessDenied, Unavailable }

public sealed class WindowsFileSystem(RecoveryStore? recovery = null) : IScanFileSystem
{
    internal const int BufferSize = 1 << 20;
    internal const uint DirectoryAccess = WindowsNative.ReadData | WindowsNative.ReadAttributes;

    private static (string Absolute, string Drive, string Relative) LocalPath(string selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath) || !Path.IsPathFullyQualified(selectedPath))
            throw new ArgumentException("Enter an absolute Windows drive path.");
        var absolute = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedPath));
        if (absolute.StartsWith(@"\\?\", StringComparison.Ordinal))
            absolute = absolute[4..];
        var drive = Path.GetPathRoot(absolute);
        if (drive is not { Length: 3 } || !char.IsAsciiLetter(drive[0]) || drive[1] != ':')
            throw new SafetyException("Choose a local internal or removable drive path.");
        var relative = absolute[drive.Length..];
        RelativePath.Validate(relative, allowEmpty: true);
        if (relative.Split('\\').Any(Exclusions.IsReservedName))
            throw new SafetyException("A backup or original root cannot be inside CopyKeel-managed storage.");
        return (absolute, drive, relative);
    }

    public Endpoint Identify(string selectedPath)
    {
        var (absolute, drive, relative) = LocalPath(selectedPath);
        using var directory = OpenVolume(drive, expected: null);
        var volume = WindowsNative.Volume(directory.Handle).Key;
        var volumePath = volume.Id + "\\";
        if (!string.Equals(directory.Canonical.TrimEnd('\\'), volume.Id, StringComparison.OrdinalIgnoreCase))
            throw new SafetyException("Substituted drives and volume aliases cannot be used as roots.");
        Walk(directory, relative, create: false);
        var canonical = directory.Canonical;
        if (!canonical.StartsWith(volumePath, StringComparison.OrdinalIgnoreCase))
            throw new SafetyException("The selected root is outside the directly mounted volume.");
        var normalizedRelative = canonical[volumePath.Length..];
        RelativePath.Validate(normalizedRelative, allowEmpty: true);
        if (normalizedRelative.Split('\\').Any(Exclusions.IsReservedName))
            throw new SafetyException("A backup or original root cannot be inside CopyKeel-managed storage.");
        return new(absolute, canonical, volume, normalizedRelative, WindowsNative.Inspect(directory.Handle).Identity.Id);
    }

    // A deleted original has no directory ID. Resolve every existing component by handle,
    // including short names, then protect the missing suffix without creating it.
    public static void RequireSeparateExport(Endpoint destination, string name, string originalPath)
    {
        RelativePath.Validate(name);
        var (_, drive, relative) = LocalPath(originalPath);
        var binding = ResolveExistingPrefix(drive, relative);
        var original = Path.Combine(binding.Volume.Id + "\\", binding.RelativeRoot).TrimEnd('\\');
        var file = Path.Combine(destination.CanonicalPath, name);
        if (file.Equals(original, StringComparison.OrdinalIgnoreCase) ||
            file.StartsWith(original + "\\", StringComparison.OrdinalIgnoreCase) ||
            original.StartsWith(file + "\\", StringComparison.OrdinalIgnoreCase))
            throw new SafetyException("Choose a file outside the original folders.");
    }

    // A manual folder can be missing or partly typed. Only disregard invalid input
    // or another drive. Access failures on the destination volume must stop writes.
    internal static VolumeBinding? ManualBackupOn(string? input, Endpoint target)
    {
        if (string.IsNullOrWhiteSpace(input))
            return null;
        string drive, relative;
        try
        {
            (_, drive, relative) = LocalPath(input.Trim());
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or SafetyException or PathTooLongException)
        {
            return null;
        }

        DirectoryLease root;
        try
        {
            root = OpenVolume(drive, null);
        }
        catch (StorageException error) when (error.Code is 2 or 3 or 15 or 21 or 55 or 433 or 1006 or 1110 or 1167 &&
            !drive.Equals(Path.GetPathRoot(target.DisplayPath), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        using (root)
        {
            var volume = WindowsNative.Volume(root.Handle).Key;
            return volume.Id.Equals(target.Volume.Id, StringComparison.OrdinalIgnoreCase)
                ? ResolveExistingPrefix(root, volume, relative) : null;
        }
    }

    internal static VolumeBinding ResolveExistingPrefix(string drive, string relative, VolumeKey? expected = null)
    {
        using var directory = OpenVolume(drive, expected);
        return ResolveExistingPrefix(directory, WindowsNative.Volume(directory.Handle).Key, relative);
    }

    private static VolumeBinding ResolveExistingPrefix(DirectoryLease directory, VolumeKey volume, string relative)
    {
        var root = volume.Id;
        if (!string.Equals(directory.Canonical.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase))
            throw new SafetyException("The protected folder uses a substituted drive or volume alias.");
        var parts = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var index = 0;
        for (; index < parts.Length; index++)
        {
            // Checking attributes does not require permission to list the original's files.
            var child = WindowsNative.OpenChild(directory.Handle, parts[index], WindowsNative.ReadAttributes,
                FileShare.ReadWrite, directory: true, exactCase: CheckCase(directory, parts[index]));
            if (child is null)
                break;
            directory.Push(child);
            WindowsNative.RequireOrdinary(WindowsNative.Inspect(child), directory: true);
        }
        var canonical = directory.Canonical;
        if (!canonical.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new SafetyException("The protected folder is outside the directly mounted volume.");
        var path = Path.Combine(canonical, string.Join("\\", parts, index, parts.Length - index));
        return new(volume, path[(root.Length + 1)..].TrimEnd('\\'));
    }

    public Endpoint Resolve(VolumeBinding binding)
    {
        RelativePath.Validate(binding.RelativeRoot, allowEmpty: true);
        var candidates = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                continue;
            try
            {
                using var root = OpenVolume(drive.RootDirectory.FullName, null);
                if (WindowsNative.Volume(root.Handle).Key == binding.Volume &&
                    string.Equals(root.Canonical.TrimEnd('\\'), binding.Volume.Id, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(drive.RootDirectory.FullName);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // Volumes may be inaccessible or removed while enumerating drive letters.
            }
        }
        if (candidates.Count != 1)
            throw new SafetyException(candidates.Count == 0 ? "The expected backup volume is absent or inaccessible." :
                "The expected volume has multiple drive letters. Choose one location and rebind the profile.");
        var endpoint = Identify(Path.Combine(candidates[0], binding.RelativeRoot));
        if (endpoint.Volume != binding.Volume)
            throw new SafetyException("The backup volume changed while resolving its drive letter.");
        return endpoint;
    }

    public static void ValidateRoots(Endpoint original, Endpoint backup)
    {
        if (original.Overlaps(backup))
            throw new SafetyException("Original and backup directories must be distinct and may not overlap.");
    }

    public VolumeDetails Details(Endpoint endpoint)
    {
        using var directory = Pin(endpoint);
        var volume = WindowsNative.Volume(directory.VolumeRoot);
        var space = WindowsNative.Space(volume.Key.Id + "\\");
        return new(volume.Key, volume.Label, space.Free, space.Cluster);
    }

    public DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken) =>
        List(root, relative, new OperationControl(cancellationToken), _ => { });

    public DirectoryIdentity? RootIdentity(Endpoint root, OperationControl control)
    {
        control.Checkpoint();
        using var directory = Pin(root);
        return IdentityOf(WindowsNative.Inspect(directory.Handle));
    }

    public DirectoryListing List(Endpoint root, string relative, OperationControl control, Action<int> discovered)
    {
        using var directory = Pin(root, relative);
        var started = WindowsNative.Inspect(directory.Handle);
        var caseSensitive = WindowsNative.CaseSensitive(directory.Handle);
        var entries = new List<DiskEntry>();
        var enumeration = Enumerate(directory.Canonical);
        var batch = 0;
        control.Checkpoint();
        foreach (var item in enumeration)
        {
            var entry = item;
            if (item.Stamp.Reparse && RelativePath.IsSafeName(item.Name) && !Exclusions.IsReservedName(item.Name))
            {
                try
                {
                    using var child = WindowsNative.OpenChild(directory.Handle, item.Name, WindowsNative.ReadAttributes,
                        FileShare.ReadWrite, exactCase: caseSensitive);
                    if (child is not null && WindowsNative.InspectLinkAware(child).Stamp is { Link: not null } stamp)
                        entry = item with { Stamp = stamp };
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    // Keep inaccessible or unsupported links blocked without affecting their siblings.
                }
            }
            entries.Add(entry);
            if (++batch == 512)
            {
                discovered(batch);
                batch = 0;
                control.Checkpoint();
            }
        }
        if (batch != 0)
            discovered(batch);
        control.Checkpoint();
        var ended = WindowsNative.Inspect(directory.Handle);
        if (started.Identity != ended.Identity || started.Stamp.LastWriteTicks != ended.Stamp.LastWriteTicks)
            throw new StaleDataException("The directory changed while it was being enumerated. Compare it again.");
        return new(entries, caseSensitive, IdentityOf(started));
    }

    public PathObservation? Probe(Endpoint root, string relative, OperationControl control)
    {
        control.Checkpoint();
        try
        {
            using var parent = Pin(root, RelativePath.Parent(relative));
            var name = RelativePath.Name(relative);
            using var child = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes, FileShare.ReadWrite,
                exactCase: CheckCase(parent, name));
            if (child is null)
                return null;
            var info = WindowsNative.InspectLinkAware(child);
            return new(info.Stamp, IdentityOf(info)) { Changed = info.Changed };
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public ExplorerEntry InspectForExplorer(Endpoint root, string relative, OperationControl control)
    {
        try
        {
            var observed = Probe(root, relative, control);
            if (observed is { Stamp: { IsDirectory: true, Reparse: false }, Identity: { } expected })
            {
                using var directory = Pin(root, relative);
                return IdentityOf(WindowsNative.Inspect(directory.Handle)) == expected
                    ? ExplorerEntry.Folder : ExplorerEntry.Unavailable;
            }
            return observed?.Stamp switch
            {
                null => ExplorerEntry.Missing,
                { Reparse: true } => ExplorerEntry.Linked,
                _ => ExplorerEntry.File
            };
        }
        catch (StorageException failure) when (failure.Code == 5)
        {
            return ExplorerEntry.AccessDenied;
        }
        catch (UnauthorizedAccessException)
        {
            return ExplorerEntry.AccessDenied;
        }
        catch (Exception failure) when (failure is IOException or ArgumentException)
        {
            return ExplorerEntry.Unavailable;
        }
    }

    private static DirectoryIdentity IdentityOf(HandleInfo info) => new(info.Identity.Id, info.Identity.Created);

    public FolderIconFile? ReadFolderIconFile(Endpoint root, string relative, FileStamp expected,
        DirectoryIdentity? expectedParent, OperationControl control)
    {
        if (expected.Size < 0 || expected.Size > FolderIcons.MaximumBytes || expected.Reparse || expected.IsDirectory)
            return null;
        control.Checkpoint();
        using var parent = Pin(root, RelativePath.Parent(relative));
        RequireScannedParent(parent, expectedParent);
        using var file = OpenFile(parent, RelativePath.Name(relative), WindowsNative.GenericRead, FileShare.Read)
            ?? throw new StaleDataException("Folder settings changed. Compare again.");
        var before = WindowsNative.Inspect(file);
        VerifyExpected(relative, expected, before.Stamp);
        using var input = new FileStream(file, FileAccess.Read, 1);
        var contents = new byte[(int)expected.Size];
        input.ReadExactly(contents);
        if (input.ReadByte() != -1 || !Stable(before, WindowsNative.Inspect(file)))
            throw new StaleDataException("Folder settings changed during inspection.");
        return new(contents, WindowsNative.Inspect(parent.Handle).Stamp.Attributes,
            new(before.Stamp, IdentityOf(before)) { Changed = before.Changed });
    }

    public bool IsManagedArtifact(Endpoint root, string relative, FileStamp stamp)
    {
        var name = RelativePath.Name(relative);
        var versionStore = stamp.IsDirectory && name.Equals(".CopyKeel", StringComparison.OrdinalIgnoreCase);
        if (stamp.Reparse || (!versionStore && (stamp.IsDirectory || recovery is null)))
            return false;
        try
        {
            using var parent = Pin(root, RelativePath.Parent(relative));
            using var child = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes,
                FileShare.ReadWrite, directory: stamp.IsDirectory, exactCase: CheckCase(parent, name));
            if (child is null)
                return false;
            var current = WindowsNative.Inspect(child);
            return !current.Stamp.Reparse && (versionStore
                ? VersionVault.IsOwnedDirectory(parent, name, IdentityOf(current), root.Volume)
                : recovery!.IsOwnedArtifact(root, relative, IdentityOf(WindowsNative.Inspect(parent.Handle)), current));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    internal static FileSystemEnumerable<DiskEntry> Enumerate(string canonical) => new(canonical,
        static (ref FileSystemEntry entry) => new DiskEntry(entry.FileName.ToString(),
            new FileStamp(entry.IsDirectory ? 0 : entry.Length, entry.LastWriteTimeUtc.UtcTicks, entry.Attributes)),
        new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 65_536 });

    public FileStamp ReadStamp(Endpoint root, string relative) => ReadStamp(root, relative, null);

    public FileStamp ReadStamp(Endpoint root, string relative, DirectoryIdentity? expectedParent)
    {
        using var parent = Pin(root, RelativePath.Parent(relative));
        RequireScannedParent(parent, expectedParent);
        using var handle = OpenFile(parent, RelativePath.Name(relative), WindowsNative.GenericRead, FileShare.Read)
            ?? throw new FileNotFoundException("The file is no longer present.", relative);
        return WindowsNative.Inspect(handle).Stamp;
    }

    public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null) =>
        Hash(root, relative, expected, null, control, bytes);

    public byte[] Hash(Endpoint root, string relative, FileStamp expected, DirectoryIdentity? expectedParent,
        OperationControl control, Action<int>? bytes = null) =>
        HashOpened(root, relative, expected, expectedParent, control, bytes, out _);

    public ObservedHash HashObserved(Endpoint root, string relative, FileStamp expected, DirectoryIdentity? expectedParent,
        OperationControl control, Action<int>? bytes = null)
    {
        var digest = HashOpened(root, relative, expected, expectedParent, control, bytes, out var before);
        return new(digest, new(before.Stamp, IdentityOf(before)) { Changed = before.Changed });
    }

    private static byte[] HashOpened(Endpoint root, string relative, FileStamp expected, DirectoryIdentity? expectedParent,
        OperationControl control, Action<int>? bytes, out HandleInfo before)
    {
        control.Checkpoint();
        using var parent = Pin(root, RelativePath.Parent(relative));
        RequireScannedParent(parent, expectedParent);
        using var file = OpenFile(parent, RelativePath.Name(relative), WindowsNative.GenericRead, FileShare.Read)
            ?? throw new FileNotFoundException("The file is no longer present.", relative);
        before = WindowsNative.Inspect(file);
        VerifyExpected(relative, expected, before.Stamp);
        using var stream = new FileStream(file, FileAccess.Read, 1);
        var digest = HashStream(stream, control, bytes, out var length);
        if (length != expected.Size || !Stable(before, WindowsNative.Inspect(file)))
            throw new StaleDataException($"The file changed during verification: {relative}");
        return digest;
    }

    private static void RequireScannedParent(DirectoryLease parent, DirectoryIdentity? expected)
    {
        if (expected is { } identity && IdentityOf(WindowsNative.Inspect(parent.Handle)) != identity)
            throw new StaleDataException("The containing directory changed since comparison. Compare the folder again.");
    }

    internal static byte[] HashStream(Stream stream, OperationControl control, Action<int>? bytes, out long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        length = 0;
        try
        {
            while (true)
            {
                control.Checkpoint();
                var count = stream.Read(buffer, 0, BufferSize);
                if (count == 0)
                    return hash.GetHashAndReset();
                hash.AppendData(buffer, 0, count);
                bytes?.Invoke(count);
                length += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static bool Stable(HandleInfo first, HandleInfo last) =>
        first.Identity == last.Identity && first.Stamp == last.Stamp && first.Changed == last.Changed;

    internal static void VerifyExpected(string relative, FileStamp? expected, FileStamp? actual)
    {
        if (expected != actual)
            throw new StaleDataException($"The approved metadata changed for {relative}. Compare again.");
    }

    internal static DirectoryLease Pin(Endpoint endpoint, string relative = "", uint leafAccess = DirectoryAccess)
    {
        RelativePath.Validate(relative, allowEmpty: true);
        RelativePath.Validate(endpoint.RelativeRoot, allowEmpty: true);
        DirectoryLease lease;
        try
        {
            lease = OpenVolume(endpoint.Volume.Id + "\\", endpoint.Volume,
                endpoint.RelativeRoot.Length == 0 && relative.Length == 0 ? leafAccess : DirectoryAccess);
        }
        catch (StorageException failure) when (failure.Code is 2 or 3 or 15 or 21 or 55 or 433 or 1006 or 1110 or 1167)
        {
            throw new SafetyException($"The approved volume is unavailable. {failure.Message}");
        }
        try
        {
            try
            {
                Walk(lease, endpoint.RelativeRoot, create: false, relative.Length == 0 ? leafAccess : DirectoryAccess);
            }
            catch (DirectoryNotFoundException failure)
            {
                throw new SafetyException($"A selected root directory is missing. {failure.Message}");
            }
            if (WindowsNative.Inspect(lease.Handle).Identity.Id != endpoint.RootId)
                throw new SafetyException("A selected root directory was replaced after comparison.");
            Walk(lease, relative, create: false, leafAccess);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static DirectoryLease OpenVolume(string path, VolumeKey? expected, uint access = DirectoryAccess)
    {
        var lease = new DirectoryLease(WindowsNative.OpenAnchor(path, access));
        try
        {
            WindowsNative.RequireOrdinary(WindowsNative.Inspect(lease.Handle), directory: true);
            var key = WindowsNative.Volume(lease.Handle).Key;
            if (key.FileSystem is not ("NTFS" or "FAT32" or "exFAT") || (expected is not null && key != expected))
                throw new SafetyException("The volume is unsupported or its identity changed.");
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void Walk(DirectoryLease lease, string path, bool create, uint leafAccess = DirectoryAccess)
    {
        if (path.Length == 0)
            return;
        var parts = path.Split('\\');
        for (var i = 0; i < parts.Length; i++)
        {
            var name = parts[i];
            var sensitive = CheckCase(lease, name);
            var handle = WindowsNative.OpenChild(lease.Handle, name, i == parts.Length - 1 ? leafAccess : DirectoryAccess, FileShare.ReadWrite,
                create ? WindowsNative.OpenOrCreate : WindowsNative.OpenExisting, directory: true, exactCase: sensitive)
                ?? throw new DirectoryNotFoundException($"Directory is missing: {name}");
            lease.Push(handle);
            WindowsNative.RequireOrdinary(WindowsNative.Inspect(handle), directory: true);
        }
    }

    internal static SafeFileHandle? OpenFile(DirectoryLease parent, string name, uint access, FileShare share,
        uint disposition = WindowsNative.OpenExisting)
    {
        var exact = CheckCase(parent, name);
        var handle = WindowsNative.OpenChild(parent.Handle, name, access | WindowsNative.ReadAttributes, share, disposition,
            directory: false, exactCase: exact);
        if (handle is null)
            return null;
        try
        {
            WindowsNative.RequireOrdinary(WindowsNative.Inspect(handle), directory: false);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static bool CheckCase(DirectoryLease parent, string name)
    {
        if (!WindowsNative.CaseSensitive(parent.Handle))
            return false;
        foreach (var entry in Enumerate(parent.Canonical))
            if (name != entry.Name && name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase))
                throw new SafetyException($"Case-sensitive directory contains a colliding name: {entry.Name}");
        return true;
    }

    internal sealed class DirectoryLease(SafeFileHandle volume) : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [volume];
        public SafeFileHandle Handle => handles[^1];
        public SafeFileHandle VolumeRoot => handles[0];
        public string Canonical => WindowsNative.CanonicalPath(Handle);
        public void Push(SafeFileHandle handle) => handles.Add(handle);

        public void Dispose()
        {
            for (var index = handles.Count - 1; index >= 0; index--)
                handles[index].Dispose();
        }
    }
}
