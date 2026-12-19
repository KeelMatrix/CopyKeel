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
    private string summary = "Choose folders and compare to review proposed changes.";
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
            (_, _) => RefreshProgress(), dispatcher);
        progressTimer.Stop();
        filterTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background,
            async (_, _) =>
            {
                filterTimer!.Stop();
                if (Idle)
                    await Safe(RefreshRows(resetPage: true));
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
        Add("FreshBackup", _ => FreshBackup());
        Add("BrowseOriginal", _ => Browse(false));
        Add("BrowseBackup", _ => Browse(true));
        Add("Settings", _ => EditSettings());
        Add("Exclusions", _ => EditExclusions());
        Add("SaveProfile", _ => SaveProfile(false), () => Idle && ActiveProfile is not null);
        Add("Manual", _ => Manual(), () => Idle && ActiveProfile is not null);
        Add("NewProfile", _ => SaveProfile(true));
        Add("DeleteProfile", _ => DeleteProfile(), () => Idle && ActiveProfile is not null);
        Add("Rebind", _ => SaveProfile(false, rebind: true), () => Idle && ActiveProfile is not null);
        Add("Import", _ => Import());
        Add("ExportProfile", _ => ExportProfile(), () => Idle && ActiveProfile is not null);
        Add("ToggleFolder", item => ToggleFolder(item as ResultRow));
        Add("Previous", _ => ChangePage(-1), () => Idle && page > 0);
        Add("Next", _ => ChangePage(1), () => Idle && page + 1 < PageCount);
        Add("SelectFiltered", _ => SelectFiltered(true), HasSession);
        Add("ClearFiltered", _ => SelectFiltered(false), HasSession);
        Add("Invert", _ => SelectFiltered(null), HasSession);
        Add("SelectStatus", _ => SelectStatus(), HasSession);
        Add("SelectRows", _ => SelectHighlighted(true), HasSession);
        Add("ClearRows", _ => SelectHighlighted(false), HasSession);
        Add("ToggleRows", _ => SelectHighlighted(null), HasSession);
        Add("Immediate", _ => OnDemand("immediate"), HasSession);
        Add("Extend", _ => OnDemand("extend"), HasSession);
        Add("Recursive", _ => OnDemand("recursive"), HasSession);
        Add("Rescan", _ => OnDemand("rescan"), HasSession);
        Add("Verify", _ => OnDemand("verify"), HasSession);
        Add("VerifyProfile", _ => Compare(integrity: true));
        Add("Prepare", _ => OnDemand("prepare"), HasSession);
        Add("Exclude", _ => ExcludeRows(), HasSession);
        Add("ShowIssues", _ => ShowIssues(), () => HasSession() && Banner?.HasReviewItems == true);
        Add("ReviewIssue", _ => ReviewIssue(), () => HasSession() && HasHighlightedIssue);
        Add("ReviewRow", item => ReviewIssue(item as ResultRow), HasSession);
        Add("Review", _ => ApproveRows(), () => HasSession() && highlighted.Any(handle => session!.Contains(handle) &&
            session.Get(handle.Id).Result.Action == ProposedAction.Review));
        Add("OriginalExplorer", _ => Explorer(false), HasSession);
        Add("BackupExplorer", _ => Explorer(true), HasSession);
        Add("DryRun", _ => Apply(dry: true), CanApply);
        Add("Apply", _ => Apply(dry: false), CanApply);
        Add("Pause", _ => Pause(), () => Busy && control is not null && cancel?.IsCancellationRequested == false);
        Add("Cancel", _ => Cancel(), () => Busy && cancel?.IsCancellationRequested == false);
        Add("Retry", _ => Apply(dry: false, retry: true), () => HasSession() &&
            lastReport is { DryRun: false, Successful: false } && lastReport.Plan.Matches(session!));
        Add("Report", _ => ExportReport(), () => Idle && (session is not null || lastReport is not null));
        Add("Versions", _ => ViewVersions(), () => Idle && ActiveProfile is not null);
        Add("Recovery", _ => ReviewRecovery());
        Add("Rename", _ => Advisory(duplicates: false), HasSession);
        Add("Duplicates", _ => Advisory(duplicates: true), HasSession);
        AddLayoutCommands(commands);
        Commands = commands;

        void Add(string name, Func<object?, Task> action, Func<bool>? allowed = null) =>
            commands.Add(name, new UiCommand(action, allowed ?? (() => Idle), Error));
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
        .Concat(Enum.GetValues<ComparisonStatus>().Select(value => new FilterChoice(Text.Label(value), value))).ToArray();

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
        Notify(nameof(ProfileState));
        Notify(nameof(DepthExplanation));
        NotifyLayout();
        CommandManager.InvalidateRequerySuggested();
    }

    public ComparisonMode Mode    public ComparisonMode Mode { get => mode; set { if (Set(ref mode, value)) ConfigurationChanged(); } }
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
    public string OptionsText => $"{Text.Label(copy.Verification)} validation · Versions {(copy.PreserveVersions ? "on" : "off")} · {comparison.Exclusions.Length:N0} exclusion rules";
    public bool Busy { get => busy; private set { if (Set(ref busy, value)) { Notify(nameof(Idle)); Notify(nameof(CanRetry)); NotifyLayout(); CommandManager.InvalidateRequerySuggested(); } } }
    public bool Idle => !Busy;
    public bool HasProgress { get => hasProgress; private set { if (Set(ref hasProgress, value)) NotifyLayout(); } }
    public bool Indeterminate { get => indeterminate; private set => Set(ref indeterminate, value); }
    public double ProgressValue { get => progressValue; private set => Set(ref progressValue, value); }
    public string ProgressHeading { get => progressHeading; private set => Set(ref progressHeading, value); }
    public string ProgressTiming { get => progressTiming; private set => Set(ref progressTiming, value); }
    public string ProgressDetails { get => progressDetails; private set => Set(ref progressDetails, value); }
    public string ProgressPath { get => progressPath; private set => Set(ref progressPath, value); }
    public string PauseLabel => control?.IsPaused == true ? "Resume" : "Pause";
    public string PageLabel => $"{(resultIds.Length == 0 ? 0 : page + 1):N0} / {PageCount:N0} · {resultIds.LongLength:N0} rows";
    public IReadOnlyList<ResultRow> Rows { get => rows; private set => Set(ref rows, value); }
    public IReadOnlyList<RunIssue> Issues { get; private set; } = [];
    public string ReportSummary { get; private set; } = "Run a dry run or backup to see its results.";
    public int ResultTab { get => resultTab; set => Set(ref resultTab, value); }
    public AppSettings Settings => settings;
    public bool HasHighlightedIssue => session is { } current && highlighted.Length > 0 && current.Contains(highlighted[0]) &&
        ResultQuery.NeedsAttention(current.Get(highlighted[0].Id).Result.Status);

    private int PageCount => (int)((resultIds.LongLength + settings.PageSize - 1) / settings.PageSize);
    private bool HasSession() => Idle && session is not null;
    private bool CanApply() => HasSession() && !sessionApplied && session!.Get(0).SelectedCount > 0;
    public void Highlight(IEnumerable<ResultRow> items)
    {
        if (Idle && session is { } current)
        {
            highlighted = items.Where(item => Matches(current, item)).Select(item => item.Handle).ToArray();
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
        projectionCancel?.Cancel();
        session = null;
        sessionApplied = false;
        expanded.Clear();
        resultIds = [];
        resultRevision = summaryRevision = -1;
        Rows = [];
        highlighted = [];
        Notify(nameof(HasHighlightedIssue));
        Summary = "Compare the selected folders to review proposed changes.";
        Banner = null;
        comparisonInterrupted = false;
        Selection = "No changes selected";
        Notify(nameof(PageLabel));
        CommandManager.InvalidateRequerySuggested();
    }

    private void ScheduleFilter()
    {
        projectionDirty = true;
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
        if (request != validationVersion || saved != ActiveProfile || Busy)
            return;
        OriginalError = sourceError;
        BackupError = targetError;
        if (backup is not null && details is not null)
        {
            if (string.IsNullOrWhiteSpace(text))
                ShowBackupPath(backup.DisplayPath);
            ShowVolume(details);
        }
    }

    private static bool IsLocationError(Exception failure) =>
        failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or Win32Exception;

    private static string LocationError(Exception error, string side) =>
        $"Check the {side} folder. {ComparisonIssue.Explain(error.Message)}";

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
                            false, false, _ => { })).ToArray();
                    _ = dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (Busy && session is null)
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
                BackupError = LocationError(failure, checkingSide);
            Banner = ComparisonBanner.Failed(ComparisonIssue.Explain(failure.Message));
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
            if (!interrupted && profile is not null)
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
        if (dialogs.FreshBackup(OriginalPath, BackupPath) is not { } paths)
            return;
        var options = comparison with { Depth = null, Exclusions = [], ExcludeHidden = false, ExcludeSystem = false };
        var copyOptions = copy with { PreserveVersions = false };
        var prepared = await Track((operation, tracker) =>
        {
            tracker.Observe(OperationPhase.Discovering, paths.Original);
            if (!Path.IsPathFullyQualified(paths.Original))
                throw new ArgumentException("Choose an absolute original file or folder path.");
            var item = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Original));
            var sourceFolder = Path.GetDirectoryName(item)
                ?? throw new ArgumentException("To back up a whole drive, use the regular Compare workflow.");
            var source = disk.Identify(sourceFolder);
            var backup = disk.Identify(paths.BackupParent);
            WindowsFileSystem.ValidateRoots(source, backup);
            var fresh = comparisonService.CompareNewItem(source, backup, Path.GetFileName(item), options, operation, tracker);
            var summary = fresh.Summarize(operation.Token);
            if (!summary.Complete || summary[ComparisonStatus.Conflict] > 0 || summary[ComparisonStatus.Error] > 0 ||
                summary[ComparisonStatus.Excluded] > 0)
                throw new SafetyException("Some items could not be included in a complete fresh backup. Use Compare to review the original and backup folders.");
            var plan = PlanBuilder.Build(fresh, adhoc, copyOptions, disk.Details(backup).AllocationUnit, operation.Token);
            return (Session: fresh, Plan: plan, Name: Path.GetFileName(item));
        });
        if (prepared.Plan.Operations.IsDefaultOrEmpty)
            throw new ArgumentException("The selected item could not be included in a backup.");
        if (!dialogs.ConfirmPlan(prepared.Plan, out var approved, freshItem: prepared.Name))
            return;
        var approval = approved.Approve(prepared.Session);
        ClearSession();
        SetReport(await Track((operation, tracker) => engine.Execute(approval, operation, tracker), approved));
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
        Banner = null;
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
        foreach (var profile in profiles.Where(item => succeeded.Contains(item.Id)))
            UpdateProfile(profile with { LastCompared = DateTimeOffset.UtcNow }, persist: false);
        store.SaveProfiles(Profiles);
        Status = $"Compared {succeeded.Count:N0} of {profiles.Length:N0} profiles.";
        if (retainedProfile is not null)
            Status += $" Showing {retainedProfile.Name}.";
        dialogs.ProfileResults(summaries, retainedProfile?.Name);
    }

    private static string FormatTotals(ComparisonSummary totals)
    {
        var parts = new List<string>();
        void Count(string label, long count)
        {
            if (count > 0)
                parts.Add($"{count:N0} {label}");
        }

        Count("new files", totals[ComparisonStatus.New]);
        Count("new folders", totals[ComparisonStatus.NewDirectory]);
        Count("modified", totals[ComparisonStatus.Modified]);
        Count("different", totals[ComparisonStatus.Different]);
        Count("conflicts", totals[ComparisonStatus.Conflict]);
        Count("inaccessible", totals[ComparisonStatus.Error]);
        Count("unscanned", totals[ComparisonStatus.Unscanned]);
        Count("backup only", totals[ComparisonStatus.BackupOnly]);
        Count("matching files", totals.Unchanged);
        Count("matching links", totals[ComparisonStatus.MatchingLink]);
        Count("excluded", totals[ComparisonStatus.Excluded]);
        if (parts.Count == 0)
            parts.Add("No file differences found");
        return (totals.Complete ? "" : "Partial · ") + string.Join(" · ", parts);
    }

    private async Task RefreshRows(bool resetPage = false, bool counts = false)
    {
        if (session is not { } current)
            return;
        var query = new ResultQuery(Search.Trim(), Filter.Status, Flat, sort, descending, Filter.NeedsAttentionOnly);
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
                    return (Revision: revision, Ids: ids, Totals: totals);
                }
            });
            if (!ReferenceEquals(request, projectionCancel) || request.IsCancellationRequested ||
                current != session || Busy || result.Revision != current.Revision)
                return;
            expanded.RemoveWhere(handle => !current.Contains(handle));
            resultIds = result.Ids;
            resultRevision = result.Revision;
            projectionDirty = false;
            displayedFlat = query.Flat || query.Status.HasValue || query.Search.Length != 0 || query.NeedsAttentionOnly;
            if (resetPage)
                page = 0;
            page = Math.Clamp(page, 0, Math.Max(0, PageCount - 1));
            ShowPage(current);
            if (result.Totals is { } totals)
            {
                summaryRevision = result.Revision;
                Banner = sessionApplied ? ResultsOutOfDate() : ComparisonBanner.FromSummary(totals, comparisonInterrupted);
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
            page += step;
            ShowPage(current);
        }
        return Task.CompletedTask;
    }

    private void ShowPage(ComparisonSession current)
    {
        if (resultRevision != current.Revision)
            return;
        Rows = resultIds.Skip(page * settings.PageSize).Take(settings.PageSize)
            .Select(id =>
            {
                var handle = current.Handle(id);
                var revision = current.Revision;
                return new ResultRow(current.Get(id), current.GetPath(id), current.Identity, handle, revision,
                    expanded.Contains(handle), displayedFlat, pick =>
                    {
                        if (Idle && ReferenceEquals(current, session) && revision == current.Revision)
                            _ = Safe(Select([handle], pick, subtree: true));
                    });
            }).ToArray();
        var (files, folders, bytes) = current.Selection;
        Selection = files + folders == 0 ? "No changes selected" :
            $"{files:N0} files · {folders:N0} folders · {Text.Bytes(bytes)} incoming · " +
            $"Space to budget approximately {Text.Bytes(checked(bytes + (folders * 4096) + (16L << 20)))}";
        Notify(nameof(PageLabel));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task Select(NodeHandle[] handles, bool? value, bool subtree)
    {
        if (Busy || session is not { } current || handles.Length == 0)
            return;
        var previous = current.Revision;
        await Mutate(() => current.Select(handles.Where(current.Contains).Select(handle => handle.Id), value, subtree));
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
        if (resultRevision == previous)
        {
            resultRevision = current.Revision;
            if (summaryRevision == previous)
                summaryRevision = current.Revision;
            ShowPage(current);
        }
        if (projectionDirty || resultRevision != current.Revision)
            await RefreshRows();
    }

    private async Task SelectFiltered(bool? value)
    {
        var current = session!;
        var previous = current.Revision;
        var candidates = new ResultQuery(Search.Trim(), Filter.Status, true, ResultField.Name, false, Filter.NeedsAttentionOnly);
        await Track((operation, tracker) =>
        {
            tracker.Observe(OperationPhase.Planning, "Filtered results");
            var ids = candidates.Build(current, new HashSet<int>(), operation.Token);
            current.SelectAll(ids, value);
            return true;
        });
        await RefreshSelection(current, previous);
    }

    private async Task SelectStatus()
    {
        if (Filter.Status is null && !Filter.NeedsAttentionOnly)
            throw new ArgumentException("Choose a status before selecting by status.");
        await SelectFiltered(true);
    }

    private Task SelectHighlighted(bool? value) => Select([.. highlighted], value, subtree: true);

    private static bool Matches(ComparisonSession current, ResultRow row) =>
        row.Session == current.Identity && row.Revision == current.Revision && current.Contains(row.Handle);

    private async Task ToggleFolder(ResultRow? item)
    {
        if (item is null || !item.CanExpand || session is not { } current || !Matches(current, item))
            return;
        if (!expanded.Add(item.Handle))
        {
            expanded.Remove(item.Handle);
            await RefreshRows();
            return;
        }
        highlighted = [item.Handle];
        if (item.Entry.Scan is ScanState.Unscanned or ScanState.Failed)
            await OnDemand("immediate");
        else
            await RefreshRows();
    }

    private async Task OnDemand(string action)
    {
        var current = session!;
        var items = highlighted.Length == 0 ? new[] { current.Handle(0) } : highlighted;
        var interrupted = false;
        Banner = null;
        try
        {
            await Track((operation, tracker) =>
            {
                var verifyTargets = new HashSet<NodeHandle>();
                foreach (var handle in items)
                {
                    operation.Checkpoint();
                    if (!current.Contains(handle))
                        continue;
                    var id = handle.Id;
                    var item = current.Get(id);
                    if (action == "rescan")
                        comparisonService.Rescan(current, id, operation, tracker);
                    else if (item.IsDirectory && item.Result.Action is not ProposedAction.Block && item.Scan != ScanState.Excluded)
                    {
                        if (action == "extend")
                            comparisonService.Extend(current, id, operation, tracker);
                        else
                            comparisonService.Scan(current, id, action == "immediate" ? 1 : int.MaxValue, operation, tracker);
                        if (action == "prepare" && current.Contains(handle))
                            current.Select([id], include: true, subtree: true);
                        if (action == "verify" && current.Contains(handle))
                            verifyTargets.UnionWith(current.Traverse(id).Select(current.Handle));
                    }
                    else if (action == "verify")
                        verifyTargets.Add(handle);
                }
                if (verifyTargets.Count > 0)
                    comparisonService.Verify(current, verifyTargets.Where(current.Contains).Select(handle => handle.Id), operation, tracker);
                return true;
            });
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
        }
        catch (Exception failure)
        {
            Banner = ComparisonBanner.Failed(ComparisonIssue.Explain(failure.Message));
            throw;
        }
        comparisonInterrupted = interrupted;
        sessionApplied = false;
        if (action is "immediate" or "extend" or "recursive" or "prepare")
            foreach (var handle in items.Where(current.Contains))
                expanded.Add(handle);
        Status = interrupted ? "Operation cancelled. Review partial results." : "Comparison results updated.";
        await RefreshRows(counts: true);
    }

    private async Task ExcludeRows()
    {
        var current = session!;
        var targets = highlighted;
        await Mutate(() =>
        {
            foreach (var handle in targets.Where(current.Contains))
                current.Exclude(handle.Id);
        });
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
        Status = "Select a row, then choose Review selected item for the cause and next step.";
    }

    private async Task ReviewIssue(ResultRow? row = null)
    {
        if (row is not null && !Matches(session!, row))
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
        Status = action == IssueAction.Exclude ? "Path excluded. You can back up the remaining selected items." :
            "Original selected. Choose Apply selected changes to review the backup plan.";
    }

    private async Task ApproveRows()
    {
        var current = session!;
        var revision = current.Revision;
        var targets = highlighted.Where(handle => current.Contains(handle) &&
            current.Get(handle.Id).Result.Action == ProposedAction.Review).ToArray();
        var ids = targets.Select(handle => handle.Id).ToArray();
        if (ids.Length == 0)
            throw new ArgumentException("Select a file marked Review.");
        var preview = string.Join("\n", ids.Take(8).Select(id =>
        {
            var item = current.Get(id);
            return $"{current.GetPath(id)} · Original {item.Original?.LastWriteUtc.ToLocalTime():g} · Backup {item.Backup?.LastWriteUtc.ToLocalTime():g}";
        }));
        if (ids.Length > 8)
            preview += $"\n… and {ids.Length - 8:N0} more files";
        if (!dialogs.Confirm("Review backup conflicts",
            $"Allow replacing {ids.Length:N0} reviewed backup files? Review entries can include newer backup copies. " +
            $"Application still requires a separate approval.\n\n{preview}", "Select reviewed files"))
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
        if (copy.PreserveVersions && ActiveProfile is null)
            throw new ArgumentException("Save a named profile before using version preservation.");
        var options = copy;
        var profile = ActiveProfile;
        var previous = lastReport;
        var plan = await Track((operation, tracker) =>
        {
            tracker.Observe(OperationPhase.Planning, current.Backup.DisplayPath);
            var cluster = disk.Details(current.Backup).AllocationUnit;
            if (retry && previous is not null)
            {
                var indices = Enumerable.Range(0, previous.Results.Length)
                    .Where(previous.IsRetryable).ToHashSet();
                return PlanBuilder.Retry(previous.Plan, indices, cluster, previous.CreatedDirectories);
            }
            return PlanBuilder.Build(current, profile?.Id ?? adhoc, options, cluster, operation.Token);
        });
        if (plan.Operations.IsDefaultOrEmpty)
            throw new ArgumentException("Choose approved changes first.");
        if (dry)
        {
            SetReport(await Track((operation, tracker) => engine.DryRun(plan, operation, tracker)));
            return;
        }
        if (!dialogs.ConfirmPlan(plan, out var approvedPlan, retry))
            return;
        plan = approvedPlan;
        var approval = plan.Approve(current);
        var report = await Track((operation, tracker) => engine.Execute(approval, operation, tracker), plan);
        sessionApplied = true;
        Banner = ResultsOutOfDate();
        SetReport(report);
        if (report.Successful && !retry && !plan.Summary.Partial && profile is not null && await Task.Run(() =>
        {
            lock (modelGate)
                return plan.Matches(current) && current.Traverse().Select(current.Get).All(entry => entry.Result.Action switch
                {
                    ProposedAction.Copy or ProposedAction.Update or ProposedAction.Review => entry.Selected,
                    ProposedAction.Prepare => entry.SelectedCount > 0,
                    ProposedAction.Block or ProposedAction.Inspect or ProposedAction.Report => false,
                    _ => true
                });
        }))
            UpdateProfile(profile with { LastSynchronized = DateTimeOffset.UtcNow });
    }

    private static ComparisonBanner ResultsOutOfDate() =>
        new(ComparisonTone.Yellow, "Compare again", "Run a fresh comparison to see which items still need a backup.");

    private void SetReport(RunReport report)
    {
        lastReport = report;
        Issues = report.Issues.Select(issue => issue.Warning || issue.Message.Contains("Recovery record", StringComparison.Ordinal)
            ? issue : issue with { Message = ComparisonIssue.Explain(issue.Message) }).ToArray();
        var counts = report.Results.GroupBy(result => result).ToDictionary(group => group.Key, group => group.LongCount());
        ReportSummary = $"{(report.DryRun ? "Dry run" : "Backup")} · {report.Outcome} · " +
            $"{counts.GetValueOrDefault(RunStatus.Completed):N0} {(report.DryRun ? "validated" : "completed")} · " +
            $"{counts.GetValueOrDefault(RunStatus.Failed):N0} failed · {counts.GetValueOrDefault(RunStatus.Skipped):N0} skipped · " +
            $"{counts.GetValueOrDefault(RunStatus.Pending):N0} pending · " +
            $"{counts.GetValueOrDefault(RunStatus.CompletedRecoveryPending):N0} installed, recovery pending · " +
            $"{counts.GetValueOrDefault(RunStatus.RecoveryRequired):N0} require recovery · " +
            $"{counts.GetValueOrDefault(RunStatus.IncompleteMetadata):N0} incomplete metadata" +
            (counts.TryGetValue(RunStatus.CompletedCleanupPending, out var cleanupPending) ? $" · {cleanupPending:N0} links installed, old items remain" : "") +
            (report.Plan.Summary.Partial ? " · Partial comparison" : "") +
            (report.OmittedIssues > 0 ? $" · {report.OmittedIssues:N0} additional messages omitted" : "");
        Notify(nameof(ReportSummary));
        Notify(nameof(Issues));
        ResultTab = 1;
        Status = counts.ContainsKey(RunStatus.CompletedRecoveryPending) || counts.ContainsKey(RunStatus.RecoveryRequired)
            ? "Recovery is required. Open Tools → Review interrupted changes."
            : ReportSummary;
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task SaveProfile(bool create, bool rebind = false)
    {
        var existing = create ? null : ActiveProfile;
        var name = rebind ? existing?.Name : dialogs.Name(existing is null ? "Save new profile" : "Edit profile", existing?.Name ?? "Backup");
        if (name is null)
            return;
        var paths = (OriginalPath, BackupPath);
        var edited = backupTouched;
        var options = CurrentComparison();
        var target = await Track((operation, tracker) =>
        {
            var original = disk.Identify(paths.OriginalPath.Trim());
            var backup = (!edited || string.IsNullOrWhiteSpace(paths.BackupPath)) && existing?.Destination is { } bound ?
                disk.Resolve(bound) : disk.Identify(paths.BackupPath.Trim());
            WindowsFileSystem.ValidateRoots(original, backup);
            return (original, backup, disk.Details(backup));
        });
        if (existing?.Destination is { } prior && target.backup.Binding != prior && !dialogs.Confirm("Rebind backup volume",
            $"Profile {name}\n\nReplacement location  {target.backup.DisplayPath}\n{VolumeLabel(target.Item3)}\n\nFuture comparisons will use this volume and folder.",
            "Rebind profile"))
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
        if (rebind || (existing is not null && existing.Destination != profile.Destination))
            ClearSession();
        ShowBackupPath(target.backup.DisplayPath);
        ShowVolume(target.Item3);
        Status = $"Saved profile {name}.";
    }

    private void UpdateProfile(Profile value, bool persist = true)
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
            if (persist)
                store.SaveProfiles(Profiles);
        }
        finally
        {
            loadingProfile = false;
        }
    }

    private Task DeleteProfile()
    {
        var profile = ActiveProfile!;
        if (dialogs.Confirm("Delete profile", $"Delete {profile.Name} from CopyKeel? Its backup files and versions stay on disk.", "Delete profile"))
        {
            Profiles.Remove(profile);
            ActiveProfile = null;
            store.SaveProfiles(Profiles);
            Status = $"Deleted profile {profile.Name}.";
        }
        return Task.CompletedTask;
    }

    private async Task Import()
    {
        if (dialogs.OpenProfile() is not { } file)
            return;
        var imported = await Track((operation, tracker) => LocalState.Import(file));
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
        await Track((operation, tracker) => { ReportWriter.Profile(target.Folder, target.Name, profile); return true; });
        Status = $"Profile exported to {file}.";
    }

    private async Task ExportReport()
    {
        if (dialogs.Save("Export current report", "CopyKeel-report.csv", "CSV (*.csv)|*.csv|JSON (*.json)|*.json|Text (*.txt)|*.txt") is not { } file)
            return;
        var report = ResultTab == 1 ? lastReport : null;
        var current = session;
        var target = await ExportTarget(file);
        var format = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".json" => ReportFormat.Json, ".txt" => ReportFormat.Text, _ => ReportFormat.Csv
        };
        await Track((operation, tracker) =>
        {
            if (report is not null)
                ReportWriter.Run(target.Folder, target.Name, format, report, operation.Token);
            else if (current is not null)
                ReportWriter.Comparison(target.Folder, target.Name, format, current, operation.Token);
            return true;
        });
        Status = $"Report exported to {file}.";
    }

    private async Task<(Endpoint Folder, string Name)> ExportTarget(string file, string? profileOriginal = null)
    {
        var path = Path.GetFullPath(file);
        var sources = ProtectedOriginals(profileOriginal);
        return await Track((_, _) =>
        {
            var destination = disk.Identify(Path.GetDirectoryName(path)!);
            RequireOutsideOriginals(destination, "", sources);
            return (destination, Path.GetFileName(path));
        });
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

    private async Task ViewVersions()
    {
        var profile = ActiveProfile!;
        var backup = await Track((operation, tracker) =>
        {
            var target = disk.Resolve(profile.Destination!);
            WindowsFileSystem.ValidateRoots(disk.Identify(profile.OriginalPath), target);
            return target;
        });
        var inventory = await Track((operation, tracker) => versions.List(backup, profile.Id, operation.Token));
        while (dialogs.Versions(inventory) is { } choice)
        {
            if (choice.Action == "Remove")
            {
                if (dialogs.Confirm("Remove saved version", $"Permanently remove the saved version of {choice.Item.RelativePath} from {choice.Item.SavedUtc:g} UTC?",
                    "Remove version"))
                {
                    await Track((operation, tracker) =>
                    {
                        using var exclusive = store.Recovery.LockForUserAction(backup);
                        versions.Remove(backup, choice.Item);
                        return true;
                    });
                }
            }
            else
            {
                var restore = choice.Action == "Restore";
                var target = backup;
                var relative = choice.Item.RelativePath;
                if (!restore)
                {
                    if (dialogs.Save("Export saved version", Path.GetFileName(relative), "All files (*.*)|*.*") is not { } file)
                        continue;
                    (target, relative) = await ExportTarget(file, profile.OriginalPath);
                }
                var sources = ProtectedOriginals(profile.OriginalPath);
                var plan = await Track((operation, tracker) =>
                {
                    RequireOutsideOriginals(target, RelativePath.Parent(relative), sources);
                    return versions.PrepareTransfer(backup, choice.Item, target, relative, restore, copy);
                });
                if (dialogs.ConfirmPlan(plan, out var approved))
                {
                    var approval = approved.ApproveArchiveTransfer();
                    SetReport(await Track((operation, tracker) => engine.Execute(approval, operation, tracker), approved));
                    if (restore)
                        ClearSession();
                }
            }
            inventory = await Track((operation, tracker) => versions.List(backup, profile.Id, operation.Token));
        }
    }

    private async Task Advisory(bool duplicates)
    {
        var current = session!;
        var hash = !duplicates && (current.Options.Mode != ComparisonMode.Fast ||
            dialogs.Confirm("Detect renames and moves", "Hash equal-sized original-only and backup-only candidates to confirm content matches?",
                "Confirm with SHA-256"));
        var result = await Track((operation, tracker) =>
            new FileAdvisories(disk).Analyze(current, duplicates, hash, operation, tracker));
        var body = new System.Text.StringBuilder($"{result.Groups.Count:N0} groups · {(current.Get(0).Scan == ScanState.Complete ? "Complete" : "Partial")} comparison\n\n");
        foreach (var group in result.Groups.Take(500))
        {
            body.AppendLine($"{group.Kind} · {Text.Bytes(group.Size)} · {group.OriginalCount:N0} original · {group.BackupCount:N0} backup");
            foreach (var path in group.Examples)
                body.AppendLine("  " + path);
        }
        if (result.Groups.Count > 500 || result.Omitted > 0)
            body.AppendLine($"\nShowing first {Math.Min(500, result.Groups.Count):N0} groups. {result.Omitted:N0} additional entries exceeded the analysis limit.");
        if (result.Errors.Count > 0)
            body.AppendLine(string.Join("\n", result.Errors));
        dialogs.Read(duplicates ? "Duplicate files" : "Rename and move candidates", body.ToString());
    }

    private async Task RecoverOnStartup()
    {
        var result = await Track((operation, _) =>
        {
            var startupRecovery = store.Recovery.Reconcile(operation.Token);
            foreach (var warning in startupRecovery.Warnings)
                store.Log(warning);
            return startupRecovery;
        });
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
            var items = await Track((operation, _) => store.Recovery.Review(operation.Token));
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
                        });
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
                    });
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

    private Task Explorer(bool backup)
    {
        Status = OpenExplorer(backup);
        return Task.CompletedTask;
    }

    private string OpenExplorer(bool backup, NodeHandle? selected = null)
    {
        var side = backup ? "backup" : "original";
        ExplorerTarget target;
        try
        {
            target = GetExplorerTarget(backup, selected);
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

    internal ExplorerTarget GetExplorerTarget(bool backup, NodeHandle? selected = null)
    {
        var current = session!;
        var handle = selected ?? (highlighted.Length == 0 ? current.Handle(0) : highlighted[0]);
        if (!current.Contains(handle))
            throw new StaleDataException("The selected path changed. Select it again.");
        var entry = current.Get(handle.Id);
        var endpoint = backup ? current.Backup : current.Original;
        var stamp = backup ? entry.Backup : entry.Original;

        var mounted = disk.Identify(endpoint.DisplayPath);
        if (mounted.Volume != endpoint.Volume || mounted.RootId != endpoint.RootId)
            throw new SafetyException("The selected root changed. Compare the folders again.");

        var relative = current.GetPath(entry.Id);
        var operation = new OperationControl(CancellationToken.None);
        return ExplorerNavigation.Locate(endpoint.DisplayPath, relative, candidate =>
            candidate == relative && stamp?.Reparse == true ? ExplorerEntry.Linked : disk.InspectForExplorer(endpoint, candidate, operation));
    }

    private async Task<T> Track<T>(Func<OperationControl, ProgressTracker, T> work, SyncPlan? plan = null)
    {
        if (Busy)
            throw new InvalidOperationException("CopyKeel is already working.");
        projectionCancel?.Cancel();
        using var cancellation = new CancellationTokenSource();
        cancel = cancellation;
        var operation = new OperationControl(cancellation.Token);
        var tracker = new ProgressTracker(plan, control: operation);
        control = operation;
        progress = tracker;
        copyProgress = plan is null ? null : new(plan.IsArchiveTransfer ? "Transferring saved version" : "Backing up files");
        Busy = true;
        HasProgress = true;
        RefreshProgress();
        progressTimer.Start();
        try
        {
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
            tracker.Observe(OperationPhase.Cancelling, "");
            tracker.Finish(false);
            Status = "Operation cancelled.";
            throw;
        }
        catch
        {
            tracker.Observe(cancellation.IsCancellationRequested ? OperationPhase.Cancelling : OperationPhase.Error, "");
            tracker.Finish(false);
            throw;
        }
        finally
        {
            RefreshProgress();
            progressTimer.Stop();
            Indeterminate = false;
            progress = null;
            copyProgress = null;
            control = null;
            cancel = null;
            Busy = false;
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
        Status = "Cancelling at the next safe boundary.";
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
        var display = copyProgress?.Update(snapshot) ??
            (Heading: CopyProgressDisplay.Heading(snapshot.Phase), Timing: snapshot.Stalled ? "Waiting for storage or processing" : "");
        ProgressHeading = display.Heading;
        ProgressTiming = display.Timing;
        ProgressPath = snapshot.Path;
        var counts = copyProgress is null
            ? $"Discovered {snapshot.Discovered:N0} · Compared {snapshot.Compared:N0}"
            : $"Files {snapshot.CommittedFiles:N0} / {snapshot.PlannedFiles:N0} · Folders {snapshot.Directories:N0} / {snapshot.PlannedDirectories:N0}";
        ProgressDetails = $"{counts}\n" +
            $"Pending {snapshot.Pending:N0} · Failed {snapshot.Failed:N0} · Skipped {snapshot.Skipped:N0}\n" +
            $"Backed up {Text.Bytes(snapshot.CommittedBytes)} / {Text.Bytes(snapshot.PlannedBytes)}\n" +
            $"Current file {Text.Bytes(snapshot.CurrentBytes)} / {Text.Bytes(snapshot.CurrentSize)}\n" +
            $"Writes {Text.Bytes(snapshot.TransferredBytes)} · Awaiting flush {Text.Bytes(snapshot.CachePendingBytes)}\n" +
            $"Buffered write speed {Text.Rate(snapshot.InstantBytesPerSecond)} · Smoothed {Text.Rate(snapshot.SmoothedBytesPerSecond)}\n" +
            $"Backup average {Text.Rate(snapshot.ActiveElapsed.TotalSeconds > 0 ? snapshot.CommittedBytes / snapshot.ActiveElapsed.TotalSeconds : 0)}\n" +
            $"Verified {Text.Bytes(snapshot.VerifiedBytes)} · Read speed {Text.Rate(snapshot.VerifyBytesPerSecond)}\n" +
            $"{snapshot.FilesPerSecond:N1} files/s · {snapshot.DirectoriesPerSecond:N1} folders/s · Active {Text.Time(snapshot.ActiveElapsed)} · " +
            $"Wall {Text.Time(snapshot.WallElapsed)} · Paused {Text.Time(snapshot.Paused)}";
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
