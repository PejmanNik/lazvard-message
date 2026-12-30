using Lazvard.Message.Amqp.Server.Helpers;

namespace Lazvard.Message.Amqp.Server.UnitTests.Helpers;

public class AddressParserTests
{
    [Theory]
    [InlineData("queue", "queue", "", false, false)]
    [InlineData("/queue", "queue", "", false, false)]
    [InlineData("a/b/queue", "a/b/queue", "", false, false)]
    [InlineData("queue/$DeadLetterQueue", "queue", "", true, false)]
    [InlineData("queue/$management", "queue", "", false, true)]
    [InlineData("queue/$DeadLetterQueue/$management", "queue", "", true, true)]
    [InlineData("topic/Subscriptions/sub", "topic", "sub", false, false)]
    [InlineData("a/topic/subscriptions/sub", "a/topic", "sub", false, false)]
    [InlineData("topic/Subscriptions/sub/$DeadLetterQueue", "topic", "sub", true, false)]
    [InlineData("topic/Subscriptions/sub/$management", "topic", "sub", false, true)]
    [InlineData("$cbs", "$cbs", "", false, false)]
    [InlineData("", "", "", false, false)]
    public void Parse_ReturnsNodeAndSubscription(string address, string node, string subscription, bool isDeadletter, bool isManagement)
    {
        var result = AddressParser.Parse(address);

        Assert.Equal(node, result.Node);
        Assert.Equal(subscription, result.Subscription);
        Assert.Equal(isDeadletter, result.IsDeadletter);
        Assert.Equal(isManagement, result.IsManagement);
    }
}
