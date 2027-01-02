using CraftQueue.Server;
using System.Reflection;
using Xunit;

namespace CraftQueue.Tests;
public sealed class CraftTimeTests
{
    private static int craft(double seconds, double reduction, bool developer = false)
    {
        MethodInfo method = typeof(CraftQueueService).GetMethod(
            "adjustedCraftSeconds",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        return (int)method.Invoke(null, [seconds, reduction, developer])!;
    }

    private static int scavCase(double seconds, double reduction, double? fence, bool developer = false)
    {
        MethodInfo method = typeof(CraftQueueService).GetMethod(
            "adjustedScavCaseSeconds",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        return (int)method.Invoke(null, [seconds, reduction, fence, developer])!;
    }
    private static double share(int level, double perLevel = 0.75) => level * perLevel / 100;

    [Fact]
    public void TheCraftingSkillShortensACraft()
    {
        Assert.Equal(1092, craft(1560, share(40)));
        Assert.Equal(1560, craft(1560, share(0)));
        Assert.Equal(975, craft(1560, share(50)));
    }

    [Fact]
    public void ACraftIsRoundedAsSptRoundsIt()
    {
        Assert.Equal(48, craft(50, share(4)));
        Assert.Equal(49, craft(50, share(3)));
    }

    [Fact]
    public void ACraftNeverTakesUnderFiveSeconds()
    {
        Assert.Equal(5, craft(4, 0));
        Assert.Equal(5, craft(0, 0));
        Assert.Equal(5, craft(6, share(50)));
    }

    [Fact]
    public void ADeveloperProfileGetsSptsFlatTime()
    {
        Assert.Equal(40, craft(1560, share(40), developer: true));
        Assert.Equal(40, craft(20, 0, developer: true));
        Assert.Equal(5, craft(0, 0, developer: true));
    }

    [Fact]
    public void AScavCaseRunTakesTheSkillAndFencesStandingIntoAccount()
    {
        Assert.Equal(16800, scavCase(16800, 0, null));
        Assert.Equal(16800, scavCase(16800, 0, 1.0));
        Assert.Equal(11760, scavCase(16800, share(40), 1.0));
        Assert.Equal(9408, scavCase(16800, share(40), 0.8));
        Assert.Equal(97, scavCase(100, share(3), 1.0));
        Assert.Equal(40, scavCase(16800, share(40), 0.8, developer: true));
    }

    [Fact]
    public void TheRecipeListShowsAndSortsByTheProfilesTime()
    {
        string html = WebUI.BuildHtml("test-token");

        Assert.Contains("state.craftTimes?.[recipe.recipeId]", html);
        Assert.Contains("${timeHtml(recipe)}</div>", html);
        Assert.Contains("(timeOf(a)-timeOf(b))", html);
        Assert.Contains("(perHourOf(b)-perHourOf(a))", html);
        Assert.Contains("const perHour=perHourOf(recipe);", html);
        Assert.DoesNotContain("fmt(recipe.productionTime)", html);
        Assert.DoesNotContain("a.productionTime-b.productionTime", html);
    }
}
