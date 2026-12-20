using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using CopyKeel.Core;
using Microsoft.Win32.SafeHandles;

namespace CopyKeel.Infrastructure;

internal readonly record struct StreamFile(WindowsFileSystem.DirectoryLease Parent, string Name, FileIdentity Identity)
{
    public (string Name, long Size)[] List() => WindowsNative
        .EnumerateNamedStreams(RelativePath.Join(Parent.Canonical.TrimEnd('\\'), Name))
        .OrderBy(stream => stream.Name, StringComparer.Ordinal)
        .ToArray();

    public SafeFileHandle Open(string stream, bool create, FileShare share)
    {
        var handle = WindowsNative.OpenNamedStream(Parent.Handle, Name, stream,
            WindowsNative.GenericRead | (create ? WindowsNative.GenericWrite : 0), share,
            create ? WindowsNative.CreateNew : WindowsNative.OpenExisting, WindowsFileSystem.CheckCase(Parent, Name));
        try
        {
            var info = WindowsNative.Inspect(handle);
            WindowsNative.RequireOrdinary(info, directory: false);
            if (info.Identity != Identity)
                throw new SafetyException("An alternate data stream no longer belongs to the approved file.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}

internal static class NtfsStreams
{
    public static string? Copy(StreamFile source, StreamFile staging, (string Name, long Size)[] streams,
        OperationControl control, Action<int> progress, Action<long> validate)
    {
        if (streams.Length == 0)
            return null;

        using var manifest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, size) in streams)
        {
            control.Checkpoint();
            validate(size);
            using var input = new FileStream(source.Open(name, create: false, FileShare.Read), FileAccess.Read, 1);
            using var outputHandle = staging.Open(name, create: true, FileShare.Read | FileShare.Delete);
            using var output = new FileStream(outputHandle, FileAccess.ReadWrite, 1);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (CopyEngine.Transfer(input, output, hash, size, control, (_, written) => progress(written), validate) != size ||
                output.Length != size)
                throw new StaleDataException("An alternate data stream changed size during transfer.");
            output.Flush(flushToDisk: true);
            Append(manifest, name, hash.GetHashAndReset());
        }
        if (!streams.SequenceEqual(source.List()))
            throw new StaleDataException("The original alternate data streams changed during transfer.");
        return Convert.ToHexString(manifest.GetHashAndReset());
    }

    public static string? Digest(StreamFile file, OperationControl control, Action<int>? progress = null) =>
        DigestPinned(file, file.List(), control, progress, null, FileShare.Read | FileShare.Delete);

    // Rename verification must also hold the individual streams. Windows share
    // modes for the main data stream alone do not exclude writes to other streams.
    internal static string? DigestPinned(StreamFile file, (string Name, long Size)[] streams,
        OperationControl control, Action<int>? progress, List<SafeFileHandle>? pinned, FileShare share)
    {
        if (streams.Length == 0)
            return null;

        using var manifest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, size) in streams)
        {
            control.Checkpoint();
            SafeFileHandle? handle = file.Open(name, create: false, share);
            try
            {
                using var reader = new FileStream(pinned is null ? handle :
                    new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false), FileAccess.Read, 1);
                var digest = WindowsFileSystem.HashStream(reader, control, progress, out var length);
                if (length != size)
                    throw new StaleDataException("An alternate data stream changed size during verification.");
                Append(manifest, name, digest);
                if (pinned is not null)
                {
                    pinned.Add(handle);
                    handle = null;
                }
            }
            finally
            {
                handle?.Dispose();
            }
        }
        if (!streams.SequenceEqual(file.List()))
            throw new StaleDataException("The alternate data streams changed during verification.");
        return Convert.ToHexString(manifest.GetHashAndReset());
    }

    private static void Append(IncrementalHash manifest, string name, byte[] digest)
    {
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, name.Length);
        manifest.AppendData(length);
        manifest.AppendData(MemoryMarshal.AsBytes(name.AsSpan()));
        manifest.AppendData(digest);
    }
}
