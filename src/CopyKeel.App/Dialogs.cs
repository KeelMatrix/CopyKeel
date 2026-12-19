using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CopyKeel.Core;
using CopyKeel.Infrastructure;
using Microsoft.Win32;

namespace CopyKeel.App;

internal sealed partial class Dialogs(Window owner)
{
    public string? Folder(string title, string current)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (Directory.Exists(current))
            dialog.InitialDirectory = current;
        return dialog.ShowDialog(owner) == true ? dialog.FolderName : null;
    }

    public (string Original, string BackupParent)? FreshBackup(string original, string backup)
    {
        var (window, body, buttons) = Layout("Fresh backup", 660, 380);
        body.Children.Add(new TextBlock
        {
            Text = "Choose one file or folder and the folder in which its new copy should be created. The item must be absent from the backup. This copies the entire selected item, including hidden files and subfolders.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        var source = Field(body, "Original file or folder", original);
        var browseSource = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        body.Children.Add(browseSource);
        AddButton(browseSource, "Choose file…", () =>
        {
            var dialog = new OpenFileDialog { Title = "Choose original file", Filter = "All files|*.*" };
            if (dialog.ShowDialog(window) == true)
                source.Text = dialog.FileName;
        });
        AddButton(browseSource, "Choose folder…", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose original folder" };
            if (dialog.ShowDialog(window) == true)
                source.Text = dialog.FolderName;
        });
        var destination = Field(body, "Backup parent folder", backup);
        AddButton(body, "Choose backup folder…", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose folder in which to create the new copy" };
            if (Directory.Exists(destination.Text))
                dialog.InitialDirectory = destination.Text;
            if (dialog.ShowDialog(window) == true)
                destination.Text = dialog.FolderName;
        });
        var target = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        body.Children.Add(target);
        source.TextChanged += (_, _) => ShowTarget();
        destination.TextChanged += (_, _) => ShowTarget();
        ShowTarget();
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        AddButton(buttons, "Prepare backup", () => window.DialogResult = true, primary: true);
        return window.ShowDialog() == true ? (source.Text.Trim(), destination.Text.Trim()) : null;

        void ShowTarget()
        {
            try
            {
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(source.Text.Trim()));
                target.Text = string.IsNullOrWhiteSpace(destination.Text) || string.IsNullOrWhiteSpace(name)
                    ? "Choose both paths to see the new location."
                    : $"New copy  {Path.Combine(destination.Text.Trim(), name)}";
            }
            catch (ArgumentException)
            {
                target.Text = "Enter valid original and backup paths.";
            }
        }
    }

    public string? OpenProfile()
    {
        var dialog = new OpenFileDialog { Title = "Import CopyKeel profile", Filter = "CopyKeel profile (*.json)|*.json" };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public string? Save(string title, string suggested, string filter)
    {
        var dialog = new SaveFileDialog { Title = title, Filter = filter, FileName = suggested, OverwritePrompt = false };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    public bool Confirm(string title, string message, string action, bool defaultAction = true)
    {
        var (window, body, buttons) = Layout(title, 580, 255);
        body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
        AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true);
        var approve = AddButton(buttons, action, () => window.DialogResult = true, primary: true);
        approve.IsDefault = defaultAction;
        return window.ShowDialog() == true;
    }

    public bool ConfirmPlan(SyncPlan plan, out SyncPlan approved, bool retry = false, string? freshItem = null)
    {
        approved = plan;
        var summary = plan.Summary;
        var options = plan.Options;
        var original = freshItem is null ? plan.Original.DisplayPath : Path.Combine(plan.Original.DisplayPath, freshItem);
        var backup = freshItem is null ? plan.Backup.DisplayPath : Path.Combine(plan.Backup.DisplayPath, freshItem);
        var details = $"Original  {original}\nBackup  {backup}\n\n" +
            $"{summary.Files:N0} files · {summary.Directories:N0} folders · {summary.Reviewed:N0} reviewed replacements\n" +
            $"Incoming {Text.Bytes(summary.Space.Incoming)} · storage growth {Text.Bytes(summary.Space.Growth)}\n" +
            $"Peak additional space {Text.Bytes(summary.Space.Peak)} including {Text.Bytes(summary.Space.Margin)} reserve\n" +
            $"Verification {Text.Label(options.Verification)} · Previous versions {(options.PreserveVersions ? "On" : "Off")}\n" +
            "Duration will be estimated from measured performance once copying begins.";
        if (summary.Warnings.Length > 0)
            details += "\n\n" + string.Join("\n", summary.Warnings);
        var kept = plan.Operations.Where(item => item.Keep is not null).ToArray();
        if (kept.Length > 0)
        {
            var (window, body, buttons) = Layout("Approve backup changes", 700, 560);
            body.Children.Add(new TextBlock
            {
                Text = $"Links and existing backup items at {kept.Length:N0} location(s)", FontWeight = FontWeights.SemiBold
            });
            body.Children.Add(new TextBlock
            {
                Text = "The original contains links where the backup already has an item. Choose whether to keep the old items under the names shown below, or permanently delete the old items after copying and checking the links. Cancel and untick any rows you want to skip.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 8)
            });
            var paths = new ListBox
            {
                ItemsSource = kept.Select(item => $"{item.RelativePath}  →  {KeptBackup.Name(item.RelativePath, item.Keep!.Id)}"),
                MaxHeight = 160, Margin = new Thickness(0, 0, 0, 12)
            };
            AutomationProperties.SetName(paths, "Backup items and their new names");
            body.Children.Add(paths);
            body.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
            AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true);
            var remove = false;
            AddButton(buttons, "Replace links and delete old items…", () =>
            {
                if (!Confirm("Permanently delete existing backup items",
                    $"Delete the entire existing item (including any files and subfolders inside it) at all {kept.Length:N0} listed backup locations after installing the links? These deletions bypass the Recycle Bin and previous versions. Any backup-only contents in these folders will be lost.",
                    "Delete old items and apply changes", defaultAction: false))
                    return;
                remove = true;
                window.DialogResult = true;
            });
            AddButton(buttons, "Keep both and apply changes", () => window.DialogResult = true, primary: true).IsDefault = false;
            if (window.ShowDialog() != true)
                return false;
            approved = plan.WithLinkConflictRemoval(remove);
            return true;
        }
        return Confirm(freshItem is not null ? "Approve fresh backup" :
            plan.IsArchiveTransfer ? "Approve version transfer" : retry ? "Approve remaining changes" : "Approve backup changes",
            details, freshItem is not null ? "Create backup" : plan.IsArchiveTransfer ? "Transfer file" : "Apply changes");
    }

    public void Read(string title, string content)
    {
        var (window, body, buttons) = Layout(title, 720, 410);
        var text = new TextBox
        {
            Text = content, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            Height = 300, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(12)
        };
        body.Children.Add(text);
        AddButton(buttons, "Close", window.Close, cancel: true);
        window.ShowDialog();
    }

    public string? Name(string title, string initial)
    {
        var (window, body, buttons) = Layout(title, 420, 135);
        var input = Field(body, "Profile name", initial);
        input.SelectAll();
        window.Loaded += (_, _) => input.Focus();
        AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true);
        AddButton(buttons, "Save", () =>
        {
            if (input.Text.Trim().Length is > 0 and <= 120)
                window.DialogResult = true;
        }, primary: true);
        return window.ShowDialog() == true ? input.Text.Trim() : null;
    }

    public string[]? Exclusions(string[] initial)
    {
        var (window, body, buttons) = Layout("Exclusions", 580, 560);
        body.Children.Add(new TextBlock
        {
            Text = "Enter one rule per line. When you save, CopyKeel skips matches in both folders. A skipped folder and its contents stay out of the comparison.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        var rules = Field(body, "Exclusion rules", string.Join('\n', initial));
        rules.AcceptsReturn = true;
        rules.Height = 130;
        rules.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

        var examples = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) };
        foreach (var (pattern, meaning) in new[]
        {
            ("Thumbs.db", "This exact name in any folder"),
            ("*.tmp", "Any name ending in .tmp"),
            ("/Photos/notes.txt", "Only this path relative to the selected folder"),
            ("**/node_modules/**", "Folders named node_modules anywhere, including their contents"),
            ("report-?.txt", "One character after the dash, such as report-1.txt")
        })
        {
            if (examples.Inlines.Count != 0)
                examples.Inlines.Add(new System.Windows.Documents.LineBreak());
            examples.Inlines.Add(new System.Windows.Documents.Run(pattern) { FontFamily = new("Consolas") });
            examples.Inlines.Add("  —  " + meaning);
        }
        examples.Inlines.Add(new System.Windows.Documents.LineBreak());
        examples.Inlines.Add("Use Settings to exclude files and folders marked hidden or system.");
        body.Children.Add(new Expander { Header = "Rule examples", Content = examples, Margin = new Thickness(0, 0, 0, 16) });

        var target = Field(body, "Check a rule or path", "");
        body.Children.Add(new TextBlock
        {
            Text = "Paste a rule to check it, or enter a path like src/node_modules to see whether your rules would skip it.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var checkControls = new WrapPanel();
        body.Children.Add(checkControls);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        body.Children.Add(feedback);
        string[]? valid = null;
        AddButton(checkControls, "Check", CheckInput);
        target.TextChanged += (_, _) => feedback.Text = "";
        rules.TextChanged += (_, _) => feedback.Text = "";
        target.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                args.Handled = true;
                CheckInput();
            }
        };
        AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true);
        AddButton(buttons, "Save rules", () =>
        {
            try
            {
                valid = ReadRules();
                _ = new Exclusions(valid);
                window.DialogResult = true;
            }
            catch (ArgumentException failure)
            {
                feedback.Text = failure.Message;
            }
        }, primary: true);
        return window.ShowDialog() == true ? valid : null;

        void CheckInput()
        {
            try
            {
                feedback.Text = CheckExclusion(ReadRules(), target.Text);
            }
            catch (ArgumentException failure)
            {
                feedback.Text = failure.Message;
            }
        }

        string[] ReadRules() => rules.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool IsRule(string text) => text.StartsWith('/') || text.Contains('*') || text.Contains('?');

    internal static string CheckExclusion(string[] rules, string example)
    {
        var input = example.Trim();
        if (input.Length == 0)
            return "Enter a rule or a file or folder path to check.";
        if (IsRule(input))
        {
            if (input.StartsWith('/') && (input.Contains('*') || input.Contains('?')))
                return "A rule starting with / names one exact path. For a wildcard pattern, use a rule like src/*.tmp.";
            _ = new Exclusions([input]);
            return rules.Contains(input, StringComparer.OrdinalIgnoreCase)
                ? "Valid rule. It is in the list above and will be applied when you save."
                : "Valid rule. Add it to Exclusion rules above to apply it when you save.";
        }

        var path = input.Replace('/', '\\');
        try
        {
            RelativePath.Validate(path);
        }
        catch (ArgumentException)
        {
            return "Use a path inside the original or backup folder without a drive letter, such as src/report.txt.";
        }

        var exclusions = new Exclusions(rules);
        if (exclusions.Matches(path, FileAttributes.Normal))
            return "This path matches a rule and would be skipped in both folders.";
        for (var parent = RelativePath.Parent(path); parent.Length > 0; parent = RelativePath.Parent(parent))
            if (exclusions.Matches(parent, FileAttributes.Directory))
                return $"This path would be skipped because its parent folder “{parent}” matches a rule.";
        if (exclusions.Matches(path, FileAttributes.Directory))
            return "If this path is a folder, it and its contents would be skipped. A file at this path would be kept.";
        return "This path matches no exclusion rule in the list above.";
    }

    public Window CreateSettingsWindow(AppSettings settings, ComparisonOptions comparison, CopyOptions copy,
        Action<AppSettings, ComparisonOptions, CopyOptions> apply)
    {
        var feedback = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var (window, body, buttons) = Layout("Settings", 580, 580, feedback);
        window.Title = "Settings";
        var theme = Explain(Choice(body, "Theme", Enum.GetValues<AppTheme>(), settings.Theme),
            "System follows your Windows appearance. Light and Dark set it for CopyKeel.");
        var verification = Explain(Choice(body, "Check copied files", new[] { "Basic", "Size", "SHA-256" }, Text.Label(copy.Verification)),
            "Basic checks that the expected number of bytes was copied.\n" +
            "Size adds an extra size check on the new file.\n" +
            "SHA-256 reads the new copy again to check its contents against the original.");
        var page = Explain(Field(body, "Results per page (100–2000)", settings.PageSize.ToString()),
            "How many results appear before you need to switch to the next page.");
        var tolerance = Explain(Field(body, "File time tolerance (0–60000 ms)", comparison.ToleranceMilliseconds.ToString()),
            "Modification times within this gap count as equal during comparison. 2000 ms is 2 seconds.");
        var enumeration = Explain(Field(body, "Folder scans at once (1–2)", comparison.EnumerationWorkers.ToString()),
            "1 scans the original and backup one at a time. 2 can scan both at once.");
        var hashing = Explain(Field(body, "File content checks at once (1–8)", comparison.HashWorkers.ToString()),
            "Limits how many files CopyKeel checks at once when a comparison needs to read file contents.");
        var copies = Explain(Field(body, "Files copied at once (1–8)", copy.Workers.ToString()),
            "1 copies one file at a time. Higher values may be faster on SSDs and slower on hard drives.");
        var retries = Explain(Field(body, "Copy retry attempts (0–5)", copy.Retries.ToString()),
            "Extra tries after a temporary problem, such as a locked file. With 0, each copy gets one attempt.");
        var hidden = Flag("Exclude hidden files and folders", comparison.ExcludeHidden,
            "Skip items marked Hidden in Windows when comparing the original and backup.");
        var system = Flag("Exclude system files and folders", comparison.ExcludeSystem,
            "Skip items marked System in Windows when comparing the original and backup.");
        var versions = Flag("Preserve previous backup versions", copy.PreserveVersions,
            "Keep the old backup file when it is replaced. Saved versions use extra disk space.");
        AddButton(buttons, "Reset defaults", () =>
        {
            theme.SelectedItem = AppTheme.System;
            verification.SelectedIndex = 1;
            page.Text = "500";
            tolerance.Text = "2000";
            enumeration.Text = hashing.Text = copies.Text = "1";
            retries.Text = "2";
            hidden.IsChecked = system.IsChecked = versions.IsChecked = false;
            feedback.Text = "";
        }).ToolTip = "Fill in the standard settings. Apply or Save to use them.";
        AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true).ToolTip =
            "Close and discard edits made since you last applied settings.";
        AddButton(buttons, "Apply", () => ApplyChanges(close: false)).ToolTip =
            "Use these settings and keep this window open.";
        AddButton(buttons, "Save", () => ApplyChanges(close: true), primary: true).ToolTip =
            "Use these settings and close this window.";
        return window;

        void ApplyChanges(bool close)
        {
            try
            {
                var nextSettings = settings with { Theme = (AppTheme)theme.SelectedItem, PageSize = int.Parse(page.Text) };
                var nextComparison = comparison with
                {
                    ToleranceMilliseconds = int.Parse(tolerance.Text), HashWorkers = int.Parse(hashing.Text),
                    EnumerationWorkers = int.Parse(enumeration.Text), ExcludeHidden = hidden.IsChecked == true,
                    ExcludeSystem = system.IsChecked == true
                };
                var nextCopy = copy with { Workers = int.Parse(copies.Text), Retries = int.Parse(retries.Text),
                    Verification = (VerificationMode)verification.SelectedIndex, PreserveVersions = versions.IsChecked == true };
                nextSettings.Validate();
                nextComparison.Validate();
                nextCopy.Validate();
                apply(nextSettings, nextComparison, nextCopy);
                if (close)
                    window.DialogResult = true;
                else
                    feedback.Text = "Settings applied.";
            }
            catch (Exception failure) when (failure is ArgumentException or FormatException or OverflowException
                or IOException or UnauthorizedAccessException)
            {
                feedback.Text = failure.Message;
            }
        }

        CheckBox Flag(string label, bool value, string explanation)
        {
            var check = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 2, 0, 4) };
            body.Children.Add(check);
            return Explain(check, explanation);
        }

        T Explain<T>(T control, string explanation) where T : Control
        {
            var margin = control.Margin;
            control.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 4);
            AutomationProperties.SetHelpText(control, explanation);
            body.Children.Add(new TextBlock
            {
                Text = explanation, TextWrapping = TextWrapping.Wrap,
                Style = (Style)owner.FindResource("Caption"),
                Margin = new Thickness(0, 0, 0, 10)
            });
            return control;
        }
    }

    public (SavedVersion Item, string Action)? Versions(VersionInventory inventory)
    {
        var (window, body, buttons) = Layout("Previous backup versions", 820, 530);
        body.Children.Add(new TextBlock
        {
            Text = $"{inventory.Versions.Count:N0} saved versions. Restore writes to the backup location.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, ItemsSource = inventory.Versions,
            Height = 345, EnableRowVirtualization = true, SelectionMode = DataGridSelectionMode.Single
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "Backup relative path", Binding = new Binding("RelativePath"),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
        grid.Columns.Add(new DataGridTextColumn { Header = "Saved (UTC)", Binding = new Binding("SavedUtc") { StringFormat = "yyyy-MM-dd HH:mm:ss" } });
        grid.Columns.Add(new DataGridTextColumn { Header = "Bytes", Binding = new Binding("Bytes") { StringFormat = "N0" } });
        body.Children.Add(grid);
        if (inventory.Warnings.Count > 0)
            body.Children.Add(new TextBlock { Text = string.Join("\n", inventory.Warnings.Take(3)), TextWrapping = TextWrapping.Wrap });
        (SavedVersion, string)? result = null;
        AddButton(buttons, "Close", window.Close, cancel: true);
        AddButton(buttons, "Clean up", () => Choose("Remove"));
        AddButton(buttons, "Export…", () => Choose("Export"));
        AddButton(buttons, "Restore to backup…", () => Choose("Restore"), primary: true);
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

    private (Window Window, StackPanel Body, StackPanel Buttons) Layout(string title, double width, double height,
        FrameworkElement? footerStatus = null)
    {
        var window = new Window
        {
            Owner = owner, Title = title + " · CopyKeel", Width = width, SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(400, SystemParameters.WorkArea.Height - 50), MinWidth = 360, ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            FontFamily = owner.FontFamily, FontSize = owner.FontSize
        };
        window.SetResourceReference(Control.BackgroundProperty, "WindowSurface");
        var layout = new DockPanel { Margin = new Thickness(22) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        if (footerStatus is not null)
        {
            DockPanel.SetDock(footerStatus, Dock.Bottom);
            layout.Children.Add(footerStatus);
        }
        var heading = new TextBlock { Text = title, FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);
        var body = new StackPanel();
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = Math.Min(height, window.MaxHeight - 145) });
        window.Content = layout;
        return (window, body, buttons);
    }

    private Button AddButton(Panel buttons, string label, Action action, bool primary = false, bool cancel = false)
    {
        var button = new Button { Content = label, IsDefault = primary, IsCancel = cancel,
            Style = (Style)owner.FindResource(primary ? "PrimaryButton" : "ToolbarButton") };
        button.Click += (_, _) => action();
        buttons.Children.Add(button);
        return button;
    }

    private static TextBox Field(Panel body, string title, string value)
    {
        var box = new TextBox { Text = value, Margin = new Thickness(0, 0, 0, 9) };
        body.Children.Add(new Label { Content = title, Target = box, Padding = new Thickness(0, 0, 0, 3) });
        body.Children.Add(box);
        return box;
    }

    private static ComboBox Choice<T>(Panel body, string title, IEnumerable<T> choices, T selected)
    {
        var box = new ComboBox { ItemsSource = choices, SelectedItem = selected, Margin = new Thickness(0, 0, 0, 9) };
        body.Children.Add(new Label { Content = title, Target = box, Padding = new Thickness(0, 0, 0, 3) });
        body.Children.Add(box);
        return box;
    }
}
