using Iso8601DurationHelper;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// The settings of an entity that the clients can receive messages from
/// </summary>
public abstract class MessageEntityConfig(string name)
{
    public string Name { get; set; } = name;
    public Duration LockDuration { get; set; } = Duration.FromMinutes(1);
    public int MaxDeliveryCount { get; set; } = 50;
    /// <summary>
    /// The time to live of the messages, a message can only have a shorter one
    /// </summary>
    public Duration TimeToLive { get; set; } = Duration.FromDays(14);

    /// <summary>
    /// Move the expired messages to the dead-letter queue instead of dropping them
    /// </summary>
    public bool DeadLetteringOnMessageExpiration { get; set; }

    /// <summary>
    /// It's false for the dead-letter queues, their messages stay until they are received
    /// </summary>
    internal bool HasExpiration { get; init; } = true;

    /// <summary>
    /// Only the messages with a session id are accepted, and they can only be received by the session receivers
    /// </summary>
    public bool RequiresSession { get; set; }
}

public class QueueConfig(string name) : MessageEntityConfig(name);

public class TopicSubscriptionConfig(string name) : MessageEntityConfig(name);

public class TopicConfig
{
    public TopicConfig(string name, IEnumerable<TopicSubscriptionConfig> subscriptions)
    {
        Name = name;
        Subscriptions = subscriptions.ToArray();

        if (Subscriptions.Any(x => string.IsNullOrEmpty(x.Name)))
        {
            throw new ArgumentException(
                $"A subscription of the topic '{name}' doesn't have a name, use {nameof(QueueConfig)} to define a queue.",
                nameof(subscriptions));
        }
    }

    public string Name { get; set; }
    public IEnumerable<TopicSubscriptionConfig> Subscriptions { get; set; }
}

public class BrokerConfig
{
    public int Port { get; set; } = AmqpConstants.DefaultSecurePort;
    public string IP { get; set; } = "localhost";
    public uint MaxFrameSize { get; set; } = 64 * 1024;
    public uint ConnectionIdleTimeOut { get; set; } = 4 * 60 * 1000;
    public uint MaxMessageSize { get; set; } = 64 * 1024 * 1024;

    public IEnumerable<QueueConfig> Queues { get; set; } = [];
    public IEnumerable<TopicConfig> Topics { get; set; } = [];
}
