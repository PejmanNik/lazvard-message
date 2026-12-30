namespace Lazvard.Message.Amqp.Server;

internal sealed class QueueNode(string name, MessageEntity entity, ILoggerFactory loggerFactory)
    : EntityNode(name, entity.Queue, loggerFactory)
{
    protected override MessageEntity? FindEntity(string subscription) => subscription == "" ? entity : null;
}
