using System.IO;
using System.Windows;
using System.Windows.Input;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed record RestoreProfile(string Name, Profile? Saved);
internal sealed record RestoreChoice(string Label, RestoreFilter Filter);

internal sealed partial class RestoreViewModel : Observable
{
    private readonly Dialogs dialogs;
    private readonly WindowsFileSystem disk;
    private readonly ComparisonService service;
    private readonly LocalState store;
    private readonly VolumeBinding[] protectedBackups;
    private readonly string manualBackup;
    private RestoreLocations? locations;
    private ComparisonSession? current;
    private ComparisonSummary? scope;
    private RestoreProfile profile;
    private VolumeBinding? binding;
    private Endpoint? created;
    private string source = "", target = "", depth = "Unlimited";
    private bool suggested;
    private bool running;
    private string message = "";
    private int mode;

    public RestoreViewModel(Window owner, MainViewModel host, LocalState state)
    {
        Host = host;
        dialogs = new(owner);
        store = state;
        disk = new(state.Recovery);
        service = new(disk);
        protectedBackups = host.KnownBackups().ToArray();
        manualBackup = host.BackupPath.Trim();
        Profiles = [new("Manual folders", null), .. host.Profiles.Select(p => new RestoreProfile(p.Name, p))];
        profile = Profiles[0];
        var commands = new Dictionary<string, ICommand>();
        Commands = commands;
        Add("From", _ => Browse(true));
        Add("To", _ => Browse(false));
        Add("Create", _ => Create(), () => HasSource);
        Add("Find", _ => Find(), () => HasSource && !string.IsNullOrWhiteSpace(Target));
        Add("Check", _ => CheckAll(true), () => Ready && current!.Get(0).CandidateCount > current.SelectedCount);
        Add("Clear", _ => CheckAll(false), CanRestore);
        Add("Review", row => Review(row as RestoreRow), () => Ready && highlighted.Any(r => r.ShowReview));
        Add("ReviewRow", row => Review(row as RestoreRow), () => Ready);
        Add("Expand", row => Expand(row as RestoreRow), () => Ready);
        Add("Scan", _ => Refresh(highlighted.Where(r => r.NeedsScan), RefreshKind.Recursive), () => CanScan);
        Add("Rescan", _ => Refresh(highlighted, RefreshKind.Rescan), () => Ready && highlighted.Length > 0);
        Add("Previous", _ => PageBy(-1), () => Ready && page > 0);
        Add("Next", _ => PageBy(1), () => Ready && page + 1 < PageCount);
        Add("DryRun", _ => Apply(dry: true), CanRestore);
        Add("Restore", _ => Apply(), CanRestore);
        Add("Retry", _ => Apply(retry: true), () => RetryAvailable);
        Add("Open", _ => Open(), () => Finished);
        Add("Issues", _ => ShowIssues(), () => HasIssues);
        Add("Export", _ => Export(), () => Report is not null);
        void Add(string name, Func<object?, Task> work, Func<bool>? enabled = null) =>
            commands.Add(name, new UiCommand(value => Perform(() => work(value)),
                () => Idle && (enabled?.Invoke() ?? true), Error));
    }

    public MainViewModel Host { get; }
    public IReadOnlyDictionary<string, ICommand> Commands { get; }
    public RestoreProfile[] Profiles { get; }
    public bool HasProfiles => Profiles.Length > 1;
    public bool Idle => !running;
    public bool HasResults => current is not null && !applied && !Finished;
    public bool Ready => HasResults && projection is null && revision == current!.Revision;
    public bool CanCheck => Idle && Ready;
    private bool HasSource => !string.IsNullOrWhiteSpace(Source);
    private bool CanRestore() => Ready && current!.SelectedCount > 0;
    public bool CanScan => Ready && highlighted.Any(row => row.NeedsScan);
    public string Message { get => message; private set => Set(ref message, value); }
    public string FindLabel => Mode == 0 ? "Find missing items" : "Compare";
    public bool ShowHints => current is null;
    public string Guidance => Mode == 0
        ? "Existing files stay untouched. CopyKeel checks missing items automatically."
        : "SHA-256 compares existing files. Only missing items start checked. Review differences to replace files.";
    public string DepthHint => Depth.Trim().Equals("Unlimited", StringComparison.OrdinalIgnoreCase)
        ? "All levels · No profile exclusions" : "Limited depth · Deeper contents stay unchecked";

    public string Source
    {
        get => source;
        set
        {
            if (!Idle || !Set(ref source, value)) return;
            binding = null;
            Reset(manual: true);
        }
    }

    public string Target
    {
        get => target;
        set
        {
            if (!Idle || !Set(ref target, value)) return;
            created = null;
            suggested = false;
            Reset(manual: true);
        }
    }

    public int Mode
    {
        get => mode;
        set { if (Idle && value is 0 or 1 && Set(ref mode, value)) Reset(); }
    }

    public string Depth
    {
        get => depth;
        set { if (Idle && Set(ref depth, value)) Reset(); }
    }

    public RestoreProfile Profile
    {
        get => profile;
        set
        {
            if (Idle && value is not null && value != profile)
                _ = Perform(() => UseProfile(value));
        }
    }

    private async Task Perform(Func<Task> work)
    {
        if (!Idle) return;
        running = true;
        Message = "";
        Changed();
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            Message = "Cancelled. Check the results or scan again.";
        }
        catch (Exception failure)
        {
            Error(failure);
        }
        finally
        {
            running = false;
            Changed();
        }
    }

    private void Changed()
    {
        Notify(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    private void Error(Exception failure) =>
        Message = ComparisonIssue.Explain(failure.Message, restoring: true);

    private void Reset(bool manual = false)
    {
        CancelFilter();
        if (manual)
            profile = Profiles[0];
        current = null;
        scope = null;
        locations = null;
        Report = null;
        Message = "";
        applied = false;
        expanded.Clear();
        ids = [];
        page = 0;
        revision = -1;
        search = "";
        filter = Filters[0];
        Rows = [];
        highlighted = [];
        Changed();
    }

    private async Task UseProfile(RestoreProfile choice)
    {
        profile = choice;
        if (choice.Saved is not { } saved)
        {
            Reset();
            return;
        }
        binding = saved.Destination;
        source = "";
        target = saved.OriginalPath;
        created = null;
        suggested = true;
        Reset();
        try
        {
            var resolved = await Host.Track((_, _) => ResolveSource(), heading: "Finding the backup drive");
            source = resolved.DisplayPath;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            binding = null;
            throw new SafetyException("Reconnect the backup and reselect the profile, or choose a backup folder manually. " + failure.Message);
        }
        Message = "Check the suggested restore folder. You can change either location without editing the profile.";
    }

    private Task Browse(bool from)
    {
        if (dialogs.Folder(from ? "Choose the backup to read" : "Choose where to restore", from ? Source : Target) is { } path)
        {
            if (from) { source = path; binding = null; }
            else { target = path; suggested = false; created = null; }
            Reset(manual: true);
        }
        return Task.CompletedTask;
    }

    private Endpoint ResolveSource() => binding is null ? Identify(Source, true) : disk.Resolve(binding);

    private Endpoint Identify(string path, bool from)
    {
        try { return disk.Identify(path.Trim()); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new SafetyException((from ? "Choose a readable backup folder. " :
                "Choose an existing restore folder or use New folder. ") + failure.Message);
        }
    }

    private RestoreLocations Guard() => new(store, protectedBackups, manualBackup);

    private async Task Create()
    {
        if (dialogs.Folder("Choose a parent for the new restore folder", Target) is not { } path)
            return;
        var (from, parent, guard) = await Host.Track((_, _) =>
            (ResolveSource(), Identify(path, false), Guard()), heading: "Checking the selected locations");
        if (dialogs.NewRestoreFolder(parent) is not { } name) return;
        created = await Host.Track((_, _) => guard.CreateFolder(from, parent, name), heading: "Creating the restore folder");
        Host.InvalidateAfterRestore(created);
        source = from.DisplayPath;
        target = created.DisplayPath;
        suggested = false;
        Reset(manual: true);
        Message = "Empty restore folder created. Scan the backup to choose what to restore.";
    }

    private async Task Find()
    {
        Reset();
        int? limit = null;
        if (!Depth.Trim().Equals("Unlimited", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(Depth, out var levels) || levels is < 1 or > 32767)
                throw new ArgumentException("Enter a depth from 1 to 32767, or choose Unlimited.");
            limit = levels;
        }
        var mode = Mode == 0 ? RestoreMode.MissingOnly : RestoreMode.ReviewAll;
        var result = await Host.Track((operation, progress) =>
        {
            var from = ResolveSource();
            var to = Identify(Target, false);
            if (created is not null && created != to)
                throw new SafetyException("The folder you created has changed. Choose the restore folder again.");
            var guard = Guard();
            guard.Validate(from, to);
            var session = service.CompareRestore(from, to, mode, limit, operation, progress);
            return (session, guard, counts: session.Summarize(operation.Token));
        }, heading: Mode == 0 ? "Finding missing items" : "Comparing backup contents");
        current = result.session;
        locations = result.guard;
        scope = result.counts;
        source = current.Original.DisplayPath;
        target = current.Backup.DisplayPath;
        if (current.Get(0).Scan == ScanState.Failed)
            filter = Filters.Single(f => f.Filter == RestoreFilter.Blocked);
        else if (Mode == 0 && scope.MissingFiles + scope.MissingDirectories > 0 && scope.Existing > 0 && scope.Unchecked == 0)
            filter = Filters.Single(f => f.Filter == RestoreFilter.Missing);
        await Project();
    }
}
