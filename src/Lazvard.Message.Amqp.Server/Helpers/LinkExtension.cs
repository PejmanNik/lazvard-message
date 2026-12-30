namespace Lazvard.Message.Amqp.Server.Helpers;

internal static class LinkExtension
{
    /// <summary>
    /// The name that identifies the holder of a session. The name of a link is only unique in its connection,
    /// so two clients can use the same name at the same time
    /// </summary>
    /// <param name="linkName">The name of a link in the same connection as this link</param>
    public static string GetSessionHolderName(this AmqpLink link, string linkName) =>
        $"{link.Session?.Connection?.Identifier}/{linkName}";
}
