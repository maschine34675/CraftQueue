using CraftQueue.Server;
using Xunit;

namespace CraftQueue.Tests;
public sealed class QueueSeveralTests
{
    private static readonly string html = WebUI.BuildHtml("test-token");

    [Fact]
    public void TheSelectorOffersFixedCountsAndIsRemembered()
    {
        Assert.Contains("id=\"queueTimes\"", html);
        foreach (string times in new[] { "1", "3", "5", "10" })
            Assert.Contains($"<option value=\"{times}\">×{times}</option>", html);
        Assert.Contains("localStorage.getItem('craftqueue-times')", html);
        Assert.Contains("localStorage.setItem('craftqueue-times'", html);
        Assert.Contains("QUEUE_TIMES.includes(n)?n:1", html);
    }

    [Fact]
    public void ACountSendsThatManyRequestsAndStopsAtTheFirstRefusal()
    {
        Assert.Contains("for(let sent=0;sent<count;sent++)", html);
        Assert.Contains("tally.refused+=count-sent;", html);
        Assert.Contains("${t.ok} of ${t.total} queued, ${t.refused} refused: ${reason}", html);
        Assert.Contains("if(queues&&queueBusy)return;", html);
        Assert.Contains("Date.now()-actionTally.startedAt>150000", html);
        Assert.Contains("tallySending=true;", html);
        Assert.Contains("if(sending)return;", html);
    }

    [Fact]
    public void ActiveAndQueuedCraftsCanBeQueuedAgainUnderTheCraftButtonsRules()
    {
        Assert.Contains("data-action=\"queue-again\"", html);
        Assert.Contains("${queueAgainButton(recipe,production.recipeId)}", html);
        Assert.Contains("${review?'':queueAgainButton(recipe,entry.recipeId)}", html);
        Assert.Contains("(state.availableRecipeIds||[]).includes(recipe.recipeId)", html);
        Assert.Contains("isCraftable(recipe,(state.materialAvailability||{})[recipe.recipeId])", html);
    }

    [Fact]
    public void ScavCaseRunsAreAlwaysQueuedOneAtATime()
    {
        Assert.Contains("function queueTimesFor(recipe){return recipe?.isScavCase?1:queueTimes;}", html);
        Assert.Contains("Scav case runs are queued one at a time", html);
    }
}
