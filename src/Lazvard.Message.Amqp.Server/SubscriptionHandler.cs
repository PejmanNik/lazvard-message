using Lazvard.Message.Amqp.Server.Constants;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Lazvard.Message.Amqp.Server;

public class SubscriptionHandler
{
    readonly ConcurrentDictionary<string, ISubscription> subscriptions;

    private readonly ILogger logger;

    public SubscriptionHandler(
        IEnumerable<ISubscription> subscriptions,
        ILoggerFactory loggerFactory)
    {
        this.subscriptions = new(
            subscriptions
                .Select(s => KeyValuePair.Create(s.Name.ToLowerInvariant(), s))
        );

        MessageSubscriptions = this.subscriptions.Values
            .Where(x => !x.Name.EndsWith(SubscriptionConstants.Management))
            .Where(x => !x.Name.EndsWith(SubscriptionConstants.DeadletterQueue))
            .ToArray();

        logger = loggerFactory.CreateLogger<SubscriptionHandler>();
    }

    /// <summary>
    /// The subscriptions that receive the published messages
    /// </summary>
    public ISubscription[] MessageSubscriptions { get; }

    public ISubscription? GetSubscription(Address address) =>
        subscriptions.GetValueOrDefault(AddressParser.Parse(address).Subscription.ToLowerInvariant());

    public void OnAttachSendingLink(SendingAmqpLink link)
    {
        var address = ((Source)link.Settings.Source).Address;

        logger.LogTrace("attach sending link from source {Address} and link {Link} with Identifier {Identifier}",
            address, link.Name, link.Identifier);


        if (address is null)
        {
            link.SafeClose(new AmqpException(AmqpErrorCode.InternalError, "The subscription address is not valid."));
            return;
        }

        var subscription = GetSubscription(address);
        if (subscription is null)
        {
            logger.LogWarning("can not find the subscription {Address}", address);
            link.SafeClose(new AmqpException(AmqpErrorCode.InternalError, "Can not find the subscription."));
            return;
        }

        subscription.OnAttachSendingLink(link);
    }
}
