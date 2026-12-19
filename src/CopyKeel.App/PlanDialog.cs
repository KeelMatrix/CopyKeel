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
        if (plan.IsArchiveTransfer != (version is not null) || plan.Operations.IsDefaultOrEmpty)
            throw new ArgumentException("Choose the changes to review first.");
        var summary = plan.Summary;
        var title = version is not null ? (restore ? "Restore saved version" : "Export saved version") :
            freshItem is not null ? "Review fresh backup" : retry ? "Review remaining changes" : "Review and copy";
        var (window, body, buttons) = Layout(title, 695, summary.LinkConflicts > 0 ? 695 : 505, id: "PlanReview");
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
            body.Children.Add(Identify(Copyable("From   " + source, "Original"), "PlanSource"));
        }
        body.Children.Add(Identify(Copyable("To   " + destination, "Destination"), "PlanDestination"));

        if (version is null)
        {
            var counts = $"{summary.Files - summary.Replacements - summary.Links:N0} new files   ·   " +
                $"{summary.Replacements:N0} file replacements   ·   {summary.Directories:N0} new folders";
            if (summary.Links > 0)
                counts += $"   ·   {summary.Links:N0} links";
            if (summary.Reviewed > 0)
                counts += $"\n{summary.Reviewed:N0} of the replacements were selected after conflict review.";
            body.Children.Add(Identify(Paragraph(counts, emphasized: true), "PlanCounts"));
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
        body.Children.Add(Identify(Paragraph($"Space needed  {Text.Bytes(space.Peak)}   ·   Available  {available}\n" +
            $"Copy check  {Text.Label(plan.Options.Verification)}   ·   Previous versions  {versions}"), "PlanSpace"));
        if (!enough)
            body.Children.Add(Identify(Paragraph("There is not enough free space. Free space or choose fewer items and try again.",
                emphasized: true), "InsufficientSpace"));
        foreach (var warning in summary.Warnings)
            body.Children.Add(Paragraph(warning, emphasized: true));

        var delete = false;
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        if (summary.LinkConflicts > 0)
        {
            body.Children.Add(Paragraph($"At {summary.LinkConflicts:N0} locations the backup already uses a link’s name.",
                emphasized: true));
            body.Children.Add(Paragraph("Keep both saves the current items beside the new links under the names below. " +
                "Deleting removes the entire old items after the links are installed and checked, even if versions are on. " +
                "Cancel and uncheck any locations you want to skip."));
            AddLinkNames(body, plan);
            AddButton(buttons, "Delete old items…", () =>
            {
                if (!new Dialogs(window).Confirm("Delete old backup items?",
                    $"This also applies the other changes in this plan. After installing the links, permanently delete " +
                    $"the existing items at all {summary.LinkConflicts:N0} listed locations in {destination}?\n\n" +
                    "This includes all files and subfolders inside them, even items only in the backup. " +
                    "These deletions bypass the Recycle Bin and saved versions.",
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
        var action = version is not null ? (restore ? "Restore version" : "Export version") :
            summary.LinkConflicts > 0 ? "Keep both and copy" : freshItem is not null ? "Create backup" : "Copy now";
        AddButton(buttons, action, () => window.DialogResult = true, primary: true, id: "ApprovePlan").IsEnabled = enough;
        if (window.ShowDialog() != true)
            return null;
        return delete ? await Task.Run(() => plan.WithLinkConflictRemoval(true)) : plan;
    }

    private void AddLinkNames(Panel body, SyncPlan plan)
    {
        // Use the immutable plan's offsets. Avoid building strings for every conflict up front.
        const int pageSize = 50;
        var offsets = plan.Summary.LinkIndexes;
        var first = 0;
        var paths = Identify(new ListBox { MaxHeight = 145, Margin = new Thickness(0, 0, 0, 8) }, "LinkNames");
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
