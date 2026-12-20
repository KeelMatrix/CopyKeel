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
        var (window, body, buttons) = Layout("Review interrupted changes", 740, 515, id: "Recovery");
        if (!string.IsNullOrWhiteSpace(feedback))
            body.Children.Add(Paragraph(ComparisonIssue.Explain(feedback), emphasized: true));

        var picker = Identify(new ComboBox
        {
            ItemsSource = items, DisplayMemberPath = nameof(RecoveryReviewItem.OriginalLocation),
            Margin = new Thickness(0, 0, 0, 10)
        }, "RecoveryPicker");
        body.Children.Add(new Label { Content = "_Destination when interrupted", Target = picker, Padding = new Thickness(0, 0, 0, 4) });
        body.Children.Add(picker);
        var name = Identify(Paragraph("", emphasized: true), "RecoveryName");
        var reason = Identify(Paragraph(""), "RecoveryReason");
        var remaining = Identify(Paragraph(""), "RemainingFiles");
        var guidance = Identify(Paragraph(""), "RecoveryAdvice");
        AutomationProperties.SetLiveSetting(guidance, AutomationLiveSetting.Polite);
        body.Children.Add(name);
        body.Children.Add(reason);
        body.Children.Add(remaining);
        body.Children.Add(guidance);

        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        body.Children.Add(actions);
        RecoveryDialogSelection? result = null;
        var retry = AddButton(actions, "Retry automatically…", () => Choose(RecoveryReviewAction.RetryAutomatic), id: "RetryRecovery");
        var restore = AddButton(actions, "Restore previous…", () => Choose(RecoveryReviewAction.RestorePrevious), id: "RestorePrevious");
        var preserve = AddButton(actions, "Preserve conflicts…", () => Choose(RecoveryReviewAction.PreserveConflicts), id: "PreserveConflicts");
        var complete = AddButton(actions, "Mark resolved…", () => Choose(RecoveryReviewAction.Complete), id: "MarkResolved");
        var evidence = Identify(Copyable("", "Recovery evidence"), "RecoveryEvidence");
        var details = Identify(new Expander { Header = "Locations and technical evidence", Content = evidence }, "EvidenceDetails");
        body.Children.Add(details);
        var explorer = AddButton(buttons, "Open folder in Explorer", () => Choose(null), id: "RecoveryExplorer");
        AddButton(buttons, "Refresh", () =>
        {
            result = new(picker.SelectedItem as RecoveryReviewItem, null, Refresh: true);
            window.DialogResult = true;
        }, id: "RefreshRecovery");
        AddButton(buttons, "Close", window.Close, cancel: true);
        picker.SelectionChanged += (_, _) => ShowSelected();
        picker.SelectedItem = items.FirstOrDefault(item => item.Id == selectedId) ?? items[0];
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

            name.Text = (item.IsMove ? "Interrupted move · " : item.IsRestore ? "Interrupted restore · " : "") +
                System.IO.Path.GetFileName(item.OriginalLocation);
            reason.Text = ComparisonIssue.Explain(item.Reason, item.IsRestore);
            remaining.Text = item.IsMove
                ? $"New backup name · {State(item.Installed)}\n{item.OriginalLocation}\nPrevious backup name · {State(item.Previous)}\n{item.MoveSourceLocation}"
                : $"Destination   {State(item.Installed)}\nPrevious copy   {State(item.Previous)}\nTemporary copy   {State(item.Temporary)}";
            if (item.PreservedFiles.Count != 0)
                remaining.Text += $"\n{item.PreservedFiles.Count:N0} items saved separately. See locations below.";
            var options = new List<string>();
            if (item.IsRestore)
                options.Add("Recovery checks the restore folder only. The source backup stays unchanged.");
            if (restore.IsEnabled)
                options.Add("Restore previous returns the identified old copy to the empty location.");
            if (preserve.IsEnabled)
                options.Add("Preserve conflicts moves the uncertain items to unused names so you can keep and inspect them.");
            if (complete.IsEnabled)
                options.Add(item.IsMove
                    ? "Mark resolved only after checking both names and ensuring the file is accounted for. No files are changed."
                    : "Mark resolved keeps the files where they are and clears this record after a final check.");
            if (retry.IsEnabled)
                options.Add(item.IsMove ? "Retry identifies the verified file at its old or new name and leaves it there."
                    : "Retry checks again and completes any repair the evidence allows.");
            if (!explorer.IsEnabled)
                options.Add(item.Id == Guid.Empty
                    ? "CopyKeel cannot verify this record. Keep the record and files for inspection."
                    : "Reconnect the destination drive, check that you have access, then choose Refresh.");
            if (options.Count == 0)
                options.Add("Inspect the files in Explorer and refresh this review. Keep every copy until you know which is correct.");
            guidance.Text = string.Join("\n", options);
            details.IsExpanded = false;
            evidence.Text = $"Recorded location\n{item.OriginalLocation}\n\nAffected destination\n{item.DestinationPath}\n\n" +
                $"Expected volume\n{item.ExpectedVolume}\n\nOperation stage\n{item.Stage}\n\n" +
                $"Why automatic recovery stopped\n{item.Reason}\n\nVerification evidence\n{item.VerificationEvidence}\n\n" +
                Section("Installed file", item.Installed) + Section("Previous copy", item.Previous) +
                Section("Temporary file", item.Temporary);
            if (item.PreservedFiles.Count != 0)
                evidence.AppendText("Preserved files\n" + string.Join("\n", item.PreservedFiles));
            evidence.ScrollToHome();

            bool Available(RecoveryReviewAction action) => item?.AvailableActions.Contains(action) == true;
        }

        static string State(RecoveryReviewFile file) => file.State switch
        {
            RecoveryFileState.Present => "Item found",
            RecoveryFileState.Absent => "Empty",
            _ => "Could not check"
        };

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
            RecoveryReviewAction.RetryAutomatic when item.IsMove => ("Check interrupted move",
                "Check both recorded backup names and verify the identified file. No file will be moved or removed."),
            RecoveryReviewAction.RetryAutomatic => ("Retry automatic recovery",
                "Recheck this record and apply the repair supported by its evidence. If the new copy is verified, CopyKeel may remove the previous file."),
            RecoveryReviewAction.RestorePrevious when item.IsRestore => ("Return previous file",
                "Return the file that was in the restore folder before this restore. Its name must be free. The source backup stays unchanged."),
            RecoveryReviewAction.RestorePrevious => ("Restore previous backup",
                "Move the identified previous backup to the destination. The destination must be vacant."),
            RecoveryReviewAction.PreserveConflicts => ("Preserve conflicting files",
                "Move the conflicting files to separate, unused names in the affected folder so they remain available for inspection."),
            RecoveryReviewAction.Complete when item.IsMove => ("Mark move resolved",
                $"Confirm that you checked both backup locations and accounted for the moved file, including any copy you saved elsewhere. " +
                $"CopyKeel will clear this record without changing files.\n\nPrevious name\n{item.MoveSourceLocation}"),
            RecoveryReviewAction.Complete => ("Mark recovery resolved",
                "Confirm that you reviewed the files for this record. CopyKeel will keep the files and remove the active record once every file is accounted for."),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        return Confirm(title, $"{item.OriginalLocation}\n\n{message}\n\nChecked location\n{item.DestinationPath}", title);
    }
}
