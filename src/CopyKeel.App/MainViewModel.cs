using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class MainViewModel : Observable
{
    private readonly LocalState store;
    private readonly WindowsFileSystem disk;
    private readonly VersionVault versions = new();
    private readonly ComparisonService comparisonService;
    private readonly CopyEngine engine;
    private readonly Dialogs dialogs;
    private readonly Action<string, bool> launchExplorer;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer progressTimer;
    private readonly DispatcherTimer filterTimer;
    private readonly DispatcherTimer volumeTimer;
    private readonly Guid adhoc = Guid.NewGuid();
    private readonly HashSet<NodeHandle> expanded = [];
    private readonly System.Threading.Lock modelGate = new();
    private CancellationTokenSource? cancel;
    private CancellationTokenSource? projectionCancel;
    private OperationControl? control;
    private ProgressTracker? progress;
    private CopyProgressDisplay? copyProgress;
    private ComparisonSession? session;
    private RunReport? lastReport;
    private bool retryAvailable;
    private Profile? activeProfile;
    private ComparisonOptions comparison = new();
    private CopyOptions copy = new();
    private AppSettings settings;
    private int[] resultIds = [];
    private NodeHandle[] highlighted = [];
    private IReadOnlyList<ResultRow> rows = [];
    private int page;
    private bool busy;
    private bool sessionApplied;
    private bool loadingProfile;
    private bool backupTouched;
    private string? displayedProfileBackup;
    private long hiddenSelection;
    private bool hasMatchingChanges;
    private long resultRevision = -1;
    private long summaryRevision = -1;
    private bool displayedFlat;
    private bool projectionDirty;
    private int resultTab;
    private bool hasProgress;
    private bool indeterminate;
    private double progressValue;
    private string status;
    private string progressHeading = "";
    private string progressTiming = "";
    private string progressDetails = "";
    private string progressPath = "";
    private string volumeText = "";
    private string volumeDetailsText = "";
    private string originalError = "";
    private string backupError = "";
    private int validationVersion;
    private string progressCounts = "";
    private long validationTotal;
    private string? operationHeading;
    private string summary = "";
    private ComparisonBanner? banner;
    private bool comparisonInterrupted;
    private string selection = "No changes selected";
    private string originalPath = "";
    private string backupPath = "";
    private string search = "";
    private string customDepth = "20";
    private FilterChoice filter;
    private DepthChoice depth;
    private ComparisonMode mode;
    private ResultField sort;
    private bool descending;
    private bool flat;

    public MainViewModel(Window owner, LocalState store, Action<string, bool>? launchExplorer = null)
    {
        this.store = store;
        disk = new(store.Recovery);
        dispatcher = owner.Dispatcher;
        dialogs = new(owner);
        this.launchExplorer = launchExplorer ?? ExplorerNavigation.Open;
        comparisonService = new(disk);
        engine = new(disk, store.Recovery);
        var savedSettings = store.LoadSettings();
        var savedProfiles = store.LoadProfiles();
        settings = savedSettings.Value;
        Profiles = new(savedProfiles.Value.OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase));
        depth = Depths.Single(choice => !choice.Custom && choice.Depth == comparison.Depth);
        filter = Filters[0];
        flat = settings.FlatResults;
        status = savedSettings.Warning ?? savedProfiles.Warning ?? "Ready";
        progressTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(125), DispatcherPriority.Background,
            (_, _) =>
            {
                RefreshProgress();
                HasProgress = progress is not null;
            }, dispatcher);
        progressTimer.Stop();
        filterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            async (_, _) =>
            {
                filterTimer!.Stop();
                if (Idle && projectionDirty)
                    await Safe(RefreshRows(resetPage: true));
                else if (projectionDirty)
                    filterTimer.Start();
            }, dispatcher);
        filterTimer.Stop();
        volumeTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(450), DispatcherPriority.Background,
            async (_, _) =>
            {
                volumeTimer!.Stop();
                await RefreshVolume();
            }, dispatcher);
        volumeTimer.Stop();
        ((App)Application.Current).ApplyTheme(settings.Theme);

        var commands = new Dictionary<string, ICommand>();
        Add("Compare", _ => Compare());
        Add("CompareAll", _ => CompareAll(), () => Idle && Profiles.Count > 0);
        Add("Restore", _ => OpenRestore(owner));
        Add("FreshBackup", _ => FreshBackup());
        Add("BrowseOriginal", _ => Browse(false));
        Add("BrowseBackup", _ => Browse(true));
        Add("Settings", _ => EditSettings());
        Add("Exclusions", _ => EditExclusions());
        Add("SaveProfile", _ => SaveProfile(false), () => Idle && ActiveProfile is not null);
        Add("Manual", _ => Manual(), () => Idle && ActiveProfile is not null);
        Add("NewProfile", _ => SaveProfile(true));
        Add("DeleteProfile", _ => DeleteProfile(), () => Idle && ActiveProfile is not null);
        Add("Rebind", _ => RebindBackup(dialogs.Folder), () => Idle && ActiveProfile?.Destination is not null);
        Add("Import", _ => dialogs.OpenProfile() is { } file ? ImportProfile(file) : Task.CompletedTask);
        Add("ExportProfile", _ => ExportProfile(), () => Idle && ActiveProfile is not null);
        Add("ToggleFolder", item => ToggleFolder(item as ResultRow), ResultsReady);
        Add("Previous", _ => ChangePage(-1), () => ResultsReady() && page > 0);
        Add("Next", _ => ChangePage(1), () => ResultsReady() && page + 1 < PageCount);
        Add("SelectFiltered", _ => SelectFiltered(true), CanSelectMatching);
        Add("ClearFiltered", _ => SelectFiltered(false), CanSelectMatching);
        Add("Invert", _ => SelectFiltered(null), CanSelectMatching);
        Add("SelectRows", _ => SelectHighlighted(true), CanPickHighlighted);
        Add("ClearRows", _ => SelectHighlighted(false), CanPickHighlighted);
        Add("ToggleRows", _ => SelectHighlighted(null), CanPickHighlighted);
        Add("Immediate", _ => OnDemand(RefreshKind.Immediate), HasFolder);
        Add("Extend", _ => OnDemand(RefreshKind.Extend), () => HasHighlighted() &&
            highlighted.Any(item => session!.Get(item.Id) is { IsDirectory: true, Result.Action: not ProposedAction.Block,
                Scan: ScanState.Unscanned or ScanState.Partial or ScanState.Failed }));
        Add("Recursive", _ => OnDemand(RefreshKind.Recursive), HasFolder);
        Add("Rescan", _ => OnDemand(RefreshKind.Rescan), HasHighlighted);
        Add("Verify", _ => OnDemand(RefreshKind.Verify), CanVerifyHighlighted);
        Add("VerifyProfile", _ => Compare(integrity: true));
        Add("Prepare", _ => OnDemand(RefreshKind.Prepare), () => !sessionApplied && HasHighlighted() &&
            highlighted.Any(item => session!.Get(item.Id) is { Original.IsDirectory: true, IsDirectory: true,
                Result.Action: not ProposedAction.Block, Scan: not ScanState.Excluded }));
        Add("Exclude", _ => ExcludeRows(), () => !sessionApplied && HasHighlighted() && highlighted.All(item => item.Id != 0));
        Add("ShowIssues", _ => ShowIssues(), () => HasSession() && Banner?.HasReviewItems == true);
        Add("ReviewIssue", _ => ReviewIssue(), () => CanEditResults() && HasHighlightedIssue);
        Add("ReviewRow", item => ReviewIssue(item as ResultRow), CanEditResults);
        Add("Review", _ => ApproveRows(), () => CanEditResults() && highlighted.Any(handle => session!.Contains(handle) &&
            session.Get(handle.Id) is { Approved: false, Result.Action: ProposedAction.Review }));
        Add("OriginalExplorer", _ => Explorer(false), HasHighlighted);
        Add("BackupExplorer", _ => Explorer(true), HasHighlighted);
        Add("DryRun", _ => Apply(dry: true), CanApply);
        Add("Apply", _ => Apply(dry: false), CanApply);
        Add("Pause", _ => Pause(), () => Busy && control is not null && cancel?.IsCancellationRequested == false);
        Add("Cancel", _ => Cancel(), () => Busy && cancel?.IsCancellationRequested == false);
        Add("Retry", _ => Apply(dry: false, retry: true), () => CanRetry);
        Add("Report", _ => ExportReport(), () => Idle && CanExport);
        Add("Versions", _ => ViewVersions(), () => Idle && ActiveProfile is not null);
        Add("Recovery", _ => ReviewRecovery());
        Add("Rename", _ => Advisory(duplicates: false), CanEditResults);
        Add("Duplicates", _ => Advisory(duplicates: true), HasSession);
        AddLayoutCommands(commands);
        Commands = commands;

        void Add(string name, Func<object?, Task> action, Func<bool>? allowed = null) =>
            commands.Add(name, new UiCommand(action,
                () => (!restoreOpen || name is "Pause" or "Cancel") && (allowed?.Invoke() ?? Idle), Error));
    }

    public IReadOnlyDictionary<string, ICommand> Commands { get; }
    public ObservableCollection<Profile> Profiles { get; }
    public IReadOnlyList<ComparisonModeChoice> Modes { get; } =
    [
        new(ComparisonMode.Fast, "Fast", "Compares file sizes and modification times only."),
        new(ComparisonMode.Smart, "Smart", "Also checks file contents when sizes match but modification times differ."),
        new(ComparisonMode.Strict, "Strict", "Checks the contents of every matching pair with the same size using SHA-256. Usually takes the longest.")
    ];
    public IReadOnlyList<DepthChoice> Depths { get; } =
        [new("1 level", 1), new("2 levels", 2), new("3 levels", 3), new("5 levels", 5),
         new("10 levels", 10), new("Unlimited", null), new("Custom", null, Custom: true)];
    public IReadOnlyList<FilterChoice> Filters { get; } = new[] { new FilterChoice("All statuses", null), new("Needs attention", null, true) }
        .Concat(Enum.GetValues<ComparisonStatus>().Where(value => value != ComparisonStatus.AlreadyExists)
            .Select(value => new FilterChoice(Text.Label(value), value))).ToArray();

    public Profile? ActiveProfile
    {
        get => activeProfile;
        set
        {
            if (loadingProfile || value == activeProfile || Busy)
                return;
            LoadProfile(value);
        }
    }

    private void LoadProfile(Profile? value)
    {
        loadingProfile = true;
        try
        {
            activeProfile = value;
            Notify(nameof(ActiveProfile));
            ClearSession();
            comparison = value?.Comparison ?? new();
            copy = value?.Copy ?? new();
            OriginalPath = value?.OriginalPath ?? OriginalPath;
            BackupPath = value is null ? BackupPath : "";
            backupTouched = false;
            displayedProfileBackup = null;
            Mode = comparison.Mode;
            Depth = Depths.FirstOrDefault(item => !item.Custom && item.Depth == comparison.Depth) ?? Depths[^1];
            if (Depth.Custom)
                CustomDepth = comparison.Depth?.ToString() ?? "20";
        }
        finally
        {
            loadingProfile = false;
        }
        ScheduleVolume();
        NotifyConfiguration();
    }

    private Task Manual()
    {
        ClearSession();
        DetachProfile();
        ScheduleVolume();
        Status = "Choose folders for a manual comparison. Your saved profile is unchanged.";
        return Task.CompletedTask;
    }

    private void DetachProfile()
    {
        activeProfile = null;
        displayedProfileBackup = null;
        backupTouched = false;
        copy = copy with { PreserveVersions = false };
        Notify(nameof(ActiveProfile));
        NotifyConfiguration();
    }

    private static bool SameOptions(ComparisonOptions left, ComparisonOptions right) =>
        left with { Exclusions = right.Exclusions } == right && left.Exclusions.SequenceEqual(right.Exclusions);

    public bool IsModified => ActiveProfile is { } saved &&
        (!string.Equals(OriginalPath, saved.OriginalPath, StringComparison.OrdinalIgnoreCase) ||
         (backupTouched && !string.Equals(BackupPath, displayedProfileBackup, StringComparison.OrdinalIgnoreCase)) ||
         (Depth.Custom && (!int.TryParse(CustomDepth, out var limit) || limit != saved.Comparison.Depth)) ||
         (!Depth.Custom && Depth.Depth != saved.Comparison.Depth) || Mode != saved.Comparison.Mode ||
         copy != saved.Copy || !SameOptions(comparison with { Mode = Mode, Depth = saved.Comparison.Depth }, saved.Comparison));

    public string ProfileState => ActiveProfile is null ? "Manual selection" :
        IsModified ? "Unsaved changes" : "Saved profile";

    public string DepthExplanation
    {
        get
        {
            var limit = Depth.Custom ? int.TryParse(CustomDepth, out var value) ? value : 0 : Depth.Depth;
            return limit switch
            {
                null => "Checks every subfolder except exclusions.",
                < 1 or > 32767 => "Enter a depth from 1 to 32,767.",
                1 => "Lists folders such as Photos, leaving their contents unchecked.",
                2 => @"Lists Photos\Trips but leaves its contents unchecked.",
                _ => $"Folders {limit} levels down are listed with contents unchecked. For example, Photos is level 1."
            };
        }
    }

    private void NotifyConfiguration()
    {
        Notify(nameof(OptionsText));
        Notify(nameof(IsModified));
        Notify(nameof(CanRetry));
        Notify(nameof(ProfileState));
        Notify(nameof(DepthExplanation));
        NotifyLayout();
        CommandManager.InvalidateRequerySuggested();
    }

    public ComparisonMode Mode { get => mode; set { if (Set(ref mode, value)) ConfigurationChanged(); } }
    public string OriginalPath { get => originalPath; set { if (Set(ref originalPath, value)) { ConfigurationChanged(); ScheduleVolume(); } } }
    public string BackupPath
    {
        get => backupPath;
        set
        {
            if (Set(ref backupPath, value))
            {
                if (!loadingProfile)
                    backupTouched = true;
                ConfigurationChanged();
                ScheduleVolume();
            }
        }
    }
    public DepthChoice Depth
    {
        get => depth;
        set
        {
            if (value is not null && Set(ref depth, value))
            {
                Notify(nameof(IsCustomDepth));
                ConfigurationChanged();
            }
        }
    }
    public bool IsCustomDepth => Depth.Custom;
    public string CustomDepth { get => customDepth; set { if (Set(ref customDepth, value)) ConfigurationChanged(); } }
    public bool Flat
    {
        get => flat;
        set
        {
            if (Set(ref flat, value))
            {
                settings = settings with { FlatResults = value };
                ScheduleFilter();
            }
        }
    }
    public string Search { get => search; set { if (Set(ref search, value)) ScheduleFilter(); } }
    public FilterChoice Filter { get => filter; set { if (value is not null && Set(ref filter, value)) ScheduleFilter(); } }
    public string Status { get => status; private set => Set(ref status, value); }
    public string VolumeText { get => volumeText; private set => Set(ref volumeText, value); }
    public string VolumeDetailsText { get => volumeDetailsText; private set => Set(ref volumeDetailsText, value); }
    public string OriginalError { get => originalError; private set => Set(ref originalError, value); }
    public string BackupError { get => backupError; private set => Set(ref backupError, value); }
    public string ProgressCounts { get => progressCounts; private set => Set(ref progressCounts, value); }
    public string Summary { get => summary; private set => Set(ref summary, value); }
    public ComparisonBanner? Banner { get => banner; private set { if (Set(ref banner, value)) NotifyLayout(); } }
    public string Selection { get => selection; private set => Set(ref selection, value); }
    public string OptionsText
    {
        get
        {
            var summary = $"{Text.Label(copy.Verification)} verification · Previous versions {(copy.PreserveVersions ? "on" : "off")}";
            var skipped = (comparison.ExcludeHidden, comparison.ExcludeSystem) switch
            {
                (true, true) => "Skip hidden and system items",
                (true, false) => "Skip hidden items",
                (false, true) => "Skip system items",
                _ => ""
            };
            var count = comparison.Exclusions.Length;
            if (count > 0)
                skipped += (skipped.Length > 0 ? " · " : "") + (count == 1 ? "1 exclusion rule" : $"{count:N0} exclusion rules");
            return skipped.Length == 0 ? summary : $"{summary}\n{skipped}";
        }
    }
    public bool Busy { get => busy; private set { if (Set(ref busy, value)) { Notify(nameof(Idle)); Notify(nameof(CanRetry)); NotifyLayout(); CommandManager.InvalidateRequerySuggested(); } } }
    public bool Idle => !Busy;
    public bool HasProgress { get => hasProgress; private set { if (Set(ref hasProgress, value)) NotifyLayout(); } }
    public bool Indeterminate { get => indeterminate; private set => Set(ref indeterminate, value); }
    public double ProgressValue { get => progressValue; private set => Set(ref progressValue, value); }
    public string ProgressHeading { get => progressHeading; private set => Set(ref progressHeading, value); }
    public string ProgressTiming { get => progressTiming; private set => Set(ref progressTiming, value); }
    public string ProgressDetails { get => progressDetails; private set => Set(ref progressDetails, value); }
    public string ProgressPath { get => progressPath; private set { if (Set(ref progressPath, value)) Notify(nameof(CurrentItemName)); } }
    public string PauseLabel => control?.IsPaused == true ? "Resume" : "Pause";
    public string PageLabel => $"{(resultIds.Length == 0 ? 0 : page + 1):N0} / {PageCount:N0} · {resultIds.LongLength:N0} rows";
    private readonly HashSet<ResultRow> visible = [];
    public IReadOnlyList<ResultRow> Rows
    {
        get => rows;
        private set
        {
            visible.Clear();
            visible.UnionWith(value);
            Set(ref rows, value);
            NotifyLayout();
        }
    }
    public IReadOnlyList<ReportIssue> Issues { get; private set; } = [];
    public string ReportSummary { get; private set; } = "After a dry run or backup, review the results here. Export the report before closing CopyKeel if you want to keep it.";
    public bool CanRetry => HasSession() && sessionApplied && retryAvailable && lastReport is { } report &&
        report.Plan.Matches(session!) && report.Plan.Options == copy && report.Plan.ProfileId == (ActiveProfile?.Id ?? adhoc);
    public bool CanExport => ResultTab switch { 0 => session is not null, 1 => lastReport is not null, _ => false };
    public int ResultTab
    {
        get => resultTab;
        set
        {
            if (Set(ref resultTab, value))
            {
                NotifyLayout();
                Notify(nameof(CanExport));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public AppSettings Settings => settings;
    public bool HasHighlightedIssue => CanEditResults() && session is { } current && highlighted.Length > 0 && current.Contains(highlighted[0]) &&
        ResultQuery.NeedsAttention(current.Get(highlighted[0].Id).Result.Status);

    private int PageCount => (int)((resultIds.LongLength + settings.PageSize - 1) / settings.PageSize);
    private bool HasSession() => Idle && session is not null;
    public bool IsApplied => sessionApplied;
    private bool ResultsReady() => HasSession() && !projectionDirty && resultRevision == session!.Revision;
    private bool CanEditResults() => ResultsReady() && !sessionApplied;
    private bool CanSelectMatching() => CanEditResults() && hasMatchingChanges;
    private bool CanApply() => ResultTab == 0 && CanEditResults() && session!.Get(0).SelectedCount > 0;
    private bool HasHighlighted() => ResultsReady() && highlighted.Length > 0 && highlighted.All(session!.Contains);
    private bool CanPickHighlighted() => !sessionApplied && HasHighlighted() &&
        highlighted.Any(item => session!.Get(item.Id).CandidateCount > 0);
    private bool HasFolder() => HasHighlighted() && highlighted.Any(item =>
        session!.Get(item.Id) is { IsDirectory: true, Result.Action: not ProposedAction.Block, Scan: not ScanState.Excluded });
    private bool CanVerifyHighlighted() => HasFolder() || HasHighlighted() &&
        highlighted.Any(item => session!.Get(item.Id).CanVerifyFile);

    public void Highlight(IEnumerable<ResultRow> items)
    {
        if (Idle && session is { } current)
        {
            highlighted = items.Where(item => Matches(current, item) && visible.Contains(item)).Select(item => item.Handle).ToArray();
            NotifyLayout();
            Notify(nameof(HasHighlightedIssue));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public void RunCommand(string key, object? parameter = null) => Commands[key].Execute(parameter);

    public void SortBy(ResultField field, bool reverse)
    {
        sort = field;
        descending = reverse;
        ScheduleFilter();
    }

    public void SaveWindow(WindowPlacement placement, string[] hidden)
    {
        settings = settings with { Window = placement, HiddenColumns = hidden };
        store.SaveSettings(settings);
    }

    public async Task Start()
    {
        await Safe(RecoverOnStartup());
        HasProgress = false;
        if (Profiles.Count == 1 && ActiveProfile is null)
            ActiveProfile = Profiles[0];
    }

    private void ConfigurationChanged()
    {
        if (!loadingProfile)
        {
            ClearSession();
            NotifyConfiguration();
        }
    }

    private void ClearSession()
    {
        filterTimer.Stop();
        projectionCancel?.Cancel();
        projectionDirty = false;
        page = 0;
        hiddenSelection = 0;
        session = null;
        Notify(nameof(CanExport));
        sessionApplied = false;
        Notify(nameof(IsApplied));
        Notify(nameof(CanRetry));
        expanded.Clear();
        resultIds = [];
        resultRevision = summaryRevision = -1;
        Rows = [];
        highlighted = [];
        Notify(nameof(HasHighlightedIssue));
        Summary = "";
        Banner = null;
        comparisonInterrupted = false;
        Selection = "No changes selected";
        Notify(nameof(PageLabel));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ScheduleFilter()
    {
        projectionDirty = session is not null;
        NotifyLayout();
        CommandManager.InvalidateRequerySuggested();
        projectionCancel?.Cancel();
        filterTimer.Stop();
        filterTimer.Start();
    }

    private void ScheduleVolume()
    {
        validationVersion++;
        OriginalError = BackupError = VolumeText = VolumeDetailsText = "";
        volumeTimer.Stop();
        volumeTimer.Start();
    }

    private async Task RefreshVolume()
    {
        if (Busy)
        {
            volumeTimer.Start();
            return;
        }
        var request = validationVersion;
        var original = OriginalPath;
        var text = BackupPath;
        var saved = ActiveProfile;
        var edited = backupTouched;
        var displayedBackup = displayedProfileBackup;
        Endpoint? source = null;
        Endpoint? backup = null;
        VolumeDetails? details = null;
        var sourceError = "";
        var targetError = "";
        await Task.Run(() =>
        {
            try
            {
                if (original.Length > 0)
                    source = disk.Identify(original.Trim());
            }
            catch (Exception failure) when (IsLocationError(failure))
            {
                sourceError = LocationError(failure, "original");
            }
            try
            {
                if (text.Length > 0 || saved?.Destination is not null && !edited)
                {
                    backup = ResolveBackup(text, saved, edited, displayedBackup);
                    details = disk.Details(backup);
                    if (source is not null)
                        WindowsFileSystem.ValidateRoots(source, backup);
                }
            }
            catch (Exception failure) when (IsLocationError(failure))
            {
                targetError = LocationError(failure, "backup");
            }
        });
        if (request != validationVersion)
            return;
        if (saved != ActiveProfile || Busy)
        {
            volumeTimer.Start();
            return;
        }
        OriginalError = sourceError;
        BackupError = targetError;
        if (backup is not null && details is not null)
        {
            if (!edited && saved?.Destination is not null && !string.Equals(text, backup.DisplayPath, StringComparison.Ordinal))
                ShowBackupPath(backup.DisplayPath);
            ShowVolume(details);
        }
    }

    private static bool IsLocationError(Exception failure) =>
        failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or Win32Exception;

    private static string LocationError(Exception error, string side) =>
        error.Message.Contains("may not overlap", StringComparison.Ordinal)
            ? "Choose two separate folders. Neither can be inside the other."
            : $"Check the {side} folder. {ComparisonIssue.Explain(error.Message)}";

    private void ShowVolume(VolumeDetails details)
    {
        VolumeText = VolumeLabel(details);
        VolumeDetailsText = $"{VolumeText} · Serial {details.Key.Serial:X8} · {details.Key.Id}";
    }

    private static string VolumeLabel(VolumeDetails details) =>
        $"{(string.IsNullOrWhiteSpace(details.Label) ? "Backup drive" : details.Label)} · {details.Key.FileSystem} · {Text.Bytes(details.AvailableBytes)} free";

    private void ShowBackupPath(string path)
    {
        validationVersion++;
        backupPath = path;
        backupTouched = false;
        displayedProfileBackup = ActiveProfile is null ? null : path;
        Notify(nameof(BackupPath));
        NotifyConfiguration();
    }

    private ComparisonOptions CurrentComparison()
    {
        int? limit = Depth.Depth;
        if (Depth.Custom)
        {
            if (!int.TryParse(CustomDepth, out var value) || value < 1)
                throw new ArgumentException("Enter a custom depth from 1 to 32,767.");
            limit = value;
        }
        var options = comparison with { Mode = Mode, Depth = limit };
        options.Validate();
        return options;
    }

    private Endpoint ResolveBackup(string input, Profile? profile, bool edited, string? displayedBackup)
    {
        if (edited && string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("Choose a backup folder to compare.");
        if (profile?.Destination is not { } binding)
            return disk.Identify(input.Trim());
        if (edited && (displayedBackup is null || !string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.Trim())),
            Path.TrimEndingDirectorySeparator(displayedBackup), StringComparison.OrdinalIgnoreCase)))
            return disk.Identify(input.Trim());
        return disk.Resolve(binding);
    }

    private async Task Compare(bool integrity = false)
    {
        if (integrity)
        {
            Mode = ComparisonMode.Strict;
            Depth = Depths.Single(choice => choice.Depth is null && !choice.Custom);
        }
        var original = OriginalPath;
        var backup = BackupPath;
        var edited = backupTouched;
        var profile = ActiveProfile;
        var displayedBackup = displayedProfileBackup;
        ClearSession();
        ResultTab = 0;
        ComparisonSession? scanned = null;
        VolumeDetails? volume = null;
        var interrupted = false;
        var detached = false;
        validationVersion++;
        volumeTimer.Stop();
        OriginalError = BackupError = "";
        var checkingSide = "";
        try
        {
            var options = CurrentComparison();
            await Track((operation, tracker) =>
            {
                tracker.Observe(OperationPhase.Discovering, original);
                checkingSide = "original";
                if (string.IsNullOrWhiteSpace(original))
                    throw new ArgumentException("Choose an existing original folder.");
                var source = disk.Identify(original.Trim());
                checkingSide = "backup";
                if (string.IsNullOrWhiteSpace(backup) && profile?.Destination is null)
                    throw new ArgumentException("Choose an existing backup folder.");
                var target = ResolveBackup(backup, profile, edited, displayedBackup);
                WindowsFileSystem.ValidateRoots(source, target);
                volume = disk.Details(target);
                checkingSide = "";
                scanned = new(source, target, options);
                comparisonService.Scan(scanned, 0, options.Depth ?? int.MaxValue, operation, tracker, partial =>
                {
                    var preview = partial.Children(0).Take(100).Select(id =>
                        new ResultRow(partial.Get(id), partial.GetPath(id), partial.Identity, partial.Handle(id), partial.Revision,
                            false, false, (_, _) => { })).ToArray();
                    _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (ReferenceEquals(operation, control) && session is null)
                            Rows = preview;
                    });
                });
                return true;
            });
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
        }
        catch (Exception failure)
        {
            if (checkingSide == "original")
                OriginalError = LocationError(failure, checkingSide);
            if (checkingSide == "backup")
            {
                BackupError = LocationError(failure, checkingSide);
                VolumeText = VolumeDetailsText = "";
            }
            Banner = ComparisonBanner.Failed(checkingSide.Length == 0
                ? ComparisonIssue.Explain(failure.Message) : LocationError(failure, checkingSide));
            throw;
        }
        comparisonInterrupted = interrupted;
        if (scanned is not null)
        {
            if (profile is not null && (scanned.Backup.Binding != profile.Destination ||
                !string.Equals(scanned.Original.DisplayPath, profile.OriginalPath, StringComparison.OrdinalIgnoreCase)))
            {
                // A manually chosen folder pair is an independent session. Keep the profile and its versions intact.
                DetachProfile();
                profile = null;
                detached = true;
            }
            session = scanned;
            ShowBackupPath(scanned.Backup.DisplayPath);
            if (volume is not null)
                ShowVolume(volume);
            await RefreshRows(resetPage: true, counts: true);
            if (session != scanned)
                return;
            if (!interrupted && profile is not null && profile == ActiveProfile)
                UpdateProfile(profile with { LastCompared = DateTimeOffset.UtcNow });
        }
        else if (interrupted)
            Banner = new(ComparisonTone.Yellow, "Comparison incomplete", "The comparison was cancelled. Run it again to check both folders.");
        Status = interrupted ? "Comparison cancelled. Discovered results are partial." :
            detached ? "Comparison finished. Using the new folders. Your saved profile is kept. Save a new profile to preserve versions." :
            integrity ? "SHA-256 integrity comparison finished." : "Comparison finished.";
    }

    private async Task FreshBackup()
    {
        var original = OriginalPath;
        var parent = BackupPath;
        string? feedback = null;
        while (dialogs.FreshBackup(original, parent, feedback) is { } paths)
        {
            original = paths.Original;
            parent = paths.BackupParent;
            (ComparisonSession Session, SyncPlan Plan, string Name) prepared;
            try
            {
                var options = comparison with { Depth = null, Mode = Mode, Exclusions = [], ExcludeHidden = false, ExcludeSystem = false };
                var copyOptions = copy with { PreserveVersions = false };
                prepared = await Track((operation, tracker) =>
                {
                    tracker.Observe(OperationPhase.Discovering, original);
                    if (!Path.IsPathFullyQualified(original))
                        throw new ArgumentException("Choose an absolute original file or folder path.");
                    var item = Path.TrimEndingDirectorySeparator(Path.GetFullPath(original));
                    var sourceFolder = Path.GetDirectoryName(item)
                        ?? throw new ArgumentException("To back up a whole drive, use the regular Compare workflow.");
                    var source = disk.Identify(sourceFolder);
                    var backup = disk.Identify(parent);
                    WindowsFileSystem.ValidateRoots(source, backup);
                    var fresh = comparisonService.CompareNewItem(source, backup, Path.GetFileName(item), options, operation, tracker);
                    var summary = fresh.Summarize(operation.Token);
                    if (!summary.Complete || summary[ComparisonStatus.Conflict] > 0 || summary[ComparisonStatus.Error] > 0 ||
                        summary[ComparisonStatus.Excluded] > 0)
                        throw new SafetyException("Some items could not be included. Use Compare to review the original and backup folders.");
                    var details = disk.Details(backup);
                    var plan = PlanBuilder.Build(fresh, adhoc, copyOptions, details.AllocationUnit, operation.Token, details.AvailableBytes);
                    engine.CheckBeforeApproval(plan);
                    operation.Checkpoint();
                    return (fresh, plan, Path.GetFileName(item));
                });
            }
            catch (Exception failure) when (IsLocationError(failure))
            {
                feedback = ComparisonIssue.Explain(failure.Message);
                continue;
            }
            if (await dialogs.ConfirmPlan(prepared.Plan, freshItem: prepared.Name) is not { } approved)
                return;
            var approval = approved.Approve(prepared.Session);
            ClearSession();
            await RunPlan(approved, approval, prepared.Name);
            return;
        }
    }

    private async Task CompareAll()
    {
        if (IsModified && !dialogs.Confirm("Compare saved profiles",
            $"Use the saved folders and settings for {ActiveProfile!.Name}? Loading the results will discard the unsaved edits. Cancel to save them first.",
            "Use saved profiles", defaultAction: false))
            return;
        var profiles = Profiles.ToArray();
        var summaries = new List<ProfileOutcome>();
        var succeeded = new HashSet<Guid>();
        ComparisonSession? retained = null;
        Profile? retainedProfile = null;
        var current = ActiveProfile;
        var interrupted = false;
        try
        {
            await Track((operation, tracker) =>
            {
                foreach (var profile in profiles)
                {
                    operation.Checkpoint();
                    try
                    {
                        tracker.Observe(OperationPhase.Discovering, profile.Name);
                        var source = disk.Identify(profile.OriginalPath);
                        var backup = disk.Resolve(profile.Destination!);
                        WindowsFileSystem.ValidateRoots(source, backup);
                        var compared = comparisonService.Compare(source, backup, profile.Comparison, operation, tracker);
                        var counts = compared.Summarize(operation.Token);
                        summaries.Add(new(profile.Name, ComparisonBanner.FromSummary(counts).Title, FormatTotals(counts)));
                        succeeded.Add(profile.Id);
                        if (retained is null || profile.Id == current?.Id)
                        {
                            retained = compared;
                            retainedProfile = profile;
                        }
                    }
                    catch (Exception failure) when (failure is IOException or ArgumentException or UnauthorizedAccessException)
                    {
                        summaries.Add(new(profile.Name, "Comparison failed", ComparisonIssue.Explain(failure.Message)));
                    }
                }
                return true;
            });
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
            foreach (var remaining in profiles.Skip(summaries.Count))
                summaries.Add(new(remaining.Name, "Cancelled", "No complete results."));
        }
        if (succeeded.Count != 0)
        {
            var now = DateTimeOffset.UtcNow;
            var updated = profiles.Select(item => succeeded.Contains(item.Id) ? item with { LastCompared = now } : item).ToArray();
            store.SaveProfiles(updated);
            foreach (var item in updated.Where(item => succeeded.Contains(item.Id)))
                PublishProfile(item);
            retainedProfile = updated.Single(item => item.Id == retainedProfile!.Id);
        }
        if (retained is not null)
        {
            ResultTab = 0;
            // Reapply saved settings even when the active profile object is already selected.
            LoadProfile(retainedProfile);
            session = retained;
            ShowBackupPath(retained.Backup.DisplayPath);
            ScheduleVolume();
            await RefreshRows(true, true);
        }
        else
        {
            ResultTab = 0;
            ClearSession();
            Banner = interrupted
                ? new(ComparisonTone.Yellow, "Comparison incomplete", "The comparison was cancelled before a profile finished.")
                : ComparisonBanner.Failed("No saved profile could be compared. See the profile results for details.");
        }
        Status = $"Compared {succeeded.Count:N0} of {profiles.Length:N0} profiles.";
        if (retainedProfile is not null)
            Status += $" Showing {retainedProfile.Name}.";
        dialogs.ProfileResults(summaries, retainedProfile?.Name);
    }

    private static string FormatTotals(ComparisonSummary totals)
    {
        var parts = new List<string>();
        void Count(string label, long count, string? singular = null)
        {
            if (count > 0)
                parts.Add($"{count:N0} {(count == 1 ? singular ?? label : label)}");
        }

        Count("new files", totals[ComparisonStatus.New] - totals.NewLinks, "new file");
        Count("new links", totals.NewLinks, "new link");
        Count("new folders", totals[ComparisonStatus.NewDirectory], "new folder");
        Count("modified", totals[ComparisonStatus.Modified]);
        Count("different", totals[ComparisonStatus.Different]);
        Count("conflicts", totals[ComparisonStatus.Conflict], "conflict");
        Count("inaccessible", totals[ComparisonStatus.Error]);
        Count("unscanned", totals[ComparisonStatus.Unscanned]);
        Count("backup only", totals[ComparisonStatus.BackupOnly]);
        Count("matching files", totals.Unchanged, "matching file");
        Count("matching links", totals[ComparisonStatus.MatchingLink], "matching link");
        Count("excluded", totals[ComparisonStatus.Excluded]);
        if (parts.Count == 0)
            parts.Add("No file differences found");
        return (totals.Complete ? "" : "Partial · ") + string.Join(" · ", parts);
    }

    private async Task RefreshRows(bool resetPage = false, bool counts = false)
    {
        if (session is not { } current)
            return;
        filterTimer.Stop();
        var query = new ResultQuery(Search.Trim(), Filter.Status, Flat, sort, descending, Filter.NeedsAttentionOnly);
        var filtered = HasFilters;
        var folders = expanded.ToArray();
        var previousSummary = summaryRevision;
        projectionCancel?.Cancel();
        using var request = new CancellationTokenSource();
        projectionCancel = request;
        projectionDirty = true;
        try
        {
            var result = await Task.Run(() =>
            {
                lock (modelGate)
                {
                    request.Token.ThrowIfCancellationRequested();
                    var revision = current.Revision;
                    var ids = query.Build(current, folders.Where(current.Contains).Select(folder => folder.Id).ToHashSet(), request.Token);
                    var totals = counts || previousSummary != revision ? current.Summarize(request.Token) : null;
                    var selection = filtered ? FilterSelection(current, ids, request.Token)
                        : (Hidden: 0L, Eligible: current.Get(0).CandidateCount > 0);
                    return (Revision: revision, Ids: ids, Totals: totals, Selection: selection);
                }
            });
            if (!ReferenceEquals(request, projectionCancel) || request.IsCancellationRequested ||
                current != session || Busy || result.Revision != current.Revision)
                return;
            expanded.RemoveWhere(handle => !current.Contains(handle));
            hiddenSelection = result.Selection.Hidden;
            hasMatchingChanges = result.Selection.Eligible;
            resultIds = result.Ids;
            resultRevision = result.Revision;
            projectionDirty = false;
            displayedFlat = query.IsFlat;
            if (resetPage)
                page = 0;
            page = Math.Clamp(page, 0, Math.Max(0, PageCount - 1));
            ShowPage(current);
            if (result.Totals is { } totals)
            {
                summaryRevision = result.Revision;
                Banner = sessionApplied ? ResultsOutOfDate() : CurrentBanner(current, totals);
                Summary = FormatTotals(totals);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // A newer request or an exclusive mutation owns the next publication.
        }
        finally
        {
            if (ReferenceEquals(projectionCancel, request))
                projectionCancel = null;
        }
    }

    private Task ChangePage(int step)
    {
        if (session is { } current && resultRevision == current.Revision)
        {
            highlighted = [];
            page += step;
            ShowPage(current);
        }
        return Task.CompletedTask;
    }

    private void ShowPage(ComparisonSession current)
    {
        if (resultRevision != current.Revision)
            return;
        var previous = highlighted.ToHashSet();
        var next = resultIds.Skip(page * settings.PageSize).Take(settings.PageSize)
            .Select(id =>
            {
                var handle = current.Handle(id);
                return new ResultRow(current.Get(id), current.GetPath(id), current.Identity, handle, current.Revision,
                    expanded.Contains(handle), displayedFlat, (row, pick) =>
                    {
                        if (CanEditResults() && ReferenceEquals(current, session) && Matches(current, row) && visible.Contains(row))
                            _ = Safe(Select([handle], pick, subtree: true));
                    });
            }).ToArray();
        highlighted = next.Where(row => previous.Contains(row.Handle)).Select(row => row.Handle).ToArray();
        Rows = next;
        Notify(nameof(HasHighlightedIssue));
        UpdateSelection(current);
        Notify(nameof(PageLabel));
    }

    private static (long Hidden, bool Eligible) FilterSelection(ComparisonSession current, int[] matches, CancellationToken token)
    {
        long hidden = current.SelectedCount;
        var eligible = false;
        foreach (var id in matches)
        {
            token.ThrowIfCancellationRequested();
            var entry = current.Get(id);
            if (!entry.Eligible)
                continue;
            eligible = true;
            if (entry.Selected)
                hidden--;
        }
        return (hidden, eligible);
    }

    private void UpdateSelection(ComparisonSession current)
    {
        var (files, folders, bytes) = current.Selection;
        Selection = files + folders == 0 ? "No changes selected" :
            $"All pages · {files:N0} {(files == 1 ? "file" : "files")} · {folders:N0} {(folders == 1 ? "folder" : "folders")} · {Text.Bytes(bytes)} incoming" +
            (hiddenSelection > 0 ? $"\n{hiddenSelection:N0} checked {(hiddenSelection == 1 ? "item" : "items")} hidden by filters" : "");
        Notify(nameof(CanRetry));
        Notify(nameof(CanExport));
        NotifyLayout();
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task Select(NodeHandle[] handles, bool? value, bool subtree)
    {
        if (!CanEditResults() || session is not { } current || handles.Length == 0)
            return;
        var filtered = HasFilters;
        var previous = current.Revision;
        await Mutate(() =>
        {
            current.Select(handles.Where(current.Contains).Select(handle => handle.Id), value, subtree);
            // File-only edits cannot change selected entries outside this projection.
            if (filtered && subtree && handles.Any(handle => current.Get(handle.Id).IsDirectory))
                hiddenSelection = FilterSelection(current, resultIds, CancellationToken.None).Hidden;
        });
        await RefreshSelection(current, previous);
    }

    private async Task Mutate(Action mutation)
    {
        projectionCancel?.Cancel();
        Busy = true;
        try
        {
            await Task.Run(() =>
            {
                lock (modelGate)
                    mutation();
            });
        }
        finally
        {
            Busy = false;
        }
    }

    private async Task RefreshSelection(ComparisonSession current, long previous)
    {
        if (!ReferenceEquals(session, current))
            return;
        if (resultRevision == previous && !projectionDirty)
        {
            resultRevision = current.Revision;
            summaryRevision = current.Revision;
            foreach (var row in Rows)
                row.Refresh(current.Get(row.Id), resultRevision);
            Banner = CurrentBanner(current, current.Summarize());
            UpdateSelection(current);
        }
        else
            await RefreshRows();
    }

    private async Task SelectFiltered(bool? value)
    {
        var current = session!;
        var previous = current.Revision;
        // Flat projections contain every match. Collapsed trees also have undisplayed descendants.
        if (displayedFlat && resultIds.Length <= settings.PageSize)
        {
            await Mutate(() => current.Select(resultIds, value));
        }
        else
        {
            var matches = displayedFlat ? resultIds : current.Traverse();
            try
            {
                await Track((operation, _) =>
                {
                    current.SelectAll(CheckedIds(), value);
                    return true;

                    IEnumerable<int> CheckedIds()
                    {
                        var count = 0;
                        foreach (var id in matches)
                        {
                            if ((count++ & 511) == 0)
                                operation.Checkpoint();
                            yield return id;
                        }
                    }
                }, heading: "Updating checked items");
            }
            catch (OperationCanceledException)
            {
                Status = "Stopped updating checks. Review the changes already checked before copying.";
            }
        }
        await RefreshSelection(current, previous);
    }

    private Task SelectHighlighted(bool? value) => Select([.. highlighted], value, subtree: true);

    private static bool Matches(ComparisonSession current, ResultRow row) =>
        row.Session == current.Identity && row.Revision == current.Revision && current.Contains(row.Handle);

    private async Task ToggleFolder(ResultRow? item)
    {
        if (item is null || !item.CanExpand || !visible.Contains(item) || session is not { } current || !Matches(current, item))
            return;
        if (!expanded.Add(item.Handle))
        {
            expanded.Remove(item.Handle);
            await RefreshRows();
            return;
        }
        highlighted = [item.Handle];
        if (item.Entry.Scan is ScanState.Unscanned or ScanState.Failed)
            await OnDemand(RefreshKind.Immediate);
        else
            await RefreshRows();
    }

    private async Task OnDemand(RefreshKind kind)
    {
        var current = session!;
        if (!HasHighlighted())
            return;
        var items = highlighted;

        var interrupted = false;
        try
        {
            await Track((operation, tracker) =>
            {
                comparisonService.Refresh(current, items, kind, operation, tracker);
                return true;
            });
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
        }
        catch (Exception failure)
        {
            comparisonInterrupted = true;
            await RefreshRows(counts: true);
            Banner = sessionApplied ? ResultsOutOfDate() : ComparisonBanner.Failed(ComparisonIssue.Explain(failure.Message));
            throw;
        }
        // Interrupted verification marks the affected results incomplete. A
        // successful recheck can clear that condition without hiding an earlier
        // interruption of the original comparison.
        if (kind != RefreshKind.Verify)
            comparisonInterrupted |= interrupted;
        if (kind is RefreshKind.Immediate or RefreshKind.Extend or RefreshKind.Recursive or RefreshKind.Prepare)
            foreach (var handle in items.Where(current.Contains))
                expanded.Add(handle);
        Status = sessionApplied ? "Compare again before copying. These results include an earlier backup." :
            interrupted ? "Operation cancelled. Review partial results." : "Comparison results updated.";
        await RefreshRows(counts: true);
    }

    private async Task ExcludeRows()
    {
        var current = session!;
        var targets = highlighted;
        await Mutate(() => current.Exclude(targets));
        comparison = current.Options;
        NotifyConfiguration();
        await RefreshRows(counts: true);
    }

    private async Task ShowIssues()
    {
        ResultTab = 0;
        Search = "";
        Filter = Filters.Single(choice => choice.NeedsAttentionOnly);
        filterTimer.Stop();
        await RefreshRows(resetPage: true);
        Status = "Choose Review on a row to see the cause and next step.";
    }

    private async Task ReviewIssue(ResultRow? row = null)
    {
        if ((row is null && !HasHighlightedIssue) ||
            (row is not null && (!visible.Contains(row) || !Matches(session!, row))))
            return;
        var current = session!;
        var handle = row?.Handle ?? highlighted[0];
        var revision = current.Revision;
        var entry = current.Get(handle.Id);
        var path = current.GetPath(handle.Id);
        if (ComparisonIssue.For(entry) is not { } issue)
            return;
        var canExclude = issue.CanExclude && entry.Id != 0 && path.Split('\\').All(RelativePath.IsSafeName);
        var action = dialogs.ReviewIssue(path.Length == 0 ? "Compared folders" : path, entry, issue, canExclude,
            backup => OpenExplorer(backup, handle));
        if (action == IssueAction.Close)
            return;
        if (action == IssueAction.Exclude && !dialogs.Confirm("Exclude this path",
            $"Skip {path} on both sides of this comparison and in the backup plan? You can remove the rule in Exclusions.",
            "Exclude path", defaultAction: false))
            return;

        await Mutate(() =>
        {
            if (!ReferenceEquals(current, session) || current.Revision != revision || !current.Contains(handle))
                throw new StaleDataException("The comparison changed. Select the item and review it again.");
            if (action == IssueAction.Exclude && canExclude)
                current.Exclude(handle.Id);
            else if (action == IssueAction.SelectOriginal)
                current.ApproveReview(handle.Id);
        });
        if (action == IssueAction.Exclude)
        {
            comparison = current.Options;
            NotifyConfiguration();
        }
        await RefreshRows(counts: true);
        if (session != current)
            return;
        Status = action == IssueAction.Exclude ? "Path excluded. You can back up the remaining selected items." :
            "Original selected. Choose Review and copy to check the plan.";
    }

    private async Task ApproveRows()
    {
        var current = session!;
        var revision = current.Revision;
        var targets = highlighted.Where(handle => current.Contains(handle) &&
            current.Get(handle.Id) is { Approved: false, Result.Action: ProposedAction.Review }).ToArray();
        var ids = targets.Select(handle => handle.Id).ToArray();
        if (ids.Length == 0)
            throw new ArgumentException("Select a file marked Review.");
        if (!dialogs.ConfirmReviews(current, ids))
            return;
        await Mutate(() =>
        {
            if (current.Revision != revision)
                throw new StaleDataException("The review selection changed. Reopen the review.");
            foreach (var handle in targets.Where(current.Contains))
                current.ApproveReview(handle.Id);
        });
        await RefreshRows(counts: true);
    }

    private async Task Apply(bool dry, bool retry = false)
    {
        var current = session!;
        if (copy.PreserveVersions && ActiveProfile is null && !(retry && lastReport?.Plan.Summary.Moves > 0))
            throw new ArgumentException("Save a named profile before using version preservation.");
        var options = copy;
        var profile = ActiveProfile;
        var previous = lastReport;
        var plan = await Track((operation, tracker) =>
        {
            tracker.Observe(OperationPhase.Planning, current.Backup.DisplayPath);
            var details = disk.Details(current.Backup);
            SyncPlan prepared;
            if (retry && previous is not null)
            {
                var indices = new HashSet<int>();
                for (var index = 0; index < previous.Results.Length; index++)
                {
                    operation.Checkpoint();
                    if (previous.IsRetryable(index))
                        indices.Add(index);
                }
                prepared = PlanBuilder.Retry(previous.Plan, indices, details.AllocationUnit, previous.CreatedDirectories,
                    details.AvailableBytes, operation.Token);
            }
            else
                prepared = PlanBuilder.Build(current, profile?.Id ?? adhoc, options, details.AllocationUnit,
                    operation.Token, details.AvailableBytes);
            if (!dry)
                engine.CheckBeforeApproval(prepared);
            operation.Checkpoint();
            return prepared;
        });
        if (plan.Operations.IsDefaultOrEmpty)
            throw new ArgumentException("Choose approved changes first.");
        if (dry)
        {
            await RunPlan(plan, approval: null);
            return;
        }
        if (await dialogs.ConfirmPlan(plan, retry) is not { } approvedPlan)
            return;
        if (!ReferenceEquals(session, current) || Busy || options != copy || profile?.Id != ActiveProfile?.Id)
            throw new StaleDataException("The setup changed during review. Compare again before copying.");
        plan = approvedPlan;
        var approval = plan.Approve(current);
        // A failure or cancellation may occur after the first installation. Only a fresh comparison clears this flag.
        sessionApplied = true;
        retryAvailable = false;
        Notify(nameof(IsApplied));
        Banner = ResultsOutOfDate();
        var report = await RunPlan(plan, approval, previous: retry ? previous : null);
        if (!retry && !plan.Summary.Partial && profile is not null && await Task.Run(() =>
        {
            lock (modelGate)
                return report.Successful && plan.Matches(current) && current.Traverse().Select(current.Get).All(entry => entry.Result.Action switch
                {
                    ProposedAction.Copy or ProposedAction.Update or ProposedAction.Review => entry.Selected,
                    ProposedAction.Prepare => entry.SelectedCount > 0,
                    ProposedAction.Block or ProposedAction.Inspect or ProposedAction.Report => false,
                    _ => true
                });
        }) && current == session && profile == ActiveProfile)
            UpdateProfile(profile with { LastSynchronized = DateTimeOffset.UtcNow });
    }

    private ComparisonBanner CurrentBanner(ComparisonSession current, ComparisonSummary totals) =>
        ComparisonBanner.FromSummary(totals, comparisonInterrupted) with
        {
            // The prompt only offers an explicit analysis. It does not imply
            // any of the new/backup-only names contain matching data.
            MayHaveMoves = current.Backup.Volume.FileSystem == "NTFS" &&
                totals[ComparisonStatus.New] > totals.NewLinks && totals[ComparisonStatus.BackupOnly] > 0
        };

    private static ComparisonBanner ResultsOutOfDate() =>
        new(ComparisonTone.Yellow, "Compare again", "Run a fresh comparison to see which items still need a backup.");

    private async Task<RunReport> RunPlan(SyncPlan plan, ApprovedPlan? approval, string? freshItem = null,
        RunReport? previous = null)
    {
        var result = await Track((operation, tracker) =>
        {
            var report = approval is null ? engine.DryRun(plan, operation, tracker) : engine.Execute(approval, operation, tracker);
            if (previous is not null) report = previous.WithRetry(report);
            var counts = new Dictionary<RunStatus, long>();
            long moved = 0, reused = 0;
            for (var i = 0; i < report.Results.Length; i++)
            {
                var status = report.Results[i];
                counts[status] = counts.GetValueOrDefault(status) + 1;
                if (report.Plan.Summary.Moves > 0 && status == RunStatus.Completed &&
                    report.Plan.Operations[i].Type == OperationType.MoveFile)
                {
                    moved++;
                    reused += report.Plan.Operations[i].Size;
                }
            }
            return (Report: report, Counts: counts, Retry: engine.CanRetry(report), Moved: moved, Reused: reused);
        }, plan, dryRun: approval is null);
        lastReport = result.Report;
        retryAvailable = result.Retry;
        PresentReport(lastReport, result.Counts, freshItem, result.Moved, result.Reused);
        Notify(nameof(CanRetry));
        Notify(nameof(CanExport));
        CommandManager.InvalidateRequerySuggested();
        return lastReport;
    }

    internal async Task RebindBackup(Func<string, string, string?> chooseFolder)
    {
        var saved = ActiveProfile!;
        var path = backupTouched && !string.IsNullOrWhiteSpace(BackupPath) ? BackupPath :
            chooseFolder($"Choose a new backup folder for {saved.Name}", BackupPath);
        if (path is null)
            return;

        // Changing a binding must be possible without opening the previous drive.
        // Check the saved original, even when the editor shows an unsaved path.
        var target = await Track((operation, tracker) =>
        {
            var backup = disk.Identify(path.Trim());
            WindowsFileSystem.ValidateRoots(disk.Identify(saved.OriginalPath), backup);
            return (backup, details: disk.Details(backup));
        }, heading: "Checking new backup location");
        if (target.backup.Binding != saved.Destination)
        {
            if (!ConfirmDestination(saved, target.backup, target.details, onlyBinding: true))
                return;
            UpdateProfile(saved with { Destination = target.backup.Binding });
            ClearSession();
        }
        ShowBackupPath(target.backup.DisplayPath);
        ScheduleVolume();
        Status = $"Backup location confirmed for {saved.Name}." + (IsModified ? " Other changes are still unsaved." : "");
    }

    private bool ConfirmDestination(Profile saved, Endpoint backup, VolumeDetails details, bool onlyBinding)
    {
        var prior = saved.Destination!;
        var previous = displayedProfileBackup ?? $@"\{prior.RelativeRoot}";
        return dialogs.Confirm("Change saved backup location",
            $"{saved.Name}\n\nPrevious folder  {previous}\n{prior.Volume.FileSystem} · Serial {prior.Volume.Serial:X8} · {prior.Volume.Id}\n\n" +
            $"New folder  {backup.DisplayPath}\n{VolumeLabel(details)} · Serial {details.Key.Serial:X8} · {details.Key.Id}\n\n" +
            (onlyBinding ? "Only the backup location will be saved. Other edits will stay unsaved." :
                "Updating this profile also saves your other edits."),
            onlyBinding ? "Change location" : "Update profile");
    }

    private async Task SaveProfile(bool create)
    {
        var existing = create ? null : ActiveProfile;
        var name = dialogs.Name(existing is null ? "Save new profile" : "Edit profile", existing?.Name ?? "Backup");
        if (name is null)
            return;
        var paths = (OriginalPath, BackupPath);
        var edited = backupTouched;
        var options = CurrentComparison();
        var target = await Track((operation, tracker) =>
        {
            var original = disk.Identify(paths.OriginalPath.Trim());
            var backup = !edited && existing?.Destination is { } bound ?
                disk.Resolve(bound) : disk.Identify(paths.BackupPath.Trim());
            WindowsFileSystem.ValidateRoots(original, backup);
            return (original, backup, disk.Details(backup));
        }, heading: "Checking folders");
        if (existing?.Destination is { } prior && target.backup.Binding != prior &&
            !ConfirmDestination(existing, target.backup, target.Item3, onlyBinding: false))
            return;
        var profile = (existing ?? new Profile()) with
        {
            Name = name, OriginalPath = target.original.DisplayPath, Destination = target.backup.Binding,
            Comparison = options, Copy = copy
        };
        UpdateProfile(profile);
        if (existing is null)
            ActiveProfile = profile;
        NotifyConfiguration();
        if (existing is not null && existing.Destination != profile.Destination)
            ClearSession();
        ShowBackupPath(target.backup.DisplayPath);
        ShowVolume(target.Item3);
        Status = $"Saved profile {name}.";
    }

    private void UpdateProfile(Profile value)
    {
        var candidates = Profiles.ToList();
        var index = candidates.FindIndex(item => item.Id == value.Id);
        if (index < 0)
            candidates.Add(value);
        else
            candidates[index] = value;
        store.SaveProfiles(candidates);
        PublishProfile(value);
    }

    private void PublishProfile(Profile value)
    {
        var wasActive = ActiveProfile?.Id == value.Id;
        loadingProfile = true;
        try
        {
            var previous = Profiles.FirstOrDefault(item => item.Id == value.Id);
            if (previous is not null)
                Profiles[Profiles.IndexOf(previous)] = value;
            else
                Profiles.Add(value);
            if (wasActive)
            {
                activeProfile = value;
                Notify(nameof(ActiveProfile));
            }
        }
        finally
        {
            loadingProfile = false;
        }
    }

    private Task DeleteProfile()
    {
        var profile = ActiveProfile!;
        if (dialogs.Confirm("Delete profile", $"Delete {profile.Name} from CopyKeel? Its backup files and versions stay on disk.", "Delete profile", defaultAction: false))
        {
            store.SaveProfiles(Profiles.Where(item => item.Id != profile.Id));
            Profiles.Remove(profile);
            ActiveProfile = null;
            Status = $"Deleted profile {profile.Name}.";
        }
        return Task.CompletedTask;
    }

    internal async Task ImportProfile(string file)
    {
        var imported = await Track((operation, tracker) => LocalState.Import(file), heading: "Importing profile");
        UpdateProfile(imported);
        ActiveProfile = imported;
        Status = $"Imported profile {imported.Name}.";
    }

    private async Task ExportProfile()
    {
        var profile = ActiveProfile!;
        if (dialogs.Save("Export profile", "CopyKeel-profile.json", "JSON (*.json)|*.json") is not { } file)
            return;
        var target = await ExportTarget(file, profile.OriginalPath);
        await Track((operation, tracker) => { ReportWriter.Profile(target.Folder, target.Name, profile); return true; }, heading: "Exporting profile");
        Status = $"Profile exported to {file}.";
    }

    private async Task ExportReport()
    {
        if (!CanExport)
            return;
        var label = ResultTab == 1 ? "session report" : "comparison";
        if (dialogs.Save($"Export {label}", $"CopyKeel-{label}.csv", "CSV (*.csv)|*.csv|JSON (*.json)|*.json|Text (*.txt)|*.txt") is { } file)
            await ExportActiveTab(file);
    }

    internal async Task ExportActiveTab(string file)
    {
        if (!CanExport)
            throw new InvalidOperationException("There is nothing to export from this tab.");
        var report = ResultTab == 1 ? lastReport : null;
        var current = ResultTab == 0 ? session : null;
        var target = await ExportTarget(file);
        var format = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".json" => ReportFormat.Json, ".txt" => ReportFormat.Text, _ => ReportFormat.Csv
        };
        await Track((operation, tracker) =>
        {
            if (report is not null)
                ReportWriter.Run(target.Folder, target.Name, format, report, operation.Token);
            else
                ReportWriter.Comparison(target.Folder, target.Name, format, current!, operation.Token);
            return true;
        }, heading: report is null ? "Exporting comparison" : "Exporting session report");
        Status = $"{(report is null ? "Comparison" : "Session report")} exported to {file}.";
    }

    internal async Task<(Endpoint Folder, string Name)> ExportTarget(string file, string? profileOriginal = null)
    {
        var path = Path.GetFullPath(file);
        var sources = ProtectedOriginals(profileOriginal);
        return await Track((_, _) =>
        {
            var destination = disk.Identify(Path.GetDirectoryName(path)!);
            RequireOutsideOriginals(destination, "", sources);
            return (destination, Path.GetFileName(path));
        }, heading: "Checking export location");
    }

    private (Endpoint[] Known, string[] Entered) ProtectedOriginals(string? profileOriginal = null)
    {
        var known = new[] { session?.Original, lastReport?.Plan.Original }
            .OfType<Endpoint>().Where(endpoint => !(lastReport?.Plan.IsArchiveTransfer == true && endpoint == lastReport.Plan.Original))
            .ToArray();
        var entered = Profiles.Select(profile => profile.OriginalPath).Append(OriginalPath).Append(profileOriginal)
            .OfType<string>().Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return (known, entered);
    }

    private void RequireOutsideOriginals(Endpoint destination, string relative, (Endpoint[] Known, string[] Entered) sources)
    {
        var directory = relative.Length == 0 ? destination.RelativeRoot : RelativePath.Join(destination.RelativeRoot, relative);
        foreach (var original in sources.Known)
            RequireSeparate(original);
        foreach (var source in sources.Entered)
        {
            Endpoint original;
            try
            {
                original = disk.Identify(source);
            }
            catch (Exception failure) when (failure is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // An inaccessible source may still be an alias on this volume.
                var drive = Path.GetPathRoot(source);
                if (string.Equals(drive, Path.GetPathRoot(destination.DisplayPath), StringComparison.OrdinalIgnoreCase))
                    throw new SafetyException($"Cannot safely separate the destination from original folder {source}. {failure.Message}");
                continue;
            }
            RequireSeparate(original);
        }

        void RequireSeparate(Endpoint original)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(destination.Volume.Id, original.Volume.Id) &&
                (original.RelativeRoot.Length == 0 ||
                 StringComparer.OrdinalIgnoreCase.Equals(original.RelativeRoot, directory) ||
                 directory.StartsWith(original.RelativeRoot + "\\", StringComparison.OrdinalIgnoreCase)))
                throw new SafetyException("Choose a destination outside original data.");
        }
    }

    private async Task Advisory(bool duplicates)
    {
        var current = session!;
        var hash = duplicates ? false : dialogs.ChooseRenameVerification();
        if (hash is null)
            return;
        var verifiedMoves = !duplicates && hash.Value;
        var result = await Track((operation, tracker) => verifiedMoves
            ? new RenameBackups(disk).Analyze(current, operation, tracker)
            : new FileAdvisories(disk).Analyze(current, duplicates, hash.Value, operation, tracker),
            heading: duplicates ? "Finding duplicate files" : "Checking for renamed files");
        var complete = current.Get(0).Scan == ScanState.Complete;
        if (!verifiedMoves)
        {
            dialogs.ShowAdvisories(result, duplicates, complete);
            return;
        }
        if (!ReferenceEquals(session, current) || sessionApplied)
            throw new StaleDataException("Compare again before reviewing moves.");
        if (dialogs.ReviewBackupMoves(result, complete) is { Length: > 0 } moves)
            await ApplyBackupMoves(current, moves);
    }

    private async Task ApplyBackupMoves(ComparisonSession current, BackupMoveCandidate[] moves)
    {
        var options = copy;
        var profile = ActiveProfile;
        var plan = await Track((operation, tracker) =>
        {
            tracker.Observe(OperationPhase.Planning, current.Backup.DisplayPath);
            var drive = disk.Details(current.Backup);
            var prepared = PlanBuilder.BuildMoves(current, profile?.Id ?? adhoc, options, moves,
                drive.AllocationUnit, operation.Token, drive.AvailableBytes, operation);
            engine.CheckBeforeApproval(prepared, operation);
            return prepared;
        }, heading: "Preparing backup moves");
        if (await dialogs.ConfirmPlan(plan) is not { } approved)
            return;
        if (!ReferenceEquals(session, current) || sessionApplied || Busy || copy != options ||
            profile?.Id != ActiveProfile?.Id)
            throw new StaleDataException("The setup changed while reviewing moves. Compare again.");
        var approval = approved.Approve(current);
        sessionApplied = true;
        retryAvailable = false;
        Notify(nameof(IsApplied));
        Banner = ResultsOutOfDate();
        await RunPlan(approved, approval);
    }

    private async Task RecoverOnStartup()
    {
        var result = await Track((operation, _) =>
        {
            var startupRecovery = store.Recovery.Reconcile(operation.Token);
            foreach (var warning in startupRecovery.Warnings)
                store.Log(warning);
            return startupRecovery;
        }, heading: "Checking interrupted changes");
        if (result.Warnings.Count > 0)
            Status = $"{result.Warnings.Count:N0} recovery entries need attention. Open Tools → Review interrupted changes.";
        else if (result.Resolved > 0)
            Status = $"Recovery reconciled {result.Resolved:N0} interrupted changes.";
    }

    private async Task ReviewRecovery()
    {
        string? feedback = null;
        Guid? selectedId = null;
        while (true)
        {
            var items = await Track((operation, _) => store.Recovery.Review(operation.Token), heading: "Checking interrupted changes");
            if (items.Count == 0)
            {
                Status = feedback ?? "There are no interrupted changes awaiting review.";
                dialogs.Read("Backup recovery", Status);
                return;
            }

            Status = $"{items.Count:N0} recovery entries need attention. Open Tools → Review interrupted changes.";
            if (dialogs.ReviewRecovery(items, feedback, selectedId) is not { } choice)
                return;
            selectedId = choice.Item?.Id ?? selectedId;
            if (choice.Refresh || choice.Item is not { } item)
            {
                feedback = null;
                continue;
            }

            try
            {
                if (choice.Action is { } action)
                {
                    if (!dialogs.ConfirmRecovery(item, action))
                        continue;
                    try
                    {
                        var outcome = await Track((operation, tracker) =>
                        {
                            tracker.Observe(OperationPhase.Finalizing, item.DestinationPath);
                            return store.Recovery.Resolve(item, action, operation.Token);
                        }, heading: "Resolving interrupted changes");
                        feedback = outcome.Message;
                    }
                    finally
                    {
                        if (session is not null)
                            ClearSession();
                    }
                }
                else
                {
                    await Track((_, _) =>
                    {
                        var path = store.Recovery.GetRecoveryDirectory(item);
                        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                        var start = new ProcessStartInfo(explorer) { UseShellExecute = true };
                        start.ArgumentList.Add(path);
                        using var launched = Process.Start(start);
                        return true;
                    }, heading: "Opening the destination folder");
                    feedback = "Refresh after inspecting the folder in Explorer.";
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException
                or System.ComponentModel.Win32Exception)
            {
                feedback = failure.Message;
            }
        }
    }

    private Task Browse(bool isBackup)
    {
        if (dialogs.Folder(isBackup ? "Choose backup folder" : "Choose original folder", isBackup ? BackupPath : OriginalPath) is { } path)
        {
            if (isBackup)
                BackupPath = path;
            else
                OriginalPath = path;
        }
        return Task.CompletedTask;
    }

    private Task EditSettings()
    {
        dialogs.CreateSettingsWindow(settings, CurrentComparison(), copy, ApplySettings, ActiveProfile?.Name).ShowDialog();
        return Task.CompletedTask;
    }

    private void ApplySettings(AppSettings nextSettings, ComparisonOptions nextComparison, CopyOptions nextCopy)
    {
        store.SaveSettings(nextSettings);
        var pageSizeChanged = nextSettings.PageSize != settings.PageSize;
        if (!SameOptions(nextComparison, CurrentComparison()))
            ClearSession();
        settings = nextSettings;
        comparison = nextComparison;
        copy = nextCopy;
        ((App)Application.Current).ApplyTheme(settings.Theme);
        NotifyConfiguration();
        if (pageSizeChanged && session is not null)
            ScheduleFilter();
    }

    private Task EditExclusions()
    {
        if (dialogs.Exclusions(comparison.Exclusions) is { } rules && !rules.SequenceEqual(comparison.Exclusions))
        {
            comparison = comparison with { Exclusions = rules };
            ClearSession();
            NotifyConfiguration();
        }
        return Task.CompletedTask;
    }

    private async Task Explorer(bool backup) => Status = await OpenExplorer(backup);

    private async Task<string> OpenExplorer(bool backup, NodeHandle? selected = null)
    {
        var side = backup ? "backup" : "original";
        ExplorerTarget target;
        try
        {
            var current = session!;
            var revision = current.Revision;
            // Capture the immutable path and stamps before leaving the dispatcher.
            target = await Task.Run(PrepareExplorerLookup(backup, selected));
            if (Busy || session != current || current.Revision != revision)
                return "The comparison changed. Choose the item again.";
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            store.Log(failure.ToString());
            return $"CopyKeel couldn’t verify the {side} folder. Check its drive and location, then compare again.";
        }
        try
        {
            launchExplorer(target.Path, target.SelectFile);
            return target.StoppedAt switch
            {
                ExplorerEntry.Linked => $"Opened the {side} folder containing the link or placeholder.",
                ExplorerEntry.AccessDenied => $"Opened the nearest {side} folder. Windows denied access to the item. Ask the folder owner for access.",
                ExplorerEntry.Unavailable => $"Opened the nearest {side} folder. Check the item in Explorer, then compare again.",
                ExplorerEntry.Missing => $"Opened the nearest {side} folder because the item is missing on this side.",
                _ => $"Opened the {side} location in Explorer."
            };
        }
        catch (Exception failure) when (IsExplorerLaunchError(failure))
        {
            store.Log(failure.ToString());
            if (target.SelectFile)
            {
                try
                {
                    launchExplorer(Path.GetDirectoryName(target.Path)!, false);
                    return $"Opened the containing {side} folder. Windows couldn’t select the file. Check its name and access in Explorer.";
                }
                catch (Exception folderFailure) when (IsExplorerLaunchError(folderFailure))
                {
                    store.Log(folderFailure.ToString());
                }
            }
            return $"Windows couldn’t open the {side} location. Try opening your chosen {side} folder directly in Explorer, then compare again.";
        }
    }

    private static bool IsExplorerLaunchError(Exception failure) =>
        failure is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or COMException;

    internal ExplorerTarget GetExplorerTarget(bool backup) => PrepareExplorerLookup(backup, null)();

    private Func<ExplorerTarget> PrepareExplorerLookup(bool backup, NodeHandle? selected)
    {
        var current = session!;
        if (selected is null && highlighted.Length == 0)
            throw new ArgumentException("Highlight the item you want to locate first.");
        var handle = selected ?? highlighted[0];
        if (!current.Contains(handle))
            throw new StaleDataException("The selected path changed. Select it again.");
        var entry = current.Get(handle.Id);
        var endpoint = backup ? current.Backup : current.Original;
        var stamp = backup ? entry.Backup : entry.Original;

        var relative = current.GetPath(entry.Id);
        return () =>
        {
            var mounted = disk.Identify(endpoint.DisplayPath);
            if (mounted.Volume != endpoint.Volume || mounted.RootId != endpoint.RootId)
                throw new SafetyException("The selected root changed. Compare the folders again.");

            var operation = new OperationControl(CancellationToken.None);
            return ExplorerNavigation.Locate(endpoint.DisplayPath, relative, candidate =>
                candidate == relative && stamp?.Reparse == true ? ExplorerEntry.Linked : disk.InspectForExplorer(endpoint, candidate, operation));
        };
    }

    internal async Task<T> Track<T>(Func<OperationControl, ProgressTracker, T> work, SyncPlan? plan = null, bool dryRun = false, string? heading = null)
    {
        if (Busy)
            throw new InvalidOperationException("CopyKeel is already working.");
        projectionCancel?.Cancel();
        using var cancellation = new CancellationTokenSource();
        cancel = cancellation;
        var operation = new OperationControl(cancellation.Token);
        control = operation;
        Busy = true;
        ProgressTracker? tracker = null;
        try
        {
            // Initializing the cost buckets walks every planned operation.
            tracker = plan is null || dryRun ? new ProgressTracker(control: operation)
                : await Task.Run(() => new ProgressTracker(plan, control: operation));
            progress = tracker;
            operationHeading = heading;
            validationTotal = dryRun ? plan!.Operations.Length : 0;
            copyProgress = plan is null || dryRun ? null :
                new(plan.Restore.HasValue ? "Restoring files" : plan.Summary.Moves > 0 ? "Moving verified backup files" :
                    plan.IsArchiveTransfer ? "Transferring saved version" : "Backing up files");
            if (plan is not null)
            {
                RefreshProgress();
                HasProgress = true;
            }
            progressTimer.Start();
            var value = await Task.Run(() =>
            {
                lock (modelGate)
                {
                    using var worker = operation.EnterWorker();
                    return work(operation, tracker);
                }
            });
            tracker.Finish(!cancellation.IsCancellationRequested && (value is not RunReport report || report.Successful));
            return value;
        }
        catch (OperationCanceledException)
        {
            tracker?.Observe(OperationPhase.Cancelling, "");
            tracker?.Finish(false);
            if (!restoreOpen) Status = "Operation cancelled.";
            throw;
        }
        catch
        {
            tracker?.Observe(cancellation.IsCancellationRequested ? OperationPhase.Cancelling : OperationPhase.Error, "");
            tracker?.Finish(false);
            throw;
        }
        finally
        {
            RefreshProgress();
            progressTimer.Stop();
            HasProgress = false;
            operationHeading = null;
            validationTotal = 0;
            Indeterminate = false;
            progress = null;
            copyProgress = null;
            control = null;
            cancel = null;
            Busy = false;
            if (session is not null && projectionDirty)
                filterTimer.Start();
            Notify(nameof(PauseLabel));
        }
    }

    private Task Pause()
    {
        if (control is { } operation)
        {
            if (operation.IsPaused)
                operation.Resume();
            else
                operation.Pause();
            Notify(nameof(PauseLabel));
            RefreshProgress();
        }
        return Task.CompletedTask;
    }

    private Task Cancel()
    {
        cancel?.Cancel();
        control?.Resume();
        progress?.Observe(OperationPhase.Cancelling, "");
        if (!restoreOpen) Status = "Cancelling at the next safe boundary.";
        RefreshProgress();
        CommandManager.InvalidateRequerySuggested();
        return Task.CompletedTask;
    }

    private void RefreshProgress()
    {
        if (progress is not { } tracker)
            return;
        var snapshot = tracker.Snapshot();
        Indeterminate = snapshot.EstimatedWorkProgress is null && snapshot.Phase != OperationPhase.Finished;
        ProgressValue = (snapshot.EstimatedWorkProgress ?? 0) * 100;
        var comparing = snapshot.Phase is OperationPhase.Discovering or OperationPhase.Enumerating
            or OperationPhase.Comparing or OperationPhase.Hashing;
        var heading = operationHeading ?? (validationTotal > 0 ? "Checking the backup plan" : comparing ? "Comparing items" :
            snapshot.Phase == OperationPhase.Planning ? "Preparing the plan" : null);
        var display = copyProgress?.Update(snapshot) ??
            (Heading: CopyProgressDisplay.Heading(snapshot.Phase, heading),
             Timing: snapshot.Stalled ? "Waiting for storage or processing" : "");
        ProgressHeading = display.Heading;
        ProgressTiming = display.Timing;
        ProgressPath = snapshot.Path;

        var details = new List<string>();
        if (validationTotal > 0)
        {
            Indeterminate = false;
            ProgressValue = Math.Min(snapshot.Phase == OperationPhase.Finished ? 100 : 99.9,
                100d * snapshot.Compared / validationTotal);
            ProgressCounts = $"Checked {snapshot.Compared:N0} of {validationTotal:N0}";
            details.Add("Dry run · No files are written");
        }
        else if (copyProgress is null)
        {
            ProgressCounts = snapshot.Discovered + snapshot.Compared > 0
                ? $"Discovered {snapshot.Discovered:N0} · Compared {snapshot.Compared:N0}"
                : snapshot.VerifiedBytes > 0 ? $"Checked {Text.Bytes(snapshot.VerifiedBytes)}" : "";
        }
        else
        {
            var primary = snapshot.PlannedFiles > 0
                ? $"{(snapshot.PlannedMoves > 0 ? "Files moved" : "Files")} {snapshot.CommittedFiles:N0} / {snapshot.PlannedFiles:N0}"
                : $"Folders {snapshot.Directories:N0} / {snapshot.PlannedDirectories:N0}";
            var rate = snapshot.ActiveElapsed.TotalSeconds > 0 ? snapshot.CommittedBytes / snapshot.ActiveElapsed.TotalSeconds : 0;
            if (snapshot.PlannedBytes > 0)
                primary += $"\n{Text.Bytes(snapshot.CommittedBytes)} / {Text.Bytes(snapshot.PlannedBytes)}" +
                    (rate > 0 ? $" · {Text.Rate(rate)}" : "");
            ProgressCounts = primary;
            if (snapshot.PlannedDirectories > 0 && snapshot.PlannedFiles > 0)
                details.Add($"Folders {snapshot.Directories:N0} / {snapshot.PlannedDirectories:N0}");
            if (snapshot.Failed + snapshot.Skipped > 0)
                details.Add($"Failed {snapshot.Failed:N0} · Skipped {snapshot.Skipped:N0}");
            if (snapshot.CurrentSize > 0 && !snapshot.RemovingDisplacedItems)
                details.Add($"{(snapshot.PlannedMoves > 0 ? "Current verification" : "Current file")} {Text.Bytes(snapshot.CurrentBytes)} / {Text.Bytes(snapshot.CurrentSize)}");
            if (snapshot.TransferredBytes > 0)
            {
                details.Add($"Written {Text.Bytes(snapshot.TransferredBytes)} · Awaiting flush {Text.Bytes(snapshot.CachePendingBytes)}");
                details.Add($"Write speed {Text.Rate(snapshot.InstantBytesPerSecond)} · Smoothed {Text.Rate(snapshot.SmoothedBytesPerSecond)}");
            }
            if (snapshot.RemovedItems > 0)
                details.Add($"Old items removed {snapshot.RemovedItems:N0}");
            if (snapshot.FilesPerSecond > 0)
                details.Add($"{snapshot.FilesPerSecond:N1} files/s · {snapshot.Pending:N0} pending");
        }
        if (snapshot.VerifiedBytes > 0)
            details.Add($"Checked {Text.Bytes(snapshot.VerifiedBytes)}" +
                (snapshot.VerifyBytesPerSecond > 0 ? $" · {Text.Rate(snapshot.VerifyBytesPerSecond)}" : ""));
        details.Add($"Active {Text.Time(snapshot.ActiveElapsed)} · Elapsed {Text.Time(snapshot.WallElapsed)}" +
            (snapshot.Paused.TotalSeconds >= 1 ? $" · Paused {Text.Time(snapshot.Paused)}" : ""));
        ProgressDetails = string.Join("\n", details);
    }

    private async Task Safe(Task work)
    {
        try
        {
            await work;
        }
        catch (OperationCanceledException)
        {
            Status = "Operation cancelled.";
        }
        catch (Exception failure)
        {
            Error(failure);
        }
    }

    private void Error(Exception failure)
    {
        Status = ComparisonIssue.Explain(failure.Message);
        store.Log(failure.ToString());
        if (session is null)
            Rows = [];
        CommandManager.InvalidateRequerySuggested();
    }
}
