using Lazvard.Message.Amqp.Server.Constants;

namespace Lazvard.Message.Amqp.Server;

public class NodeFactory
{
    private readonly ILoggerFactory loggerFactory;
    private readonly CancellationToken stopToken;
    private readonly TimeProvider timeProvider;

    /// <param name="timeProvider">The source of the current time and the timers, the default is the system clock</param>
    public NodeFactory(ILoggerFactory loggerFactory, CancellationToken stopToken, TimeProvider? timeProvider = null)
    {
        this.loggerFactory = loggerFactory;
        this.stopToken = stopToken;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected virtual IEnumerable<ISubscription> CreateSubscriptions(TopicSubscriptionConfig config)
    {
        var consumerFactory = new ConsumerFactory(loggerFactory);

        // the dead-letter queue doesn't support sessions
        var deadletterConfig = new TopicSubscriptionConfig($"{config.Name}/{SubscriptionConstants.DeadletterQueue}")
        {
            LockDuration = config.LockDuration,
            MaxDeliveryCount = config.MaxDeliveryCount,
            TimeToLive = config.TimeToLive,
        }.SetTopicName(config.TopicName);
        var deadletterMessageQueue = new MessageQueue(deadletterConfig, stopToken, null, loggerFactory, timeProvider);
        var deadletterQueue = new Subscription(deadletterConfig, deadletterMessageQueue, consumerFactory, loggerFactory, stopToken);
        yield return deadletterQueue;
        yield return CreateManagementSubscription(deadletterConfig, deadletterMessageQueue, consumerFactory);

        var messageQueue = new MessageQueue(config, stopToken, deadletterMessageQueue, loggerFactory, timeProvider);
        yield return config.RequiresSession
            ? new SessionSubscription(config, messageQueue, consumerFactory, loggerFactory)
            : new Subscription(config, messageQueue, consumerFactory, loggerFactory, stopToken);

        yield return CreateManagementSubscription(config, messageQueue, consumerFactory);
    }

    private ManagementSubscription CreateManagementSubscription(
        TopicSubscriptionConfig subjectConfig,
        IMessageQueue subjectMessageQueue,
        ConsumerFactory consumerFactory)
    {
        var managementConfig = new TopicSubscriptionConfig($"{subjectConfig.Name}/{SubscriptionConstants.Management}")
            .SetTopicName(subjectConfig.TopicName);

        return new ManagementSubscription(
            subjectMessageQueue,
            managementConfig,
            new MessageQueue(managementConfig, stopToken, null, loggerFactory, timeProvider),
            consumerFactory,
            loggerFactory,
            stopToken);
    }

    protected virtual INode CreateNode(TopicConfig config)
    {
        var subscriptions = config.Subscriptions.SelectMany(CreateSubscriptions);
        var subscriptionHandler = new SubscriptionHandler(subscriptions, loggerFactory);

        return new TopicNode(config, subscriptionHandler, loggerFactory);
    }

    public virtual IEnumerable<INode> Create(BrokerConfig config)
    {
        return config.Topics.Select(CreateNode)
            .Append(new CbsNode(loggerFactory));
    }
}
