using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Microsoft.Azure.Amqp.Framing;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Lazvard.Message.Amqp.Server;

public interface ISubscription
{
    string Name { get; }

    bool HasAddress(Address address);
    void OnAttachSendingLink(SendingAmqpLink link);
    void Write(AmqpMessage message);
}

public abstract class SubscriptionBase : ISubscription
{
    private readonly CancellationToken stopToken;
    private readonly AsyncAutoResetEvent creditEvent;
    private readonly ConsumerFactory consumerFactory;

    protected readonly ConcurrentDictionary<string, Consumer> consumers;
    protected readonly IMessageQueue messageQueue;
    protected readonly TopicSubscriptionConfig config;
    protected readonly ILogger logger;

    public string Name => config.Name;

    public SubscriptionBase(
        TopicSubscriptionConfig config,
        IMessageQueue messageQueue,
        ConsumerFactory consumerFactory,
        ILoggerFactory loggerFactory,
        CancellationToken stopToken)
    {
        this.config = config;
        this.stopToken = stopToken;
        this.messageQueue = messageQueue;
        this.consumerFactory = consumerFactory;

        logger = loggerFactory.CreateLogger<Subscription>();
        consumers = new(2, 5);
        creditEvent = new();

        _ = Task.Run(ProcessIncomingMessages, stopToken);
    }

    public bool HasAddress(Address address)
    {
        return consumers.ContainsKey(address.ToString() ?? "");
    }

    public void Write(AmqpMessage message)
    {
        var sequenceNumber = messageQueue.Enqueue(message);
        logger.LogTrace("write message {MessageSeqNo} to subscription {Subscription} channel", 
            sequenceNumber, config.FullName);
    }

    /// <summary>
    /// The unique id of the consumer in this subscription
    /// </summary>
    protected abstract string GetConsumerId(SendingAmqpLink link);

    public void OnAttachSendingLink(SendingAmqpLink link)
    {
        var id = GetConsumerId(link);

        if (!consumers.TryAdd(id, consumerFactory.Create(link, messageQueue, creditEvent.Set)))
        {
            link.SafeClose(new AmqpException(AmqpErrorCode.NotAllowed,
                $"A link with address '{id}' already exists on '{config.FullName}'"));
            return;
        }

        link.SafeAddClosed((s, e) =>
        {
            logger.LogTrace("close link {Link}", link.Name);
            consumers.TryRemove(id, out _);
        });
    }

    protected virtual bool CanProcessMessages() => consumers.Values.Any(x => x.HasCredit);

    private async Task ProcessIncomingMessages()
    {
        // limit the parallel message processing as this is a simulator
        // and we only need to deliver messages unordered
        var maxProcessThreads = 3;
        var semaphoreSlim = new SemaphoreSlim(maxProcessThreads, maxProcessThreads);

        while (!stopToken.IsCancellationRequested)
        {
            try
            {
                logger.LogTrace("waiting to receive a message in subscription {Subscription}",
                    config.FullName);

                // wait for receiving a message
                var message = await messageQueue.DequeueAsync(stopToken);

                if (!CanProcessMessages())
                {
                    logger.LogTrace("no consumers to deliver the message {MessageSeqNo} in subscription {Subscription}, waiting...",
                        message.GetTraceId(), config.FullName);

                    // put it back, an older message can be released while waiting for an active consumer
                    messageQueue.TryReEnqueue(message);
                    while (!CanProcessMessages())
                    {
                        await creditEvent.WaitAsync(stopToken);
                    }

                    continue;
                }

                await semaphoreSlim.WaitAsync(stopToken);
                _ = Task.Run(() =>
                {
                    try
                    {
                        ProcessIncomingMessage(message, stopToken);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Process message {MessageSeqNo} in subscription {Subscription} failed with exception",
                            message.GetTraceId(), config.FullName);
                    }
                    finally
                    {
                        semaphoreSlim.Release();
                    }
                }, CancellationToken.None);
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Process incoming messages failed with exception");
            }
        }
    }

    protected abstract void ProcessIncomingMessage(AmqpMessage message, CancellationToken stopToken);
}
