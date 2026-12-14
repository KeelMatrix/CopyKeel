using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class ParentIdentityTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"CopyKeel-parent-{Guid.NewGuid():N}");
    private readonly WindowsFileSystem disk = new();
    private readonly OperationControl control = new(CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replaced_ordinary_parent_blocks_the_approved_copy(bool replaceOriginal)
    {
        var (source, backup, engine) = Prepare(createBackupFolder: true);
        var plan = Compare(source, backup, out var session);
        var leaf = Path.Combine(replaceOriginal ? source.DisplayPath : backup.DisplayPath, "folder");
        Directory.Move(leaf, leaf + "-old");
        Directory.CreateDirectory(leaf);
        if (replaceOriginal)
            File.Move(Path.Combine(leaf + "-old", "data.txt"), Path.Combine(leaf, "data.txt"));
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.False(report.Successful);
        Assert.Contains(report.Issues, issue => issue.Message.Contains("approved directory was replaced", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(Path.Combine(backup.DisplayPath, "folder", "data.txt")));
    }

    [Fact]
    public void Directory_substituted_between_creation_and_child_copy_is_blocked()
    {
        var (source, backup, _) = Prepare(createBackupFolder: false);
        var folder = Path.Combine(backup.DisplayPath, "folder");
        var engine = new CopyEngine(disk, new LocalState(Path.Combine(root, "state")).Recovery)
        {
            Checkpoint = (phase, path) =>
            {
                if (phase == CopyCheckpoint.DirectoryCreated && path == "folder")
                {
                    Directory.Move(folder, folder + "-old");
                    Directory.CreateDirectory(folder);
                }
            }
        };
        var plan = Compare(source, backup, out var session);
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.False(report.Successful);
        Assert.Contains(report.Issues, issue => issue.Message.Contains("approved directory was replaced", StringComparison.OrdinalIgnoreCase));
        Assert.False(File.Exists(Path.Combine(folder, "data.txt")));
    }

    [Fact]
    public void Ordinary_destination_parent_cannot_be_moved_during_the_transfer()
    {
        var (source, backup, _) = Prepare(createBackupFolder: true);
        var folder = Path.Combine(backup.DisplayPath, "folder");
        File.WriteAllBytes(Path.Combine(source.DisplayPath, "folder", "data.txt"), new byte[4 << 20]);
        var tested = false;
        var engine = new CopyEngine(disk, new LocalState(Path.Combine(root, "state")).Recovery)
        {
            Checkpoint = (phase, _) =>
            {
                if (phase == CopyCheckpoint.Copying && !tested)
                {
                    Assert.ThrowsAny<IOException>(() => Directory.Move(folder, folder + "-old"));
                    tested = true;
                }
            }
        };
        var plan = Compare(source, backup, out var session);
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.True(tested);
        Assert.True(report.Successful, string.Join("\n", report.Issues));
        Assert.Equal(4 << 20, new FileInfo(Path.Combine(folder, "data.txt")).Length);
    }

    [Fact]
    public void Retry_keeps_the_identity_of_a_parent_created_by_the_first_run()
    {
        var (source, backup, _) = Prepare(createBackupFolder: false);
        var plan = Compare(source, backup, out _);
        var fileIndex = Enumerable.Range(0, plan.Operations.Length).Single(index =>
            plan.Operations[index].Type == OperationType.CopyFile);
        var parentIndex = plan.Operations[fileIndex].ParentOperation;
        var identity = new DirectoryIdentity(123, 456);
        var retry = PlanBuilder.Retry(plan, new HashSet<int> { fileIndex }, 4096,
            new Dictionary<int, DirectoryIdentity> { [parentIndex] = identity });
        Assert.Equal(identity, Assert.Single(retry.Operations).BackupParent);
        Assert.Throws<StaleDataException>(() => PlanBuilder.Retry(plan, new HashSet<int> { fileIndex }, 4096));
    }

    [Fact]
    public void Export_entry_points_refuse_writes_under_the_original()
    {
        var (source, backup, engine) = Prepare(createBackupFolder: true);
        var plan = Compare(source, backup, out var session);
        var sub = disk.Identify(Path.Combine(source.DisplayPath, "folder"));
        Assert.Throws<SafetyException>(() =>
            ReportWriter.Comparison(sub, "new.csv", ReportFormat.Csv, session, CancellationToken.None));
        var report = engine.DryRun(plan, control, new());
        Assert.Throws<SafetyException>(() =>
            ReportWriter.Run(sub, "new.json", ReportFormat.Json, report, CancellationToken.None));
        Assert.Throws<SafetyException>(() =>
            LocalState.Export(Path.Combine(sub.DisplayPath, "profile.json"), new Profile
            {
                Name = "Fixture",
                OriginalPath = source.DisplayPath,
                Destination = backup.Binding
            }));
        Assert.Equal("data.txt", Path.GetFileName(Assert.Single(Directory.EnumerateFiles(sub.DisplayPath))));
    }

    [Fact]
    public void New_ntfs_copy_preserves_read_only_attribute()
    {
        var (source, backup, engine) = Prepare(createBackupFolder: true);
        var original = Path.Combine(source.DisplayPath, "folder", "data.txt");
        var final = Path.Combine(backup.DisplayPath, "folder", "data.txt");
        File.SetAttributes(original, File.GetAttributes(original) | FileAttributes.ReadOnly);
        try
        {
            var plan = Compare(source, backup, out var session);
            var report = engine.Execute(plan.Approve(session), control, new(plan));
            Assert.True(report.Successful, string.Join("\n", report.Issues));
            Assert.True(File.GetAttributes(final).HasFlag(FileAttributes.ReadOnly));
        }
        finally
        {
            File.SetAttributes(original, FileAttributes.Normal);
            if (File.Exists(final))
                File.SetAttributes(final, FileAttributes.Normal);
        }
    }

    private (Endpoint Source, Endpoint Backup, CopyEngine Engine) Prepare(bool createBackupFolder)
    {
        var source = Path.Combine(root, "Original");
        var backup = Path.Combine(root, "Backup");
        Directory.CreateDirectory(Path.Combine(source, "folder"));
        Directory.CreateDirectory(createBackupFolder ? Path.Combine(backup, "folder") : backup);
        File.WriteAllText(Path.Combine(source, "folder", "data.txt"), "fixture");
        var state = new LocalState(Path.Combine(root, "state"));
        return (disk.Identify(source), disk.Identify(backup), new CopyEngine(disk, state.Recovery));
    }

    private SyncPlan Compare(Endpoint source, Endpoint backup, out ComparisonSession session)
    {
        session = new ComparisonService(disk).Compare(source, backup, new() { Depth = null }, control, new());
        return PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }
}
