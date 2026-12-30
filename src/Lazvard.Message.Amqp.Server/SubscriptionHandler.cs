using Lazvard.Message.Amqp.Server.Constants;
using System.Collections.Concurrent;

namespace Lazvard.Message.Amqp.Server;

public class SubscriptionHandler
{
    readonly ConcurrentDictionary<string, ISubscription> subscriptions;

    private readonly ILogger logger;
    private readonly IMessageQueue? topicQueue;

    /// <param name="topicQueue">
    /// Keeps the scheduled messages of a topic and forwards them to the subscriptions, a queue doesn't need it
    /// </param>
    public SubscriptionHandler(
        IEnumerable<ISubscription> subscriptions,
        ILoggerFactory loggerFactory,
        IMessageQueue? topicQueue = null)
    {
        this.topicQueue = topicQueue;
        this.subscriptions = new(
            subscriptions
                .Select(s => KeyValuePair.Create(s.Name.ToLowerInvariant(), s))
        );

        MessageSubscriptions = GetMessageSubscriptions(this.subscriptions.Values);

        logger = loggerFactory.CreateLogger<SubscriptionHandler>();
    }

    /// <summary>
    /// The subscriptions that receive the published messages
    /// </summary>
    public ISubscription[] MessageSubscriptions { get; }

    internal static ISubscription[] GetMessageSubscriptions(IEnumerable<ISubscription> subscriptions) => subscriptions
        .Where(x => !x.Name.EndsWith(SubscriptionConstants.Management))
        .Where(x => !x.Name.EndsWith(SubscriptionConstants.DeadletterQueue))
        .ToArray();

    /// <summary>
    /// A queue rejects the messages without a session id, but a topic accepts them for its other subscriptions
    /// </summary>
    public bool IsSessionQueue => MessageSubscriptions is [SessionSubscription { Name: "" }];

    /// <summary>
    /// Send the message to the subscriptions, a scheduled message stays in the topic until it's due
    /// </summary>
    public void Write(AmqpMessage message)
    {
        if (topicQueue is not null)
        {
            topicQueue.Enqueue(message);
            return;
        }

        foreach (var subscription in MessageSubscriptions)
        {
            subscription.Write(message);
        }
    }

    public ISubscription? GetSubscription(Address address) =>
        subscriptions.GetValueOrDefault(AddressParser.Parse(address).Subscription.ToLowerInvariant());

    public Task OnAttachSendingLinkAsync(SendingAmqpLink link)
    {
        var address = ((Source)link.Settings.Source).Address;

        logger.LogTrace("attach sending link from source {Address} and link {Link} with Identifier {Identifier}",
            address, link.Name, link.Identifier);


        if (address is null)
        {
            link.SafeClose(new AmqpException(AmqpErrorCode.InternalError, "The subscription address is not valid."));
            return Task.CompletedTask;
        }

        var subscription = GetSubscription(address);
        if (subscription is null)
        {
            logger.LogWarning("can not find the subscription {Address}", address);
            link.SafeClose(new AmqpException(AmqpErrorCode.InternalError, "Can not find the subscription."));
            return Task.CompletedTask;
        }

        return subscription.OnAttachSendingLinkAsync(link);
    }
}
