using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.Helpers;

/// <summary>
/// The clients request a session, and find out which one is accepted, by a filter in the source of the link
/// </summary>
internal static class SessionFilter
{
    /// <param name="sessionId">The requested session, or null for the next available one</param>
    /// <returns>False if the link is not for a session receiver</returns>
    public static bool TryRead(AmqpLink link, out string? sessionId)
    {
        sessionId = null;
        if (link.Settings.Source is not Source { FilterSet: { } filters }) return false;

        if (filters.TryGetValue<object>(SessionConstants.NonExclusiveFilter, out _))
        {
            // the clients look for this description to find out that it's not supported
            throw new AmqpException(AmqpErrorCode.NotAllowed,
                $"The link '{link.Name}' contains invalid filter type. The non-exclusive sessions are not supported.");
        }

        if (!filters.TryGetValue<object>(SessionConstants.Filter, out var filter)) return false;

        sessionId = (filter is DescribedType described ? described.Value : filter) as string;
        return true;
    }

    /// <summary>
    /// Set the accepted session in the response, in the same format as the request
    /// </summary>
    public static void Write(Source source, string sessionId)
    {
        source.FilterSet[SessionConstants.Filter] = source.FilterSet[SessionConstants.Filter] is DescribedType described
            ? new DescribedType(described.Descriptor, sessionId)
            : sessionId;
    }
}
