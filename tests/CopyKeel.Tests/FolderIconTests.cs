using System.Runtime.InteropServices;
using System.Text;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.Tests;

public sealed class FolderIconTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("CopyKeel-icons-").FullName;
    private readonly WindowsFileSystem disk = new();
    private readonly OperationControl control = new(CancellationToken.None);

    [Theory]
    [InlineData(false, VerificationMode.Basic)]
    [InlineData(true, VerificationMode.Basic)]
    [InlineData(true, VerificationMode.Size)]
    [InlineData(true, VerificationMode.Sha256)]
    public void Fresh_folder_backup_keeps_custom_icon_after_original_is_unavailable(bool absolute, VerificationMode verification)
    {
        var source = disk.Identify(Directory.CreateDirectory(Path.Combine(root, "Original")).FullName);
        var destination = disk.Identify(Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(source.DisplayPath, "Album")).FullName;
        CreateIcon(folder, absolute);
        var originalSettings = File.ReadAllBytes(Path.Combine(folder, "desktop.ini"));
        var comparer = new ComparisonService(disk);
        var comparison = comparer.CompareNewItem(source, destination, "Album", new(), control, new());
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new()
        {
            Verification = verification, Workers = verification == VerificationMode.Size ? 4 : 1
        }, 4096);
        var report = Execute(comparison, plan);
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        var copied = Path.Combine(destination.DisplayPath, "Album");
        Assert.True(File.Exists(Path.Combine(copied, "desktop.ini")));
        Assert.True(File.Exists(Path.Combine(copied, "folder.ico")));
        Assert.True(File.GetAttributes(copied).HasFlag(FileAttributes.ReadOnly));
        Assert.True(File.GetAttributes(Path.Combine(copied, "desktop.ini")).HasFlag(FileAttributes.Hidden | FileAttributes.System));
        Assert.Equal(originalSettings, File.ReadAllBytes(Path.Combine(folder, "desktop.ini")));
        Assert.Equal("[.ShellClassInfo]\r\nIconResource=folder.ico,0\r\n", File.ReadAllText(Path.Combine(copied, "desktop.ini")));
        Assert.Equal(plan.Operations.Single(item => item.RelativePath.EndsWith("desktop.ini")).Size,
            new FileInfo(Path.Combine(copied, "desktop.ini")).Length);
        var repeated = comparer.Compare(source, destination, new() { Mode = ComparisonMode.Strict }, control, new());
        Assert.Equal(0, repeated.Selection.Files);
        Assert.Equal(absolute ? VerificationState.FolderIconMatch : VerificationState.Sha256Match,
            repeated.Get(repeated.Traverse().Single(id => repeated.Get(id).Name == "desktop.ini")).Result.Verification);
        Directory.Move(folder, Path.Combine(source.DisplayPath, "Unavailable"));
        Assert.Equal(Path.Combine(copied, "folder.ico"), IconLocation(copied), ignoreCase: true);
    }

    [Fact]
    public void Ordinary_backup_activates_a_custom_icon_on_the_existing_backup_root()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: true);
        var comparison = new ComparisonService(disk).Compare(source, destination, new(), control, new());
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        var engine = Engine();
        Assert.True(engine.DryRun(plan, control, new(plan)).Successful);
        Assert.False(File.GetAttributes(destination.DisplayPath).HasFlag(FileAttributes.ReadOnly));
        var report = engine.Execute(plan.Approve(comparison), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.True(File.GetAttributes(destination.DisplayPath).HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(Path.Combine(destination.DisplayPath, "folder.ico"), IconLocation(destination.DisplayPath), ignoreCase: true);
    }

    [Fact]
    public void Existing_identical_settings_can_repair_folder_and_file_attributes_without_replacement()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: false);
        foreach (var name in new[] { "desktop.ini", "folder.ico" })
            File.Copy(Path.Combine(source.DisplayPath, name), Path.Combine(destination.DisplayPath, name));
        var targetSettings = Path.Combine(destination.DisplayPath, "desktop.ini");
        File.SetAttributes(targetSettings, FileAttributes.Archive);
        var originalTarget = disk.Probe(destination, "desktop.ini", control)!.Value;
        var comparer = new ComparisonService(disk);
        var comparison = comparer.Compare(source, destination, new(), control, new());
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        var repair = Assert.Single(plan.Operations);
        Assert.Equal(OperationType.FolderIconMetadata, repair.Type);
        Assert.Equal(1, plan.Summary.IconRepairs);
        Assert.Equal(0, plan.Summary.Replacements);
        Assert.Equal(0, plan.Summary.Space.Incoming);

        var report = Execute(comparison, plan);
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        var repaired = disk.Probe(destination, "desktop.ini", control)!.Value;
        Assert.Equal(originalTarget.Identity, repaired.Identity);
        Assert.Equal(originalTarget.Stamp.LastWriteTicks, repaired.Stamp.LastWriteTicks);
        Assert.True(repaired.Stamp.Attributes.HasFlag(FileAttributes.Hidden | FileAttributes.System));
        Assert.Equal(0, comparer.Compare(source, destination, new(), control, new()).Selection.Files);
        Assert.Equal(Path.Combine(destination.DisplayPath, "folder.ico"), IconLocation(destination.DisplayPath), ignoreCase: true);
    }

    [Fact]
    public void Previously_copied_absolute_settings_are_updated_to_the_portable_form()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: true);
        foreach (var name in new[] { "desktop.ini", "folder.ico" })
            File.Copy(Path.Combine(source.DisplayPath, name), Path.Combine(destination.DisplayPath, name));
        var comparison = new ComparisonService(disk).Compare(source, destination, new(), control, new());
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        Assert.Equal(OperationType.UpdateFile, Assert.Single(plan.Operations).Type);
        Assert.Equal(VerificationState.FolderIconDifferent,
            comparison.Get(comparison.Traverse().Single(id => comparison.Get(id).Name == "desktop.ini")).Result.Verification);
        var report = Execute(comparison, plan);
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(Path.Combine(destination.DisplayPath, "folder.ico"), IconLocation(destination.DisplayPath), ignoreCase: true);
    }

    [Fact]
    public void Settings_content_changes_with_preserved_timestamp_invalidate_approved_icon_copy()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: false);
        var comparison = new ComparisonService(disk).Compare(source, destination, new(), control, new());
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        var path = Path.Combine(source.DisplayPath, "desktop.ini");
        var time = File.GetLastWriteTimeUtc(path);
        var attributes = File.GetAttributes(path);
        var changed = Encoding.Unicode.GetBytes(File.ReadAllText(path).Replace("folder.ico", "unseen.ico"));
        using (var output = new FileStream(path, FileMode.Open, FileAccess.Write))
        {
            output.Position = Encoding.Unicode.GetPreamble().Length;
            output.Write(changed);
        }
        File.SetAttributes(path, attributes);
        File.SetLastWriteTimeUtc(path, time);
        var report = Execute(comparison, plan);
        var index = plan.Operations.IndexOf(plan.Operations.Single(item => item.RelativePath == "desktop.ini"));
        Assert.Equal(RunStatus.RecompareRequired, report.Results[index]);
        Assert.False(File.Exists(Path.Combine(destination.DisplayPath, "desktop.ini")));
    }

    [Fact]
    public void Unselected_image_and_external_icon_dependency_are_explained_before_copy()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: false);
        var settings = Path.Combine(source.DisplayPath, "desktop.ini");
        File.AppendAllText(settings, $"IconFile={Path.Combine(root, "External.ico")}\r\n", Encoding.Unicode);
        var comparison = new ComparisonService(disk).Compare(source, destination, new(), control, new());
        comparison.Select([comparison.Traverse().Single(id => comparison.Get(id).Name == "folder.ico")], false);
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        Assert.Contains(plan.Summary.Warnings, warning => warning.Contains("outside the selected folders"));
        Assert.Contains(plan.Summary.Warnings, warning => warning.Contains("discovered or checked items"));
        Assert.Single(plan.Operations);
        var report = Execute(comparison, plan);
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(File.ReadAllBytes(settings), File.ReadAllBytes(Path.Combine(destination.DisplayPath, "desktop.ini")));
        Assert.False(File.Exists(Path.Combine(destination.DisplayPath, "folder.ico")));
    }

    [Fact]
    public void Explicit_hidden_exclusion_still_skips_settings_and_icon()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: false);
        var comparison = new ComparisonService(disk).Compare(source, destination, new() { ExcludeHidden = true }, control, new());
        Assert.Equal(0, comparison.Selection.Files);
        var settings = comparison.Get(comparison.Traverse().Single(id => comparison.Get(id).Name == "desktop.ini"));
        Assert.Equal(ComparisonStatus.Excluded, settings.Result.Status);
        Assert.Contains("custom icons", settings.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_iconfile_keeps_encoding_index_comments_and_other_sections(bool unicode)
    {
        var (source, _) = Endpoints();
        var iconPath = Path.Combine(source.DisplayPath, "Images", "a folder.ico");
        var input = $"; Customization\r\n[.ShellClassInfo]\r\nIconFile=\"{iconPath}\"\r\nIconIndex=-4\r\nInfoTip=Folder details\r\n" +
            $"[Other]\r\nIconFile={iconPath}\r\n";
        var expected = input.Replace($"IconFile=\"{iconPath}\"", @"IconFile=""..\Images\a folder.ico""");
        var encoding = unicode ? Encoding.Unicode : new UTF8Encoding(false, true);
        var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(input)).ToArray();
        var result = FolderIcons.Project(bytes, source, @"Album\desktop.ini", freshScope: null)!;
        Assert.True(result.Relocated);
        Assert.False(result.External);
        Assert.Equal(encoding.GetPreamble().Concat(encoding.GetBytes(expected)), result.Contents);
        Assert.Equal(@"Images\a folder.ico", Assert.Single(result.References));

        var fresh = FolderIcons.Project(bytes, source, @"Album\desktop.ini", freshScope: "Album")!;
        Assert.True(fresh.External);
        Assert.False(fresh.Relocated);
        Assert.Equal(bytes, fresh.Contents);
    }

    [Fact]
    public void Missing_only_restore_copies_folder_icon_and_preserves_existing_files()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: true);
        var ini = Path.Combine(source.DisplayPath, "desktop.ini");
        var original = File.ReadAllBytes(ini);
        File.WriteAllText(Path.Combine(source.DisplayPath, "existing.txt"), "backup content");
        var existing = Path.Combine(destination.DisplayPath, "existing.txt");
        File.WriteAllText(existing, "my new edits");
        var state = new LocalState(Path.Combine(root, "State"));
        var locations = new RestoreLocations(state, [source.Binding]);
        var comparison = new ComparisonService(disk).CompareRestore(source, destination, RestoreMode.MissingOnly,
            null, control, new());
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        Assert.Equal(2, plan.Operations.Length);
        var report = new CopyEngine(disk, state.Recovery, restoration: locations)
            .Execute(plan.ApproveRestore(comparison), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(original, File.ReadAllBytes(ini));
        Assert.Equal("my new edits", File.ReadAllText(existing));
        Assert.Equal(Path.Combine(destination.DisplayPath, "folder.ico"), IconLocation(destination.DisplayPath), ignoreCase: true);
        Assert.Equal(0, new ComparisonService(disk).CompareRestore(source, destination, RestoreMode.MissingOnly,
            null, control, new()).Selection.Files);
    }

    [Fact]
    public void Existing_absolute_icon_settings_require_explicit_replacement_when_restoring()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: true);
        foreach (var name in new[] { "desktop.ini", "folder.ico" })
            File.Copy(Path.Combine(source.DisplayPath, name), Path.Combine(destination.DisplayPath, name));
        var comparer = new ComparisonService(disk);
        var missingOnly = comparer.CompareRestore(source, destination, RestoreMode.MissingOnly, null, control, new());
        Assert.Equal(0, missingOnly.Selection.Files);
        var comparison = comparer.CompareRestore(source, destination, RestoreMode.ReviewAll, null, control, new());
        var settings = comparison.Traverse().Single(id => comparison.Get(id).Name == "desktop.ini");
        Assert.Equal(ProposedAction.Review, comparison.Get(settings).Result.Action);
        Assert.Equal(0, comparison.Selection.Files);
        comparison.ApproveReview(settings);
        comparer.Rescan(comparison, settings, control, new());
        Assert.True(comparison.Get(settings).Approved);
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        Assert.Equal(OperationType.UpdateFile, Assert.Single(plan.Operations).Type);
        var state = new LocalState(Path.Combine(root, "State"));
        var report = new CopyEngine(disk, state.Recovery, restoration: new RestoreLocations(state, [source.Binding]))
            .Execute(plan.ApproveRestore(comparison), control, new(plan));
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(Path.Combine(destination.DisplayPath, "folder.ico"), IconLocation(destination.DisplayPath), ignoreCase: true);
    }

    [Fact]
    public void Cancelling_after_icon_install_keeps_the_settings_and_can_activate_the_folder_on_recompare()
    {
        var (source, destination) = Endpoints();
        CreateIcon(source.DisplayPath, absolute: false);
        var comparer = new ComparisonService(disk);
        // Put the image in the backup first so the only pending operation is the settings file.
        File.Copy(Path.Combine(source.DisplayPath, "folder.ico"), Path.Combine(destination.DisplayPath, "folder.ico"));
        var comparison = comparer.Compare(source, destination, new(), control, new());
        var plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        var state = new LocalState(Path.Combine(root, "State"));
        using var cancellation = new CancellationTokenSource();
        var running = new OperationControl(cancellation.Token);
        var engine = new CopyEngine(disk, state.Recovery)
        {
            Checkpoint = (stage, path) =>
            {
                if (stage == CopyCheckpoint.InstalledRecorded && path == "desktop.ini") cancellation.Cancel();
            }
        };
        var report = engine.Execute(plan.Approve(comparison), running, new(plan));
        Assert.Equal(RunStatus.IncompleteMetadata, Assert.Single(report.Results));
        Assert.Empty(state.Recovery.Review());
        Assert.True(File.Exists(Path.Combine(destination.DisplayPath, "desktop.ini")));
        comparison = comparer.Compare(source, destination, new(), control, new());
        plan = PlanBuilder.Build(comparison, Guid.NewGuid(), new(), 4096);
        Assert.Equal(OperationType.FolderIconMetadata, Assert.Single(plan.Operations).Type);
        report = Execute(comparison, plan);
        Assert.True(report.Successful, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(Path.Combine(destination.DisplayPath, "folder.ico"), IconLocation(destination.DisplayPath), ignoreCase: true);
    }

    private (Endpoint Source, Endpoint Destination) Endpoints() => (
        disk.Identify(Directory.CreateDirectory(Path.Combine(root, "Original")).FullName),
        disk.Identify(Directory.CreateDirectory(Path.Combine(root, "Backup")).FullName));

    private CopyEngine Engine() => new(disk, new LocalState(Path.Combine(root, "State")).Recovery);

    private RunReport Execute(ComparisonSession comparison, SyncPlan plan) =>
        Engine().Execute(plan.Approve(comparison), control, new(plan));

    internal static void CreateIcon(string folder, bool absolute)
    {
        var icon = Path.Combine(folder, "folder.ico");
        // A small, valid 1x1 RGBA icon with a mask.
        File.WriteAllBytes(icon, Convert.FromHexString(
            "00000100010001010000010020003000000016000000" +
            "28000000010000000200000001002000000000000400000000000000000000000000000000000000" +
            "00A0FFFF00000000"));
        File.SetAttributes(icon, FileAttributes.Hidden | FileAttributes.System);
        var ini = Path.Combine(folder, "desktop.ini");
        File.WriteAllText(ini, "[.ShellClassInfo]\r\nIconResource=" +
            (absolute ? icon : "folder.ico") + ",0\r\n", Encoding.Unicode);
        File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
        File.SetAttributes(folder, File.GetAttributes(folder) | FileAttributes.ReadOnly);
    }

    private static string IconLocation(string path)
    {
        var result = SHGetFileInfoW(path, 0, out var info, (uint)Marshal.SizeOf<ShellFileInfo>(), 0x1000);
        Assert.NotEqual(nint.Zero, result);
        return info.DisplayName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfoW(string path, uint attributes, out ShellFileInfo info, uint size, uint flags);

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        foreach (var folder in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(folder, FileAttributes.Directory);
        Directory.Delete(root, recursive: true);
    }
}
