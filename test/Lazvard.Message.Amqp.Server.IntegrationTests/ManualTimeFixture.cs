using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

/// <summary>
/// A server that its clock only moves when a test advances it, so the tests don't need to wait for the locks and
/// the scheduled messages. The clients still use the system clock, so it starts from the current time and never goes back.
/// The timers of the server run before <see cref="FakeTimeProvider.Advance"/> returns
/// </summary>
public sealed class ManualTimeFixture : IAsyncDisposable
{
    private readonly ServerFixture server;

    public FakeTimeProvider Time { get; }
    public int Port { get; }
    public ServiceBusClient Client { get; }

    public ManualTimeFixture(IMessageSink testOutputHelper)
    {
        // the precision of the AMQP timestamps is one millisecond
        Time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        Port = CommandLineTests.GetFreePort();
        server = new ServerFixture(testOutputHelper, ServerFixture.CreateConfig(Port), Time);
        Client = new ServiceBusClient(ClientFixture.GetConnectionString(Port));
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        server.Dispose();
    }
}

/// <summary>
/// The tests of a collection don't run in parallel, so they can share the clock
/// </summary>
[CollectionDefinition(Collection)]
public class ManualTimeCollection : ICollectionFixture<ManualTimeFixture>
{
    public const string Collection = "Manual Time Collection";
}
