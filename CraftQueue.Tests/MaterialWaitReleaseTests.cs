using CraftQueue.Server;
using CraftQueue.Server.Models;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Enums.Hideout;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace CraftQueue.Tests;
public sealed class MaterialWaitReleaseTests
{
    private const long Now = 1_000_000;

    private static MethodInfo method(string name) =>
        typeof(CraftQueueService).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!;

    private static QueuedProductionRequest entry(
        string recipeId,
        bool awaiting,
        long? retryAt,
        QueueEntryStatus status = QueueEntryStatus.Queued,
        int attempts = 4) => new()
    {
        RecipeId = recipeId,
        Status = status,
        RetryAt = retryAt,
        AttemptCount = attempts,
        AwaitingMaterials = awaiting,
        LastError = "Not enough Bolts to start this craft."
    };

    private static CraftQueueData data(HideoutAreas area, params QueuedProductionRequest[] entries) => new()
    {
        AreaQueues = new() { [area] = new LinkedList<QueuedProductionRequest>(entries) }
    };

    private static int release(CraftQueueData queueData) =>
        (int)method("releaseMaterialWaits").Invoke(null, [queueData, Now])!;

    [Fact]
    public void AMaterialWaitIsReleasedAndItsBackoffStartsOver()
    {
        QueuedProductionRequest waiting = entry("bolts", awaiting: true, retryAt: Now + 280);
        CraftQueueData queueData = data(HideoutAreas.Workbench, waiting);

        Assert.Equal(1, release(queueData));

        Assert.Null(waiting.RetryAt);
        Assert.Equal(0, waiting.AttemptCount);
        Assert.Equal(Now, waiting.UpdatedAt);
        Assert.Equal(QueueEntryStatus.Queued, waiting.Status);
        Assert.Equal("Not enough Bolts to start this craft.", waiting.LastError);
    }

    [Fact]
    public void OnlyMaterialWaitsInBackoffAreReleased()
    {
        QueuedProductionRequest otherFailure = entry("nuts", awaiting: false, retryAt: Now + 120);
        QueuedProductionRequest review = entry("gears", awaiting: true, retryAt: null, QueueEntryStatus.NeedsReview);
        QueuedProductionRequest claimed = entry("wires", awaiting: true, retryAt: Now + 60, QueueEntryStatus.Claimed);
        QueuedProductionRequest alreadyDue = entry("tape", awaiting: true, retryAt: Now - 1);
        QueuedProductionRequest waiting = entry("bolts", awaiting: true, retryAt: Now + 90);

        CraftQueueData queueData = data(HideoutAreas.Workbench, otherFailure, review, claimed, alreadyDue, waiting);

        Assert.Equal(1, release(queueData));
        Assert.Equal(Now + 120, otherFailure.RetryAt);
        Assert.Equal(4, otherFailure.AttemptCount);
        Assert.Equal(Now + 60, claimed.RetryAt);
        Assert.Equal(4, alreadyDue.AttemptCount);
        Assert.Equal(4, review.AttemptCount);
        Assert.Null(waiting.RetryAt);
    }

    [Fact]
    public void EveryStationIsCheckedAndASecondReleaseFindsNothing()
    {
        var queueData = new CraftQueueData
        {
            AreaQueues = new()
            {
                [HideoutAreas.Workbench] = new LinkedList<QueuedProductionRequest>([entry("bolts", true, Now + 100)]),
                [HideoutAreas.MedStation] = new LinkedList<QueuedProductionRequest>([entry("salewa", true, Now + 200)])
            }
        };

        Assert.Equal(2, release(queueData));
        Assert.Equal(0, release(queueData));
    }

    [Fact]
    public void AReleasedHeadIsPickedInsteadOfHoldingItsStation()
    {
        MethodInfo pickNext = method("pickNextForStation");
        QueuedProductionRequest head = entry("bolts", awaiting: true, retryAt: Now + 250);
        QueuedProductionRequest next = entry("nuts", awaiting: false, retryAt: null, attempts: 0);
        CraftQueueData queueData = data(HideoutAreas.Workbench, head, next);

        object?[] args() => [queueData.AreaQueues[HideoutAreas.Workbench], 1, 0,
            new HashSet<string>(StringComparer.Ordinal), Now, (Func<QueuedProductionRequest, bool>)(_ => true)];

        Assert.Null(pickNext.Invoke(null, args()));
        release(queueData);
        Assert.Same(head, pickNext.Invoke(null, args()));
    }

    [Theory]
    [InlineData("requirements_unavailable", true)]
    [InlineData("area_busy", false)]
    [InlineData("recipe_busy", false)]
    [InlineData("generator_unavailable", false)]
    [InlineData("start_exception", false)]
    [InlineData(null, false)]
    public void OnlyTheClientsMaterialCodeCountsAsAShortage(string? errorCode, bool expected)
    {
        Assert.Equal(expected, (bool)method("isMaterialShortage").Invoke(null, [errorCode])!);
    }

    [Fact]
    public void TheRaidExecutorFlagsMissingItemsButNotOtherDeferrals()
    {
        MethodInfo defer = method("deferRaidEntry");
        QueuedProductionRequest queued = entry("bolts", awaiting: false, retryAt: null, attempts: 0);

        defer.Invoke(null, [queued, Now, "Not enough Bolts to start this craft.", true, true]);
        Assert.True(queued.AwaitingMaterials);
        Assert.Equal(Now + 15, queued.RetryAt);

        defer.Invoke(null, [queued, Now, "The generator must be running before this craft can start.", true, false]);
        Assert.False(queued.AwaitingMaterials);
    }

    [Fact]
    public void TheFlagIsWrittenOnlyWhenSetAndOldQueueFilesStillLoad()
    {
        Assert.DoesNotContain("awaitingMaterials", JsonSerializer.Serialize(new QueuedProductionRequest { RecipeId = "bolts" }));

        string json = JsonSerializer.Serialize(new QueuedProductionRequest { RecipeId = "bolts", AwaitingMaterials = true });
        Assert.Contains("\"awaitingMaterials\":true", json);
        Assert.True(JsonSerializer.Deserialize<QueuedProductionRequest>(json)!.AwaitingMaterials);

        Assert.False(JsonSerializer.Deserialize<QueuedProductionRequest>("{\"recipeId\":\"bolts\"}")!.AwaitingMaterials);
    }

    [Fact]
    public void TheCollectHookTargetsSptsTakeProductionCallback()
    {
        MethodInfo resolver = typeof(HideoutCollectStockPatch).GetMethod(
            "GetTargetMethod",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodBase target = (MethodBase)resolver.Invoke(new HideoutCollectStockPatch(), null)!;

        Assert.Equal(typeof(HideoutCallbacks), target.DeclaringType);
        Assert.Equal(nameof(HideoutCallbacks.TakeProduction), target.Name);
        Assert.Equal(
            [typeof(SPTarkov.Server.Core.Models.Eft.Common.PmcData), typeof(HideoutTakeProductionRequestData), typeof(MongoId)],
            target.GetParameters().Select(parameter => parameter.ParameterType).ToArray());
        Assert.Contains(target.GetParameters(), parameter => parameter.Name == "sessionID");
    }
}
