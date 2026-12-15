using System.Buffers.Binary;
using System.Text;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class SymbolicLinkTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"CopyKeel-links-{Guid.NewGuid():N}");
    private readonly WindowsFileSystem disk = new();
    private readonly OperationControl control = new(CancellationToken.None);

    [Fact]
    public void Copy_preserves_windows_and_linux_links_and_copies_empty_regular_files()
    {
        var (original, backup, state) = Prepare();
        var outside = Directory.CreateDirectory(Path.Combine(root, "Outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "outside.txt"), "outside the approved tree");
        GiveLink(original, "lib64", SymbolicLinkStamp.WindowsTag, @"..\Outside", directory: true);
        GiveLink(original, "python", SymbolicLinkStamp.WslTag, "/usr/bin/python3");
        File.WriteAllBytes(Path.Combine(original.DisplayPath, "empty"), []);

        var session = Compare(original, backup);
        Assert.Equal(3, session.Summarize()[ComparisonStatus.New]);
        Assert.DoesNotContain(session.Traverse(), id => session.Get(id).Name == "outside.txt");
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { Verification = VerificationMode.Sha256 }, 4096);
        var report = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));

        Assert.Equal(@"..\Outside", new DirectoryInfo(Path.Combine(backup.DisplayPath, "lib64")).LinkTarget);
        Assert.Equal(Link(original, "lib64"), Link(backup, "lib64"));
        Assert.Equal(Link(original, "python"), Link(backup, "python"));
        Assert.Empty(File.ReadAllBytes(Path.Combine(backup.DisplayPath, "empty")));
        Assert.Equal("outside the approved tree", File.ReadAllText(Path.Combine(outside, "outside.txt")));
        Assert.Equal(3, Compare(original, backup).Summarize()[ComparisonStatus.ContentIdentical]);
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Link_recovery_verifies_the_installed_target(bool changeTarget)
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "python", SymbolicLinkStamp.WslTag, "/usr/bin/python3");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var engine = new CopyEngine(disk, state.Recovery)
        {
            Checkpoint = (stage, _) =>
            {
                if (stage == CopyCheckpoint.Renamed)
                    throw new InvalidOperationException("Simulated interruption.");
            }
        };
        Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        if (changeTarget)
        {
            using var parent = WindowsFileSystem.Pin(backup);
            using var link = WindowsNative.OpenChild(parent.Handle, "python",
                WindowsNative.GenericRead | WindowsNative.GenericWrite, FileShare.Read)!;
            WindowsNative.WriteLink(link, LinkBytes(SymbolicLinkStamp.WslTag, "/usr/bin/python9"));
        }
        var recovery = state.Recovery.Reconcile();
        Assert.Equal(changeTarget ? 0 : 1, recovery.Resolved);
        Assert.Equal(changeTarget ? 1 : 0, recovery.Warnings.Count);
        if (changeTarget)
            Assert.NotEqual(Link(original, "python"), Link(backup, "python"));
        else
            Assert.Equal(Link(original, "python"), Link(backup, "python"));
    }

    [Fact]
    public void An_existing_backup_folder_is_kept_and_the_link_can_be_copied_after_moving_it()
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "lib64", SymbolicLinkStamp.WindowsTag, "lib", directory: true);
        var occupying = Directory.CreateDirectory(Path.Combine(backup.DisplayPath, "lib64")).FullName;
        File.WriteAllText(Path.Combine(occupying, "keep.txt"), "keep this folder");

        var session = Compare(original, backup);
        var conflict = session.Get(Assert.Single(session.Traverse()));
        Assert.Equal(ProposedAction.Block, conflict.Result.Action);
        Assert.Contains("rename or move", ComparisonIssue.For(conflict)!.NextStep, StringComparison.Ordinal);
        Assert.Empty(PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations);

        var moved = Path.Combine(backup.DisplayPath, "old-lib64");
        Directory.Move(occupying, moved);
        session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        Assert.True(new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan)).Successful);
        Assert.Equal("lib", new DirectoryInfo(occupying).LinkTarget);
        Assert.Equal("keep this folder", File.ReadAllText(Path.Combine(moved, "keep.txt")));
    }

    private (Endpoint Original, Endpoint Backup, LocalState State) Prepare()
    {
        var original = Directory.CreateDirectory(Path.Combine(root, "Original")).FullName;
        var backup = Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName;
        return (disk.Identify(original), disk.Identify(backup), new(Path.Combine(root, "State")));
    }

    private ComparisonSession Compare(Endpoint original, Endpoint backup) =>
        new ComparisonService(disk).Compare(original, backup, new() { Mode = ComparisonMode.Strict }, control, new());

    private static SymbolicLinkStamp Link(Endpoint root, string name)
    {
        using var parent = WindowsFileSystem.Pin(root);
        using var handle = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.ReadAttributes, FileShare.Read)!;
        return WindowsNative.ReadLink(handle)!.Value.Stamp;
    }

    private static void GiveLink(Endpoint root, string name, uint tag, string target, bool directory = false)
    {
        using var parent = WindowsFileSystem.Pin(root);
        using var handle = WindowsNative.OpenChild(parent.Handle, name, WindowsNative.GenericRead | WindowsNative.GenericWrite,
            FileShare.Read, WindowsNative.CreateNew, directory)!;
        WindowsNative.WriteLink(handle, LinkBytes(tag, target));
    }

    private static byte[] LinkBytes(uint tag, string target)
    {
        var windows = tag == SymbolicLinkStamp.WindowsTag;
        var name = windows ? Encoding.Unicode.GetBytes(target) : Encoding.UTF8.GetBytes(target);
        var result = new byte[8 + (windows ? 12 + name.Length * 2 : 4 + name.Length)];
        BinaryPrimitives.WriteUInt32LittleEndian(result, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4), (ushort)(result.Length - 8));
        if (windows)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(8), (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(10), (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14), (ushort)name.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16), 1);
            name.CopyTo(result, 20);
            name.CopyTo(result, 20 + name.Length);
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), 2);
            name.CopyTo(result, 12);
        }
        return result;
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
