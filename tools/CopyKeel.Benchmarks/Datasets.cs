using System.IO;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Benchmarks;

internal sealed record Options(int Count, string Shape, int Changed, bool Real, int PayloadKiB, int LargeMiB, bool Copy,
    string CopyKind, VerificationMode Verification, bool Versions, int Workers)
{
    public int? MissingFiles { get; init; }

    public static Options Parse(string[] args)
    {
        var count = 10_000;
        var shape = "mixed";
        var changed = 20;
        var payload = 0;
        var large = 0;
        var real = false;
        var copy = false;
        var copyKind = "mixed";
        var verification = VerificationMode.Sha256;
        var versions = false;
        var workers = 1;
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            switch (arg)
            {
                case "--count": count = Number(1, 10_000_000); break;
                case "--shape": shape = Value(); break;
                case "--changed": changed = Number(0, 100); break;
                case "--payload-kib": payload = Number(0, 16_384); break;
                case "--large-mib": large = Number(0, 20_480); break;
                case "--real": real = true; break;
                case "--copy": copy = true; break;
                case "--copy-kind": copyKind = Value(); break;
                case "--verification":
                    verification = Value() switch
                    {
                        "basic" => VerificationMode.Basic,
                        "size" => VerificationMode.Size,
                        "sha256" => VerificationMode.Sha256,
                        _ => throw new ArgumentException("Use basic, size or sha256 for verification.")
                    };
                    break;
                case "--versions": versions = true; break;
                case "--workers": workers = Number(1, 8); break;
                default: throw new ArgumentException($"Unknown argument {arg}. Use --help.");
            }
            string Value() => ++index < args.Length ? args[index] : throw new ArgumentException($"Missing value for {arg}.");
            int Number(int minimum, int maximum) => int.TryParse(Value(), out var number) && number >= minimum && number <= maximum
                ? number : throw new ArgumentException($"{arg} must be between {minimum} and {maximum}.");
        }
        if (shape is not ("mixed" or "deep" or "wide") || (!real && (copy || payload > 0 || large > 0)))
            throw new ArgumentException("Use shape mixed, deep, or wide. Physical payloads and copies require --real.");
        if (copyKind == "verified" && (payload == 0 || large != 0))
            throw new ArgumentException("Use --payload-kib above zero and omit --large-mib for verified replacements.");
        if (copyKind is not ("mixed" or "new" or "replace" or "verified") || (!copy && (versions || workers != 1 || copyKind != "mixed")))
            throw new ArgumentException("Use mixed, new or replace for copy kind. Copy settings require --copy.");
        return new(count, shape, changed, real, payload, large, copy, copyKind, verification, versions, workers);
    }
}

internal static class Shape
{
    public const int MixedBatch = 512;
    public const int DeepLevels = 90;

    public static string Folder(int index, Options options) => options.Shape switch
    {
        "wide" => "",
        "deep" => DeepPath(index / DeepBatch(options)),
        _ => $"folder-{index / MixedBatch:D6}"
    };

    public static string DeepPath(int depth) => string.Join('\\', Enumerable.Range(0, depth).Select(level => $"d{level:D3}"));
    public static int DeepBatch(Options options) => (options.Count + DeepLevels - 1) / DeepLevels;
    public static string Name(int index) => $"file-{index:D8}.dat";
    public static bool BackupMissing(int index, Options options) => options.CopyKind switch
    {
        // Distribute an exact count across the collection, independently of edited files.
        _ when options.MissingFiles is int missing =>
            (index + 1L) * missing / options.Count != (long)index * missing / options.Count,
        "new" => BackupOlder(index, options.Changed),
        "replace" or "verified" => false,
        _ => index % 100 < (options.Changed + 1) / 2
    };
    public static bool BackupOlder(int index, int changed) => index % 100 < changed;
}

internal sealed class SyntheticData(Options options) : IScanFileSystem
{
    public static Endpoint Original { get; } = new("original", "original", new("a", 1, "NTFS"), "", 1);
    public static Endpoint Backup { get; } = new("backup", "backup", new("b", 2, "NTFS"), "", 2);
    private static readonly long Timestamp = new DateTime(2026, 5, 1).Ticks;
    private static readonly FileStamp DirectoryStamp = new(0, Timestamp, FileAttributes.Directory);
    private static readonly long[] SimulatedSizes = [0, 1024, 4096, 8192, 65536, 120_000, 400_000, 12_000_000];

    public DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken)
    {
        var results = new List<DiskEntry>();
        int start;
        int end;
        if (options.Shape == "mixed")
        {
            if (relative.Length == 0)
            {
                for (var index = 0; index < (options.Count + Shape.MixedBatch - 1) / Shape.MixedBatch; index++)
                    results.Add(new($"folder-{index:D6}", DirectoryStamp));
                return new(results, false);
            }
            start = int.Parse(relative.AsSpan(7)) * Shape.MixedBatch;
            end = Math.Min(options.Count, start + Shape.MixedBatch);
        }
        else if (options.Shape == "deep")
        {
            var depth = relative.Length == 0 ? 0 : relative.Count(character => character == '\\') + 1;
            start = depth * Shape.DeepBatch(options);
            end = Math.Min(options.Count, start + Shape.DeepBatch(options));
            if (end < options.Count)
                results.Add(new($"d{depth:D3}", DirectoryStamp));
        }
        else
        {
            start = 0;
            end = options.Count;
        }

        for (var index = start; index < end; index++)
        {
            if ((index & 255) == 0)
                cancellationToken.ThrowIfCancellationRequested();
            if (root == Backup && Shape.BackupMissing(index, options))
                continue;
            results.Add(new(Shape.Name(index), Stamp(root, index)));
        }
        return new(results, false);
    }

    public FileStamp ReadStamp(Endpoint root, string relative) => Stamp(root, int.Parse(RelativePath.Name(relative).AsSpan(5, 8)));

    public byte[] Hash(Endpoint root, string relative, FileStamp expected, OperationControl control, Action<int>? bytes = null) =>
        throw new InvalidOperationException("Synthetic metadata has no file contents. Use --real to benchmark hashing.");

    private FileStamp Stamp(Endpoint root, int index)
    {
        var size = SimulatedSizes[index % SimulatedSizes.Length];
        return new(size, Timestamp - (root == Backup && Shape.BackupOlder(index, options.Changed) ? TimeSpan.TicksPerHour : 0), FileAttributes.Normal);
    }
}

internal sealed class PhysicalData : IDisposable
{
    private readonly string root;

    private PhysicalData(string root, WindowsFileSystem disk, Endpoint original, Endpoint backup, LocalState state,
        DateTime reference)
    {
        this.root = root;
        FileSystem = disk;
        Original = original;
        Backup = backup;
        State = state;
        Reference = reference;
    }

    public WindowsFileSystem FileSystem { get; }
    public Endpoint Original { get; }
    public Endpoint Backup { get; }
    public LocalState State { get; }
    public DateTime Reference { get; }

    public static byte[] Payload(Options options)
    {
        var data = new byte[checked(options.PayloadKiB * 1024)];
        new Random(416).NextBytes(data);
        return data;
    }

    public static PhysicalData Create(Options options)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"CopyKeel-benchmark-{Guid.NewGuid():N}");
        var original = System.IO.Path.Combine(root, "Original");
        var target = System.IO.Path.Combine(root, "Backup");
        Directory.CreateDirectory(original);
        Directory.CreateDirectory(target);
        var previous = "";
        var originalFolder = original;
        var targetFolder = target;
        var data = Payload(options);
        var reference = DateTime.UtcNow.AddDays(-1);
        try
        {
            for (var index = 0; index < options.Count; index++)
            {
                var folder = Shape.Folder(index, options);
                if (folder != previous)
                {
                    originalFolder = System.IO.Path.Combine(original, folder);
                    targetFolder = System.IO.Path.Combine(target, folder);
                    Directory.CreateDirectory(originalFolder);
                    Directory.CreateDirectory(targetFolder);
                    previous = folder;
                }
                var left = System.IO.Path.Combine(originalFolder, Shape.Name(index));
                var right = System.IO.Path.Combine(targetFolder, Shape.Name(index));
                var verified = options.CopyKind == "verified";
                var length = verified ? data.Length : data.Length * (index % 8) / 7;
                File.WriteAllBytes(left, data.AsSpan(0, length));
                File.SetLastWriteTimeUtc(left, reference);
                if (!Shape.BackupMissing(index, options))
                {
                    var changed = Shape.BackupOlder(index, options.Changed);
                    if (verified && changed)
                        data[0] ^= 1;
                    File.WriteAllBytes(right, data.AsSpan(0, changed && !verified ? length / 2 : length));
                    if (verified && changed)
                        data[0] ^= 1;
                    File.SetLastWriteTimeUtc(right, changed ? reference.AddDays(-2) : reference);
                }
            }
            if (options.LargeMiB > 0)
            {
                var blocks = new byte[1 << 20];
                new Random(802).NextBytes(blocks);
                using var stream = File.Create(System.IO.Path.Combine(original, "large.bin"));
                for (var index = 0; index < options.LargeMiB; index++)
                    stream.Write(blocks);
                if (options.CopyKind == "replace")
                {
                    var prior = System.IO.Path.Combine(target, "large.bin");
                    File.WriteAllText(prior, "previous");
                    File.SetLastWriteTimeUtc(prior, reference);
                }
            }
            var disk = new WindowsFileSystem();
            return new(root, disk, disk.Identify(original), disk.Identify(target),
                new LocalState(System.IO.Path.Combine(root, "State")), reference);
        }
        catch
        {
            Directory.Delete(root, recursive: true);
            throw;
        }
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
