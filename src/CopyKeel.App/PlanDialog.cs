using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class Dialogs
{
    public async Task<SyncPlan?> ConfirmPlan(SyncPlan plan, bool retry = false, string? freshItem = null,
        SavedVersion? version = null, bool restore = false)
    {
        if (plan.Restore.HasValue || plan.IsArchiveTransfer != (version is not null) || plan.Operations.IsDefaultOrEmpty)
            throw new ArgumentException("Choose the changes to review first.");
        var summary = plan.Summary;
        var moving = summary.Moves > 0;
        var title = moving ? (retry ? "Review remaining moves" : "Review backup moves") :
            version is not null ? (restore ? "Restore saved version" : "Export saved version") :
            freshItem is not null ? "Review fresh backup" : retry ? "Review remaining changes" : "Review and copy";
        var height = moving ? 660 : summary.LinkConflicts switch { 0 => 455, 1 => 555, _ => 690 };
        var (window, body, buttons) = Layout(title, 695, height, id: "PlanReview");
        var destination = plan.Backup.DisplayPath;
        if (version is not null)
        {
            body.Children.Add(Identify(Copyable(
                $"{version.RelativePath}\nSaved {version.SavedUtc.ToLocalTime():G} · {Text.Bytes(version.Bytes)}",
                "Selected version"), "PlanSource"));
            destination = Path.Combine(destination, plan.Operations[^1].RelativePath);
        }
        else
        {
            var source = plan.Original.DisplayPath;
            if (freshItem is not null)
            {
                source = Path.Combine(source, freshItem);
                destination = Path.Combine(destination, freshItem);
            }
            AddPlanPath(body, moving ? "Original" : "From", source, "PlanSource");
        }
        AddPlanPath(body, moving ? "Backup" : "To", destination, "PlanDestination");

        if (version is null)
        {
            var changes = new List<string>();
            Count(summary.Files - summary.Replacements - summary.Links - summary.Moves - summary.IconRepairs, "new file");
            Count(summary.Moves, "verified move");
            Count(summary.IconRepairs, "folder icon repair");
            Count(summary.Replacements, "file replacement");
            Count(summary.Directories, "new folder");
            Count(summary.Links, "link");
            var counts = string.Join("   ·   ", changes);
            if (summary.Reviewed > 0)
                counts += $"\nSelected after conflict review   {summary.Reviewed:N0} of {summary.Replacements:N0} replacements";
            body.Children.Add(Identify(Paragraph(counts, emphasized: true), "PlanCounts"));

            void Count(long count, string label)
            {
                if (count > 0)
                    changes.Add($"{count:N0} {label}{(count == 1 ? "" : "s")}");
            }
        }
        if (moving)
        {
            body.Children.Add(Identify(Paragraph($"Reuse {Text.Bytes(summary.ReusedBytes)} of existing backup data.",
                emphasized: true), "MoveBytes"));
            body.Children.Add(Paragraph("Each listed backup file will move to its new name, so the previous name will disappear. " +
                "CopyKeel checks both files again with SHA-256 before moving. Existing destinations and original files are kept untouched. " +
                "Old folders and other backup-only files stay in place. Moves keep the backup file's permissions and details. " +
                "A move does not create a separate saved version."));
            AddMoveNames(body, plan);
        }
        if (summary.Replacements > 0)
            body.Children.Add(Identify(Paragraph(plan.Options.PreserveVersions
                ? "CopyKeel will replace existing files and keep the previous copies in Saved versions."
                : "Replacing these files will overwrite the backup copies. Previous versions are off.", emphasized: true),
                "ReplacementWarning"));
        else if (version is not null)
            body.Children.Add(Paragraph("Creates a new file at this location. The saved version stays available."));
        if (freshItem is not null)
            body.Children.Add(Paragraph("This copy uses the whole item, ignoring scan depth and exclusions."));

        var space = summary.Space;
        var available = summary.AvailableBytes is long free ? Text.Bytes(free) : "Unknown";
        var enough = summary.AvailableBytes is not long capacity || capacity >= space.Peak;
        var versions = plan.Options.PreserveVersions ? "On" : "Off";
        var check = moving ? "Move check  SHA-256 on both files · No new file data to copy" :
            $"Copy check  {Text.Label(plan.Options.Verification)}   ·   Previous versions  {versions}";
        body.Children.Add(Identify(Paragraph($"Space needed  {Text.Bytes(space.Peak)}   ·   Available  {available}\n" +
            check), "PlanSpace"));
        if (!enough)
            body.Children.Add(Identify(Paragraph("There is not enough free space. Free space or choose fewer items and try again.",
                emphasized: true), "InsufficientSpace"));
        foreach (var warning in summary.Warnings)
            body.Children.Add(Paragraph(warning, emphasized: true));

        var delete = false;
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        if (summary.LinkConflicts > 0)
        {
            body.Children.Add(Paragraph(summary.LinkConflicts == 1
                ? "One link has the same name as an existing backup item."
                : $"{summary.LinkConflicts:N0} links have the same names as existing backup items.",
                emphasized: true));
            body.Children.Add(Paragraph("Choose “Keep both” to save existing items under the names below. " +
                "“Delete old items” permanently removes them after checking the new links, even if versions are on. " +
                "To skip a location, cancel and uncheck its row."));
            AddLinkNames(body, plan);
            AddButton(buttons, "Delete old items…", () =>
            {
                var affected = summary.LinkConflicts == 1
                    ? Path.Combine(destination, plan.Operations[summary.LinkIndexes[0]].RelativePath)
                    : $"All {summary.LinkConflicts:N0} listed locations in {destination}";
                if (!new Dialogs(window).Confirm("Delete old backup items?",
                    $"After the links are installed, CopyKeel will permanently delete the existing items here.\n{affected}\n\n" +
                    "This includes all their files and subfolders, even those only in the backup. " +
                    "Deletion bypasses the Recycle Bin and saved versions. This also applies the rest of the plan.",
                    "Delete old items and copy"))
                    return;
                delete = true;
                window.DialogResult = true;
            }, id: "DeleteDisplaced").IsEnabled = enough;
        }
        var technical = $"Incoming  {Text.Bytes(space.Incoming)}   ·   Estimated growth  {Text.Bytes(space.Growth)}\n" +
            $"Space needed includes temporary work and a {Text.Bytes(space.Margin)} reserve.";
        if (!summary.Notes.IsDefaultOrEmpty)
            technical += "\n" + string.Join("\n", summary.Notes);
        body.Children.Add(new Expander { Header = "Space and file details", Content = Paragraph(technical) });
        var action = moving ? "Move selected files" : version is not null ? (restore ? "Restore version" : "Export version") :
            summary.LinkConflicts > 0 ? "Keep both and copy" : freshItem is not null ? "Create backup" : "Copy now";
        AddButton(buttons, action, () => window.DialogResult = true, primary: true, id: "ApprovePlan").IsEnabled = enough;
        if (window.ShowDialog() != true)
            return null;
        return delete ? await Task.Run(() => plan.WithLinkConflictRemoval(true)) : plan;
    }

    private static void AddPlanPath(Panel body, string label, string path, string id)
    {
        var row = new DockPanel();
        var field = Identify(Copyable(path, label), id);
        row.Children.Add(new Label { Content = label, MinWidth = 52, Target = field });
        row.Children.Add(field);
        body.Children.Add(row);
    }

    private static void AddMoveNames(Panel body, SyncPlan plan)
    {
        const int pageSize = 40;
        var moves = plan.Operations.Where(operation => operation.Type == OperationType.MoveFile).ToArray();
        var paths = Identify(new ListBox { MaxHeight = 145, Margin = new Thickness(0, 0, 0, 8) }, "MoveNames");
        AutomationProperties.SetName(paths, "Previous and new backup paths");
        ScrollViewer.SetHorizontalScrollBarVisibility(paths, ScrollBarVisibility.Auto);
        body.Children.Add(Paragraph("Previous backup name → New backup name", emphasized: true));
        body.Children.Add(paths);
        var pages = new WrapPanel { Visibility = moves.Length > pageSize ? Visibility.Visible : Visibility.Collapsed };
        body.Children.Add(pages);
        var range = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        pages.Children.Add(range);
        var first = 0;
        Button previous = null!, next = null!;
        previous = AddButton(pages, "Previous", () => Show(first - pageSize), id: "PreviousMoves");
        next = AddButton(pages, "Next", () => Show(first + pageSize), id: "NextMoves");
        Show(0);

        void Show(int start)
        {
            first = start;
            var count = Math.Min(pageSize, moves.Length - first);
            var names = new string[count];
            for (var i = 0; i < count; i++)
                names[i] = $"{moves[first + i].PreviousPath}  →  {moves[first + i].RelativePath}";
            paths.ItemsSource = names;
            paths.ScrollIntoView(names[0]);
            range.Text = $"{first + 1:N0}–{first + count:N0} of {moves.Length:N0}";
            previous.IsEnabled = first > 0;
            next.IsEnabled = first + count < moves.Length;
        }
    }

    private static void AddLinkNames(Panel body, SyncPlan plan)
    {
        // Use the immutable plan's offsets. Avoid building strings for every conflict up front.
        const int pageSize = 50;
        var offsets = plan.Summary.LinkIndexes;
        var first = 0;
        var paths = Identify(new ListBox { MaxHeight = 145, Margin = new Thickness(0, 0, 0, 8) }, "LinkNames");
        ScrollViewer.SetHorizontalScrollBarVisibility(paths, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(paths, "Existing backup items and their saved names");
        body.Children.Add(paths);
        var pages = new WrapPanel { Visibility = offsets.Length > pageSize ? Visibility.Visible : Visibility.Collapsed };
        var range = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        pages.Children.Add(range);
        Button previous = null!, next = null!;
        previous = AddButton(pages, "Previous", () => Show(first - pageSize), id: "PreviousLinks");
        next = AddButton(pages, "Next", () => Show(first + pageSize), id: "NextLinks");
        body.Children.Add(pages);
        Show(0);

        void Show(int start)
        {
            first = start;
            var count = Math.Min(pageSize, offsets.Length - first);
            var names = new string[count];
            for (var i = 0; i < count; ++i)
            {
                var operation = plan.Operations[offsets[first + i]];
                var saved = KeptBackup.Name(operation.RelativePath, operation.Keep!.Id);
                names[i] = $"{operation.RelativePath}  →  {saved}";
            }
            paths.ItemsSource = names;
            paths.ScrollIntoView(names[0]);
            range.Text = $"{first + 1:N0}–{first + count:N0} of {offsets.Length:N0}";
            previous.IsEnabled = first > 0;
            next.IsEnabled = first + count < offsets.Length;
        }
    }
}
