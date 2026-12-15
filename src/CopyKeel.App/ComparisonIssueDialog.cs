using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CopyKeel.Core;

namespace CopyKeel.App;

internal enum IssueAction { Close, SelectOriginal, Exclude }

internal sealed partial class Dialogs
{
    public IssueAction ReviewIssue(string path, ComparisonEntry entry, ComparisonIssue issue, bool canExclude,
        Func<bool, string> openExplorer)
    {
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var (window, body, buttons) = Layout("Review comparison item", 630, 420);
        body.Children.Add(Paragraph(path, emphasized: true));
        body.Children.Add(Paragraph(issue.Title, emphasized: true));
        body.Children.Add(Paragraph(issue.NextStep));

        var reviewable = entry.Result.Action == ProposedAction.Review;
        if (reviewable)
        {
            body.Children.Add(Paragraph($"Original modified  {entry.Original?.LastWriteUtc.ToLocalTime():g}\n" +
                $"Backup modified  {entry.Backup?.LastWriteUtc.ToLocalTime():g}"));
            body.Children.Add(Paragraph("Selecting the original adds it to the backup plan. You still review and confirm the plan before copying."));
        }

        var explorerButtons = new WrapPanel();
        AddButton(explorerButtons, "Show original in Explorer", () => feedback.Text = openExplorer(false));
        AddButton(explorerButtons, "Show backup in Explorer", () => feedback.Text = openExplorer(true));
        body.Children.Add(explorerButtons);
        body.Children.Add(feedback);
        if (entry.Result.Status == ComparisonStatus.Error && !string.IsNullOrWhiteSpace(entry.Detail))
            body.Children.Add(new Expander { Header = "Technical details", Content = Paragraph(entry.Detail) });

        var action = IssueAction.Close;
        AddButton(buttons, "Close", window.Close, cancel: true).IsDefault = true;
        if (canExclude)
            AddButton(buttons, "Exclude this path…", () => Finish(IssueAction.Exclude));
        if (reviewable)
            AddButton(buttons, "Select original for backup", () => Finish(IssueAction.SelectOriginal));
        window.ShowDialog();
        return action;

        void Finish(IssueAction selection)
        {
            action = selection;
            window.DialogResult = true;
        }

        static TextBlock Paragraph(string text, bool emphasized = false) => new()
        {
            Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
            FontWeight = emphasized ? FontWeights.SemiBold : FontWeights.Normal
        };
    }
}
