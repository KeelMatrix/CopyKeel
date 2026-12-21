using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CopyKeel.Core;

namespace CopyKeel.App;

internal enum IssueAction { Close, SelectOriginal, Exclude }

internal sealed partial class Dialogs
{
    public IssueAction ReviewIssue(string path, ComparisonEntry entry, ComparisonIssue issue, bool canExclude,
        Func<bool, Task<string>> openExplorer)
    {
        var (window, body, buttons) = Layout("Review comparison item", 655, 495, id: "ReviewItem");
        body.Children.Add(Identify(Copyable(path, "Relative path"), "ReviewPath"));
        body.Children.Add(Paragraph(issue.Title, emphasized: true));
        body.Children.Add(Identify(Paragraph($"Original   {DescribeSide(entry.Original)}"), "OriginalEvidence"));
        body.Children.Add(Identify(Paragraph($"Backup    {DescribeSide(entry.Backup)}"), "BackupEvidence"));
        body.Children.Add(Identify(Paragraph(Verification(entry)), "ReviewEvidence"));
        body.Children.Add(Identify(Paragraph(issue.NextStep), "ReviewAdvice"));
        var reviewable = entry.Result.Action == ProposedAction.Review;
        if (reviewable)
            body.Children.Add(Paragraph("Selecting the original checks this file for copying. " +
                "Only after you approve the plan will its contents replace the backup at this path.", emphasized: true));

        var feedback = Identify(Paragraph(""), "ExplorerFeedback");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var explorerButtons = new WrapPanel();
        AddButton(explorerButtons, "Show original in Explorer", async () => await Show(false), id: "ShowOriginal");
        AddButton(explorerButtons, "Show backup in Explorer", async () => await Show(true), id: "ShowBackup");
        body.Children.Add(explorerButtons);
        body.Children.Add(feedback);
        if (!string.IsNullOrWhiteSpace(entry.Detail))
            body.Children.Add(new Expander { Header = "Technical details", Content = Copyable(entry.Detail, "Technical details") });

        var action = IssueAction.Close;
        AddButton(buttons, "Close", window.Close, cancel: true);
        if (canExclude)
            AddButton(buttons, "Exclude this path…", () => Finish(IssueAction.Exclude), id: "ExcludePath");
        if (reviewable)
            AddButton(buttons, "Select original", () => Finish(IssueAction.SelectOriginal), primary: true, id: "SelectOriginal");
        window.ShowDialog();
        return action;

        async Task Show(bool backup)
        {
            explorerButtons.IsEnabled = false;
            feedback.Text = "Checking the folder…";
            try
            {
                feedback.Text = await openExplorer(backup);
            }
            catch (Exception failure) when (failure is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
            {
                feedback.Text = ComparisonIssue.Explain(failure.Message);
            }
            finally
            {
                explorerButtons.IsEnabled = true;
                if (window.IsVisible)
                    feedback.BringIntoView();
            }
        }

        void Finish(IssueAction selection)
        {
            action = selection;
            window.DialogResult = true;
        }
    }

    public bool ConfirmReviews(ComparisonSession session, int[] ids)
    {
        var (window, frame, buttons) = Frame("Review file replacements", 935, 530, "BulkReview");
        ExplainList(frame, $"Select all {ids.Length:N0} originals below? After final approval, each will replace " +
            "the backup at the same path, including any newer backup. Cancel to change the selection.");
        var grid = ListGrid(frame, "Backup files that may be overwritten",
            ids.Select(id => new ReviewFile(session, id)).ToArray());
        Column(grid, "Backup path", nameof(ReviewFile.Path));
        Column(grid, "Original", nameof(ReviewFile.Original), 235);
        Column(grid, "Backup", nameof(ReviewFile.Backup), 235);
        Column(grid, "Reason", nameof(ReviewFile.Reason), 160);
        SelectionDetails<ReviewFile>(frame, grid, item => item.FullDetails, rows: 4);
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        AddButton(buttons, "Select originals", () => window.DialogResult = true, primary: true, id: "SelectOriginals")
            .IsEnabled = ids.Length > 0;
        return window.ShowDialog() == true;
    }

    private sealed class ReviewFile(ComparisonSession session, int id)
    {
        private ComparisonEntry Entry => session.Get(id);
        public string Path => session.GetPath(id);
        public string Original => DescribeSide(Entry.Original, compact: true);
        public string Backup => DescribeSide(Entry.Backup, compact: true);
        public string Reason => Entry.Result.Status == ComparisonStatus.Conflict ? "Backup newer" : "Copies differ";
        public string FullDetails => $"{System.IO.Path.Combine(session.Backup.DisplayPath, Path)}\n" +
            $"Original   {DescribeSide(Entry.Original)}\nBackup    {DescribeSide(Entry.Backup)}\n{Verification(Entry)}";
    }

    private static string DescribeSide(FileStamp? stamp, bool compact = false)
    {
        if (stamp is not { } item)
            return "No details available";
        var label = item switch
        {
            { Link: not null } => "Link",
            { Reparse: true } => "Link or placeholder",
            { IsDirectory: true } => "Folder",
            _ => compact ? Text.Bytes(item.Size) : $"{item.Size:N0} bytes"
        };
        return compact ? $"{label} · {item.LastWriteUtc.ToLocalTime():g}" :
            $"{label} · Modified {item.LastWriteUtc.ToLocalTime():G}";
    }

    private static string Verification(ComparisonEntry entry) => entry.Result.Verification switch
    {
        VerificationState.Sha256Different => "SHA-256 checks confirmed that the file contents differ.",
        VerificationState.Sha256Match => "The file contents matched in a SHA-256 check.",
        VerificationState.FolderIconMatch => "The portable folder icon settings matched in a SHA-256 check.",
        VerificationState.FolderIconDifferent => "The existing settings differ from the portable version of the folder icon settings.",
        VerificationState.SizeDifferent => "The file sizes differ. No content check was needed.",
        VerificationState.LinkMatch => "The links have the same target.",
        VerificationState.Metadata => "Compared size and modification time. File contents were not checked.",
        VerificationState.Revalidate => "Verification was interrupted. Compare again to check these files.",
        _ => "Contents could not be compared."
    };
}
