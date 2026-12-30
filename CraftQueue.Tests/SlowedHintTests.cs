using CraftQueue.Server;
using CraftQueue.Server.Models;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace CraftQueue.Tests;
public sealed class SlowedHintTests
{
    private static bool fromRate(double rate, bool scav) => (bool)typeof(CraftQueueService)
        .GetMethod("slowedByPowerFromRate", BindingFlags.Static | BindingFlags.NonPublic)!
        .Invoke(null, [rate, scav])!;

    private static bool fromTelemetry(double rate, bool scav, bool needsPower, AreaSlotTelemetry? slot) =>
        (bool)typeof(CraftQueueService)
            .GetMethod("slowedByPowerFromTelemetry", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [rate, scav, needsPower, slot])!;

    [Theory]
    [InlineData(0.07, false, true)]
    [InlineData(1.0, false, false)]
    [InlineData(0.0, false, false)]
    [InlineData(0.07, true, false)]
    public void TheServerViewFlagsOnlyACraftAdvancingBelowFullSpeed(double rate, bool scav, bool expected)
    {
        Assert.Equal(expected, fromRate(rate, scav));
    }

    [Fact]
    public void AConnectedClientIsJudgedByTheStationNotByItsRate()
    {
        var off = new AreaSlotTelemetry { AreaType = 10, CanStart = false };
        var on = new AreaSlotTelemetry { AreaType = 10, CanStart = true };

        Assert.True(fromTelemetry(1.0, false, true, off));
        Assert.False(fromTelemetry(1.0, false, true, on));
        Assert.False(fromTelemetry(0.0, false, true, off));
        Assert.False(fromTelemetry(1.0, false, true, null));
    }

    [Fact]
    public void TheScavCaseAndStationsWithoutPowerAreNeverFlagged()
    {
        var off = new AreaSlotTelemetry { AreaType = 14, CanStart = false };
        Assert.False(fromTelemetry(1.0, true, false, off));
        Assert.False(fromTelemetry(1.0, false, false, off));
        Assert.False(fromTelemetry(1.0, true, true, off));
    }

    [Fact]
    public void ThePageReceivesSlowedAndKeepsItsCountdown()
    {
        string json = JsonSerializer.Serialize(
            new ActiveProductionView { RecipeId = "r", Slowed = true },
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        Assert.Contains("\"slowed\":true", json);

        string html = WebUI.BuildHtml("test-token");
        Assert.Contains("rate>0&&production.slowed?' · slowed, the generator is off':''", html);
        Assert.Contains("data-rate=\"${rate}\"", html);
        Assert.Contains("if(Number(element.dataset.rate)<=0)return;", html);
    }
}
