using Lazvard.Message.Amqp.Server.Constants;
using Microsoft.Azure.Amqp.Encoding;

namespace Lazvard.Message.Amqp.Server.Management;

/// <param name="replyLink">The clients open it in the same connection as the receivers that hold the locks</param>
internal sealed class ManagementRequest(AmqpMessage message, SendingAmqpLink replyLink)
{
    public string? Operation => GetApplicationProperty(ManagementConstants.Request.Operation);

    /// <summary>
    /// The name of the link that holds the locks of the messages
    /// </summary>
    public string? LinkName => GetApplicationProperty(ManagementConstants.Request.AssociatedLinkName);

    /// <summary>
    /// The name of the link that holds the lock of the session
    /// </summary>
    public string? SessionHolderName => LinkName is { } linkName ? replyLink.GetSessionHolderName(linkName) : null;

    public Result<T> Read<T>(MapKey key) => message.ReadAsMap<T>(key);

    private string? GetApplicationProperty(string key) => message.GetAppProperties(key, out var value) ? value : null;
}
