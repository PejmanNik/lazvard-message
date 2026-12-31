using Iso8601DurationHelper;
using Lazvard.Message.Amqp.Server.Helpers;
using Lazvard.Message.Cli;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("lazvard").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    private Result<CliConfig> Read(string content)
    {
        var path = Path.Combine(folder, "config.toml");
        File.WriteAllText(path, content);

        return Configuration.Read(path);
    }

    [Fact]
    public async Task WriteAndRead_DefaultConfig_CreatesTheFolder()
    {
        var path = Path.Combine(folder, "new", "config.toml");
        var expected = Configuration.CreateDefaultConfig();

        await Configuration.WriteAsync(expected, path);
        var result = Configuration.Read(path);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(expected.Port, result.Value.Port);
        Assert.Equal(expected.LogLevel, result.Value.LogLevel);
        Assert.Equal(expected.Topics.Select(x => x.Name), result.Value.Topics.Select(x => x.Name));
        Assert.Equal(GetSettings(expected.Queues), GetSettings(result.Value.Queues));
        Assert.Equal(
            GetSettings(expected.Topics.SelectMany(x => x.Subscriptions)),
            GetSettings(result.Value.Topics.SelectMany(x => x.Subscriptions)));

        static IEnumerable<(string, int, TimeSpan)> GetSettings(IEnumerable<MessageEntityConfig> entities) =>
            entities.Select(x => (x.Name, x.MaxDeliveryCount, x.LockDuration.ToTimeSpan()));
    }

    [Fact]
    public void Read_MissingSections_UsesTheDefaults()
    {
        var result = Read("[[Queues]]\nName = \"q\"");

        Assert.True(result.IsSuccess, result.Error);
        var defaults = new CliConfig();
        Assert.Equal(defaults.IP, result.Value.IP);
        Assert.Equal(defaults.Port, result.Value.Port);
        Assert.Equal(defaults.MaxFrameSize, result.Value.MaxFrameSize);
        Assert.Equal("", result.Value.CertificatePath);
        Assert.Equal(50, result.Value.Queues.Single().MaxDeliveryCount);
    }

    [Fact]
    public async Task WriteAndRead_KeepsRequiresSession()
    {
        var path = Path.Combine(folder, "config.toml");
        await Configuration.WriteAsync(new CliConfig
        {
            Queues = [new QueueConfig("q") { RequiresSession = true }],
            Topics =
            [
                new TopicConfig("t", [new TopicSubscriptionConfig("a") { RequiresSession = true }, new TopicSubscriptionConfig("b")]),
            ],
        }, path);

        var result = Configuration.Read(path);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(
            [("q", true), ("a", true), ("b", false)],
            result.Value.Queues.Concat<MessageEntityConfig>(result.Value.Topics.Single().Subscriptions)
                .Select(x => (x.Name, x.RequiresSession)));
    }

    [Fact]
    public async Task WriteAndRead_KeepsTheExpirationSettings()
    {
        var path = Path.Combine(folder, "config.toml");
        await Configuration.WriteAsync(new CliConfig
        {
            Queues =
            [
                new QueueConfig("q") { TimeToLive = Duration.FromHours(1), DeadLetteringOnMessageExpiration = true },
                new QueueConfig("default"),
            ],
            Topics = [new TopicConfig("t", [new TopicSubscriptionConfig("s") { TimeToLive = Duration.FromDays(1) }])],
        }, path);

        var result = Configuration.Read(path);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(
            [(TimeSpan.FromHours(1), true), (TimeSpan.FromDays(14), false)],
            result.Value.Queues.Select(x => (x.TimeToLive.ToTimeSpan(), x.DeadLetteringOnMessageExpiration)));
        Assert.Equal(TimeSpan.FromDays(1), result.Value.Topics.Single().Subscriptions.Single().TimeToLive.ToTimeSpan());
    }

    [Fact]
    public void TopicConfig_SubscriptionWithoutName_Fails()
    {
        Assert.Throws<ArgumentException>(() => new TopicConfig("t", [new TopicSubscriptionConfig("")]));
    }

    [Theory]
    [InlineData("[Server\nIP = \"x", "line 1")]
    [InlineData("[Server]\nPort = \"x\"", "'Port' should be an integer")]
    [InlineData("[Server]\nPort = 70000", "'Port' should be an integer")]
    [InlineData("[Server]\nIP = 1", "'IP' should be a string")]
    [InlineData("[Server]\nUseHttps = 1", "'UseHttps' should be true or false")]
    [InlineData("[Server]\nLogLevel = \"Verbose\"", "'LogLevel' should be one of Trace, Debug")]
    [InlineData("[Server]\nLogLevel = \"1\"", "'LogLevel' should be one of Trace, Debug")]
    [InlineData("[AMQP]\nMaxFrameSize = -1", "'MaxFrameSize' should be an integer")]
    [InlineData("Queues = 1", "'Queues' should be an array")]
    [InlineData("[[Queues]]\nMaxDeliveryCount = 1", "queue name is missing")]
    [InlineData("[[Queues]]\nName = \"q\"\n[[Topics]]\nName = \"Q\"", "is duplicated")]
    [InlineData("[[Queues]]\nName = \"q\"\nLockDuration = \"abc\"", "'abc' is not a valid LockDuration")]
    [InlineData("[[Queues]]\nName = \"q\"\nLockDuration = \"PT0S\"", "'PT0S' is not a valid LockDuration")]
    [InlineData("[[Queues]]\nName = \"q\"\nTimeToLive = \"PT0S\"", "'PT0S' is not a valid TimeToLive")]
    [InlineData("[[Queues]]\nName = \"q\"\nDeadLetteringOnMessageExpiration = 1", "'DeadLetteringOnMessageExpiration' should be true or false")]
    [InlineData("[[Queues]]\nName = \"q\"\nMaxDeliveryCount = 0", "'MaxDeliveryCount' should be an integer")]
    [InlineData("[[Queues]]\nName = \"q\"\nRequiresSession = 1", "'RequiresSession' should be true or false")]
    [InlineData("[[Topics]]\nName = \"t\"\n[[Topics.Subscriptions]]\nName = \"s\"\nLockDuration = \"abc\"", "'abc' is not a valid LockDuration")]
    [InlineData("[[Topics]]\nName = \"t\"\n[[Topics.Subscriptions]]\nName = \"s\"\n[[Topics.Subscriptions]]\nName = \"S\"", "is duplicated")]
    public void Read_InvalidConfig_ReturnsTheError(string content, string error)
    {
        var result = Read(content);

        Assert.False(result.IsSuccess);
        Assert.Contains(error, result.Error);
    }
}
