using Lazvard.Message.Amqp.Server.Helpers;

namespace Lazvard.Message.Amqp.Server.UnitTests.Helpers;

public class AddressParserTests
{
    [Theory]
    [InlineData("queue", "queue", "", false)]
    [InlineData("/queue", "queue", "", false)]
    [InlineData("a/b/queue", "a/b/queue", "", false)]
    [InlineData("queue/$DeadLetterQueue", "queue", "/$deadletterqueue", false)]
    [InlineData("queue/$management", "queue", "/$management", true)]
    [InlineData("queue/$DeadLetterQueue/$management", "queue", "/$deadletterqueue/$management", true)]
    [InlineData("topic/Subscriptions/sub", "topic", "sub", false)]
    [InlineData("a/topic/subscriptions/sub", "a/topic", "sub", false)]
    [InlineData("topic/Subscriptions/sub/$DeadLetterQueue", "topic", "sub/$deadletterqueue", false)]
    [InlineData("topic/Subscriptions/sub/$management", "topic", "sub/$management", true)]
    [InlineData("$cbs", "$cbs", "", false)]
    [InlineData("", "", "", false)]
    public void Parse_ReturnsNodeAndSubscription(string address, string node, string subscription, bool isManagement)
    {
        var result = AddressParser.Parse(address);

        Assert.Equal(node, result.Node);
        Assert.Equal(subscription, result.Subscription);
        Assert.Equal(isManagement, result.IsManagement);
    }
}
