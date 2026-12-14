using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed record RecoveryDialogSelection(RecoveryReviewItem? Item, RecoveryReviewAction? Action, bool Refresh = false);

internal sealed partial class Dialogs
{
    public RecoveryDialogSelection? ReviewRecovery(IReadOnlyList<RecoveryReviewItem> items, string? feedback, Guid? selectedId)
    {
        var (window, body, buttons) = Layout("Review interrupted changes", 840, 565);
        if (!string.IsNullOrWhiteSpace(feedback))
        {
            body.Children.Add(new TextBlock
            {
                Text = feedback,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
        }

        var picker = new ComboBox
        {
            ItemsSource = items,
            DisplayMemberPath = nameof(RecoveryReviewItem.DestinationPath),
            Margin = new Thickness(0, 0, 0, 10)
        };
        body.Children.Add(new Label { Content = "_Interrupted change", Target = picker, Padding = new Thickness(0, 0, 0, 4) });
        body.Children.Add(picker);
        var evidence = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Height = 300,
            Padding = new Thickness(12)
        };
        AutomationProperties.SetName(evidence, "Recovery evidence");
        body.Children.Add(evidence);
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(actions);

        RecoveryDialogSelection? result = null;
        var retry = AddButton(actions, "Retry automatically…", () => Choose(RecoveryReviewAction.RetryAutomatic));
        var restore = AddButton(actions, "Restore previous…", () => Choose(RecoveryReviewAction.RestorePrevious));
        var preserve = AddButton(actions, "Preserve conflicts…", () => Choose(RecoveryReviewAction.PreserveConflicts));
        var complete = AddButton(actions, "Mark resolved…", () => Choose(RecoveryReviewAction.Complete));
        var explorer = AddButton(buttons, "Open folder in Explorer", () => Choose(null));
        AddButton(buttons, "Refresh", () =>
        {
            result = new(picker.SelectedItem as RecoveryReviewItem, null, Refresh: true);
            window.DialogResult = true;
        });
        AddButton(buttons, "Close", window.Close, cancel: true);
        picker.SelectionChanged += (_, _) => ShowSelected();
        picker.SelectedItem = items.FirstOrDefault(item => item.Id == selectedId) ?? items[0];
        ShowSelected();
        return window.ShowDialog() == true ? result : null;

        void ShowSelected()
        {
            var item = picker.SelectedItem as RecoveryReviewItem;
            retry.IsEnabled = Available(RecoveryReviewAction.RetryAutomatic);
            restore.IsEnabled = Available(RecoveryReviewAction.RestorePrevious);
            preserve.IsEnabled = Available(RecoveryReviewAction.PreserveConflicts);
            complete.IsEnabled = Available(RecoveryReviewAction.Complete);
            explorer.IsEnabled = item?.CanOpenDirectory == true;
            if (item is null)
                return;

            evidence.Text = $"Affected destination\n{item.DestinationPath}\n\n" +
                $"Expected volume\n{item.ExpectedVolume}\n\nOperation stage\n{item.Stage}\n\n" +
                $"Why automatic recovery stopped\n{item.Reason}\n\nVerification evidence\n{item.VerificationEvidence}\n\n" +
                Section("Installed file", item.Installed) + Section("Previous backup", item.Previous) +
                Section("Temporary file", item.Temporary);
            if (item.PreservedFiles.Count != 0)
                evidence.AppendText("Preserved files\n" + string.Join("\n", item.PreservedFiles));
            evidence.ScrollToHome();

            bool Available(RecoveryReviewAction action) => item?.AvailableActions.Contains(action) == true;
        }

        void Choose(RecoveryReviewAction? action)
        {
            if (picker.SelectedItem is RecoveryReviewItem item &&
                (action is { } selected ? item.AvailableActions.Contains(selected) : item.CanOpenDirectory))
            {
                result = new(item, action);
                window.DialogResult = true;
            }
        }

        static string Section(string label, RecoveryReviewFile? file) =>
            file is null ? $"{label}\nNo location recorded.\n\n" : $"{label}\n{file.Location}\n{file.Evidence}\n\n";
    }

    public bool ConfirmRecovery(RecoveryReviewItem item, RecoveryReviewAction action)
    {
        var (title, message) = action switch
        {
            RecoveryReviewAction.RetryAutomatic => ("Retry automatic recovery",
                "Recheck this record and apply the repair supported by its evidence. Verified rollback cleanup can remove the previous file."),
            RecoveryReviewAction.RestorePrevious => ("Restore previous backup",
                "Move the identified previous backup to the destination. The destination must be vacant."),
            RecoveryReviewAction.PreserveConflicts => ("Preserve conflicting files",
                "Move the conflicting files to separate, unused names in the affected folder so they remain available for inspection."),
            RecoveryReviewAction.Complete => ("Mark recovery resolved",
                "Confirm that you reviewed the files for this record. CopyKeel will keep the files and remove the active record once every file is accounted for."),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return Confirm(title, $"{item.DestinationPath}\n\n{message}", title, defaultAction: false);
    }
}
