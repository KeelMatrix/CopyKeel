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

internal sealed class ResultRow
{
    private readonly bool? selected;
    private readonly Action<bool> change;
    public ResultRow(ComparisonEntry item, string path, Guid session, NodeHandle handle, long revision,
        bool expanded, bool flat, Action<bool> change)
    {
        Entry = item;
        RelativePath = path;
        this.change = change;
        Session = session;
        Handle = handle;
        Revision = revision;
        Expanded = expanded;
        Indent = new Thickness(flat ? 0 : Math.Clamp(item.Depth - 1, 0, 22) * 12, 0, 0, 0);
        selected = item.SelectedCount == 0 ? false : item.SelectedCount == item.CandidateCount ? true : null;
    }

    public ComparisonEntry Entry { get; }
    public Guid Session { get; }
    public NodeHandle Handle { get; }
    public long Revision { get; }
    public int Id => Entry.Id;
    public string Name => Entry.Id == 0 ? "Compared folders" : Entry.Name;
    public string RelativePath { get; }
    public string Status => Text.Label(Entry.Result.Status);
    public string Action => Entry.Original?.Link is not null && Entry.Result.Action == ProposedAction.Copy
        ? "Copy link" : Text.Label(Entry.Result.Action);
    public string Verified => Text.Label(Entry.Result.Verification);
    public string Scan => Text.Label(Entry.Scan);
    public string? Detail => ComparisonIssue.For(Entry)?.Title ?? Entry.Detail ??
        (Entry.Scan == ScanState.Unscanned ? "Expand to compare immediate contents." : null);
    public string OriginalSize => Entry.Original is { IsDirectory: false } value ? Text.Bytes(value.Size) : "—";
    public string BackupSize => Entry.Backup is { IsDirectory: false } value ? Text.Bytes(value.Size) : "—";
    public string OriginalTime => Entry.Original?.LastWriteUtc.ToLocalTime().ToString("g") ?? "—";
    public string BackupTime => Entry.Backup?.LastWriteUtc.ToLocalTime().ToString("g") ?? "—";
    public string Icon => Entry.IsDirectory ? "\uE8B7" : "\uE7C3";
    public string Triangle => Expanded ? "▾" : "▸";
    public bool Expanded { get; }
    public bool CanExpand => Entry.IsDirectory && Entry.Result.Action != ProposedAction.Block && Entry.Scan != ScanState.Excluded;
    public bool CanPick => Entry.CandidateCount > 0;
    public bool NeedsReview => !Entry.Approved && ResultQuery.NeedsAttention(Entry.Result.Status);
    public bool ShowCheckbox => !NeedsReview;
    public Thickness Indent { get; }
    public bool? Picked
    {
        get => selected;
        set
        {
            var next = value ?? false;
            if (next != selected)
                change(next);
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

    public static string Eta(EtaRange eta)
    {
        if (eta is not { Minimum: { } from, Maximum: { } to })
            return "Calculating estimate…";
        var step = to.TotalMinutes >= 10 ? 300 : to.TotalMinutes >= 1 ? 30 : 5;
        var lower = TimeSpan.FromSeconds(Math.Floor(from.TotalSeconds / step) * step);
        var upper = TimeSpan.FromSeconds(Math.Ceiling(to.TotalSeconds / step) * step);
        return $"About {Time(lower)}–{Time(upper)} remaining · {eta.Confidence} confidence";
    }

    public static string Label<T>(T value) where T : Enum => value.ToString() switch
    {
        "MatchedDirectory" => "Matched folder",
        "ProbablyIdentical" => "Probably identical",
        "ContentIdentical" => "Content identical",
        "BackupOnly" => "Backup only",
        "NewDirectory" => "New folder",
        "Sha256" => "SHA-256",
        "Sha256Match" => "SHA-256 match",
        "Sha256Different" => "SHA-256 differs",
        "DirectoryCreation" => "Creating folders",
        "PreservingVersion" => "Preserving previous version",
        _ => value.ToString()
    };
}
