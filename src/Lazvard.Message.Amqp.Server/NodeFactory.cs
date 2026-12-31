using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Management;

namespace Lazvard.Message.Amqp.Server;

public class NodeFactory
{
    private readonly ILoggerFactory loggerFactory;
    private readonly CancellationToken stopToken;
    private readonly TimeProvider timeProvider;
    private readonly ConsumerFactory consumerFactory;

    /// <param name="timeProvider">The source of the current time and the timers, the default is the system clock</param>
    public NodeFactory(ILoggerFactory loggerFactory, CancellationToken stopToken, TimeProvider? timeProvider = null)
    {
        this.loggerFactory = loggerFactory;
        this.stopToken = stopToken;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        consumerFactory = new ConsumerFactory(loggerFactory);
    }

    public virtual IEnumerable<INode> Create(BrokerConfig config)
    {
        return config.Queues.Select(CreateQueueNode)
            .Concat(config.Topics.Select(CreateTopicNode))
            .Append(new CbsNode(loggerFactory));
    }

    private INode CreateQueueNode(QueueConfig config)
    {
        return new QueueNode(config.Name, CreateEntity(config.Name, config, isTarget: true), loggerFactory);
    }

    private INode CreateTopicNode(TopicConfig config)
    {
        var subscriptions = config.Subscriptions
            .Select(x => KeyValuePair.Create(x.Name, CreateEntity($"{config.Name}/{x.Name}", x, isTarget: false)))
            .ToArray();

        var topic = new Topic(
            config.Name, subscriptions.Select(x => x.Value.Queue).ToArray(), loggerFactory, timeProvider, stopToken);
        var management = new ManagementEndpoint(config.Name, null, topic, loggerFactory);

        return new TopicNode(config.Name, topic, management, subscriptions, loggerFactory);
    }

    /// <param name="isTarget">The clients can send messages to it, they can't send to a subscription</param>
    private MessageEntity CreateEntity(string name, MessageEntityConfig config, bool isTarget)
    {
        var deadletterName = $"{name}/{SubscriptionConstants.DeadletterQueue}";
        // the dead-letter queue doesn't support sessions
        var deadletterConfig = new QueueConfig(deadletterName)
        {
            LockDuration = config.LockDuration,
            MaxDeliveryCount = config.MaxDeliveryCount,
            HasExpiration = false,
        };
        var deadletter = CreateEntity(deadletterName, deadletterConfig, null, isTarget: false);

        return CreateEntity(name, config, deadletter, isTarget);
    }

    private MessageEntity CreateEntity(string name, MessageEntityConfig config, MessageEntity? deadletter, bool isTarget)
    {
        var (queue, subscription) = config.RequiresSession
            ? CreateSessionQueue(name, config, deadletter?.Queue)
            : CreateSharedQueue(name, config, deadletter?.Queue);
        var management = new ManagementEndpoint(name, queue, isTarget ? queue : null, loggerFactory);

        return new MessageEntity(queue, subscription, management, deadletter);
    }

    private (MessageQueue, ISubscription) CreateSharedQueue(string name, MessageEntityConfig config, MessageQueue? deadletterQueue)
    {
        var queue = new SharedMessageQueue(name, config, stopToken, deadletterQueue, loggerFactory, timeProvider);
        return (queue, new Subscription(name, queue, consumerFactory, loggerFactory, stopToken));
    }

    private (MessageQueue, ISubscription) CreateSessionQueue(string name, MessageEntityConfig config, MessageQueue? deadletterQueue)
    {
        var queue = new SessionMessageQueue(name, config, stopToken, deadletterQueue, loggerFactory, timeProvider);
        return (queue, new SessionSubscription(name, queue, consumerFactory, loggerFactory));
    }
}
