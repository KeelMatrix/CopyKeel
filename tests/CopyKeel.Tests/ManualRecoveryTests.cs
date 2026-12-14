using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class ManualRecoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"CopyKeel-review-{Guid.NewGuid():N}");
    private readonly WindowsFileSystem disk = new();
    private readonly OperationControl control = new(CancellationToken.None);

    [Fact]
    public void Ambiguous_staging_is_preserved_and_the_next_backup_can_run()
    {
        var fixture = Prepare();
        Interrupt(fixture, CopyCheckpoint.Copying);
        Assert.Single(fixture.Store.Reconcile().Warnings);
        var item = Item(fixture);
        Assert.Contains("CopyKeel", item.Temporary.Location, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Staging", item.Stage);
        Assert.Equal(fixture.Backup.DisplayPath, Path.TrimEndingDirectorySeparator(fixture.Store.GetRecoveryDirectory(item)));
        Assert.DoesNotContain(RecoveryReviewAction.Complete, item.AvailableActions);
        Assert.False(fixture.Store.Resolve(item, RecoveryReviewAction.PreserveConflicts).Resolved);

        var after = Item(fixture);
        var retained = Assert.Single(after.PreservedFiles);
        Assert.Equal(Fixture.Incoming, File.ReadAllText(retained));
        Assert.Equal(Fixture.Old, File.ReadAllText(fixture.Target));
        Assert.Throws<StaleDataException>(() => fixture.Store.Resolve(item, RecoveryReviewAction.PreserveConflicts));
        Assert.True(fixture.Store.Resolve(after, RecoveryReviewAction.Complete).Resolved);
        Assert.Empty(fixture.Store.Review());
        Assert.Empty(fixture.Store.Reconcile().Warnings);

        var (session, plan) = Compare(fixture);
        var report = new CopyEngine(disk, fixture.Store).Execute(plan.Approve(session), control, new(plan));
        Assert.True(report.Successful, string.Join("\n", report.Issues));
        Assert.Equal(Fixture.Incoming, File.ReadAllText(fixture.Target));
        Assert.Equal(Fixture.Incoming, File.ReadAllText(retained));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void User_can_preserve_a_changed_install_then_restore_an_identified_previous_file(bool versions)
    {
        var fixture = Prepare();
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded, versions);
        File.WriteAllText(fixture.Target, "An external edit after installation.");
        Assert.Single(fixture.Store.Reconcile().Warnings);
        var item = Item(fixture);
        Assert.DoesNotContain(RecoveryReviewAction.RestorePrevious, item.AvailableActions);
        Assert.Throws<SafetyException>(() => fixture.Store.Resolve(item, RecoveryReviewAction.RestorePrevious));
        fixture.Store.Resolve(item, RecoveryReviewAction.PreserveConflicts);

        var preserved = Item(fixture);
        Assert.False(File.Exists(fixture.Target));
        var changed = Assert.Single(preserved.PreservedFiles);
        Assert.Equal("An external edit after installation.", File.ReadAllText(changed));
        Assert.Equal(versions, preserved.AvailableActions.Contains(RecoveryReviewAction.Complete));
        fixture.Store.Resolve(preserved, RecoveryReviewAction.RestorePrevious);

        Assert.Equal(Fixture.Old, File.ReadAllText(fixture.Target));
        Assert.True(fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.Complete).Resolved);
        Assert.Equal("An external edit after installation.", File.ReadAllText(changed));
        Assert.Empty(fixture.Store.Review());
    }

    [Fact]
    public void Replaced_parent_and_directory_substitution_block_manual_moves()
    {
        var fixture = Prepare(nested: true);
        Interrupt(fixture, CopyCheckpoint.Copying);
        var item = Item(fixture);
        var temporary = item.Temporary.Location;
        File.Delete(temporary);
        Directory.CreateDirectory(temporary);
        Assert.Throws<StaleDataException>(() => fixture.Store.Resolve(item, RecoveryReviewAction.PreserveConflicts));
        var substituted = Item(fixture);
        Assert.DoesNotContain(RecoveryReviewAction.PreserveConflicts, substituted.AvailableActions);
        Assert.True(Directory.Exists(temporary));

        var parent = Path.GetDirectoryName(fixture.Target)!;
        Directory.Move(parent, parent + ".old");
        Directory.CreateDirectory(parent);
        var detached = Item(fixture);
        Assert.False(detached.CanOpenDirectory);
        Assert.Throws<SafetyException>(() => fixture.Store.GetRecoveryDirectory(item));
        Assert.Throws<SafetyException>(() => fixture.Store.Resolve(item, RecoveryReviewAction.PreserveConflicts));
    }

    [Fact]
    public void Previous_stamp_is_rechecked_after_review_even_if_attributes_and_size_match()
    {
        var fixture = Prepare();
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded);
        var item = Item(fixture);
        var previous = item.Previous.Location;
        var lastWrite = File.GetLastWriteTimeUtc(previous);
        File.WriteAllText(previous, new string('x', Fixture.Old.Length));
        File.SetLastWriteTimeUtc(previous, lastWrite);
        File.Delete(fixture.Target);

        var edited = Item(fixture);
        Assert.DoesNotContain(RecoveryReviewAction.RestorePrevious, edited.AvailableActions);
        Assert.Throws<SafetyException>(() => fixture.Store.Resolve(edited, RecoveryReviewAction.RestorePrevious));
        Assert.Single(fixture.Store.Reconcile().Warnings);
        Assert.False(File.Exists(fixture.Target));
        Assert.Equal(new string('x', Fixture.Old.Length), File.ReadAllText(previous));
    }

    [Fact]
    public void A_rejected_digest_makes_metadata_matching_final_available_for_preservation()
    {
        var fixture = Prepare();
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded, versions: true);
        var record = ReadRecord(fixture);
        fixture.Store.Save(record with { Sha256 = new string('0', 64) });

        Assert.Contains("SHA-256", Assert.Single(fixture.Store.Reconcile().Warnings), StringComparison.Ordinal);
        var item = Item(fixture);
        Assert.Contains(RecoveryReviewAction.PreserveConflicts, item.AvailableActions);
        Assert.DoesNotContain(RecoveryReviewAction.Complete, item.AvailableActions);
        fixture.Store.Resolve(item, RecoveryReviewAction.PreserveConflicts);
        Assert.Equal(Fixture.Incoming, File.ReadAllText(Assert.Single(Item(fixture).PreservedFiles)));
        fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.RestorePrevious);
        Assert.True(fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.Complete).Resolved);
        Assert.Equal(Fixture.Old, File.ReadAllText(fixture.Target));
    }

    [Fact]
    public void Confirmed_preservation_can_resume_after_rename_without_overwrite()
    {
        var fixture = Prepare();
        Interrupt(fixture, CopyCheckpoint.Copying);
        var (record, move, preserved) = PreparePendingMove(fixture);
        File.Move(Path.Combine(fixture.Backup.DisplayPath, record.TempName), preserved);
        Assert.Single(fixture.Store.Reconcile().Warnings);
        var item = Item(fixture);
        Assert.Contains(RecoveryReviewAction.PreserveConflicts, item.AvailableActions);
        Assert.DoesNotContain(RecoveryReviewAction.Complete, item.AvailableActions);
        fixture.Store.Resolve(item, RecoveryReviewAction.PreserveConflicts);

        Assert.Equal(Fixture.Incoming, File.ReadAllText(preserved));
        var recorded = ReadRecord(fixture);
        Assert.Equal(move.Before.Identity, Assert.Single(recorded.Manual!.Moves).After!.Value.Identity);
        Assert.True(fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.Complete).Resolved);
        Assert.Empty(fixture.Store.Reconcile().Warnings);
    }

    [Fact]
    public void An_occupied_preservation_name_is_not_overwritten_and_the_review_can_resume()
    {
        var fixture = Prepare();
        Interrupt(fixture, CopyCheckpoint.Copying);
        var (record, _, preserved) = PreparePendingMove(fixture);
        var available = Item(fixture);
        File.WriteAllText(preserved, "unrelated");
        Assert.Throws<StaleDataException>(() => fixture.Store.Resolve(available, RecoveryReviewAction.PreserveConflicts));
        Assert.Equal("unrelated", File.ReadAllText(preserved));
        Assert.Equal(Fixture.Incoming, File.ReadAllText(Path.Combine(fixture.Backup.DisplayPath, record.TempName)));
        Assert.DoesNotContain(RecoveryReviewAction.Complete, Item(fixture).AvailableActions);

        File.Move(preserved, preserved + ".separate");
        fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.PreserveConflicts);
        Assert.Equal("unrelated", File.ReadAllText(preserved + ".separate"));
        Assert.Equal(Fixture.Incoming, File.ReadAllText(preserved));
        Assert.True(fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.Complete).Resolved);
    }

    [Fact]
    public void Missing_previous_evidence_cannot_be_dismissed_even_if_conflicting_files_are_preserved()
    {
        var fixture = Prepare();
        Interrupt(fixture, CopyCheckpoint.InstalledRecorded);
        var item = Item(fixture);
        File.Move(item.Previous.Location, Path.Combine(fixture.Backup.DisplayPath, "moved-by-user"));
        File.WriteAllText(fixture.Target, "External change");
        fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.PreserveConflicts);
        var unresolved = Item(fixture);
        Assert.DoesNotContain(RecoveryReviewAction.Complete, unresolved.AvailableActions);
        Assert.Throws<SafetyException>(() => fixture.Store.Resolve(unresolved, RecoveryReviewAction.Complete));
        var movedByUser = Path.Combine(fixture.Backup.DisplayPath, "moved-by-user");
        Assert.Equal(Fixture.Old, File.ReadAllText(movedByUser));
        File.Move(movedByUser, item.Previous.Location);
        // A user move changes NTFS metadata. Preserve the now-present file under a confirmed name
        // and use its recorded physical identity to account for the prior payload.
        var present = Item(fixture);
        if (present.AvailableActions.Contains(RecoveryReviewAction.RestorePrevious))
            fixture.Store.Resolve(present, RecoveryReviewAction.RestorePrevious);
        else
            fixture.Store.Resolve(present, RecoveryReviewAction.PreserveConflicts);
        Assert.True(fixture.Store.Resolve(Item(fixture), RecoveryReviewAction.Complete).Resolved);
    }

    private static (ActiveMutation Record, RecoveryMove Move, string Preserved) PreparePendingMove(Fixture fixture)
    {
        var record = ReadRecord(fixture);
        using var parent = WindowsFileSystem.Pin(fixture.Backup);
        using var temp = WindowsFileSystem.OpenFile(parent, record.TempName, WindowsNative.GenericRead, FileShare.Read)!;
        var move = new RecoveryMove(RecoveryPart.Temporary, Guid.NewGuid(), RecoveryFile.Capture(WindowsNative.Inspect(temp)));
        fixture.Store.Save(record with { Manual = new([move]) });
        return (record, move, Path.Combine(fixture.Backup.DisplayPath, move.Name("file.txt")));
    }

    private static ActiveMutation ReadRecord(Fixture fixture) =>
        LocalState.ReadJson<ActiveMutation>(Assert.Single(Directory.EnumerateFiles(fixture.RecoveryDirectory, "*.json")));

    private static RecoveryReviewItem Item(Fixture fixture) => Assert.Single(fixture.Store.Review());

    private Fixture Prepare(bool nested = false)
    {
        var original = Path.Combine(root, "original");
        var backup = Path.Combine(root, "backup");
        var relative = nested ? Path.Combine("nested", "file.txt") : "file.txt";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(original, relative))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(backup, relative))!);
        var target = Path.Combine(backup, relative);
        File.WriteAllText(Path.Combine(original, relative), Fixture.Incoming);
        File.WriteAllText(target, Fixture.Old);
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-1));
        var records = Path.Combine(root, "records");
        return new(disk.Identify(original), disk.Identify(backup), target, records, new RecoveryStore(records));
    }

    private (ComparisonSession Session, SyncPlan Plan) Compare(Fixture fixture, bool versions = false)
    {
        var session = new ComparisonService(disk).Compare(fixture.Original, fixture.Backup, new() { Depth = null }, control, new());
        return (session, PlanBuilder.Build(session, Guid.NewGuid(), new()
        {
            Verification = VerificationMode.Sha256,
            PreserveVersions = versions
        }, disk.Details(fixture.Backup).AllocationUnit));
    }

    private void Interrupt(Fixture fixture, CopyCheckpoint point, bool versions = false)
    {
        var (session, plan) = Compare(fixture, versions);
        var engine = new CopyEngine(disk, fixture.Store)
        {
            Checkpoint = (phase, _) =>
            {
                if (phase == point)
                    throw new SimulatedInterruption();
            }
        };
        var failure = Assert.Throws<AggregateException>(() => engine.Execute(plan.Approve(session), control, new(plan)));
        Assert.IsType<SimulatedInterruption>(Assert.Single(failure.Flatten().InnerExceptions));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed record Fixture(Endpoint Original, Endpoint Backup, string Target, string RecoveryDirectory, RecoveryStore Store)
    {
        internal const string Incoming = "The complete transferred contents";
        internal const string Old = "Previously backed up contents";
    }

    private sealed class SimulatedInterruption : Exception;
}
