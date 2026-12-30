using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.Constants;

internal static class SessionConstants
{
    public static readonly AmqpSymbol Filter = AmqpConstants.Vendor + ":session-filter";
    public static readonly AmqpSymbol NonExclusiveFilter = AmqpConstants.Vendor + ":non-exclusive-session-filter";

    // the properties of the link
    public static readonly AmqpSymbol Timeout = AmqpConstants.Vendor + ":timeout";
    public static readonly AmqpSymbol LockedUntilUtc = AmqpConstants.Vendor + ":locked-until-utc";

    public const string SessionIdRequiredError =
        "The SessionId was not set on a message, and it cannot be sent to the entity. " +
        "Entities that have session support enabled can only receive messages that have the SessionId set to a valid value.";

    /// <summary>
    /// How long to wait for the next session when the client doesn't specify it
    /// </summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(1);
}
