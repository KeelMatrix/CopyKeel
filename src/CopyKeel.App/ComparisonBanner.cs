using CopyKeel.Core;

namespace CopyKeel.App;

internal enum ComparisonTone { Green, Yellow, Red }

internal sealed record ComparisonBanner(ComparisonTone Tone, string Title, string Detail, bool HasReviewItems = false)
{
    public static ComparisonBanner FromSummary(ComparisonSummary summary, bool cancelled = false)
    {
        var needsBackup = summary[ComparisonStatus.New] + summary[ComparisonStatus.NewDirectory] +
            summary[ComparisonStatus.Modified] + summary.SelectedReviews > 0;
        if (summary[ComparisonStatus.Error] > 0)
            return new(ComparisonTone.Red, "Comparison has errors",
                "CopyKeel could not read some items marked Error. Open the review list for the cause and next step.", HasReviewItems: true);
        if (summary[ComparisonStatus.Conflict] + summary[ComparisonStatus.Different] > summary.ApprovedReviews)
            return new(ComparisonTone.Red, "Review needed",
                "Items marked Conflict or Different need a decision or a fix before they can be copied. Other eligible files can still be backed up.",
                HasReviewItems: true);
        if (cancelled || !summary.Complete)
        {
            var detail = cancelled ? "The comparison was cancelled. Run it again to finish checking both folders." :
                "Some items are unscanned. Compare those folders to check the rest.";
            if (needsBackup)
                detail += " The scanned items include changes to back up.";
            return new(ComparisonTone.Yellow, "Comparison incomplete", detail);
        }
        if (summary.KeepBothCount > 0)
            return new(ComparisonTone.Yellow, "Backup needed",
                $"Keep both ({summary.KeepBothCount:N0}) saves existing backup items under new names so the original links can go in their place. Choose Apply selected changes to review the names.");
        if (needsBackup)
            return new(ComparisonTone.Yellow, "Backup needed", summary.SelectedReviews > 0
                ? "Reviewed files are selected. Use Apply selected changes to review the backup plan."
                : "New or modified items are ready for you to review and copy.");

        var evidence = summary[ComparisonStatus.ProbablyIdentical] > 0
            ? "Some files matched by size and modification time."
            : summary[ComparisonStatus.ContentIdentical] > 0
                ? "Matching file contents were verified with SHA-256."
                : "No new or modified items were found.";
        if (summary[ComparisonStatus.BackupOnly] > 0)
            evidence += " Extra items in the backup can stay.";
        if (summary[ComparisonStatus.Excluded] > 0)
            evidence += " Excluded items were skipped.";
        return new(ComparisonTone.Green, "No backup needed", evidence);
    }

    public static ComparisonBanner Failed(string message) => new(ComparisonTone.Red, "Comparison failed", message);
}
