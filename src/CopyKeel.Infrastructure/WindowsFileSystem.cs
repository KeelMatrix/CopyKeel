using System.Buffers;
using System.IO.Enumeration;
using System.Security.Cryptography;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

public sealed class WindowsFileSystem : IScanFileSystem
{
    internal const int BufferSize = 1 << 20;
    internal const uint DirectoryAccess = WindowsNative.ReadData | WindowsNative.ReadAttributes;

    public Endpoint Identify(string selectedPath)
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
        if (relative.Split('\\').Any(Exclusions.IsOwned))
            throw new SafetyException("A backup or original root cannot be inside CopyKeel-managed storage.");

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
        if (normalizedRelative.Split('\\').Any(Exclusions.IsOwned))
            throw new SafetyException("A backup or original root cannot be inside CopyKeel-managed storage.");
        return new(absolute, canonical, volume, normalizedRelative, WindowsNative.Inspect(directory.Handle).Identity.Id);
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
        if (original.Volume.Id.Equals(backup.Volume.Id, StringComparison.OrdinalIgnoreCase) &&
            (original.RootId == backup.RootId || Contains(original.RelativeRoot, backup.RelativeRoot) ||
             Contains(backup.RelativeRoot, original.RelativeRoot)))
            throw new SafetyException("Original and backup directories must be distinct and may not overlap.");

        static bool Contains(string ancestor, string child) => ancestor.Length == 0 ||
            ancestor.Equals(child, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(ancestor + "\\", StringComparison.OrdinalIgnoreCase);
    }

    public VolumeDetails Details(Endpoint endpoint)
    {
        using var directory = Pin(endpoint);
        var volume = WindowsNative.Volume(directory.VolumeRoot);
        var space = WindowsNative.Space(volume.Key.Id + "\\");
        return new(volume.Key, volume.Label, space.Free, space.Cluster);
    }

    public DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken)
    {
        using var directory = Pin(root, relative);
        var started = WindowsNative.Inspect(directory.Handle);
        var caseSensitive = WindowsNative.CaseSensitive(directory.Handle);
        var entries = new List<DiskEntry>();
        var enumeration = Enumerate(directory.Canonical);
        var seen = 0;
        foreach (var item in enumeration)
        {
            if ((++seen & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            entries.Add(item);
        }
        var ended = WindowsNative.Inspect(directory.Handle);
        if (started.Identity != ended.Identity || started.Stamp.LastWriteTicks != ended.Stamp.LastWriteTicks)
            throw new StaleDataException("The directory changed while it was being enumerated. Compare it again.");
        return new(entries, caseSensitive);
    }

    internal static FileSystemEnumerable<DiskEntry> Enumerate(string canonical) => new(canonical,
        static (ref FileSystemEntry entry) => new DiskEntry(entry.FileName.ToString(),
            new FileStamp(entry.IsDirectory ? 0 : entry.Length, entry.LastWriteTimeUtc.UtcTicks, entry.Attributes)),
        new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = 65_536 });

    public FileStamp ReadStamp(Endpoint root, string relative)
    {
        using var parent = Pin(root, RelativePath.Parent(relative));
        using var handle = OpenFile(parent, RelativePath.Name(relative), WindowsNative.GenericRead, FileShare.Read)
            ?? throw new FileNotFoundException("The file is no longer present.", relative);
        return WindowsNative.Inspect(handle).Stamp;
    }

    public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null)
    {
        control.Checkpoint();
        using var parent = Pin(root, RelativePath.Parent(relative));
        using var file = OpenFile(parent, RelativePath.Name(relative), WindowsNative.GenericRead, FileShare.Read)
            ?? throw new FileNotFoundException("The file is no longer present.", relative);
        var before = WindowsNative.Inspect(file);
        VerifyExpected(relative, expected, before.Stamp);
        using var stream = new FileStream(file, FileAccess.Read, 1);
        var digest = HashStream(stream, control, bytes, out var length);
        if (length != expected.Size || !Stable(before, WindowsNative.Inspect(file)))
            throw new StaleDataException($"The file changed during verification: {relative}");
        return digest;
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

    internal static DirectoryLease Pin(Endpoint endpoint, string relative = "")
    {
        RelativePath.Validate(relative, allowEmpty: true);
        RelativePath.Validate(endpoint.RelativeRoot, allowEmpty: true);
        DirectoryLease lease;
        try
        {
            lease = OpenVolume(endpoint.Volume.Id + "\\", endpoint.Volume);
        }
        catch (StorageException failure) when (failure.Code is 2 or 3 or 15 or 21 or 55 or 433 or 1006 or 1110 or 1167)
        {
            throw new SafetyException($"The approved volume is unavailable. {failure.Message}");
        }
        try
        {
            try
            {
                Walk(lease, endpoint.RelativeRoot, create: false);
            }
            catch (DirectoryNotFoundException failure)
            {
                throw new SafetyException($"A selected root directory is missing. {failure.Message}");
            }
            if (WindowsNative.Inspect(lease.Handle).Identity.Id != endpoint.RootId)
                throw new SafetyException("A selected root directory was replaced after comparison.");
            Walk(lease, relative, create: false);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static DirectoryLease OpenVolume(string path, VolumeKey? expected)
    {
        var lease = new DirectoryLease(WindowsNative.OpenAnchor(path));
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

    internal static void Walk(DirectoryLease lease, string path, bool create)
    {
        if (path.Length == 0)
            return;
        foreach (var name in path.Split('\\'))
        {
            var sensitive = CheckCase(lease, name);
            var handle = WindowsNative.OpenChild(lease.Handle, name, DirectoryAccess, FileShare.ReadWrite,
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
