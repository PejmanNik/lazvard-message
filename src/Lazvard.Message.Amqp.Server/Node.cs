namespace Lazvard.Message.Amqp.Server;

public interface INode
{
    string Name { get; }

    /// <summary>
    /// The link is opened when the task is completed, or it's rejected when the task fails
    /// </summary>
    Task OnAttachLinkAsync(AmqpLink link);
}

public abstract class Node : INode
{
    public string Name { get; }

    public Node(string name)
    {
        Name = name;
    }

    public Task OnAttachLinkAsync(AmqpLink link)
    {
        if (link.IsReceiver && link is ReceivingAmqpLink receiver)
        {
            OnAttachReceivingLink(receiver);
        }
        else if (link is SendingAmqpLink sender)
        {
            return OnAttachSendingLinkAsync(sender);
        }
        else
        {
            link.SafeClose(new AmqpException(AmqpErrorCode.NotAllowed, "The link type is not supported"));
        }

        return Task.CompletedTask;
    }

    public abstract void OnAttachReceivingLink(ReceivingAmqpLink link);
    public abstract Task OnAttachSendingLinkAsync(SendingAmqpLink link);
}
