using CopyKeel.App;
using CopyKeel.Core;

namespace CopyKeel.Tests;

public sealed class ComparisonBannerTests
{
    [Theory]
    [InlineData(5, "denied access")]
    [InlineData(32, "Close the file")]
    [InlineData(1167, "Reconnect the drive")]
    [InlineData(112, "Free up space")]
    [InlineData(206, "Shorten a folder name")]
    public void Windows_failures_offer_a_next_step(int code, string nextStep)
    {
        var detail = $"Operation failed (Windows error {code}).";
        Assert.Contains(nextStep, ComparisonIssue.Explain(detail));
        Assert.Equal(detail + " Review recovery.", ComparisonIssue.Explain(detail + " Review recovery."));
    }

    [Theory]
    [InlineData(ComparisonStatus.ProbablyIdentical, true, "No backup needed", "size and modification time")]
    [InlineData(ComparisonStatus.ContentIdentical, true, "No backup needed", "SHA-256")]
    [InlineData(ComparisonStatus.MatchingLink, true, "No backup needed", "same targets")]
    [InlineData(ComparisonStatus.BackupOnly, true, "No backup needed", "Extra items")]
    [InlineData(ComparisonStatus.Excluded, true, "No changes in checked items", "Excluded items")]
    [InlineData(ComparisonStatus.Modified, true, "Backup needed", "modified")]
    [InlineData(ComparisonStatus.NewDirectory, true, "Backup needed", "new")]
    [InlineData(ComparisonStatus.New, false, "Comparison incomplete", "changes to back up")]
    [InlineData(ComparisonStatus.Unscanned, false, "Comparison incomplete", "unscanned")]
    [InlineData(ComparisonStatus.Different, true, "Review needed", "Different")]
    [InlineData(ComparisonStatus.Conflict, false, "Review needed", "Conflict")]
    [InlineData(ComparisonStatus.Error, false, "Comparison has errors", "Error")]
    public void Result_names_reflect_what_needs_attention(ComparisonStatus status, bool complete, string title, string detail)
    {
        var summary = Summarize(complete, status);
        var banner = ComparisonBanner.FromSummary(summary);

        Assert.Equal(title, banner.Title);
        Assert.Contains(detail, banner.Detail, StringComparison.Ordinal);
        Assert.Equal(ResultQuery.NeedsAttention(status), banner.HasReviewItems);
    }

    [Fact]
    public void Selecting_a_reviewed_original_moves_the_banner_to_backup_needed()
    {
        var summary = Summarize(true, ComparisonStatus.Conflict) with { ApprovedReviews = 1, SelectedReviews = 1 };
        var banner = ComparisonBanner.FromSummary(summary);

        Assert.Equal("Backup needed", banner.Title);
        Assert.False(banner.HasReviewItems);
        Assert.Contains("Review and copy", banner.Detail, StringComparison.Ordinal);
        Assert.Equal(ComparisonTone.Yellow, ComparisonBanner.FromSummary(summary with { SelectedReviews = 0 }).Tone);
    }

    [Fact]
    public void Errors_take_priority_and_a_cancelled_comparison_cannot_show_green()
    {
        var errors = ComparisonBanner.FromSummary(Summarize(false, ComparisonStatus.New, ComparisonStatus.Conflict, ComparisonStatus.Error));
        var cancelled = ComparisonBanner.FromSummary(Summarize(true, ComparisonStatus.ProbablyIdentical), cancelled: true);

        Assert.Equal(ComparisonTone.Red, errors.Tone);
        Assert.Equal("Comparison has errors", errors.Title);
        Assert.Equal(ComparisonTone.Yellow, cancelled.Tone);
        Assert.Contains("cancelled", cancelled.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Mixed_link_and_file_results_confine_SHA256_evidence_to_files()
    {
        var banner = ComparisonBanner.FromSummary(Summarize(true, ComparisonStatus.MatchingLink, ComparisonStatus.ContentIdentical));
        Assert.Contains("File contents matched by SHA-256", banner.Detail, StringComparison.Ordinal);
        Assert.Contains("Target contents weren’t checked", banner.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Exclusions_do_not_hide_unchecked_reviewed_differences()
    {
        var summary = Summarize(true, ComparisonStatus.Excluded, ComparisonStatus.Different) with { ApprovedReviews = 1 };
        var banner = ComparisonBanner.FromSummary(summary);
        Assert.Equal(ComparisonTone.Yellow, banner.Tone);
        Assert.Contains("unchecked", banner.Detail, StringComparison.Ordinal);
    }

    private static ComparisonSummary Summarize(bool complete, params ComparisonStatus[] statuses)
    {
        var counts = new long[Enum.GetValues<ComparisonStatus>().Length];
        foreach (var status in statuses)
            counts[(int)status]++;
        return new(counts, complete);
    }
}
