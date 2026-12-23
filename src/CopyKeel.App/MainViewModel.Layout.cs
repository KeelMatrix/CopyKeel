using System.IO;
using System.Windows.Input;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class MainViewModel
{
    public bool HasComparison => session is not null;
    public bool HasProfile => ActiveProfile is not null;
    public bool ShowControls => !HasProgress;
    public string CurrentItemName => ProgressPath.Length <= 32 ? ProgressPath : Path.GetFileName(Path.TrimEndingDirectorySeparator(ProgressPath));
    public bool ShowComparisonTools => HasComparison && ResultTab == 0;
    public bool ShowReportActions => HasReport && ResultTab == 1;
    public bool ShowSelection => HasComparison && !sessionApplied && ResultTab == 0;
    public bool ShowReviewAndCopy { get; private set; }
    public bool ShowPrepare => ShowSelection && highlighted is [var handle] &&
        Rows.Any(row => row.Handle == handle && row.Entry is { IsDirectory: true, Original.IsDirectory: true, Result.Action: not ProposedAction.Block,
            Scan: ScanState.Unscanned or ScanState.Partial });
    public bool HasFilters => !string.IsNullOrWhiteSpace(Search) || Filter != Filters[0];
    public bool CanSwitchLayout => !HasFilters;
    public bool ShowCompareAll => Profiles.Count > 0 && !ShowReviewAndCopy;
    public bool EffectiveFlat { get => Flat || HasFilters; set { if (!HasFilters) Flat = value; } }
    public string ComparisonEmptyTitle => HasComparison
        ? HasFilters ? "No matching items" : "No items to list"
        : Banner is null ? "Back up your files" : "Check your folders and try again";
    public string ComparisonEmptyHelp => HasComparison
        ? HasFilters ? "Choose Clear to show all results. Your checks stay in place." : "Check the folder paths and exclusions if you expected to see files."
        : Banner is null
            ? "Choose both folders and select Compare to preview changes.\nTo recover files, use Tools → Restore from backup."
            : "Check the message above, then select Compare again. Comparing never copies files.";

    private void AddLayoutCommands(Dictionary<string, ICommand> commands)
    {
        Profiles.CollectionChanged += (_, _) => Notify(nameof(ShowCompareAll));
        commands.Add("ClearFilters", new UiCommand(_ =>
        {
            Search = "";
            Filter = Filters[0];
            return Task.CompletedTask;
        }, () => Idle && HasFilters, Error));
    }

    private void NotifyLayout()
    {
        if (Idle)
            ShowReviewAndCopy = ShowSelection && session!.Get(0).SelectedCount > 0;
        Notify(nameof(HasComparison));
        Notify(nameof(HasProfile));
        Notify(nameof(ShowControls));
        Notify(nameof(ShowComparisonTools));
        Notify(nameof(ShowReportActions));
        Notify(nameof(ShowSelection));
        Notify(nameof(ShowReviewAndCopy));
        Notify(nameof(ShowPrepare));
        Notify(nameof(HasFilters));
        Notify(nameof(CanSwitchLayout));
        Notify(nameof(ShowCompareAll));
        Notify(nameof(EffectiveFlat));
        Notify(nameof(ComparisonEmptyTitle));
        Notify(nameof(ComparisonEmptyHelp));
    }

    public bool HasReport => lastReport is not null;
    public bool ReportNeedsRecovery { get; private set; }
    public string ReportHeading { get; private set; } = "No session report yet";
    public string ReportLocations { get; private set; } = "";
    public string ReportHelp { get; private set; } = "";

    private void PresentReport(RunReport report, IReadOnlyDictionary<RunStatus, long> counts, string? freshItem = null,
        long moved = 0, long reused = 0)
    {
        var plan = report.Plan;
        ReportLocations = plan.IsArchiveTransfer
            ? $"Saved version → {Path.Combine(plan.Backup.DisplayPath, plan.Operations[^1].RelativePath)}"
            : freshItem is not null
                ? $"{Path.Combine(plan.Original.DisplayPath, freshItem)} → {Path.Combine(plan.Backup.DisplayPath, freshItem)}"
                : $"{plan.Original.DisplayPath} → {plan.Backup.DisplayPath}";
        ReportNeedsRecovery = counts.ContainsKey(RunStatus.CompletedRecoveryPending) || counts.ContainsKey(RunStatus.RecoveryRequired);
        var title = report.DryRun ? "Dry run" : plan.IsArchiveTransfer ? "Version transfer" :
            plan.Summary.Moves > 0 ? "Backup moves" : "Backup";
        var incomplete = report.Interrupted || report.ErrorCount > 0 ||
            counts.Any(pair => pair.Key != RunStatus.Completed && pair.Value > 0);
        var outcome = ReportNeedsRecovery ? "needs recovery" : report.Interrupted ? "interrupted" :
            incomplete ? "needs attention" : "complete";
        ReportHeading = $"{title} {outcome}";
        var parts = new List<string>();
        Add(RunStatus.Failed, "failed");
        Add(RunStatus.RecompareRequired, "need a new comparison");
        Add(RunStatus.Skipped, "skipped");
        Add(RunStatus.Pending, "unfinished");
        Add(RunStatus.RecoveryRequired, "need recovery");
        Add(RunStatus.CompletedRecoveryPending, "installed, recovery pending");
        Add(RunStatus.CompletedCleanupPending, "links installed, old items remain");
        Add(RunStatus.IncompleteMetadata, "with incomplete folder details");
        if (plan.Summary.Moves > 0)
        {
            parts.Add(report.DryRun ? $"{moved:N0} moves validated" :
                $"{moved:N0} of {plan.Summary.Moves:N0} files moved · {Text.Bytes(reused)} reused");
            var folders = counts.GetValueOrDefault(RunStatus.Completed) - moved;
            if (folders > 0)
                parts.Add($"{folders:N0} folders {(report.DryRun ? "validated" : "created")}");
        }
        else
            Add(RunStatus.Completed, report.DryRun ? "validated" : "completed");
        if (plan.Summary.Partial)
            parts.Add("Partial comparison");
        if (report.OmittedIssues > 0)
            parts.Add($"{report.OmittedIssues:N0} additional messages omitted");
        ReportSummary = string.Join("  ·  ", parts);
        ReportHelp = ReportNeedsRecovery ? "Review the interrupted changes before copying again." :
            counts.ContainsKey(RunStatus.CompletedCleanupPending) ? "Check the saved items listed below before removing anything." :
            incomplete ? "Check the messages below. Compare again after resolving the problem." :
            report.DryRun ? "No files were copied. Return to Comparison to review and copy your selection." :
            plan.Summary.Moves > 0 ? "The selected backup files were moved. Compare again to find any remaining changes." :
            "All approved changes were applied. Compare again to refresh the results.";
        if (report.RetrySucceeded && incomplete)
            ReportHelp = "Retry succeeded. Other items still need attention. " + ReportHelp;
        Issues = report.Issues.Select(issue => new ReportIssue(issue)).ToArray();
        Notify(nameof(HasReport));
        Notify(nameof(ShowReportActions));
        Notify(nameof(ReportHeading));
        Notify(nameof(ReportSummary));
        Notify(nameof(ReportLocations));
        Notify(nameof(ReportHelp));
        Notify(nameof(ReportNeedsRecovery));
        Notify(nameof(Issues));
        ResultTab = 1;
        Status = ReportNeedsRecovery ? ReportHelp : ReportHeading;

        void Add(RunStatus status, string label)
        {
            if (counts.GetValueOrDefault(status) is > 0 and var value)
                parts.Add($"{value:N0} {label}");
        }
    }
}

internal sealed class ReportIssue(RunIssue issue)
{
    public string Path => issue.Path;
    public string Phase => Text.Label(issue.Phase);
    public string Severity => issue.Warning ? "Warning" : "Error";
    public string Message => issue.Message;
    public string Guidance => ComparisonIssue.Explain(issue.Message);
}
