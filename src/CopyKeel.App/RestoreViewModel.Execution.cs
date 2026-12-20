using System.Diagnostics;
using System.IO;
using CopyKeel.Core;
using CopyKeel.Infrastructure;

namespace CopyKeel.App;

internal sealed partial class RestoreViewModel
{
    private bool applied;
    private bool canRetry;
    public RunReport? Report { get; private set; }
    public bool Finished => Report is not null;
    public bool ShowResults => !Finished;
    public bool HasIssues => Report is { Issues.Count: > 0 };
    public bool RetryAvailable => applied && canRetry && Report?.Plan.Matches(current!) == true;
    public string Outcome { get; private set; } = "";
    public string Details { get; private set; } = "";
    public bool DryRun => Report?.DryRun == true;

    internal void ReturnToResults()
    {
        if (!Idle || !DryRun) return;
        Report = null;
        Changed();
    }

    private async Task Apply(bool dry = false, bool retry = false)
    {
        var session = current!;
        var last = Report;
        var engine = new CopyEngine(disk, store.Recovery, restoration: locations);
        var (plan, volume) = await Host.Track((control, progress) =>
        {
            progress.Observe(OperationPhase.Planning, session.Backup.DisplayPath);
            locations!.Validate(session.Original, session.Backup);
            var drive = disk.Details(session.Backup);
            SyncPlan prepared;
            if (retry && last is not null)
            {
                if (!engine.CanRetry(last) || !last.Plan.Matches(session))
                    throw new StaleDataException("Scan again to check which items still need restoring.");
                var remaining = new HashSet<int>();
                for (var i = 0; i < last.Results.Length; i++)
                {
                    control.Checkpoint();
                    if (last.IsRetryable(i)) remaining.Add(i);
                }
                prepared = PlanBuilder.Retry(last.Plan, remaining, drive.AllocationUnit, last.CreatedDirectories,
                    drive.AvailableBytes, control.Token);
            }
            else
                prepared = PlanBuilder.Build(session, Guid.Empty, new(), drive.AllocationUnit,
                    control.Token, drive.AvailableBytes, control, progress);
            if (!dry) engine.CheckBeforeApproval(prepared, control);
            control.Checkpoint();
            return (prepared, drive);
        }, heading: "Preparing the restore plan");

        ApprovedPlan? approval = null;
        if (!dry)
        {
            var label = string.IsNullOrWhiteSpace(volume.Label) ? "Unnamed drive" : volume.Label;
            var drive = $"Restore drive   {label} · {volume.Key.FileSystem} · Serial {volume.Key.Serial:X8}";
            if (!dialogs.ConfirmRestore(plan, scope!, drive, retry, suggested)) return;
            approval = plan.ApproveRestore(session);
            applied = true;
            canRetry = false;
            // Even an interrupted attempt can install files. Never reuse either comparison afterwards.
            Host.InvalidateAfterRestore(plan.Backup);
            if (!retry) Report = null;
            Rows = [];
            ids = [];
            highlighted = [];
            Changed();
        }

        var result = await Host.Track((op, tracker) =>
        {
            var time = Stopwatch.StartNew();
            var run = approval is null ? engine.DryRun(plan, op, tracker) : engine.Execute(approval, op, tracker);
            time.Stop();
            run = run with { Elapsed = time.Elapsed };
            if (retry) run = last!.WithRetry(run);
            var summary = SummarizeRun(run, scope!);
            return (run, summary, retry: engine.CanRetry(run));
        }, plan, dry, dry ? "Checking the restore plan" : "Restoring files");
        Report = result.run;
        (Outcome, Details) = result.summary;
        canRetry = result.retry;
    }

    private static (string Title, string Details) SummarizeRun(RunReport report, ComparisonSummary scope)
    {
        long files = 0, bytes = 0, replaced = 0, failed = 0, skipped = 0, needsRecovery = 0, incomplete = 0;
        for (var i = 0; i < report.Results.Length; i++)
        {
            var status = report.Results[i];
            var entry = report.Plan.Operations[i];
            if (status is RunStatus.CompletedRecoveryPending or RunStatus.RecoveryRequired) needsRecovery++;
            if (status == RunStatus.IncompleteMetadata) incomplete++;
            if (status is RunStatus.Failed or RunStatus.RecompareRequired or RunStatus.RecoveryRequired) failed++;
            if (status is RunStatus.Pending or RunStatus.Skipped) skipped++;
            if (entry.Type == OperationType.CreateDirectory ||
                status is not (RunStatus.Completed or RunStatus.CompletedRecoveryPending)) continue;
            files++;
            bytes += entry.Size;
            if (entry.Type == OperationType.UpdateFile) replaced++;
        }
        var title = report.DryRun ? "Dry run" : "Restore";
        title += needsRecovery > 0 ? " needs recovery" : report.Interrupted ? " interrupted" :
            report.Successful ? " complete" : " needs attention";
        var text = report.DryRun
            ? $"Validated {report.Results.Count(status => status == RunStatus.Completed):N0} of {report.Results.Length:N0} items. No files were written."
            : $"Restored and verified with SHA-256   {files:N0} files · {Text.Bytes(bytes)}\n" +
              $"Folders created   {report.CreatedDirectories.Count:N0}   ·   Files replaced   {replaced:N0}" +
              $"   ·   Existing files kept   {scope.ExistingFiles - replaced:N0}";
        text += $"\nFailed   {failed:N0}   ·   Skipped or unfinished   {skipped:N0}   ·   Elapsed   {Text.Time(report.Elapsed)}";
        if (report.RetrySucceeded && !report.Successful)
            text += "\nRetry succeeded. Other items in the original restore still need attention.";
        if (scope.Blocked + scope.Unchecked > 0)
            text += $"\nOutside the plan   {scope.Blocked:N0} blocked · {scope.Unchecked:N0} unscanned folders";
        if (incomplete > 0) text += $"\nFolder details incomplete   {incomplete:N0}";
        if (needsRecovery > 0) text += "\nClose Restore and choose Tools → Review interrupted changes.";
        else if (report.Interrupted || !report.Successful) text += "\nReview issues or scan again. Completed files stay in place.";
        else if (!report.DryRun) text += "\nThe backup is unchanged. Scan again to see the updated results.";
        if (report.OmittedIssues > 0) text += $"\n{report.OmittedIssues:N0} further messages omitted.";
        return (title, text);
    }

    private async Task Open()
    {
        var folder = Report!.Plan.Backup;
        if (await Task.Run(() => disk.Identify(folder.DisplayPath)) != folder)
            throw new SafetyException("The restore folder has changed. Reconnect the expected drive first.");
        ExplorerNavigation.Open(folder.DisplayPath, false);
    }

    private Task ShowIssues()
    {
        dialogs.RestoreIssues(Report!);
        return Task.CompletedTask;
    }

    private async Task Export()
    {
        if (dialogs.Save("Export restore report", "Restore.csv",
            "CSV (*.csv)|*.csv|JSON (*.json)|*.json|Text (*.txt)|*.txt") is { } file)
            await ExportReport(file);
    }

    internal async Task ExportReport(string file)
    {
        var run = Report ?? throw new InvalidOperationException("No restore report to export.");
        var target = await Host.ExportTarget(file);
        var format = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".json" => ReportFormat.Json, ".txt" => ReportFormat.Text, _ => ReportFormat.Csv
        };
        await Host.Track((op, _) =>
        {
            locations!.Validate(run.Plan.Original, target.Folder);
            ReportWriter.Run(target.Folder, target.Name, format, run, op.Token);
            return true;
        }, heading: "Exporting restore report");
        Message = "Report exported to " + file;
    }
}
