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

    public (string Original, string BackupParent)? FreshBackup(string original, string backup, string? error = null)
    {
        var (window, body, buttons) = Layout("Fresh backup", 655, 545, id: "FreshBackup");
        var feedback = Identify(Paragraph(error is null ? "" : ComparisonIssue.Explain(error), emphasized: true), "FreshError");
        feedback.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        body.Children.Add(feedback);
        body.Children.Add(Paragraph("Copy one file or folder under its own name. The new location must be unused. " +
            "CopyKeel includes subfolders and hidden files, ignoring scan depth and exclusion rules."));
        var source = Identify(Field(body, "Original file or folder", original), "FreshOriginal");
        var browseSource = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        body.Children.Add(browseSource);
        AddButton(browseSource, "Choose file…", () =>
        {
            var dialog = new OpenFileDialog { Title = "Choose original file", Filter = "All files|*.*", DereferenceLinks = false };
            if (dialog.ShowDialog(window) == true)
                source.Text = dialog.FileName;
        });
        AddButton(browseSource, "Choose folder…", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose original folder" };
            if (dialog.ShowDialog(window) == true)
                source.Text = dialog.FolderName;
        });
        var destination = Identify(Field(body, "Create the copy inside this existing folder", backup), "FreshParent");
        AddButton(body, "Choose backup folder…", () =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose folder in which to create the new copy" };
            if (dialog.ShowDialog(window) == true)
                destination.Text = dialog.FolderName;
        });
        var label = Paragraph("New backup location", emphasized: true);
        label.Margin = new Thickness(0, 12, 0, 4);
        body.Children.Add(label);
        var target = Identify(Copyable("", "New backup location"), "FreshDestination");
        body.Children.Add(target);
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        var prepare = AddButton(buttons, "Prepare backup", () => window.DialogResult = true,
            primary: true, id: "PrepareFresh", defaultAction: true);
        source.TextChanged += (_, _) => ShowTarget();
        destination.TextChanged += (_, _) => ShowTarget();
        ShowTarget();
        return window.ShowDialog() == true ? (source.Text.Trim(), destination.Text.Trim()) : null;

        void ShowTarget()
        {
            prepare.IsEnabled = false;
            target.Text = "Choose an original file or folder and an existing backup folder.";
            try
            {
                string input = source.Text.Trim(), output = destination.Text.Trim();
                if (!Path.IsPathFullyQualified(input) || !Path.IsPathFullyQualified(output))
                    return;
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(input)));
                if (string.IsNullOrWhiteSpace(name))
                {
                    target.Text = "To back up a whole drive, use Compare in the main window.";
                    return;
                }
                target.Text = Path.Combine(Path.GetFullPath(output), name);
                prepare.IsEnabled = true;
            }
            catch (Exception failure) when (failure is ArgumentException or IOException or NotSupportedException)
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

    public bool Confirm(string title, string message, string action, bool defaultAction = false)
    {
        var (window, body, buttons) = Layout(title, 580, 300, id: "Confirmation");
        body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 21 });
        AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true);
        var approve = AddButton(buttons, action, () => window.DialogResult = true, primary: true, id: "Confirm");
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
        var (window, body, buttons) = Layout(title, 440, 285, id: "ProfileName");
        var input = Identify(Field(body, "Profile name", initial), "Name");
        var feedback = Paragraph("");
        body.Children.Add(feedback);
        input.SelectAll();
        window.Loaded += (_, _) => input.Focus();
        AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true);
        AddButton(buttons, "Save", () =>
        {
            if (input.Text.Trim().Length is > 0 and <= 120)
                window.DialogResult = true;
            else
            {
                feedback.Text = "Enter a name between 1 and 120 characters.";
                input.Focus();
                input.SelectAll();
            }
        }, primary: true, id: "Save", defaultAction: true);
        return window.ShowDialog() == true ? input.Text.Trim() : null;
    }

    public string[]? Exclusions(string[] initial)
    {
        var (window, body, buttons) = Layout("Exclusions", 590, 580, id: "Exclusions");
        body.Children.Add(new TextBlock
        {
            Text = "Enter one rule per line. Matches are skipped on both sides, including the contents of skipped folders. Save or update a profile to reuse these rules.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        var rules = Identify(Field(body, "Exclusion rules", string.Join('\n', initial)), "Rules");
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

        var target = Identify(Field(body, "Check a rule or path", ""), "CheckPath");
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
                rules.Focus();
                feedback.Text = failure.Message;
                feedback.BringIntoView();
            }
        }, primary: true, id: "SaveRules", defaultAction: true);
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
        Action<AppSettings, ComparisonOptions, CopyOptions> apply, string? profileName = null)
    {
        var feedback = Identify(new TextBlock { TextWrapping = TextWrapping.Wrap }, "SettingsFeedback");
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var (window, body, buttons) = Layout("Settings", 590, 710, feedback, "Settings");
        window.Title = "Settings";
        var advanced = new StackPanel { Margin = new Thickness(6, 10, 0, 0) };
        var tuning = Identify(new Expander { Header = "Advanced comparison and copy settings", Content = advanced }, "Advanced");
        var numbers = new List<(TextBox Input, TextBlock Error, string Label, int Minimum, int Maximum)>();

        body.Children.Add(Paragraph("Application preferences", emphasized: true));
        body.Children.Add(Paragraph("Apply or Save remembers these preferences for every profile."));
        var theme = Explain(body, Choice(body, "Theme", Enum.GetValues<AppTheme>(), settings.Theme), "Theme",
            "System follows your Windows appearance. Light and Dark override it for CopyKeel.");
        var page = Number(body, "Results per page", "PageSize", settings.PageSize, 100, 2000,
            "Choose how many rows appear on each page of the comparison.");

        body.Children.Add(Paragraph("Current comparison and backup", emphasized: true));
        body.Children.Add(Paragraph(profileName is null
            ? "Apply or Save changes this setup. Save a profile from the main window to reuse it later."
            : $"Apply or Save changes this setup. Update “{profileName}” from the main window to keep changes in the profile."));
        var verification = Explain(body,
            Choice(body, "Check copied files", new[] { "Basic", "Size", "SHA-256" }, Text.Label(copy.Verification)),
            "Verification", "Basic checks the number of bytes transferred. Size also checks the new file length. " +
                "SHA-256 reads the new file again to check its contents against the original.");
        var versions = Flag("Preserve previous backup versions", "Versions", copy.PreserveVersions,
            "Keep a copy of each file you replace. Uses extra space and requires a saved profile.");
        var hidden = Flag("Exclude hidden files and folders", "ExcludeHidden", comparison.ExcludeHidden,
            "Skip items marked Hidden in Windows on both sides.");
        var system = Flag("Exclude system files and folders", "ExcludeSystem", comparison.ExcludeSystem,
            "Skip items marked System in Windows on both sides.");

        body.Children.Add(tuning);
        var tolerance = Number(advanced, "Time tolerance in milliseconds", "Tolerance", comparison.ToleranceMilliseconds, 0, 60000,
            "Modification times within this gap count as equal. 2000 milliseconds is 2 seconds.");
        var enumeration = Number(advanced, "Folder scans at once", "EnumerationWorkers", comparison.EnumerationWorkers, 1, 2,
            "1 scans each side in turn. 2 can scan the original and backup at the same time.");
        var hashing = Number(advanced, "File content checks at once", "HashWorkers", comparison.HashWorkers, 1, 8,
            "Limits how many files CopyKeel reads at once when it compares contents.");
        var copies = Number(advanced, "Files copied at once", "CopyWorkers", copy.Workers, 1, 8,
            "1 copies one file at a time. Higher values may be faster on SSDs and slower on hard drives.");
        var retries = Number(advanced, "Extra copy attempts", "Retries", copy.Retries, 0, 5,
            "Try again after a temporary problem such as a locked file. With 0, each copy gets one attempt.");
        AddButton(buttons, "Reset defaults", () =>
        {
            theme.SelectedItem = AppTheme.System;
            verification.SelectedIndex = 1;
            page.Text = "500";
            tolerance.Text = "2000";
            enumeration.Text = hashing.Text = copies.Text = "1";
            retries.Text = "2";
            hidden.IsChecked = system.IsChecked = versions.IsChecked = false;
            foreach (var number in numbers)
                number.Error.Visibility = Visibility.Collapsed;
            feedback.Text = "Defaults shown. Choose Apply or Save to use them.";
        }, id: "ResetDefaults").ToolTip = "Fill in the standard settings. Apply or Save to use them.";
        AddButton(buttons, "Cancel", () => window.DialogResult = false, cancel: true).ToolTip =
            "Discard edits made since you last applied settings.";
        AddButton(buttons, "Apply", () => ApplyChanges(close: false), id: "Apply").ToolTip =
            "Use these settings and keep this window open.";
        AddButton(buttons, "Save", () => ApplyChanges(close: true), primary: true, id: "Save", defaultAction: true).ToolTip =
            "Use these settings and close this window.";
        return window;

        void ApplyChanges(bool close)
        {
            var values = new Dictionary<TextBox, int>();
            foreach (var (input, error, label, min, max) in numbers)
            {
                if (!int.TryParse(input.Text, out var value) || value < min || value > max)
                {
                    if (input.Parent == advanced)
                        tuning.IsExpanded = true;
                    error.Text = $"Enter a whole number from {min} to {max}.";
                    error.Visibility = Visibility.Visible;
                    feedback.Text = $"Check {label.ToLowerInvariant()}.";
                    window.UpdateLayout();
                    input.Focus();
                    input.SelectAll();
                    error.BringIntoView();
                    return;
                }
                values.Add(input, value);
            }

            try
            {
                var nextSettings = settings with { Theme = (AppTheme)theme.SelectedItem, PageSize = values[page] };
                var nextComparison = comparison with
                {
                    ToleranceMilliseconds = values[tolerance], HashWorkers = values[hashing],
                    EnumerationWorkers = values[enumeration], ExcludeHidden = hidden.IsChecked == true,
                    ExcludeSystem = system.IsChecked == true
                };
                var nextCopy = copy with
                {
                    Workers = values[copies], Retries = values[retries],
                    Verification = (VerificationMode)verification.SelectedIndex, PreserveVersions = versions.IsChecked == true
                };
                nextSettings.Validate();
                nextComparison.Validate();
                nextCopy.Validate();
                apply(nextSettings, nextComparison, nextCopy);
                if (close)
                    window.DialogResult = true;
                else
                    feedback.Text = "Settings applied.";
            }
            catch (Exception failure) when (failure is ArgumentException or IOException or UnauthorizedAccessException)
            {
                feedback.Text = ComparisonIssue.Explain(failure.Message);
            }
        }

        CheckBox Flag(string label, string id, bool value, string explanation)
        {
            var check = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 2, 0, 4) };
            body.Children.Add(check);
            return Explain(body, check, id, explanation);
        }

        TextBox Number(Panel parent, string label, string id, int value, int min, int max, string explanation)
        {
            var input = Field(parent, $"{label} ({min}–{max})", value.ToString());
            var error = Identify(Paragraph("", emphasized: true), id + "Error");
            error.Visibility = Visibility.Collapsed;
            AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
            input.TextChanged += (_, _) =>
            {
                error.Visibility = Visibility.Collapsed;
                feedback.Text = "";
            };
            parent.Children.Add(error);
            numbers.Add((input, error, label, min, max));
            return Explain(parent, input, id, explanation);
        }

        T Explain<T>(Panel parent, T control, string id, string explanation) where T : Control
        {
            control.Margin = new Thickness(0, 0, 0, 4);
            AutomationProperties.SetHelpText(control, explanation);
            parent.Children.Add(new TextBlock
            {
                Text = explanation, TextWrapping = TextWrapping.Wrap, Style = (Style)owner.FindResource("Caption"),
                Margin = new Thickness(0, 0, 0, 10)
            });
            return Identify(control, id);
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

    private (Window Window, StackPanel Body, WrapPanel Buttons) Layout(string title, double width, double height,
        FrameworkElement? footerStatus = null, string? id = null)
    {
        var (window, frame, buttons) = Frame(title, width, height, id);
        if (footerStatus is not null)
        {
            DockPanel.SetDock(footerStatus, Dock.Bottom);
            frame.Children.Add(footerStatus);
        }
        var body = new StackPanel();
        frame.Children.Add(Identify(new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false,
            Padding = new Thickness(0, 0, 6, 0)
        }, "DialogScroll"));
        return (window, body, buttons);
    }

    // List windows use their own scrolling surface so paging and row virtualization still work.
    private (Window Window, DockPanel Frame, WrapPanel Buttons) Frame(string title, double width, double height,
        string? id = null)
    {
        var area = SystemParameters.WorkArea;
        var window = new Window
        {
            Owner = owner, Title = title + " · CopyKeel", Width = Math.Min(width, area.Width),
            Height = Math.Min(height, area.Height), MinWidth = Math.Min(360, area.Width),
            MinHeight = Math.Min(285, area.Height), ResizeMode = ResizeMode.CanResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            FontFamily = owner.FontFamily, FontSize = owner.FontSize
        };
        if (id is not null)
            Identify(window, id);
        window.SetResourceReference(Control.BackgroundProperty, "WindowSurface");
        var layout = new DockPanel { Margin = new Thickness(16, 12, 10, 12) };
        var buttons = Identify(new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0)
        }, "DialogActions");
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        var heading = Paragraph(title, emphasized: true);
        heading.FontSize = 20;
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);
        window.Content = layout;
        return (window, layout, buttons);
    }

    private Button AddButton(Panel buttons, string label, Action action, bool primary = false, bool cancel = false,
        string? id = null, bool defaultAction = false)
    {
        var button = new Button
        {
            Content = label, IsDefault = defaultAction, IsCancel = cancel, Margin = new Thickness(0, 4, 6, 0),
            Style = (Style)owner.FindResource(primary ? "PrimaryButton" : "ToolbarButton")
        };
        if (id is not null || cancel)
            Identify(button, id ?? "Cancel");
        button.Click += (_, _) => action();
        buttons.Children.Add(button);
        return button;
    }

    private static T Identify<T>(T element, string id) where T : FrameworkElement
    {
        AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    private static TextBlock Paragraph(string text, bool emphasized = false) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
        FontWeight = emphasized ? FontWeights.SemiBold : FontWeights.Normal
    };

    private static TextBox Copyable(string text, string name)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
            Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(6)
        };
        AutomationProperties.SetName(box, name);
        return box;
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
