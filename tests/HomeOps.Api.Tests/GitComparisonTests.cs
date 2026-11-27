using HomeOps.Api.Operations;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class GitComparisonTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ExactCommitIdentityIsSharedAndTrackingEvidenceIsSeparate()
    {
        var local = Sample(Now, "main", "a", "b", "a", "b", "c");
        var remote = Sample(Now, "main", "b", null, "b", "c");
        var row = Compare(local, remote);

        Assert.Equal("localContainsPublishedTip", row.DefaultTipRelation);
        Assert.Equal("matchesPublished", row.TrackingTipRelation);
        Assert.Equal(2, row.SharedObservedDefaultCommits);
        Assert.Equal(1, row.LocalDefaultCommitsOutsidePublishedWindow);
        Assert.Equal(0, row.PublishedDefaultCommitsOutsideLocalWindow);

        var same = Compare(local, remote with { Tip = "a" });
        Assert.Equal("sameTip", same.DefaultTipRelation);
        Assert.Equal("differsFromPublished", same.TrackingTipRelation);
    }

    [Fact]
    public void BoundedOrStaleEvidenceCannotClaimCommitsAreExclusive()
    {
        var local = Sample(Now, "main", "a", "b", "a", "b");
        var remote = Sample(Now, "main", "d", null, "b", "d") with { Complete = false };
        var bounded = Compare(local, remote);
        Assert.Equal("differentTips", bounded.DefaultTipRelation);
        Assert.Equal(1, bounded.SharedObservedDefaultCommits);
        Assert.Null(bounded.LocalDefaultCommitsOutsidePublishedWindow);
        Assert.Null(bounded.PublishedDefaultCommitsOutsideLocalWindow);

        var stale = Compare(local, remote with { ObservedAt = Now.AddHours(-1), Complete = true });
        Assert.Equal("unknown", stale.DefaultTipRelation);
        Assert.Null(stale.SharedObservedDefaultCommits);
    }

    [Fact]
    public void DistinctBranchesAndStockholmDayBoundaryHaveDifferentMeaning()
    {
        var afterMidnight = new DateTimeOffset(2026, 6, 1, 22, 0, 2, TimeSpan.Zero);
        var local = Sample(afterMidnight, "main", "a", "b", "a");
        var remote = Sample(afterMidnight.AddSeconds(-3), "main", "a", null, "a");
        var comparison = GitComparisonSource.Compare("local/project", "project", local, remote,
            afterMidnight, 60, 60);
        Assert.Equal("sameTip", comparison.DefaultTipRelation);
        Assert.Equal(1, comparison.SharedObservedDefaultCommits);
        Assert.Null(comparison.PublishedDefaultCommitsOutsideLocalWindow);

        var renamed = Compare(Sample(Now, "main", "a", null, "a"), Sample(Now, "trunk", "a", null, "a"));
        Assert.Equal("unknown", renamed.DefaultTipRelation);
        Assert.Null(renamed.SharedObservedDefaultCommits);
    }

    private static GitComparisonEvidence Sample(DateTimeOffset at, string branch, string tip, string? tracking,
        params string[] commits) => new(at, branch, tip, tracking, commits.ToHashSet(StringComparer.OrdinalIgnoreCase), true);

    private static GitRepositoryComparison Compare(GitComparisonEvidence local, GitComparisonEvidence remote) =>
        GitComparisonSource.Compare("local/project", "project", local, remote, Now, 60, 300);
}
