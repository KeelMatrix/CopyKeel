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
        Assert.Equal(2, session.Summarize().NewLinks);
        var advisories = new FileAdvisories(disk).Analyze(session, duplicates: true, confirmRenames: true, control, new());
        Assert.Empty(advisories.Errors);
        Assert.Empty(advisories.Groups);
        Assert.DoesNotContain(session.Traverse(), id => session.Get(id).Name == "outside.txt");
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { Verification = VerificationMode.Sha256 }, 4096);
        var report = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));

        Assert.Equal(@"..\Outside", new DirectoryInfo(Path.Combine(backup.DisplayPath, "lib64")).LinkTarget);
        Assert.Equal(Link(original, "lib64"), Link(backup, "lib64"));
        Assert.Equal(Link(original, "python"), Link(backup, "python"));
        Assert.Empty(File.ReadAllBytes(Path.Combine(backup.DisplayPath, "empty")));
        Assert.Equal("outside the approved tree", File.ReadAllText(Path.Combine(outside, "outside.txt")));
        var checkedLinks = Compare(original, backup);
        Assert.Equal(2, checkedLinks.Summarize()[ComparisonStatus.MatchingLink]);
        Assert.Equal(1, checkedLinks.Summarize().Unchanged);
        Assert.All(checkedLinks.Traverse().Select(checkedLinks.Get).Where(item => item.Original?.Link is not null),
            item => Assert.Equal(VerificationState.LinkMatch, item.Result.Verification));
        ReportWriter.Comparison(backup, "links.csv", ReportFormat.Csv, checkedLinks, CancellationToken.None);
        var export = File.ReadAllText(Path.Combine(backup.DisplayPath, "links.csv"));
        Assert.Contains("MatchingLink", export, StringComparison.Ordinal);
        Assert.Contains("LinkMatch", export, StringComparison.Ordinal);
        Assert.DoesNotContain(export.Split('\n'), row => row.Contains("MatchingLink", StringComparison.Ordinal) &&
            row.Contains("Sha256", StringComparison.Ordinal));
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
    public void Existing_folder_is_kept_beside_the_link_after_approval()
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "lib64", SymbolicLinkStamp.WindowsTag, "lib", directory: true);
        var occupying = Directory.CreateDirectory(Path.Combine(backup.DisplayPath, "lib64")).FullName;
        File.WriteAllText(Path.Combine(occupying, "keep.txt"), "keep this folder");

        var session = Compare(original, backup);
        var id = Assert.Single(session.Traverse());
        var item = session.Get(id);
        Assert.True(item.KeepsBoth);
        Assert.False(item.IsDirectory);
        Assert.Null(ComparisonIssue.For(item));
        Assert.Equal(ComparisonTone.Yellow, ComparisonBanner.FromSummary(session.Summarize()).Tone);
        Assert.Contains("Resolve link (1)", ComparisonBanner.FromSummary(session.Summarize()).Detail);
        session.Select([id], false);
        Assert.Empty(PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations);
        session.Select([id], true);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var kept = Assert.Single(plan.Operations).Keep!;
        var moved = Path.Combine(backup.DisplayPath, KeptBackup.Name("lib64", kept.Id));
        var engine = new CopyEngine(disk, state.Recovery);
        Assert.True(engine.DryRun(plan, control, new(plan)).Successful);
        Assert.True(File.Exists(Path.Combine(occupying, "keep.txt")));
        Assert.False(Directory.Exists(moved));
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal("lib", new DirectoryInfo(occupying).LinkTarget);
        Assert.Equal("keep this folder", File.ReadAllText(Path.Combine(moved, "keep.txt")));
        Assert.Empty(PlanBuilder.Build(Compare(original, backup), Guid.NewGuid(), new(), 4096).Operations);
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Different_link_or_regular_file_is_preserved_without_following_it(bool otherLink)
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "python", SymbolicLinkStamp.WslTag, "/usr/bin/python3");
        if (otherLink)
            GiveLink(backup, "python", SymbolicLinkStamp.WslTag, "/usr/bin/python2");
        else
            File.WriteAllText(Path.Combine(backup.DisplayPath, "python"), "saved data");
        var old = otherLink ? Link(backup, "python") : null;
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { PreserveVersions = true }, 4096);
        var saved = KeptBackup.Name("python", Assert.Single(plan.Operations).Keep!.Id);
        var result = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(result.Successful, string.Join(Environment.NewLine, result.Issues));
        Assert.Equal(Link(original, "python"), Link(backup, "python"));
        if (otherLink)
            Assert.Equal(old, Link(backup, saved));
        else
            Assert.Equal("saved data", File.ReadAllText(Path.Combine(backup.DisplayPath, saved)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Approved_link_replacement_removes_old_item_without_traversing_links(bool directory)
    {
        var (original, backup, state) = Prepare();
        var outside = Directory.CreateDirectory(Path.Combine(root, "Outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "untouched.txt"), "keep");
        var old = Path.Combine(backup.DisplayPath, "item");
        GiveLink(original, "item", SymbolicLinkStamp.WindowsTag, "target", directory);
        if (directory)
        {
            var child = Directory.CreateDirectory(Path.Combine(old, "nested")).FullName;
            for (var i = 0; i < 80; i++)
                File.WriteAllText(Path.Combine(child, $"file-{i}.txt"), "old");
            GiveLink(disk.Identify(old), "outside", SymbolicLinkStamp.WindowsTag, @"..\..\Outside", directory: true);
        }
        else
            File.WriteAllText(old, "old");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).WithLinkConflictRemoval(true);
        var saved = Path.Combine(backup.DisplayPath, KeptBackup.Name("item", Assert.Single(plan.Operations).Keep!.Id));
        var engine = new CopyEngine(disk, state.Recovery);
        Assert.True(engine.DryRun(plan, control, new(plan)).Successful);
        Assert.True(directory ? Directory.Exists(old) : File.Exists(old));
        var result = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.True(result.Successful, string.Join(Environment.NewLine, result.Issues));
        Assert.Equal(Link(original, "item"), Link(backup, "item"));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(backup.DisplayPath), path => path == saved);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "untouched.txt")));
        Assert.Empty(state.Recovery.Review());
        Assert.Equal(1, Compare(original, backup).Summarize()[ComparisonStatus.MatchingLink]);
    }

    [Fact]
    public void Cleanup_failure_leaves_installed_link_and_reports_remaining_old_item()
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "item", SymbolicLinkStamp.WslTag, "/usr/bin/python");
        File.WriteAllText(Path.Combine(backup.DisplayPath, "item"), "old");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).WithLinkConflictRemoval(true);
        var saved = Path.Combine(backup.DisplayPath, KeptBackup.Name("item", Assert.Single(plan.Operations).Keep!.Id));
        var engine = new CopyEngine(disk, state.Recovery)
        {
            Checkpoint = (stage, _) =>
            {
                if (stage == CopyCheckpoint.BeforePreservedRemoval)
                    File.WriteAllText(saved, "changed");
            }
        };
        var report = engine.Execute(plan.Approve(session), control, new(plan));
        Assert.Equal(RunStatus.CompletedCleanupPending, Assert.Single(report.Results));
        Assert.False(report.IsRetryable(0));
        Assert.Equal("changed", File.ReadAllText(saved));
        Assert.Equal(Link(original, "item"), Link(backup, "item"));
        Assert.Empty(state.Recovery.Review());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Interruption_keeps_the_folder_and_recovers_the_correct_name(bool installed)
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "lib64", SymbolicLinkStamp.WindowsTag, "lib", directory: true);
        var folder = Directory.CreateDirectory(Path.Combine(backup.DisplayPath, "lib64")).FullName;
        File.WriteAllText(Path.Combine(folder, "keep.txt"), "safe");
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).WithLinkConflictRemoval(true);
        var saved = KeptBackup.Name("lib64", Assert.Single(plan.Operations).Keep!.Id);
        var engine = new CopyEngine(disk, state.Recovery)
        {
            Checkpoint = (stage, _) =>
            {
                if (stage == (installed ? CopyCheckpoint.Renamed : CopyCheckpoint.PreviousMoved))
                    throw new InvalidOperationException("Simulated interruption.");
            }
        };
        Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        var recovery = state.Recovery.Reconcile();
        Assert.True(recovery.Resolved == 1, string.Join(Environment.NewLine, recovery.Warnings));
        Assert.Equal("safe", File.ReadAllText(Path.Combine(backup.DisplayPath, installed ? saved : "lib64", "keep.txt")));
        Assert.Equal(installed ? "lib" : null, new DirectoryInfo(folder).LinkTarget);
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Change_to_either_destination_prevents_rename(bool siblingAppeared)
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "lib64", SymbolicLinkStamp.WindowsTag, "lib", directory: true);
        var folder = Directory.CreateDirectory(Path.Combine(backup.DisplayPath, "lib64"));
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var saved = Path.Combine(backup.DisplayPath, KeptBackup.Name("lib64", Assert.Single(plan.Operations).Keep!.Id));
        if (siblingAppeared)
            File.WriteAllText(saved, "occupied");
        else
        {
            var modified = folder.LastWriteTimeUtc;
            Directory.Move(folder.FullName, Path.Combine(backup.DisplayPath, "moved"));
            Directory.CreateDirectory(folder.FullName).LastWriteTimeUtc = modified;
        }
        var engine = new CopyEngine(disk, state.Recovery);
        Assert.False(engine.DryRun(plan, control, new(plan)).Successful);
        Assert.False(engine.Execute(plan.Approve(session), control, new(plan)).Successful);
        Assert.True(Directory.Exists(folder.FullName));
        Assert.Null(new DirectoryInfo(folder.FullName).LinkTarget);
        if (siblingAppeared)
            Assert.Equal("occupied", File.ReadAllText(saved));
        Assert.Empty(state.Recovery.Reconcile().Warnings);
    }

    [Fact]
    public void Multi_worker_backup_keeps_all_existing_items_in_one_approved_plan()
    {
        var (original, backup, state) = Prepare();
        for (var i = 0; i < 27; i++)
        {
            var name = $"link-{i}";
            var target = Path.Combine(backup.DisplayPath, name);
            if (i % 2 == 0)
            {
                GiveLink(original, name, SymbolicLinkStamp.WindowsTag, "lib", directory: true);
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "contents"), name);
            }
            else
            {
                GiveLink(original, name, SymbolicLinkStamp.WslTag, "/usr/bin/python3");
                File.WriteAllText(target, name);
                File.SetCreationTimeUtc(target, DateTime.UtcNow.AddYears(-1));
            }
        }
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new() { Workers = 4 }, 4096);
        Assert.Equal(27, plan.Operations.Length);
        Assert.Equal(27, plan.Summary.Links);
        Assert.Equal(27, plan.Summary.LinkConflicts);
        Assert.Equal(0, plan.Summary.Replacements);
        var destructive = plan.WithLinkConflictRemoval(true);
        Assert.Equal(Enumerable.Range(0, 27), destructive.Summary.LinkIndexes);
        var retry = PlanBuilder.Retry(destructive, new HashSet<int> { 12 }, 4096);
        Assert.False(Assert.Single(retry.Operations).Keep!.RemoveAfterInstall);
        Assert.Equal(0, Assert.Single(retry.Summary.LinkIndexes));
        Assert.True(destructive.Operations[12].Keep!.RemoveAfterInstall);
        var report = new CopyEngine(disk, state.Recovery).Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues.Where(issue => !issue.Warning)));
        foreach (var operation in plan.Operations)
        {
            var name = operation.RelativePath;
            Assert.Equal(Link(original, name), Link(backup, name));
            var kept = Path.Combine(backup.DisplayPath, KeptBackup.Name(name, operation.Keep!.Id));
            Assert.Equal(name, File.ReadAllText(operation.Original.IsDirectoryObject ? Path.Combine(kept, "contents") : kept));
        }
        Assert.Empty(state.Recovery.Review());
        Assert.Equal(27, Compare(original, backup).Summarize()[ComparisonStatus.MatchingLink]);
    }

    [Fact]
    public void Interrupted_install_keeps_changed_backup_folder_for_review()
    {
        var (original, backup, state) = Prepare();
        GiveLink(original, "lib64", SymbolicLinkStamp.WindowsTag, "lib", directory: true);
        Directory.CreateDirectory(Path.Combine(backup.DisplayPath, "lib64"));
        var session = Compare(original, backup);
        var plan = PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096);
        var saved = Path.Combine(backup.DisplayPath, KeptBackup.Name("lib64", Assert.Single(plan.Operations).Keep!.Id));
        var engine = new CopyEngine(disk, state.Recovery)
        {
            Checkpoint = (stage, _) =>
            {
                if (stage == CopyCheckpoint.InstalledRecorded)
                    throw new InvalidOperationException("Simulated interruption.");
            }
        };
        Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        File.WriteAllText(Path.Combine(saved, "extra.txt"), "keep");
        Directory.SetLastWriteTimeUtc(saved, DateTime.UtcNow.AddDays(-1));
        Assert.Single(state.Recovery.Reconcile().Warnings);
        var review = Assert.Single(state.Recovery.Review());
        Assert.EndsWith(Path.GetFileName(saved), review.Previous.Location);
        Assert.DoesNotContain(RecoveryReviewAction.Complete, review.AvailableActions);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(saved, "extra.txt")));
        Assert.Equal(Link(original, "lib64"), Link(backup, "lib64"));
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

    internal static void GiveLink(Endpoint root, string name, uint tag, string target, bool directory = false)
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
