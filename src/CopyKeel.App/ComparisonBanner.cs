using CopyKeel.Core;

namespace CopyKeel.App;

internal enum ComparisonTone { Green, Yellow, Red }

internal sealed record ComparisonBanner(ComparisonTone Tone, string Title, string Detail)
{
    public static ComparisonBanner FromSummary(ComparisonSummary summary, bool cancelled = false)
    {
        var needsBackup = summary[ComparisonStatus.New] + summary[ComparisonStatus.NewDirectory] +
            summary[ComparisonStatus.Modified] > 0;
        if (summary[ComparisonStatus.Error] > 0)
            return new(ComparisonTone.Red, "Comparison has errors", "Check the files or folders marked Error in the comparison results.");
        if (summary[ComparisonStatus.Conflict] + summary[ComparisonStatus.Different] > 0)
            return new(ComparisonTone.Red, "Review needed", "Check items marked Conflict or Different before copying files.");
        if (cancelled || !summary.Complete)
        {
            var detail = cancelled ? "The comparison was cancelled. Run it again to finish checking both folders." :
                "Some items are unscanned. Compare those folders to check the rest.";
            if (needsBackup)
                detail += " The scanned items include changes to back up.";
            return new(ComparisonTone.Yellow, "Comparison incomplete", detail);
        }
        if (needsBackup)
            return new(ComparisonTone.Yellow, "Backup needed", "New or modified items are ready for you to review and copy.");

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
