using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Framing;

namespace Lazvard.Message.Amqp.Server.Helpers;

static class AddressParser
{
    private const string SubscriptionsSegment = "Subscriptions";

    public class AddressInfo
    {
        public AddressInfo(string node, string subscription, bool isManagement)
        {
            Node = node;
            Subscription = subscription;
            IsManagement = isManagement;
        }

        /// <summary>
        /// The queue or topic name, it can contain slashes
        /// </summary>
        public string Node { get; }

        /// <summary>
        /// The subscription name followed by its sub-queues, e.g. `sub/$deadletterqueue/$management`.
        /// Queues have an empty subscription name, so their dead-letter queue is `/$deadletterqueue`
        /// </summary>
        public string Subscription { get; }

        public bool IsManagement { get; }
    }

    public static AddressInfo Parse(Address address)
    {
        // {queueName}[/$deadletterqueue][/$management]
        // {topicName}/Subscriptions/{subscriptionName}[/$deadletterqueue][/$management]
        var parts = (address.ToString() ?? "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        var isManagement = RemoveSuffix(parts, SubscriptionConstants.Management);
        var isDeadletter = RemoveSuffix(parts, SubscriptionConstants.DeadletterQueue);

        var subscription = "";
        if (parts.Count >= 3 && IsSame(parts[^2], SubscriptionsSegment))
        {
            subscription = parts[^1];
            parts.RemoveRange(parts.Count - 2, 2);
        }

        if (isDeadletter) subscription += $"/{SubscriptionConstants.DeadletterQueue}";
        if (isManagement) subscription += $"/{SubscriptionConstants.Management}";

        return new AddressInfo(string.Join("/", parts), subscription, isManagement);
    }

    private static bool RemoveSuffix(List<string> parts, string suffix)
    {
        if (parts.Count == 0 || !IsSame(parts[^1], suffix))
        {
            return false;
        }

        parts.RemoveAt(parts.Count - 1);
        return true;
    }

    private static bool IsSame(string left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
