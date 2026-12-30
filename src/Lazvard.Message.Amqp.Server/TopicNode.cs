using Lazvard.Message.Amqp.Server.Management;

namespace Lazvard.Message.Amqp.Server;

/// <param name="management">The clients schedule the messages in the topic itself, but they can't receive from it</param>
internal sealed class TopicNode(
    string name,
    Topic topic,
    ManagementEndpoint management,
    IEnumerable<KeyValuePair<string, MessageEntity>> subscriptions,
    ILoggerFactory loggerFactory) : EntityNode(name, topic, loggerFactory)
{
    private readonly Dictionary<string, MessageEntity> subscriptions = new(subscriptions, StringComparer.OrdinalIgnoreCase);

    protected override MessageEntity? FindEntity(string subscription) => subscriptions.GetValueOrDefault(subscription);

    protected override ManagementEndpoint? FindManagement(AddressParser.AddressInfo address) =>
        address is { Subscription: "", IsDeadletter: false } ? management : base.FindManagement(address);
}
