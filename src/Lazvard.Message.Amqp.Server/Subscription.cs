namespace Lazvard.Message.Amqp.Server;

public interface ISubscription
{
    /// <summary>
    /// The link is opened when the task is completed, or it's rejected when the task fails
    /// </summary>
    Task OnAttachSendingLinkAsync(SendingAmqpLink link);
}

/// <summary>
/// Distributes the messages of a queue among all of its links
/// </summary>
public sealed class Subscription : ISubscription
{
    private const int maxProcessThreads = 3;

    private readonly string name;
    private readonly ISharedMessageQueue messageQueue;
    private readonly ConsumerFactory consumerFactory;
    private readonly ILogger logger;
    private readonly CancellationToken stopToken;
    private readonly AsyncAutoResetEvent creditEvent = new();

    private readonly Lock consumersLock = new();
    // it's replaced with a new one when a link is attached or closed, so it can be read without the lock
    private volatile Consumer[] consumers = [];

    public Subscription(
        string name,
        ISharedMessageQueue messageQueue,
        ConsumerFactory consumerFactory,
        ILoggerFactory loggerFactory,
        CancellationToken stopToken)
    {
        this.name = name;
        this.messageQueue = messageQueue;
        this.consumerFactory = consumerFactory;
        this.stopToken = stopToken;
        logger = loggerFactory.CreateLogger<Subscription>();

        // limit the parallel message processing as this is a simulator
        // and we only need to deliver messages unordered
        for (var i = 0; i < maxProcessThreads; i++)
        {
            _ = Task.Run(ProcessIncomingMessages, stopToken);
        }
    }

    public Task OnAttachSendingLinkAsync(SendingAmqpLink link)
    {
        if (SessionFilter.TryRead(link, out _))
        {
            throw new AmqpException(AmqpErrorCode.NotAllowed,
                $"A sessionful message receiver cannot be created on an entity that does not require sessions. Entity: '{name}'");
        }

        var consumer = consumerFactory.Create(link, messageQueue, creditEvent.Set);
        lock (consumersLock) consumers = [.. consumers, consumer];

        // it runs immediately if the link is already closed
        link.SafeAddClosed((_, _) =>
        {
            logger.LogTrace("close link {Link}", link.Name);
            lock (consumersLock) consumers = consumers.Where(x => x != consumer).ToArray();
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Find the consumer with the fewest messages in order to distribute messages among all consumers equally
    /// </summary>
    private Consumer? GetNextConsumer()
    {
        Consumer? next = null;
        foreach (var consumer in consumers)
        {
            if (consumer.HasCredit && (next is null || consumer.ReceivedMessages < next.ReceivedMessages))
            {
                next = consumer;
            }
        }

        return next;
    }

    private async Task ProcessIncomingMessages()
    {
        while (!stopToken.IsCancellationRequested)
        {
            AmqpMessage? message = null;
            try
            {
                Log.WaitingForMessage(logger, name);
                message = await messageQueue.DequeueAsync(stopToken);

                if (GetNextConsumer() is not null)
                {
                    Deliver(message);
                    continue;
                }

                Log.WaitingForConsumer(logger, message.GetSequenceNumber(), name);

                // put it back, an older message can be released while waiting for an active consumer
                messageQueue.TryReEnqueue(message);
                while (GetNextConsumer() is null)
                {
                    await creditEvent.WaitAsync(stopToken);
                }

                // the event releases only one thread, but there can be enough credits for the others too
                creditEvent.Set();
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Process message {MessageSeqNo} in subscription {Subscription} failed with exception",
                    message?.GetSequenceNumber(), name);
            }
        }
    }

    private void Deliver(AmqpMessage message)
    {
        var messageSeqNo = message.GetSequenceNumber();

        while (GetNextConsumer() is { } consumer)
        {
            var result = consumer.TryToDeliver(message);
            Log.MessageDelivered(logger, messageSeqNo, consumer.LinkName, result);

            // the last credit can be used by another message, try the next consumer
            if (result != DeliveryResult.NoCredit) return;
        }

        if (!messageQueue.TryReEnqueue(message))
        {
            Log.MessageNotAvailable(logger, messageSeqNo, name);
        }
    }
}
