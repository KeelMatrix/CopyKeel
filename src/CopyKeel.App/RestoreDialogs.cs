using System.IO;
using System.Windows;
using System.Windows.Controls;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class Dialogs
{
    public string? NewRestoreFolder(Endpoint parent)
    {
        var (window, body, buttons) = Layout("Create an empty restore folder", 540, 330, id: "NewRestoreFolder");
        var name = Identify(Field(body, "New folder name", "Restored files"), "FolderName");
        var path = Copyable("", "New restore folder");
        body.Children.Add(path);
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        var create = AddButton(buttons, "Create folder", () => window.DialogResult = true, primary: true, id: "Create");
        name.TextChanged += (_, _) => Update();
        window.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        Update();
        return window.ShowDialog() == true ? name.Text : null;

        void Update()
        {
            create.IsEnabled = RelativePath.IsSafeName(name.Text) && !Core.Exclusions.IsReservedName(name.Text);
            path.Text = create.IsEnabled ? Path.Combine(parent.DisplayPath, name.Text) : "Enter one valid folder name.";
        }
    }

    public bool ReviewRestoreFiles(RestoreRow[] rows)
    {
        if (rows.Length == 0 || rows.Any(row => !row.Reviewable || row.Entry.Approved))
            throw new ArgumentException("Highlight different files to review.");
        var (window, frame, buttons) = Frame("Which files should you keep?", 985, 470, "RestoreReview");
        var affected = rows.Length == 1 ? "This file differs" : $"These {rows.Length:N0} files differ";
        ExplainList(frame, $"{affected} from the backup. Replacing a file discards its current contents, " +
            "including newer edits. You can still uncheck files before the final restore.");
        var grid = ListGrid(frame, "Files proposed for replacement", rows.Select(row => new RestorePair(row)).ToArray());
        Column(grid, "Relative path", nameof(RestorePair.Path));
        Column(grid, "Backup", nameof(RestorePair.Backup), 225);
        Column(grid, "Destination", nameof(RestorePair.Destination), 225);
        Column(grid, "Modified later", nameof(RestorePair.Newer), 135);
        Column(grid, "Contents", nameof(RestorePair.Check), 142);
        SelectionDetails<RestorePair>(frame, grid, item => item.Details, rows: 4);
        AddButton(buttons, rows.Length == 1 ? "Keep existing file" : "Keep existing files",
            window.Close, primary: true, cancel: true, defaultAction: true);
        AddButton(buttons, rows.Length == 1 ? "Replace with backup file" : $"Replace {rows.Length:N0} with backup files",
            () => window.DialogResult = true, id: "Replace");
        return window.ShowDialog() == true;
    }

    public bool ConfirmRestore(SyncPlan plan, ComparisonSummary scope, string drive, bool retry, bool suggested)
    {
        var totals = plan.Summary;
        if (plan.Restore is null || plan.Operations.IsDefaultOrEmpty || totals.Replacements != totals.Reviewed)
            throw new InvalidOperationException("Select missing items or review the files to replace.");
        var (window, body, buttons) = Layout(retry ? "Review unfinished items" : "Review and restore", 705,
            totals.Replacements > 0 ? 635 : 550, id: "RestorePlan");
        AddPlanPath(body, "From · Backup", plan.Original.DisplayPath, "PlanSource");
        AddPlanPath(body, "To · Restore", plan.Backup.DisplayPath, "PlanDestination");
        body.Children.Add(Paragraph(drive));
        long missing = totals.Files - totals.Replacements;
        body.Children.Add(Identify(Paragraph(
            $"Missing files to restore  {missing:N0}   ·   Folders to create  {totals.Directories:N0}\n" +
            $"Reviewed replacements  {totals.Replacements:N0}   ·   Incoming  {Text.Bytes(totals.Space.Incoming)}",
            emphasized: true), "PlanCounts"));
        var skip = retry ? "Only unfinished items from the last attempt are included." :
            $"Missing items left out  {Math.Max(0, scope.MissingFiles + scope.MissingDirectories - missing - totals.Directories):N0}" +
            $"   ·   Existing files kept  {scope.ExistingFiles - totals.Replacements:N0}";
        body.Children.Add(Paragraph($"{skip}\nBlocked  {scope.Blocked:N0}   ·   Unscanned folders  {scope.Unchecked:N0}" +
            $"   ·   Destination only  {scope[ComparisonStatus.BackupOnly]:N0}"));
        var enough = totals.AvailableBytes is long capacity && capacity >= totals.Space.Peak;
        var available = totals.AvailableBytes is long free ? Text.Bytes(free) : "Unknown";
        body.Children.Add(Identify(Paragraph($"Peak space needed  {Text.Bytes(totals.Space.Peak)}   ·   Available  {available}"), "PlanSpace"));
        body.Children.Add(Paragraph("The backup stays unchanged. CopyKeel checks each transfer against the backup using SHA-256 before installing it."));
        if (!enough)
            body.Children.Add(Identify(Paragraph("Insufficient or unknown free space. Check the drive or select fewer files.", true), "InsufficientSpace"));
        foreach (var warning in totals.Warnings)
            body.Children.Add(Paragraph(warning, emphasized: true));
        if (!totals.Notes.IsDefaultOrEmpty)
            body.Children.Add(new Expander { Header = "File details", Content = Paragraph(string.Join("\n", totals.Notes)) });

        AddButton(buttons, "Cancel", window.Close, cancel: true);
        var approve = AddButton(buttons, "Restore", () => window.DialogResult = true, primary: true, id: "ApproveRestore");
        var verifiedDrive = !suggested;
        var verifiedFiles = totals.Replacements == 0;
        void Enable() => approve.IsEnabled = enough && verifiedDrive && verifiedFiles;
        Enable();
        if (suggested)
        {
            var check = Identify(new CheckBox
            {
                Content = Paragraph("I checked this drive and folder. A drive letter alone can refer to a different device."),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 8, 0, 0)
            }, "ConfirmDrive");
            check.Checked += (_, _) => { verifiedDrive = true; Enable(); };
            check.Unchecked += (_, _) => { verifiedDrive = false; Enable(); };
            body.Children.Add(check);
        }
        if (totals.Replacements > 0)
        {
            var confirm = Identify(new CheckBox
            {
                Content = Paragraph($"Replace the reviewed files ({totals.Replacements:N0}). Their current contents will be lost. No previous version will be saved.", true),
                Margin = new Thickness(0, 10, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch
            }, "ConfirmReplacements");
            confirm.Checked += (_, _) => { verifiedFiles = true; Enable(); };
            confirm.Unchecked += (_, _) => { verifiedFiles = false; Enable(); };
            body.Children.Add(confirm);
        }
        return window.ShowDialog() == true;
    }

    public void RestoreIssues(RunReport run)
    {
        var (window, frame, buttons) = Frame("Restore issues", 855, 480, "RestoreIssues");
        ExplainList(frame, $"Restoring to {run.Plan.Backup.DisplayPath}");
        var grid = ListGrid(frame, "Restore issues", run.Issues.Select(issue => new ReportIssue(issue)).ToArray());
        Column(grid, "Level", nameof(ReportIssue.Severity), 90);
        Column(grid, "Relative path", nameof(ReportIssue.Path));
        Column(grid, "Message", nameof(ReportIssue.Message));
        SelectionDetails<ReportIssue>(frame, grid,
            issue => issue.Path + "\n" + ComparisonIssue.Explain(issue.Message, restoring: true), rows: 5);
        AddButton(buttons, "Close", window.Close, cancel: true);
        window.ShowDialog();
    }

    private sealed class RestorePair(RestoreRow row)
    {
        public string Path => row.RelativePath;
        public string Backup => DescribeSide(row.Entry.Original, compact: true);
        public string Destination => DescribeSide(row.Entry.Backup, compact: true);
        public string Check => row.Verified;
        public string Newer => (row.Entry.Original!.Value.LastWriteTicks.CompareTo(row.Entry.Backup!.Value.LastWriteTicks)) switch
        {
            > 0 => "Backup",
            < 0 => "Destination",
            _ => "Same time"
        };
        public string Details => $"{Path}\nBackup   {DescribeSide(row.Entry.Original)}\n" +
            $"Destination   {DescribeSide(row.Entry.Backup)}\n{Verification(row.Entry)}";
    }
}
