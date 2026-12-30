using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Lazvard.Message.Amqp.Server;

public interface ISubscription
{
    string Name { get; }

    bool HasAddress(Address address);

    /// <summary>
    /// The link is opened when the task is completed, or it's rejected when the task fails
    /// </summary>
    Task OnAttachSendingLinkAsync(SendingAmqpLink link);

    void Write(AmqpMessage message);
}

public abstract class SubscriptionBase : ISubscription
{
    private const int maxProcessThreads = 3;

    private readonly CancellationToken stopToken;
    private readonly AsyncAutoResetEvent creditEvent;
    private readonly ConsumerFactory consumerFactory;

    private readonly ConcurrentDictionary<string, Consumer> consumers;
    // a snapshot of the consumers, enumerating the dictionary allocates
    private volatile Consumer[] consumerList = [];

    protected readonly IMessageQueue messageQueue;
    protected readonly string name;
    protected readonly ILogger logger;

    protected ReadOnlySpan<Consumer> Consumers => consumerList;

    public string Name { get; }

    public SubscriptionBase(
        TopicSubscriptionConfig config,
        IMessageQueue messageQueue,
        ConsumerFactory consumerFactory,
        ILoggerFactory loggerFactory,
        CancellationToken stopToken)
    {
        Name = config.Name;
        name = config.FullName;
        this.stopToken = stopToken;
        this.messageQueue = messageQueue;
        this.consumerFactory = consumerFactory;

        logger = loggerFactory.CreateLogger<Subscription>();
        consumers = new(2, 5);
        creditEvent = new();

        // limit the parallel message processing as this is a simulator
        // and we only need to deliver messages unordered
        for (var i = 0; i < maxProcessThreads; i++)
        {
            _ = Task.Run(ProcessIncomingMessages, stopToken);
        }
    }

    public bool HasAddress(Address address)
    {
        return consumers.ContainsKey(address.ToString() ?? "");
    }

    public void Write(AmqpMessage message)
    {
        var sequenceNumber = messageQueue.Enqueue(message);
        Log.MessageWritten(logger, sequenceNumber, name);
    }

    /// <summary>
    /// The unique id of the consumer in this subscription
    /// </summary>
    protected abstract string GetConsumerId(SendingAmqpLink link);

    public virtual Task OnAttachSendingLinkAsync(SendingAmqpLink link)
    {
        var id = GetConsumerId(link);

        if (!consumers.TryAdd(id, consumerFactory.Create(link, messageQueue, creditEvent.Set)))
        {
            link.SafeClose(new AmqpException(AmqpErrorCode.NotAllowed,
                $"A link with address '{id}' already exists on '{name}'"));
            return Task.CompletedTask;
        }

        UpdateConsumerList();

        link.SafeAddClosed((s, e) =>
        {
            logger.LogTrace("close link {Link}", link.Name);
            consumers.TryRemove(id, out _);
            UpdateConsumerList();
        });

        return Task.CompletedTask;
    }

    private void UpdateConsumerList()
    {
        lock (consumers)
        {
            consumerList = consumers.Values.ToArray();
        }
    }

    protected bool TryGetConsumer(string id, [NotNullWhen(true)] out Consumer? consumer)
    {
        return consumers.TryGetValue(id, out consumer);
    }

    protected abstract bool CanProcessMessages();

    private async Task ProcessIncomingMessages()
    {
        while (!stopToken.IsCancellationRequested)
        {
            AmqpMessage? message = null;
            try
            {
                Log.WaitingForMessage(logger, name);
                message = await messageQueue.DequeueAsync(stopToken);

                if (CanProcessMessages())
                {
                    ProcessIncomingMessage(message);
                    continue;
                }

                Log.WaitingForConsumer(logger, message.GetSequenceNumber(), name);

                // put it back, an older message can be released while waiting for an active consumer
                messageQueue.TryReEnqueue(message);
                while (!CanProcessMessages())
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

    protected abstract void ProcessIncomingMessage(AmqpMessage message);
}
