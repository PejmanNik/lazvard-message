using Iso8601DurationHelper;
using Lazvard.Message.Cli;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

internal sealed class ServerFixture : IDisposable
{
    private readonly Broker broker;
    private readonly CancellationTokenSource source;
    // can be changed to run more than one test process at the same time
    public static readonly int Port =
        int.TryParse(Environment.GetEnvironmentVariable("LAZVARD_TEST_PORT"), out var port) ? port : 5671;

    public static readonly CliConfig CliConfig = CreateConfig(Port);

    public static CliConfig CreateConfig(int port) => new()
    {
        Port = port,
        MaxMessageSize = 64 * 1024 * 1024,
        Queues =
            [
                new QueueConfig("Queue1"),
                .. SessionQueues.All.Select(x => new QueueConfig(x)
                {
                    RequiresSession = true,
                    MaxDeliveryCount = 2,
                    LockDuration = Duration.FromSeconds(x == SessionQueues.Expiration ? 1u : 60u),
                }),
                .. IsolatedQueues.All.Select(x => new QueueConfig(x)
                {
                    MaxDeliveryCount = 2,
                    DeadLetteringOnMessageExpiration = IsolatedQueues.DeadletteringOnExpiration.Contains(x),
                })
            ],
        Topics =
            [
                new TopicConfig("Topic1", new []
                {
                    new TopicSubscriptionConfig("Subscription1")
                    {
                        LockDuration = Duration.FromSeconds(1),
                        MaxDeliveryCount = 2,
                    },
                }),
                new TopicConfig("Topic2", new []
                {
                    new TopicSubscriptionConfig("Subscription1"),
                    new TopicSubscriptionConfig("Subscription2")
                }),
                new TopicConfig("EmptyTopic", []),
                new TopicConfig("SessionTopic", new []
                {
                    new TopicSubscriptionConfig("Sessions") { RequiresSession = true },
                    new TopicSubscriptionConfig("Plain")
                }),
                new TopicConfig("ExpirationTopic", new []
                {
                    new TopicSubscriptionConfig("Short")
                    {
                        TimeToLive = Duration.FromMinutes(1),
                        DeadLetteringOnMessageExpiration = true,
                    },
                    new TopicSubscriptionConfig("Long")
                }),
                new TopicConfig("ScheduledTopic", new []
                {
                    new TopicSubscriptionConfig("Subscription1"),
                    new TopicSubscriptionConfig("Subscription2")
                })
            ],
    };

    public ServerFixture(IMessageSink testOutputHelper) : this(testOutputHelper, CliConfig, TimeProvider.System)
    {
    }

    internal ServerFixture(IMessageSink testOutputHelper, CliConfig config, TimeProvider timeProvider)
    {
        source = new CancellationTokenSource();

        ILoggerFactory loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Trace);
            builder.AddProvider(new TestLoggerProvider(testOutputHelper));
        });

        NodeFactory nodeFactory = new NodeFactory(loggerFactory, source.Token, timeProvider);
        Cli.Server server = new Lazvard.Message.Cli.Server(nodeFactory, loggerFactory);
        broker = server.Start(config, null);
    }

    public void Dispose()
    {
        source.Cancel();
        broker.Stop();
    }
}

/// <summary>
/// Queues that are used by only one test, so the tests don't need to clean up the server state
/// </summary>
internal static class IsolatedQueues
{
    public const string Peek = nameof(Peek);
    public const string PeekFrom = nameof(PeekFrom);
    public const string Renew = nameof(Renew);
    public const string Defer = nameof(Defer);
    public const string PartialDefer = nameof(PartialDefer);
    public const string DeadLetter = nameof(DeadLetter);
    public const string DeadLetterPeek = nameof(DeadLetterPeek);
    public const string DeadLetterReason = nameof(DeadLetterReason);
    public const string DeadLetterDeferred = nameof(DeadLetterDeferred);
    public const string MaxDelivery = nameof(MaxDelivery);
    public const string ReplyTo = nameof(ReplyTo);
    public const string Batch = nameof(Batch);
    public const string MixedCase = nameof(MixedCase);
    public const string Nested = "parent/child";
    public const string Credit = nameof(Credit);
    public const string ReceiveAndDelete = nameof(ReceiveAndDelete);
    public const string SharedIdentifier = nameof(SharedIdentifier);
    public const string ModifiedProperties = nameof(ModifiedProperties);
    public const string TimeToLive = nameof(TimeToLive);
    public const string Prefetch = nameof(Prefetch);
    public const string LargeBody = nameof(LargeBody);
    public const string Protocol = nameof(Protocol);
    public const string Schedule = nameof(Schedule);
    public const string ScheduleSend = nameof(ScheduleSend);
    public const string ScheduleCancel = nameof(ScheduleCancel);
    public const string SchedulePast = nameof(SchedulePast);
    public const string ScheduleParallel = nameof(ScheduleParallel);
    public const string ManyLinks = nameof(ManyLinks);
    public const string ExpirationDrop = nameof(ExpirationDrop);
    public const string ExpirationDeadLetter = nameof(ExpirationDeadLetter);
    public const string ExpirationLocked = nameof(ExpirationLocked);
    public const string ExpirationDeferred = nameof(ExpirationDeferred);
    public const string ExpirationSystemClock = nameof(ExpirationSystemClock);

    public static readonly string[] DeadletteringOnExpiration =
        [ExpirationDeadLetter, ExpirationLocked, ExpirationDeferred, ExpirationSystemClock];

    public static readonly string[] All =
    [
        Peek, PeekFrom, Renew, Defer, PartialDefer, DeadLetter, DeadLetterPeek, DeadLetterReason, DeadLetterDeferred,
        MaxDelivery, ReplyTo, Batch, MixedCase, Nested, Credit, ReceiveAndDelete, SharedIdentifier,
        ModifiedProperties, TimeToLive, Prefetch, LargeBody, Protocol,
        Schedule, ScheduleSend, ScheduleCancel, SchedulePast, ScheduleParallel,
        ManyLinks, ExpirationDrop, .. DeadletteringOnExpiration
    ];
}

/// <summary>
/// The queues that require sessions, each of them is used by only one test
/// </summary>
internal static class SessionQueues
{
    public const string Order = "SessionOrder";
    public const string Next = "SessionNext";
    public const string Wait = "SessionWait";
    public const string Cancel = "SessionCancel";
    public const string Timeout = "SessionTimeout";
    public const string Locked = "SessionLocked";
    public const string Close = "SessionClose";
    public const string Expiration = "SessionExpiration";
    public const string State = "SessionState";
    public const string Defer = "SessionDefer";
    public const string Peek = "SessionPeek";
    public const string DeadLetter = "SessionDeadLetter";
    public const string ReceiveAndDelete = "SessionReceiveAndDelete";
    public const string Invalid = "SessionInvalid";
    public const string List = "SessionList";
    public const string Processor = "SessionProcessor";
    public const string Prefetch = "SessionPrefetch";
    public const string Described = "SessionDescribed";
    public const string Schedule = "SessionSchedule";
    public const string MessageExpiration = "SessionMessageExpiration";
    public const string SameLinkName = "SessionSameLinkName";
    public const string SameLinkNameHeld = "SessionSameLinkNameHeld";

    public static readonly string[] All =
    [
        Order, Next, Wait, Cancel, Timeout, Locked, Close, Expiration, State, Defer, Peek, DeadLetter,
        ReceiveAndDelete, Invalid, List, Processor, Prefetch, Described, Schedule, MessageExpiration,
        SameLinkName, SameLinkNameHeld
    ];
}

[CollectionDefinition(Collection)]
public class ServerCollection : ICollectionFixture<ServerFixture>
{
    public const string Collection = "Server Collection";
}

public sealed class TestLoggerProvider : ILoggerProvider
{
    private readonly IMessageSink testOutputHelper;

    public TestLoggerProvider(IMessageSink testOutputHelper)
    {
        this.testOutputHelper = testOutputHelper;
    }

    public ILogger CreateLogger(string categoryName)
    {
        return new Logger(testOutputHelper);
    }

    public void Dispose()
    {
    }

    public class Logger : ILogger
    {
        private readonly IMessageSink testOutputHelper;

        public Logger(IMessageSink testOutputHelper)
        {
            this.testOutputHelper = testOutputHelper;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            throw new NotImplementedException();
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return logLevel >= LogLevel.Warning;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // the log extension methods don't check it
            if (!IsEnabled(logLevel)) return;

            DiagnosticMessage message = new DiagnosticMessage($"{TimeProvider.System.GetLocalNow():ss.fff} {formatter(state, exception)} {exception}");
            testOutputHelper.OnMessage(message);
        }
    }
}
