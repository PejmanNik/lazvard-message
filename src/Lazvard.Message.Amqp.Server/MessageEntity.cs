using Lazvard.Message.Amqp.Server.Management;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// A message queue with everything that the clients need to receive from it.
/// It's a queue, a subscription of a topic, or the dead-letter queue of one of them
/// </summary>
/// <param name="Deadletter">It's null for the dead-letter queues</param>
internal sealed record MessageEntity(
    MessageQueue Queue,
    ISubscription Subscription,
    ManagementEndpoint Management,
    MessageEntity? Deadletter = null);
