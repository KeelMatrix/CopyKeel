using System.IO;
using System.Windows;
using System.Windows.Controls;
using CopyKeel.Core;

namespace CopyKeel.App;

internal sealed partial class Dialogs
{
    public string? NewRestoreFolder(Endpoint parent)
    {
        var (window, body, buttons) = Layout("Create an empty restore folder", 540, 330, id: "NewRestoreFolder");
        var name = Identify(Field(body, "New folder name", "Restored files"), "FolderName");
        var path = Copyable("", "New restore folder");
        body.Children.Add(path);
        AddButton(buttons, "Cancel", window.Close, cancel: true);
        var create = AddButton(buttons, "Create folder", () => window.DialogResult = true, primary: true, id: "Create");
        name.TextChanged += (_, _) => Update();
        window.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        Update();
        return window.ShowDialog() == true ? name.Text : null;

        void Update()
        {
            create.IsEnabled = RelativePath.IsSafeName(name.Text) && !Core.Exclusions.IsReservedName(name.Text);
            path.Text = create.IsEnabled ? Path.Combine(parent.DisplayPath, name.Text) : "Enter one valid folder name.";
        }
    }

    public bool ReviewRestoreFiles(RestoreRow[] rows)
    {
        if (rows.Length == 0 || rows.Any(row => !row.Reviewable || row.Entry.Approved))
            throw new ArgumentException("Highlight different files to review.");
        var (window, frame, buttons) = Frame("Which files should you keep?", 985, 470, "RestoreReview");
        ExplainList(frame, $"These {rows.Length:N0} destination file(s) differ from the backup. Replacing them discards " +
            "their current contents, including newer edits. You can still uncheck them before the final restore.");
        var grid = ListGrid(frame, "Files proposed for replacement", rows.Select(row => new RestorePair(row)).ToArray());
        Column(grid, "Relative path", nameof(RestorePair.Path));
        Column(grid, "Backup", nameof(RestorePair.Backup), 225);
        Column(grid, "Destination", nameof(RestorePair.Destination), 225);
        Column(grid, "Modified later", nameof(RestorePair.Newer), 135);
        Column(grid, "Contents", nameof(RestorePair.Check), 142);
        SelectionDetails<RestorePair>(frame, grid, item => item.Details, rows: 4);
        AddButton(buttons, rows.Length == 1 ? "Keep existing file" : "Keep existing files",
            window.Close, primary: true, cancel: true, defaultAction: true);
        AddButton(buttons, rows.Length == 1 ? "Replace with backup file" : $"Replace {rows.Length:N0} with backup files",
            () => window.DialogResult = true, id: "Replace");
        return window.ShowDialog() == true;
    }

    private sealed class RestorePair(RestoreRow row)
    {
        public string Path => row.RelativePath;
        public string Backup => DescribeSide(row.Entry.Original, compact: true);
        public string Destination => DescribeSide(row.Entry.Backup, compact: true);
        public string Check => row.Verified;
        public string Newer => (row.Entry.Original!.Value.LastWriteTicks.CompareTo(row.Entry.Backup!.Value.LastWriteTicks)) switch
        {
            > 0 => "Backup",
            < 0 => "Destination",
            _ => "Same time"
        };
        public string Details => $"{Path}\nBackup   {DescribeSide(row.Entry.Original)}\n" +
            $"Destination   {DescribeSide(row.Entry.Backup)}\n{Verification(row.Entry)}";
    }
}
