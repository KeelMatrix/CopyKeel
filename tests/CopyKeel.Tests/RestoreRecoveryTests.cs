using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed partial class RestoreIoTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_competing_file_survives_even_if_created_at_the_final_installation_boundary(bool afterStaging)
    {
        File.WriteAllText(From("race"), "backup");
        var session = Compare();
        var plan = Build(session);
        if (!afterStaging)
            File.WriteAllText(To("race"), "concurrent edit");
        var report = Run(session, plan, Engine((stage, path) =>
        {
            if (stage == CopyCheckpoint.Prepared)
                File.WriteAllText(To(path), "concurrent edit");
        }));
        Assert.Equal("concurrent edit", File.ReadAllText(To("race")));
        Assert.Equal("backup", File.ReadAllText(From("race")));
        Assert.Equal(RunStatus.RecompareRequired, Assert.Single(report.Results));
        Assert.Equal("race", Assert.Single(report.Issues).Path);
        Assert.Single(Directory.GetFileSystemEntries(target.DisplayPath));
        Assert.Empty(state.Recovery.Review());
    }

    [Fact]
    public void Retry_only_unfinished_work_under_the_exact_parent_created_before_a_lock_failure()
    {
        Folder(@"Backup\Album");
        File.WriteAllText(From(@"Album\first"), "success");
        File.WriteAllText(From(@"Album\second"), "locked");
        var session = Compare();
        var plan = Build(session);
        RunReport report;
        using (File.Open(From(@"Album\second"), FileMode.Open, FileAccess.Read, FileShare.None))
            report = Run(session, plan);
        Assert.True(Engine().CanRetry(report));
        var completed = disk.Probe(target, @"Album\first", control);
        Assert.NotNull(completed);
        Assert.False(File.Exists(To(@"Album\second")));
        var pending = Enumerable.Range(0, report.Results.Length).Where(report.IsRetryable).ToHashSet();
        var retry = PlanBuilder.Retry(plan, pending, 4096, report.CreatedDirectories);
        Assert.Equal(@"Album\second", Assert.Single(retry.Operations).RelativePath);
        Assert.Equal(RestoreMode.MissingOnly, retry.Restore);
        Succeeded(Run(session, retry));
        Assert.Equal(completed, disk.Probe(target, @"Album\first", control));
        Assert.Equal("locked", File.ReadAllText(To(@"Album\second")));
    }

    [Fact]
    public void Permission_denial_does_not_write_outside_the_restore_root_or_lose_the_backup()
    {
        File.WriteAllText(From("file"), "backup");
        var session = Compare();
        var plan = Build(session);
        using var currentUser = WindowsIdentity.GetCurrent();
        var folder = new DirectoryInfo(target.DisplayPath);
        var security = folder.GetAccessControl(AccessControlSections.Access);
        var denial = new FileSystemAccessRule(currentUser.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        security.AddAccessRule(denial);
        try
        {
            folder.SetAccessControl(security);
            var result = Run(session, plan);
            Assert.False(result.Successful);
            Assert.Contains(result.Issues, issue => issue.Path == "file");
            Assert.Empty(Directory.GetFileSystemEntries(target.DisplayPath));
            Assert.Equal("backup", File.ReadAllText(From("file")));
        }
        finally
        {
            security.RemoveAccessRuleSpecific(denial);
            folder.SetAccessControl(security);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Changed_or_redirected_approved_parent_cannot_move_the_operation_elsewhere(bool sourceChanged)
    {
        Folder(@"Backup\Album");
        Folder(@"Recovered\Album");
        File.WriteAllText(From(@"Album\file"), "backup");
        var session = Compare();
        var plan = Build(session);
        var outside = Folder("Outside");
        var path = sourceChanged ? From("Album") : To("Album");
        Directory.Move(path, path + "-old");
        CreateJunction(path, outside.DisplayPath);
        try
        {
            Assert.False(Engine().DryRun(plan, control, new(plan)).Successful);
            Assert.False(Run(session, plan).Successful);
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside.DisplayPath));
        }
        finally
        {
            Directory.Delete(path);
        }
        Assert.Equal("backup", File.ReadAllText(sourceChanged ? From(@"Album-old\file") : From(@"Album\file")));
    }

    [Fact]
    public void Lost_and_reconnected_backup_is_checked_by_location_and_identity_before_any_restore()
    {
        File.WriteAllText(From("data"), "photo");
        var session = Compare();
        var plan = Build(session);
        var away = source.DisplayPath + "-offline";
        Directory.Move(source.DisplayPath, away);
        Assert.False(Run(session, plan).Successful);
        Directory.CreateDirectory(source.DisplayPath);
        File.WriteAllText(From("data"), "other device");
        Assert.False(Run(session, plan).Successful);
        Assert.False(File.Exists(To("data")));
        Directory.Move(source.DisplayPath, source.DisplayPath + "-another");
        Directory.Move(away, source.DisplayPath);
        Assert.Equal(source, disk.Resolve(source.Binding));
        Succeeded(Run(session, plan));
        Assert.Equal("photo", File.ReadAllText(To("data")));
    }

    [Fact]
    public void Managed_artifacts_are_identified_and_user_files_with_similar_names_are_restored()
    {
        var child = Folder(@"Backup\Folder");
        using (VersionVault.Prepare(child, Guid.NewGuid(), "photo", Guid.NewGuid()).Parent) { }
        using var parent = WindowsFileSystem.Pin(source);
        var record = new ActiveMutation(Guid.NewGuid(), source, "pending", WindowsNative.Inspect(parent.Handle).Identity, null);
        File.WriteAllText(From(record.TempName), "interrupted");
        using (var handle = WindowsFileSystem.OpenFile(parent, record.TempName, WindowsNative.ReadAttributes, FileShare.ReadWrite)!)
            state.Recovery.Save(record with { Stage = MutationStage.Staging, Temporary = RecoveryFile.Capture(WindowsNative.Inspect(handle)) });
        var orphan = $".copykeel-rollback-{Guid.NewGuid():N}";
        File.WriteAllText(From(orphan), "unknown");
        var userFiles = new[] { @".copykeel-tmp-notes", ".copykeel-rollback-list", @"Folder\.CopyKeel" };
        foreach (var path in userFiles)
            File.WriteAllText(From(path), "mine");
        var session = Compare();
        var paths = session.Traverse().ToDictionary(session.GetPath, id => session.Get(id).Result);
        Assert.Equal(ComparisonStatus.Excluded, paths[record.TempName].Status);
        Assert.Equal(ComparisonStatus.Excluded, paths[".CopyKeel"].Status);
        Assert.Equal(ProposedAction.Block, paths[orphan].Action);
        var plan = Build(session);
        Assert.Equal(3, plan.Summary.Files);
        Succeeded(Run(session, plan));
        foreach (var path in userFiles)
            Assert.Equal("mine", File.ReadAllText(To(path)));
        Assert.Equal("interrupted", File.ReadAllText(From(record.TempName)));
        Assert.False(Directory.Exists(To(".CopyKeel")));
        Assert.False(File.Exists(To(orphan)));
        Assert.False(File.Exists(To(record.TempName)));
    }

    [Fact]
    public void A_displaced_item_with_an_ordinary_saved_name_cannot_escape_unresolved_link_recovery()
    {
        const string previous = "old";
        var id = Guid.NewGuid();
        var saved = KeptBackup.Name(previous, id);
        File.WriteAllText(From(saved), "displaced data");
        var session = Compare();
        var plan = Build(session);
        var approval = plan.ApproveRestore(session);
        // A pending link transaction can be published by another instance during approval.
        using var parent = WindowsFileSystem.Pin(source);
        using var displaced = WindowsFileSystem.OpenFile(parent, saved, WindowsNative.ReadAttributes, FileShare.ReadWrite)!;
        var link = new FileStamp(0, DateTime.UtcNow.Ticks, FileAttributes.ReparsePoint,
            new SymbolicLinkStamp(SymbolicLinkStamp.WindowsTag, new string('0', 64)));
        state.Recovery.Save(new ActiveMutation(id, source, previous, WindowsNative.Inspect(parent.Handle).Identity,
            RecoveryFile.Capture(WindowsNative.Inspect(displaced)), MutationStage.Prepared,
            new RecoveryFile(new(123, 456), link, 0, 1), LinkSource: link));
        var report = Engine().Execute(approval, control, new(plan));
        Assert.False(report.Successful);
        Assert.False(Engine().CanRetry(report));
        Assert.Contains(report.Issues, issue => issue.Message.Contains("interrupted changes", StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target.DisplayPath));
        Assert.Equal("displaced data", File.ReadAllText(From(saved)));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string name, string existing, IntPtr attributes);

    [Fact]
    public void Linked_destination_files_require_a_separate_restore_location()
    {
        File.WriteAllText(From("photo"), "backup");
        File.WriteAllText(To("photo"), "existing edit");
        Assert.True(CreateHardLink(To("other"), To("photo"), IntPtr.Zero));
        var session = Compare(RestoreMode.ReviewAll);
        session.ApproveReview(session.Traverse().Single(id => session.GetPath(id) == "photo"));
        var plan = Build(session);
        Assert.Throws<IOException>(() => Engine().CheckBeforeApproval(plan));
        Assert.False(Run(session, plan).Successful);
        Assert.Equal("existing edit", File.ReadAllText(To("photo")));
        Assert.Equal("existing edit", File.ReadAllText(To("other")));
    }

    [Theory]
    [InlineData((int)CopyCheckpoint.StagingCreated, false)]
    [InlineData((int)CopyCheckpoint.Copying, false)]
    [InlineData((int)CopyCheckpoint.Verified, false)]
    [InlineData((int)CopyCheckpoint.Prepared, false)]
    [InlineData((int)CopyCheckpoint.PreviousMoved, true)]
    [InlineData((int)CopyCheckpoint.Renamed, true)]
    public void Cancellation_respects_the_restore_installation_boundary(int stage, bool installed)
    {
        File.WriteAllText(From("photo"), "new backup");
        File.WriteAllText(To("photo"), "old edit");
        var session = Compare(RestoreMode.ReviewAll);
        session.ApproveReview(Assert.Single(session.Traverse()));
        var plan = Build(session);
        using var cancellation = new CancellationTokenSource();
        var engine = Engine((current, _) =>
        {
            if (current == (CopyCheckpoint)stage)
                cancellation.Cancel();
        });
        var report = engine.Execute(plan.ApproveRestore(session), new(cancellation.Token), new(plan));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(installed ? RunStatus.Completed : RunStatus.Skipped, Assert.Single(report.Results));
        Assert.Equal(installed ? "new backup" : "old edit", File.ReadAllText(To("photo")));
        Assert.Equal("new backup", File.ReadAllText(From("photo")));
        Assert.Empty(state.Recovery.Review());
    }

    private sealed class PowerLoss : Exception;

    [Theory]
    [InlineData((int)CopyCheckpoint.PreviousMoved, false)]
    [InlineData((int)CopyCheckpoint.InstalledRecorded, true)]
    public void Startup_recovery_only_uses_the_approved_restore_root_even_after_the_source_is_disconnected(int stage, bool installed)
    {
        File.WriteAllText(From("photo"), "new backup");
        File.WriteAllText(To("photo"), "old edit");
        var session = Compare(RestoreMode.ReviewAll);
        session.ApproveReview(Assert.Single(session.Traverse()));
        var plan = Build(session);
        var interruption = Engine((current, _) =>
        {
            if (current == (CopyCheckpoint)stage)
                throw new PowerLoss();
        });
        var failure = Assert.Throws<AggregateException>(() => Run(session, plan, interruption));
        Assert.IsType<PowerLoss>(Assert.Single(failure.InnerExceptions));
        var disconnected = source.DisplayPath + "-disconnected";
        Directory.Move(source.DisplayPath, disconnected);
        var startup = new LocalState(state.DirectoryPath);
        var statePath = Assert.Single(Directory.GetFiles(Path.Combine(state.DirectoryPath, "Active"), "*.json"));
        var record = LocalState.ReadJson<ActiveMutation>(statePath);
        Assert.Equal(source, record.RestoreSource);
        Assert.Equal(target, record.Backup);
        var review = Assert.Single(startup.Recovery.Review());
        Assert.True(review.IsRestore);
        Assert.Equal(To("photo"), review.OriginalLocation);
        startup.Recovery.Save(record with { RestoreSource = target });
        Assert.NotEmpty(startup.Recovery.Reconcile().Warnings);
        startup.Recovery.Save(record);
        var result = startup.Recovery.Reconcile();
        Assert.Empty(result.Warnings);
        Assert.Equal(1, result.Resolved);
        Assert.Equal(installed ? "new backup" : "old edit", File.ReadAllText(To("photo")));
        Assert.Equal("new backup", File.ReadAllText(Path.Combine(disconnected, "photo")));
        Assert.Single(Directory.GetFileSystemEntries(target.DisplayPath));
        Assert.Empty(startup.Recovery.Review());
    }
}
