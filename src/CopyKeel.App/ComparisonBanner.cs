using CopyKeel.Core;

namespace CopyKeel.App;

internal enum ComparisonTone { Green, Yellow, Red }

internal sealed record ComparisonBanner(ComparisonTone Tone, string Title, string Detail, bool HasReviewItems = false)
{
    public bool MayHaveMoves { get; init; }

    public static ComparisonBanner FromSummary(ComparisonSummary summary, bool cancelled = false)
    {
        var needsBackup = summary[ComparisonStatus.New] + summary[ComparisonStatus.NewDirectory] +
            summary[ComparisonStatus.Modified] + summary.SelectedReviews > 0;
        if (summary[ComparisonStatus.Error] > 0)
            return new(ComparisonTone.Red, "Comparison has errors",
                "Open the review list to see why CopyKeel couldn’t read items marked Error.", HasReviewItems: true);
        if (summary[ComparisonStatus.Conflict] + summary[ComparisonStatus.Different] > summary.ApprovedReviews)
            return new(ComparisonTone.Red, "Review needed",
                "Check items marked Conflict or Different. You can copy other changes now.",
                HasReviewItems: true);
        if (cancelled || !summary.Complete)
        {
            var detail = cancelled ? "The comparison was cancelled. Run it again to finish checking both folders." :
                "Some items are unscanned. Verify interrupted files or scan the remaining folders.";
            if (needsBackup)
                detail += " The scanned items include changes to back up.";
            return new(ComparisonTone.Yellow, "Comparison incomplete", detail);
        }
        if (summary.KeepBothCount > 0)
            return new(ComparisonTone.Yellow, "Backup needed",
                $"Resolve link ({summary.KeepBothCount:N0}). Review and copy lets you keep the old items or delete them after installing the links.");
        if (summary.SelectedReviews < summary.ApprovedReviews)
            return new(ComparisonTone.Yellow, "Reviewed changes left out",
                "Some reviewed files are unchecked. Check them to replace the backup copies.");
        if (needsBackup)
            return new(ComparisonTone.Yellow, "Backup needed", summary.SelectedReviews > 0
                ? "Reviewed files are checked. Choose Review and copy to see the plan."
                : "Check the new or modified items you want to copy.");

        var links = summary[ComparisonStatus.MatchingLink] > 0;
        var evidence = summary[ComparisonStatus.ProbablyIdentical] > 0
            ? "Some files matched by size and modification time."
            : summary[ComparisonStatus.ContentIdentical] > 0
                ? "File contents matched by SHA-256."
                : links ? "" : "No new or modified items were found.";
        if (links)
            evidence += (evidence.Length == 0 ? "" : " ") + "Links point to the same targets. Target contents weren’t checked.";
        if (summary[ComparisonStatus.MatchingFolderIcon] > 0)
            evidence += " Portable folder icon settings match.";
        if (summary[ComparisonStatus.BackupOnly] > 0)
            evidence += " Extra items in the backup can stay.";
        if (summary[ComparisonStatus.Excluded] > 0)
            return new(ComparisonTone.Green, "No changes in checked items", evidence + " Excluded items were skipped.");
        return new(ComparisonTone.Green, "No backup needed", evidence);
    }

    public static ComparisonBanner Failed(string message) => new(ComparisonTone.Red, "Comparison failed", message);
}
