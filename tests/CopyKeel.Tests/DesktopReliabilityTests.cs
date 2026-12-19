using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using CopyKeel.App;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public Task Insufficient_space_reaches_the_disabled_plan_in_apply_and_fresh_backup() => Scenario(async test =>
    {
        var disk = new WindowsFileSystem();
        var original = disk.Identify(test.Source);
        var backup = disk.Identify(test.Target);
        var free = disk.Details(backup).AvailableBytes;
        // A sparse fixture has a large logical length without consuming the free space.
        using (var folder = WindowsFileSystem.Pin(original))
        using (var file = WindowsFileSystem.OpenFile(folder, "big", WindowsNative.GenericRead | WindowsNative.GenericWrite,
            FileShare.Read, WindowsNative.CreateNew)!)
        {
            WindowsNative.SetSparse(file);
            using var stream = new FileStream(file, FileAccess.Write);
            stream.SetLength(free + (1L << 30));
        }
        var model = test.Model;
        model.OriginalPath = test.Source;
        model.BackupPath = test.Target;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Count == 1);
        await DriveDialogs(Application.Current, model, "Apply", ("PlanReview", CheckSpace));
        await WaitFor(() => model.Idle);
        Assert.False(model.IsApplied);
        model.RunCommand("DryRun");
        await WaitFor(() => model.Idle && model.ResultTab == 1);
        Assert.NotEmpty(model.Issues);
        await DriveDialogs(Application.Current, model, "FreshBackup",
            ("FreshBackup", dialog =>
            {
                ById<TextBox>(dialog, "FreshOriginal").Text = Path.Combine(test.Source, "big");
                ById<TextBox>(dialog, "FreshParent").Text = test.Target;
                Click(ById<Button>(dialog, "PrepareFresh"));
            }), ("PlanReview", CheckSpace));
        Assert.Empty(Directory.GetFileSystemEntries(test.Target));

        static void CheckSpace(Window dialog)
        {
            Assert.False(ById<Button>(dialog, "ApprovePlan").IsEnabled);
            Assert.True(ById<TextBlock>(dialog, "InsufficientSpace").IsVisible);
            var text = ById<TextBlock>(dialog, "PlanSpace").Text;
            Assert.Contains("Space needed", text);
            Assert.Contains("Available", text);
            Assert.DoesNotContain("Unknown", text);
        }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Type_conflict_prioritizes_review_and_never_suggests_an_unavailable_scan(bool sourceFolder) => Scenario(async test =>
    {
        Directory.CreateDirectory(Path.Combine(sourceFolder ? test.Source : test.Target, "name"));
        File.WriteAllText(Path.Combine(sourceFolder ? test.Target : test.Source, "name"), "data");
        var model = test.Model;
        model.OriginalPath = test.Source;
        model.BackupPath = test.Target;
        model.RunCommand("Compare");
        await WaitFor(() => model.Idle && model.Rows.Count == 1);
        var row = Assert.Single(model.Rows);
        model.Highlight([row]);
        Assert.Equal("Conflict", row.Status);
        Assert.Equal("Review", row.Action);
        Assert.Contains("file and a folder", row.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.False(model.ShowPrepare);
        foreach (var key in new[] { "Prepare", "Immediate", "Extend", "Recursive", "Verify", "Apply" })
            Assert.False(model.Commands[key].CanExecute(null));
        await DriveDialogs(Application.Current, model, "ReviewIssue", ("ReviewItem", dialog => dialog.Close()));
    });

    [Theory]
    [InlineData("FAT32")]
    [InlineData("exFAT")]
    public Task Restricted_backup_allows_read_only_verification_via_desktop_commands(string format) => Scenario(async test =>
    {
        var model = test.Model;
        var disk = new WindowsFileSystem();
        var source = disk.Identify(test.Source);
        var backup = disk.Identify(test.Target);
        var restricted = backup with { Volume = backup.Volume with { FileSystem = format } };
        foreach (var name in new[] { "same", "diff" })
        {
            File.WriteAllText(Path.Combine(test.Source, name), "left");
            var file = Path.Combine(test.Target, name);
            File.WriteAllText(file, name == "same" ? "left" : "kept");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));
        }
        // Present a simulated removable filesystem to classification and planning.
        // Actual reads still validate the real disposable NTFS root and parents.
        var service = new ComparisonService(new TestFormatDisk(disk, backup));
        var session = service.Compare(source, restricted, new(), new(CancellationToken.None), new());
        SessionField(model) = session;
        ServiceField(model) = service;
        await RefreshRowsForTest(model, true, true);
        Assert.All(model.Rows, row => Assert.Equal(ProposedAction.Block, row.Entry.Result.Action));
        model.Highlight(model.Rows);
        Assert.True(model.Commands["Verify"].CanExecute(null));
        var revision = session.Revision;
        model.RunCommand("Verify");
        await WaitFor(() => model.Idle && model.Rows.All(row => row.Revision > revision));
        Assert.Equal(ComparisonStatus.ContentIdentical, model.Rows.Single(row => row.Name == "same").Entry.Result.Status);
        var conflict = model.Rows.Single(row => row.Name == "diff").Entry;
        Assert.Equal(ProposedAction.Block, conflict.Result.Action);
        Assert.Equal(VerificationState.Sha256Different, conflict.Result.Verification);
        Assert.False(model.Commands["Apply"].CanExecute(null));
        Assert.Empty(PlanBuilder.Build(session, Guid.NewGuid(), new(), 4096).Operations);
        Assert.Equal("kept", File.ReadAllText(Path.Combine(test.Target, "diff")));
    });

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "session")]
    private static extern ref ComparisonSession? SessionField(MainViewModel model);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "comparisonService")]
    private static extern ref ComparisonService ServiceField(MainViewModel model);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RefreshRows")]
    private static extern Task RefreshRowsForTest(MainViewModel model, bool resetPage, bool counts);

    private sealed class TestFormatDisk(WindowsFileSystem disk, Endpoint backup) : IScanFileSystem
    {
        private Endpoint Real(Endpoint root) => root.DisplayPath == backup.DisplayPath ? backup : root;
        public DirectoryListing List(Endpoint root, string relative, CancellationToken cancellationToken) =>
            disk.List(Real(root), relative, cancellationToken);
        public FileStamp ReadStamp(Endpoint root, string relative) => disk.ReadStamp(Real(root), relative);
        public FileStamp ReadStamp(Endpoint root, string relative, DirectoryIdentity? parent) =>
            disk.ReadStamp(Real(root), relative, parent);
        public byte[] Hash(Endpoint root, string relative, FileStamp stamp, OperationControl control, Action<int>? bytes) =>
            disk.Hash(Real(root), relative, stamp, control, bytes);
        public byte[] Hash(Endpoint root, string relative, FileStamp stamp, DirectoryIdentity? parent, OperationControl control, Action<int>? bytes) =>
            disk.Hash(Real(root), relative, stamp, parent, control, bytes);
    }
}
