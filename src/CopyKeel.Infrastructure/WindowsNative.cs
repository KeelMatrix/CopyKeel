using System.ComponentModel;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

internal sealed class StorageException(string operation, int code)
    : IOException($"{operation}. {new Win32Exception(code).Message} (Windows error {code}).")
{
    public int Code { get; } = code;
}

internal readonly record struct FileIdentity(ulong Id, long Created);
internal readonly record struct HandleInfo(FileIdentity Identity, FileStamp Stamp, long Accessed, long Changed, uint Links);

internal static unsafe class WindowsNative
{
    public const uint ReadData = 0x0001;
    public const uint ReadAttributes = 0x0080;
    public const uint Delete = 0x10000;
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint OpenExisting = 1;
    public const uint CreateNew = 2;
    public const uint OpenOrCreate = 3;
    private const uint Synchronize = 0x100000;
    private const uint DirectoryFile = 0x00000001;
    private const uint NonDirectoryFile = 0x00000040;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint Synchronous = 0x00000020;
    private const uint CaseInsensitive = 0x40;
    private const uint NoReparse = 0x1000;
    private const int BasicInfo = 0;
    private const int RenameInformation = 10;
    private const int DispositionInfo = 4;
    private const int DispositionInfoEx = 21;
    private const int CaseSensitiveInfo = 23;
    private const uint SetCompressionControl = 0x0009C040;
    private const uint SetSparseControl = 0x000900C4;
    private const uint GetReparsePoint = 0x000900A8;
    private const uint SetReparsePoint = 0x000900A4;

    public static SafeFileHandle OpenAnchor(string absolute, uint access = ReadData | ReadAttributes)
    {
        const uint directoryFlags = 0x02000000 | 0x00200000;
        var handle = CreateFileW(absolute, access, FileShare.ReadWrite, IntPtr.Zero,
            3, directoryFlags, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        handle.Dispose();
        throw Failure($"Cannot open volume at {absolute}");
    }

    public static SafeFileHandle? OpenChild(SafeFileHandle parent, string name, uint access, FileShare share,
        uint disposition = OpenExisting, bool? directory = null, bool exactCase = false)
    {
        if (!RelativePath.IsSafeName(name))
            throw new SafetyException($"Unsafe path component: {name}");
        return OpenRelative(parent, name, access, share, disposition, directory, exactCase);
    }

    public static SafeFileHandle OpenNamedStream(SafeFileHandle parent, string name, string stream, uint access,
        FileShare share, uint disposition, bool exactCase)
    {
        const string type = ":$DATA";
        if (!RelativePath.IsSafeName(name) || stream.Length <= 1 + type.Length ||
            stream[0] != ':' || !stream.EndsWith(type, StringComparison.Ordinal) ||
            stream.AsSpan(1, stream.Length - 1 - type.Length).IndexOfAny(":\\/\0") >= 0)
            throw new SafetyException("The file has an unsafe or unsupported alternate data stream name.");
        return OpenRelative(parent, name + stream, access, share, disposition, directory: false, exactCase)
            ?? throw new StaleDataException($"An alternate data stream changed: {name}{stream}.");
    }

    private static SafeFileHandle? OpenRelative(SafeFileHandle parent, string name, uint access, FileShare share,
        uint disposition, bool? directory, bool exactCase)
    {
        fixed (char* characters = name)
        {
            var length = checked((ushort)(name.Length * 2));
            var unicode = new UnicodeString { Length = length, MaximumLength = length, Buffer = characters };
            var attributes = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = &unicode,
                Attributes = NoReparse | (exactCase ? 0 : CaseInsensitive)
            };
            var kind = directory is null ? 0 : directory.Value ? DirectoryFile : NonDirectoryFile;
            var status = NtCreateFile(out var handle, access | Synchronize, &attributes, out _, null,
                (uint)FileAttributes.Normal, (uint)share, disposition, OpenReparsePoint | Synchronous | kind, null, 0);
            GC.KeepAlive(parent);
            if (status >= 0)
                return new SafeFileHandle(handle, ownsHandle: true);
            var error = checked((int)RtlNtStatusToDosError(status));
            if (disposition == OpenExisting && error is 2 or 3)
                return null;
            throw new StorageException($"Cannot open {name}", error);
        }
    }

    public static HandleInfo Inspect(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info) ||
            !GetFileInformationByHandleEx(handle, BasicInfo, out BasicDetails basic, sizeof(BasicDetails)))
            throw Failure("Cannot read attributes from the open file");

        var attributes = (FileAttributes)info.Attributes;
        var fileSize = attributes.HasFlag(FileAttributes.Directory) ? 0 : Combine(info.SizeHigh, info.SizeLow);
        return new(new FileIdentity((ulong)Combine(info.IndexHigh, info.IndexLow), basic.Creation),
            new FileStamp(fileSize, DateTime.FromFileTimeUtc(basic.LastWrite).Ticks, attributes),
            basic.LastAccess, basic.Change, info.Links);
    }

    public static HandleInfo InspectLinkAware(SafeFileHandle handle)
    {
        var info = Inspect(handle);
        return info.Stamp.Reparse && ReadLink(handle) is { } link
            ? info with { Stamp = info.Stamp with { Link = link.Stamp } }
            : info;
    }

    public static (SymbolicLinkStamp Stamp, byte[] Data)? ReadLink(SafeFileHandle handle)
    {
        const int capacity = 16 * 1024;
        Span<byte> data = stackalloc byte[capacity];
        uint length;
        fixed (byte* output = data)
        {
            if (!DeviceIoControl(handle, GetReparsePoint, null, 0, (IntPtr)output, capacity, out length, IntPtr.Zero))
                throw Failure("Cannot inspect the link itself");
        }
        if (length < 8)
            throw new SafetyException("Windows returned an incomplete link description.");
        var tag = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (tag is not (SymbolicLinkStamp.WindowsTag or SymbolicLinkStamp.WslTag))
            return null;
        var payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        if (payloadLength + 8 != length || payloadLength < (tag == SymbolicLinkStamp.WindowsTag ? 12 : 5))
            throw new SafetyException("Windows returned an invalid symbolic link description.");
        var raw = data[..(int)length].ToArray();
        return (new(tag, Convert.ToHexString(SHA256.HashData(raw.AsSpan(8)))), raw);
    }

    public static void WriteLink(SafeFileHandle handle, byte[] data)
    {
        fixed (byte* input = data)
        {
            if (DeviceIoControl(handle, SetReparsePoint, input, (uint)data.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                return;
            throw Failure("Cannot create the symbolic link");
        }
    }

    public static void Flush(SafeFileHandle handle)
    {
        if (!FlushFileBuffers(handle))
            throw Failure("Cannot flush the staged link");
    }

    public static void RequireOrdinary(HandleInfo info, bool directory)
    {
        if (info.Stamp.IsDirectory != directory || info.Stamp.Reparse)
            throw new SafetyException("A path component changed type or is a reparse point.");
    }

    public static string CanonicalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 1);
        if (length >= buffer.Capacity)
        {
            buffer.Capacity = checked((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 1);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw Failure("Cannot resolve the physical volume path");
        return buffer.ToString();
    }

    public static (VolumeKey Key, string Label) Volume(SafeFileHandle handle)
    {
        var canonical = CanonicalPath(handle);
        if (!canonical.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || canonical.IndexOf('}') < 0)
            throw new SafetyException("A directly mounted local Windows volume is required.");
        var id = canonical[..(canonical.IndexOf('}') + 1)];
        var label = new StringBuilder(256);
        var system = new StringBuilder(64);
        if (!GetVolumeInformationByHandleW(handle, label, (uint)label.Capacity, out var serial, out _, out _,
            system, (uint)system.Capacity))
            throw Failure("Cannot read volume identity from the open directory");
        return (new VolumeKey(id.ToUpperInvariant(), serial, system.ToString()), label.ToString());
    }

    public static (long Free, int Cluster) Space(string volumePath)
    {
        if (!GetDiskFreeSpaceExW(volumePath, out var free, out _, out _) ||
            !GetDiskFreeSpaceW(volumePath, out var sectors, out var bytes, out _, out _))
            throw Failure("Cannot query volume free space or allocation unit");
        return (checked((long)free), checked((int)(sectors * bytes)));
    }

    public static long FreeBytes(string volumePath) =>
        GetDiskFreeSpaceExW(volumePath, out var free, out _, out _)
            ? checked((long)free)
            : throw Failure("Cannot query volume free space");

    public static bool IsReadOnlyVolume(SafeFileHandle handle)
    {
        if (!GetVolumeInformationByHandleW(handle, null, 0, out _, out _, out var flags, null, 0))
            throw Failure("Cannot query volume write capabilities");
        return (flags & 0x80000) != 0;
    }

    public static bool CaseSensitive(SafeFileHandle directory)
    {
        if (GetFileInformationByHandleEx(directory, CaseSensitiveInfo, out uint flags, sizeof(uint)))
            return (flags & 1) != 0;
        var error = Marshal.GetLastPInvokeError();
        if (error is 1 or 50 or 87)
            return false; // Older Windows and filesystems without case-sensitive directories.
        throw new StorageException("Cannot query directory case sensitivity", error);
    }

    public static bool HasNamedStreams(string path) => EnumerateNamedStreams(path).Any();

    public static IEnumerable<(string Name, long Size)> EnumerateNamedStreams(string path)
    {
        using var find = FindFirstStreamW(path, 0, out var data, 0);
        if (find.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 38)
                yield break;
            throw new StorageException("Cannot query alternate data streams", error);
        }
        do
        {
            if (!string.Equals(data.Name, "::$DATA", StringComparison.Ordinal))
                yield return (data.Name, data.Size);
        } while (FindNextStreamW(find, out data));
        var end = Marshal.GetLastPInvokeError();
        if (end != 38)
            throw new StorageException("Cannot finish reading alternate data streams", end);
    }

    public static void SetCompression(SafeFileHandle file)
    {
        ushort format = 1; // COMPRESSION_FORMAT_DEFAULT
        if (!DeviceIoControl(file, SetCompressionControl, &format, sizeof(ushort), IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw Failure("Cannot preserve NTFS compression");
    }

    public static void SetSparse(SafeFileHandle file)
    {
        if (!DeviceIoControl(file, SetSparseControl, null, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw Failure("Cannot preserve the sparse file layout");
    }

    public static void SetMetadata(SafeFileHandle target, HandleInfo source, bool directory = false)
    {
        const FileAttributes supported = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System |
            FileAttributes.Archive | FileAttributes.NotContentIndexed;
        var attributes = source.Stamp.Attributes & supported;
        var details = new BasicDetails
        {
            Creation = source.Identity.Created, LastAccess = source.Accessed,
            LastWrite = source.Stamp.LastWriteUtc.ToFileTimeUtc(),
            Attributes = (uint)(attributes != 0 ? attributes : directory ? FileAttributes.Directory : FileAttributes.Normal)
        };
        if (!SetFileInformationByHandle(target, BasicInfo, &details, sizeof(BasicDetails)))
            throw Failure("Cannot apply file timestamps and attributes");
    }

    internal static void AddIconAttributes(SafeFileHandle target, FileAttributes flags)
    {
        const FileAttributes supported = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System |
            FileAttributes.Archive | FileAttributes.NotContentIndexed | FileAttributes.Temporary | FileAttributes.Offline;
        var existing = Inspect(target).Stamp.Attributes;
        if ((existing & flags) == flags)
            return;
        var details = new BasicDetails { Attributes = (uint)((existing & supported) | flags) };
        if (!SetFileInformationByHandle(target, BasicInfo, &details, sizeof(BasicDetails)))
            throw Failure("Cannot apply folder icon attributes");
        if ((Inspect(target).Stamp.Attributes & flags) != flags)
            throw new IOException("Windows did not retain the folder icon attributes.");
    }

    // The x64 FILE_RENAME_INFO layout has a naturally aligned HANDLE at byte 8.
    // Destination names are single components under a verified directory handle.
    public static void Rename(SafeFileHandle file, SafeFileHandle parent, string destinationName)
    {
        if (!RelativePath.IsSafeName(destinationName))
            throw new SafetyException("The rename destination is not a single safe name.");
        var nameBytes = Encoding.Unicode.GetByteCount(destinationName);
        Span<byte> buffer = stackalloc byte[24 + nameBytes + 2];
        buffer.Clear();
        MemoryMarshal.Write(buffer[8..], parent.DangerousGetHandle());
        MemoryMarshal.Write(buffer[16..], nameBytes);
        Encoding.Unicode.GetBytes(destinationName, buffer[20..]);
        fixed (byte* data = buffer)
        {
            var status = NtSetInformationFile(file, out _, data, (uint)buffer.Length, RenameInformation);
            if (status < 0)
                throw new StorageException($"Cannot install {destinationName} with a non-overwriting rename",
                    checked((int)RtlNtStatusToDosError(status)));
        }
        GC.KeepAlive(parent);
    }

    public static void DeleteOwned(SafeFileHandle file)
    {
        uint flags = 0x1 | 0x2 | 0x10;
        if (SetFileInformationByHandle(file, DispositionInfoEx, &flags, sizeof(uint)))
            return;
        byte delete = 1;
        if (!SetFileInformationByHandle(file, DispositionInfo, &delete, sizeof(byte)))
            throw Failure("Cannot remove the identified temporary artifact");
    }

    private static long Combine(uint high, uint low) => unchecked((long)(((ulong)high << 32) | low));
    private static StorageException Failure(string action) => new(action, Marshal.GetLastPInvokeError());

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public char* Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public IntPtr Status; public UIntPtr Information; }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleDetails
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Serial;
        public uint SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicDetails
    {
        public long Creation, LastAccess, LastWrite, Change;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StreamDetails
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
        public string Name;
    }

    private sealed class FindStreamHandle : SafeHandleMinusOneIsInvalid
    {
        private FindStreamHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out IntPtr file, uint access, ObjectAttributes* attributes, out IoStatus status,
        long* allocation, uint fileAttributes, uint share, uint disposition, uint options, void* eaBuffer, uint eaLength);
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus status, void* information,
        uint size, int fileInformationClass);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleDetails info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out BasicDetails info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out uint info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, void* info, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder? label, uint length,
        out uint serial, out uint maxComponent, out uint flags, StringBuilder? system, uint systemLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, out ulong total, out ulong free);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceW(string path, out uint sectors, out uint bytes, out uint free, out uint total);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern FindStreamHandle FindFirstStreamW(string path, int level, out StreamDetails data, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool FindNextStreamW(FindStreamHandle find, out StreamDetails data);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, void* input, uint inputSize,
        IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle handle);
}
