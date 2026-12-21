using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using CopyKeel.Core;

namespace CopyKeel.App;

internal abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        Notify(name);
        return true;
    }

    protected void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal sealed class UiCommand(Func<object?, Task> action, Func<bool> allowed, Action<Exception> error) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => allowed();

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
            return;
        try
        {
            await action(parameter);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is reflected in the operation status and report.
        }
        catch (Exception failure)
        {
            error(failure);
        }
    }
}

internal sealed record FilterChoice(string Label, ComparisonStatus? Status, bool NeedsAttentionOnly = false);
internal sealed record DepthChoice(string Label, int? Depth, bool Custom = false);
internal sealed record ComparisonModeChoice(ComparisonMode Value, string Label, string Description);

internal class ResultRow : Observable
{
    private readonly bool flat;
    private readonly Action<ResultRow, bool> change;
    public ResultRow(ComparisonEntry item, string path, Guid session, NodeHandle handle, long revision,
        bool expanded, bool flat, Action<ResultRow, bool> change)
    {
        Entry = item;
        RelativePath = path;
        this.flat = flat;
        this.change = change;
        Session = session;
        Handle = handle;
        Revision = revision;
        Expanded = expanded;
        Indent = new Thickness(flat ? 0 : Math.Clamp(item.Depth - 1, 0, 6) * 9, 0, 0, 0);
    }

    // Keep the DataGrid's row containers, focus and selection when only checks change.
    public void Refresh(ComparisonEntry entry, long revision)
    {
        Revision = revision;
        if (Entry == entry)
            return;
        Entry = entry;
        Notify(string.Empty);
    }

    public ComparisonEntry Entry { get; private set; }
    public Guid Session { get; }
    public NodeHandle Handle { get; }
    public long Revision { get; private set; }
    public int Id => Entry.Id;
    public string Name => Entry.Id == 0 ? "Compared folders" : Entry.Name;
    public string RelativePath { get; }
    public string Status => Unscanned ? (EmptyOnly ? "New · unscanned" : "Unscanned") : Text.Label(Entry.Result.Status);
    public string Action => Entry switch
    {
        { KeepsBoth: true } => "Resolve link",
        { Original.Link: not null, Result.Action: ProposedAction.Copy } => "Copy link",
        { Approved: true, Result.Action: ProposedAction.Review } => "Replace",
        _ when EmptyOnly => "Create empty",
        _ when Unscanned => "Scan first",
        { Result.Action: ProposedAction.Prepare } => "Create folder",
        { Result.Action: ProposedAction.Block or ProposedAction.Report } => "Review",
        _ => Text.Label(Entry.Result.Action)
    };
    public string Verified => Text.Label(Entry.Result.Verification);
    public string Scan => Text.Label(Entry.Scan);
    public bool Unscanned => Entry.IsDirectory && Entry.Scan == ScanState.Unscanned &&
        Entry.Result.Action is not (ProposedAction.Block or ProposedAction.Report);
    private bool EmptyOnly => Unscanned && Entry.Result.Action == ProposedAction.Prepare;
    public string Kind => Entry.Original?.Link is not null || Entry.Backup?.Link is not null ? "Link" :
        Entry.IsDirectory ? "Folder" : "File";
    public string SelectionHelp => EmptyOnly
        ? "Checking this creates an empty folder. Highlight it and choose Scan and select to include its contents."
        : Entry.IsDirectory
            ? $"Checked {Entry.SelectedCount:N0} of {Entry.CandidateCount:N0} available changes. A dash means some are checked. Checking a folder includes discovered changes, even those hidden by filters. Required parent folders are created automatically."
            : "Check this change to include it in the plan. Highlighting alone does not check it.";
    public string Detail
    {
        get
        {
            var reason = NeedsReview ? ComparisonIssue.For(Entry)?.Title : Entry.Detail;
            var tip = Unscanned ? EmptyOnly ? SelectionHelp : "Choose Scan and select to include unchecked contents." :
                Entry.IsDirectory && CanPick ? SelectionHelp : reason;
            return $"{Kind} · {RelativePath}" +
                (Entry.IsDirectory ? "" : $"\nOriginal  {OriginalSize}  {OriginalTime}\nBackup   {BackupSize}  {BackupTime}\n{Verified}") +
                (string.IsNullOrWhiteSpace(tip) ? "" : $"\n{tip}");
        }
    }
    public string OriginalSize => Size(Entry.Original);
    public string BackupSize => Size(Entry.Backup);
    private static string Size(FileStamp? stamp) => stamp switch
    {
        { Link: not null } => "Link",
        { IsDirectory: false } file => Text.Bytes(file.Size),
        _ => "—"
    };
    public string OriginalTime => Entry.Original?.LastWriteUtc.ToLocalTime().ToString("g") ?? "—";
    public string BackupTime => Entry.Backup?.LastWriteUtc.ToLocalTime().ToString("g") ?? "—";
    public string Icon => Kind == "Link" ? "\uE71B" : Entry.IsDirectory ? "\uE8B7" : "\uE7C3";
    public string Triangle => Expanded ? "▾" : "▸";
    public bool Expanded { get; }
    public bool CanExpand => !flat && Entry.IsDirectory && Entry.Result.Action != ProposedAction.Block && Entry.Scan != ScanState.Excluded;
    public bool CanPick => Entry.CandidateCount > 0;
    public bool NeedsReview => !Entry.Approved && ResultQuery.NeedsAttention(Entry.Result.Status);
    public bool ShowCheckbox => CanPick && !NeedsReview;
    public Thickness Indent { get; }
    public bool? Picked
    {
        get => Entry.SelectedCount == 0 ? false : Entry.SelectedCount == Entry.CandidateCount ? true : null;
        set
        {
            var next = value ?? false;
            if (ShowCheckbox && next != Picked)
                change(this, next);
        }
    }
}

internal static class Text
{
    public static string Bytes(long bytes) => Size(bytes);

    public static string Rate(double bytes) => Size(bytes) + "/s";

    private static string Size(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB"];
        var unit = 0;
        while (Math.Abs(bytes) >= 1024 && unit + 1 < units.Length)
        {
            bytes /= 1024;
            unit++;
        }
        return $"{bytes.ToString(unit == 0 ? "N0" : "N1")} {units[unit]}";
    }

    public static string Time(TimeSpan time) => time.TotalHours >= 1 ? $"{(int)time.TotalHours}h {time.Minutes}m" :
        time.TotalMinutes >= 1 ? $"{time.Minutes}m {time.Seconds}s" : $"{Math.Max(0, (int)time.TotalSeconds)}s";

    public static string Label<T>(T value) where T : Enum => value.ToString() switch
    {
        "MatchedDirectory" => "Matched folder",
        "ProbablyIdentical" => "Probably identical",
        "ContentIdentical" => "Content identical",
        "BackupOnly" => "Backup only",
        "NewDirectory" => "New folder",
        "MatchingLink" => "Matching link",
        "MatchingFolderIcon" => "Icon settings match",
        "LinkMatch" => "Same link target",
        "SizeDifferent" => "Sizes differ",
        "Metadata" when value is VerificationState => "Size and time",
        "None" when value is VerificationState => "Not verified",
        "Revalidate" => "Check again",
        "Sha256" => "SHA-256",
        "Sha256Match" => "SHA-256 match",
        "FolderIconMatch" => "Portable icon settings match",
        "FolderIconDifferent" => "Portable icon settings differ",
        "Sha256Different" => "SHA-256 differs",
        "DirectoryCreation" => "Creating folders",
        "PreservingVersion" => "Preserving previous version",
        _ => value.ToString()
    };
}
