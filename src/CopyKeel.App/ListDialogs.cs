using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed record ProfileOutcome(string Name, string Outcome, string Details);

internal sealed partial class Dialogs
{
    public bool? ChooseRenameVerification()
    {
        var (window, body, buttons) = Layout("Find renamed or moved files", 590, 310, id: "RenameMethod");
        body.Children.Add(Paragraph("Compare files found on only one side. This analysis does not move or change files."));
        body.Children.Add(Paragraph("Size only finds possible matches quickly. Different files can have the same size."));
        body.Children.Add(Paragraph("SHA-256 reads equal-sized files to confirm their contents. You can then review and move suitable existing backup files to their new names."));
        bool? verify = null;
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        AddButton(buttons, "Size only", () => Choose(false), id: "SizeOnly");
        AddButton(buttons, "Check with SHA-256", () => Choose(true), primary: true, id: "HashRename");
        return window.ShowDialog() == true ? verify : null;

        void Choose(bool hash)
        {
            verify = hash;
            window.DialogResult = true;
        }
    }

    public void ProfileResults(IReadOnlyList<ProfileOutcome> outcomes, string? loadedName)
    {
        var (window, frame, buttons) = Frame("Profile results", 820, 505, "ProfileResults");
        ExplainList(frame, loadedName is null ? "No detailed comparison was loaded." :
            $"Showing “{loadedName}” in the main window. To inspect another profile, choose it and compare again.");
        var grid = ListGrid(frame, "Profile comparisons", outcomes);
        Column(grid, "Profile", nameof(ProfileOutcome.Name), 175);
        Column(grid, "Result", nameof(ProfileOutcome.Outcome), 185);
        Column(grid, "Details", nameof(ProfileOutcome.Details));
        SelectionDetails<ProfileOutcome>(frame, grid, item => $"{item.Name} · {item.Outcome}\n{item.Details}");
        AddButton(buttons, "Close", window.Close, cancel: true);
        window.ShowDialog();
    }

    public void ShowAdvisories(AdvisoryResult result, bool duplicates, bool complete, bool verifiedMoves = false)
    {
        var (window, frame, buttons) = Frame(duplicates ? "Duplicate originals" : "Possible renames and moves",
            815, 565, "Advisories");
        var groups = result.Groups.Take(500).ToArray();
        var summary = groups.Length == 0 ? "No matching groups found." : $"Showing {groups.Length:N0} of {result.Groups.Count:N0} groups.";
        if (verifiedMoves)
            summary += " No verified moves from this list are available. You can still use ordinary backup copying.";
        if (!complete)
            summary += " Only scanned items were checked.";
        if (result.Omitted > 0)
            summary += $" {result.Omitted:N0} additional entries exceeded the analysis limit.";
        if (groups.Length > 0)
            summary += " Select a group to see example paths.";
        ExplainList(frame, summary);
        if (result.Errors.Count > 0)
        {
            AddButton(buttons, $"Read {result.Errors.Count:N0} issues…", () =>
                new Dialogs(window).Read("Analysis issues", string.Join("\n\n", result.Errors.Select(ComparisonIssue.Explain))),
                id: "AdvisoryIssues");
        }
        var grid = ListGrid(frame, "Matching groups", groups);
        Column(grid, "Match", nameof(AdvisoryGroup.Kind));
        Column(grid, "Bytes each", nameof(AdvisoryGroup.Size), 136, "N0");
        Column(grid, "Originals", nameof(AdvisoryGroup.OriginalCount), 100, "N0");
        if (!duplicates)
            Column(grid, "Backups", nameof(AdvisoryGroup.BackupCount), 100, "N0");
        if (verifiedMoves)
            Column(grid, "Move status", nameof(AdvisoryGroup.MoveNote), 210);
        SelectionDetails<AdvisoryGroup>(frame, grid, item => string.Join("\n", item.Examples) +
            (item.MoveNote is { } reason ? "\n\n" + ComparisonIssue.Explain(reason) : ""), rows: 6);
        AddButton(buttons, "Close", window.Close, cancel: true);
        window.ShowDialog();
    }

    public (SavedVersion Item, string Action)? Versions(VersionInventory inventory, bool canChangeBackup = true)
    {
        var (window, frame, buttons) = Frame("Saved versions", 810, 515, "Versions");
        ExplainList(frame, inventory.Versions.Count == 0 ? "No saved versions are available for this profile." :
            canChangeBackup ? "Select a version to restore it to the backup, export to a new file or permanently delete that version." :
            "Check the original folder before restoring or deleting a version. You can export if CopyKeel can confirm " +
            "the location is outside all original folders. Reconnect any missing original drive first.");
        if (inventory.Warnings.Count > 0)
            AddButton(buttons, "Read issues…", () =>
                new Dialogs(window).Read("Saved version issues", string.Join("\n\n", inventory.Warnings.Select(ComparisonIssue.Explain))));
        var grid = ListGrid(frame, "Saved versions", inventory.Versions);
        Column(grid, "Backup path", nameof(SavedVersion.RelativePath));
        Column(grid, "Saved (UTC)", nameof(SavedVersion.SavedUtc), 180, "yyyy-MM-dd HH:mm:ss");
        Column(grid, "Bytes", nameof(SavedVersion.Bytes), 130, "N0");
        SelectionDetails<SavedVersion>(frame, grid,
            item => $"{item.RelativePath}\nSaved {item.SavedUtc.ToLocalTime():G} local time · {Text.Bytes(item.Bytes)}", selectFirst: false);
        (SavedVersion, string)? result = null;
        AddButton(buttons, "Close", window.Close, cancel: true);
        var delete = AddButton(buttons, "Delete version…", () => Choose("Remove"), id: "DeleteVersion");
        var export = AddButton(buttons, "Export…", () => Choose("Export"), id: "ExportVersion");
        var restore = AddButton(buttons, "Restore to backup…", () => Choose("Restore"), primary: true, id: "RestoreVersion");
        delete.IsEnabled = export.IsEnabled = restore.IsEnabled = false;
        grid.SelectionChanged += (_, _) =>
        {
            export.IsEnabled = grid.SelectedItem is SavedVersion;
            delete.IsEnabled = restore.IsEnabled = canChangeBackup && export.IsEnabled;
        };
        return window.ShowDialog() == true ? result : null;

        void Choose(string action)
        {
            if (grid.SelectedItem is SavedVersion version)
            {
                result = (version, action);
                window.DialogResult = true;
            }
        }
    }

    private static void ExplainList(DockPanel frame, string text)
    {
        var introduction = Identify(Paragraph(text), "ListSummary");
        DockPanel.SetDock(introduction, Dock.Top);
        frame.Children.Add(introduction);
    }

    private static DataGrid ListGrid(DockPanel frame, string name, System.Collections.IEnumerable source)
    {
        var grid = Identify(new DataGrid
        {
            ItemsSource = source, IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column, EnableRowVirtualization = true,
            SelectionMode = DataGridSelectionMode.Single, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        }, "DialogList");
        AutomationProperties.SetName(grid, name);
        frame.Children.Add(grid);
        return grid;
    }

    private static void Column(DataGrid grid, string header, string property, double? width = null, string? format = null) =>
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = header, Binding = new Binding(property) { StringFormat = format },
            Width = width is null ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width.Value),
            MinWidth = width ?? 175
        });

    private static void SelectionDetails<T>(DockPanel frame, DataGrid grid, Func<T, string> describe,
        int rows = 3, bool selectFirst = true)
    {
        var details = Identify(Copyable("", "Selected item details"), "SelectionDetails");
        details.Margin = new Thickness(0, 8, 0, 0);
        details.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        frame.SizeChanged += (_, _) =>
        {
            details.Height = Math.Clamp(frame.ActualHeight * 0.27, 40, rows * 20 + 18);
        };
        details.Height = rows * 20 + 18;
        DockPanel.SetDock(details, Dock.Bottom);
        frame.Children.Insert(frame.Children.IndexOf(grid), details);
        grid.SelectionChanged += (_, _) =>
        {
            details.Visibility = grid.SelectedItem is T ? Visibility.Visible : Visibility.Collapsed;
            details.Text = grid.SelectedItem is T item ? describe(item) : "";
            details.ScrollToHome();
        };
        if (grid.Items.Count > 0 && selectFirst)
            grid.SelectedIndex = 0;
        else
            details.Visibility = Visibility.Collapsed;
    }
}
