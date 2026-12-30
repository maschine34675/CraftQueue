using CraftQueue.Shared;
using Xunit;

namespace CraftQueue.Tests;
public sealed class CollectFailureTrackerTests
{
    [Fact]
    public void FailuresCountPerRecipe()
    {
        CollectFailureTracker tracker = new();

        Assert.Equal(1, tracker.RecordFailure("a"));
        Assert.Equal(2, tracker.RecordFailure("a"));
        Assert.Equal(1, tracker.RecordFailure("b"));
    }

    [Fact]
    public void TheWarningComesExactlyOnceAtTheThirdFailure()
    {
        CollectFailureTracker tracker = new();
        List<bool> warned = [];
        for (int attempt = 0; attempt < 6; attempt++)
            warned.Add(CollectFailureTracker.ShouldWarn(tracker.RecordFailure("a")));

        Assert.Equal([false, false, true, false, false, false], warned);
    }

    [Fact]
    public void ASuccessReportsAndEndsTheStreak()
    {
        CollectFailureTracker tracker = new();
        tracker.RecordFailure("a");
        tracker.RecordFailure("a");

        Assert.Equal(2, tracker.RecordSuccess("a"));
        Assert.Equal(0, tracker.RecordSuccess("a"));
        Assert.Equal(0, tracker.Count);
        Assert.Equal(1, tracker.RecordFailure("a"));
    }

    [Fact]
    public void ForgettingDropsAStreakSilently()
    {
        CollectFailureTracker tracker = new();
        tracker.RecordFailure("a");
        tracker.Forget("a");
        tracker.Forget("never-seen");

        Assert.Equal(0, tracker.Count);
        Assert.Equal(1, tracker.RecordFailure("a"));
    }

    [Fact]
    public void RecipesDoNotAffectEachOther()
    {
        CollectFailureTracker tracker = new();
        tracker.RecordFailure("a");
        tracker.RecordFailure("a");

        Assert.Equal(0, tracker.RecordSuccess("b"));
        Assert.Equal(1, tracker.Count);
    }
}
