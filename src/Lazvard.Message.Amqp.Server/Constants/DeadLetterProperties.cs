using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.Constants;

internal static class DeadLetterProperties
{
    public const string Reason = "DeadLetterReason";
    public const string ErrorDescription = "DeadLetterErrorDescription";
    public const string MaxDeliveryCountExceeded = "MaxDeliveryCountExceeded";
    public const string Expired = "TTLExpiredException";
    public const string SessionIdIsNull = "Session ID is null.";

    /// <summary>
    /// Add the reason and the description to the properties, a new map is created only when it is required
    /// </summary>
    public static AmqpMap? AddTo(AmqpMap? properties, string? reason, string? description)
    {
        if (reason is not null) (properties ??= [])[new MapKey(Reason)] = reason;
        if (description is not null) (properties ??= [])[new MapKey(ErrorDescription)] = description;

        return properties;
    }
}
