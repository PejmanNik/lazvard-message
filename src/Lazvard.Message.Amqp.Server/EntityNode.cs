using Lazvard.Message.Amqp.Server.Management;

namespace Lazvard.Message.Amqp.Server;

/// <summary>
/// A queue or a topic, it connects the links to the part of the entity that they are addressed to
/// </summary>
internal abstract class EntityNode(string name, IMessageTarget target, ILoggerFactory loggerFactory) : Node(name)
{
    private readonly ILogger logger = loggerFactory.CreateLogger<EntityNode>();

    /// <param name="subscription">It's empty when the address is the node itself</param>
    protected abstract MessageEntity? FindEntity(string subscription);

    protected virtual ManagementEndpoint? FindManagement(AddressParser.AddressInfo address) => FindEntity(address)?.Management;

    private MessageEntity? FindEntity(AddressParser.AddressInfo address)
    {
        var entity = FindEntity(address.Subscription);
        return address.IsDeadletter ? entity?.Deadletter : entity;
    }

    public override void OnAttachReceivingLink(ReceivingAmqpLink link)
    {
        var address = (link.Settings.Target as Target)?.Address;
        if (address is null || AddressParser.Parse(address) is not { IsManagement: true } info)
        {
            // the listener of the link keeps it alive
            _ = new Publisher(link, target, loggerFactory);
            return;
        }

        if (FindManagement(info) is { } management) management.OnAttachRequestLink(link);
        else CloseNotFound(link, address);
    }

    public override Task OnAttachSendingLinkAsync(SendingAmqpLink link)
    {
        var address = ((Source)link.Settings.Source).Address;
        logger.LogTrace("attach sending link from source {Address} and link {Link} with Identifier {Identifier}",
            address, link.Name, link.Identifier);

        var info = AddressParser.Parse(address);
        if (info.IsManagement && FindManagement(info) is { } management)
        {
            management.OnAttachReplyLink(link);
            return Task.CompletedTask;
        }

        if (!info.IsManagement && FindEntity(info) is { } entity)
        {
            return entity.Subscription.OnAttachSendingLinkAsync(link);
        }

        CloseNotFound(link, address);
        return Task.CompletedTask;
    }

    private void CloseNotFound(AmqpLink link, Address address)
    {
        logger.LogWarning("can not find the subscription {Address}", address);
        link.SafeClose(new AmqpException(AmqpErrorCode.InternalError, "Can not find the subscription."));
    }
}
