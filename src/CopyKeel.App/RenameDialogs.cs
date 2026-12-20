using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using CopyKeel.Core;

namespace CopyKeel.App;

internal sealed partial class Dialogs
{
    public BackupMoveCandidate[]? ReviewBackupMoves(AdvisoryResult result, bool complete)
    {
        var choices = result.Groups.Select(group => group.Move).OfType<BackupMoveCandidate>()
            .Select(move => new MoveChoice(move)).ToArray();
        if (choices.Length == 0)
        {
            ShowAdvisories(result, duplicates: false, complete, verifiedMoves: true);
            return null;
        }

        var (window, frame, buttons) = Frame("Review renamed and moved files", 945, 565, "RenameReview");
        var summary = $"{choices.Length:N0} verified matches can reuse {Text.Bytes(choices.Sum(choice => choice.Bytes))} already in the backup. " +
             "Matching contents suggest a rename. Check the old backup names you want to move. Other items stay in place.";
        if (!complete)
            summary += "\nOnly scanned items were checked.";
        if (result.Omitted > 0)
            summary += $" {result.Omitted:N0} additional results or issues exceeded the analysis limit.";
        ExplainList(frame, summary);
        var options = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(options, Dock.Top);
        frame.Children.Add(options);
        long count = 0, bytes = 0;
        var selecting = false;
        var checkedText = Identify(Paragraph("", emphasized: true), "MoveSelection");
        AutomationProperties.SetLiveSetting(checkedText, AutomationLiveSetting.Polite);
        DockPanel.SetDock(checkedText, Dock.Top);
        frame.Children.Add(checkedText);

        var grid = ListGrid(frame, "Verified backup moves", choices);
        grid.Columns.Add(MoveCheckColumn());
        Column(grid, "Previous backup path", nameof(MoveChoice.Previous));
        Column(grid, "New backup path", nameof(MoveChoice.Destination));
        Column(grid, "Size", nameof(MoveChoice.Size), 108);
        grid.SizeChanged += (_, args) =>
        {
            if (!args.WidthChanged) return;
            // Give the two potentially long paths the viewport's available
            // width. Minimum widths still allow horizontal scrolling when small.
            var pathWidth = Math.Max(175, (grid.ActualWidth - 64 - 108 - SystemParameters.VerticalScrollBarWidth - 6) / 2);
            grid.Columns[1].Width = pathWidth;
            grid.Columns[2].Width = pathWidth;
        };
        SelectionDetails<MoveChoice>(frame, grid, choice =>
            $"Previous backup path\n{choice.Previous}\nNew backup path\n{choice.Destination}\n" +
            $"{choice.Size} already stored · Both file contents matched with SHA-256.", rows: 8);

        BackupMoveCandidate[]? selected = null;
        AddButton(buttons, "Close", window.Close, cancel: true);
        var review = AddButton(buttons, "Review selected moves…", () =>
        {
            selected = choices.Where(choice => choice.Checked).Select(choice => choice.Move).ToArray();
            if (selected.Length != 0)
                window.DialogResult = true;
        }, primary: true, id: "ReviewMoves");
        AddButton(options, "Check all verified moves", () => SelectAll(true), id: "CheckAllMoves");
        AddButton(options, "Clear checks", () => SelectAll(false), id: "ClearMoveChecks");
        var unavailable = result.Groups.Where(group => group.Move is null).ToArray();
        if (unavailable.Length > 0 || result.Errors.Count > 0 || result.Omitted > 0)
            AddButton(options, "Other matches and issues…", () => new Dialogs(window).ShowAdvisories(
                result with { Groups = unavailable }, duplicates: false, complete, verifiedMoves: true), id: "OtherMatches");

        foreach (var choice in choices)
            choice.PropertyChanged += (_, _) =>
            {
                if (selecting) return;
                var change = choice.Checked ? 1 : -1;
                count += change;
                bytes += change * choice.Bytes;
                Update();
            };
        Update();
        return window.ShowDialog() == true ? selected : null;

        void SelectAll(bool include)
        {
            selecting = true;
            foreach (var choice in choices)
                choice.Checked = include;
            selecting = false;
            count = include ? choices.LongLength : 0;
            bytes = include ? choices.Sum(choice => choice.Bytes) : 0;
            Update();
        }

        void Update()
        {
            checkedText.Text = $"{count:N0} checked · {Text.Bytes(bytes)} to reuse";
            review.IsEnabled = count > 0;
        }
    }

    private static DataGridTemplateColumn MoveCheckColumn()
    {
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(MoveChoice.Checked))
        {
            Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        check.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        check.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        check.SetValue(AutomationProperties.NameProperty, "Include verified move");
        return new DataGridTemplateColumn
        {
            Header = "Check", Width = 64, MinWidth = 64, CellTemplate = new DataTemplate { VisualTree = check }
        };
    }

    private sealed class MoveChoice(BackupMoveCandidate move) : Observable
    {
        private bool selected;
        public BackupMoveCandidate Move { get; } = move;
        public string Previous => Move.PreviousPath;
        public string Destination => Move.NewPath;
        public long Bytes => Move.Size;
        public string Size => Text.Bytes(Bytes);
        public bool Checked { get => selected; set => Set(ref selected, value); }
    }
}
