using AZBStudio.Core.Entities;

namespace AZBStudio.Tests;

public class EntityPathTests
{
    [Fact]
    public void Formats_nested_paths()
    {
        Assert.Equal("orders", EntityPath.Queue("orders").ToString());
        Assert.Equal("events/subscriptions/audit", EntityPath.SubscriptionPath("events", "audit").ToString());
        Assert.Equal("events/subscriptions/audit/rules/$Default", EntityPath.RulePath("events", "audit", "$Default").ToString());
    }

    [Fact]
    public void Parent_walks_up_one_level()
    {
        var rule = EntityPath.RulePath("events", "audit", "r1");

        Assert.Equal(EntityPath.SubscriptionPath("events", "audit"), rule.Parent);
        Assert.Equal(EntityPath.TopicPath("events"), rule.Parent!.Value.Parent);
        Assert.Null(EntityPath.Queue("q").Parent);
    }
}
