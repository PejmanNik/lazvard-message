using Iso8601DurationHelper;
using Lazvard.Message.Amqp.Server;
using Lazvard.Message.Amqp.Server.Helpers;
using Tommy;

namespace Lazvard.Message.Cli;

public class CliConfig : BrokerConfig
{
    public string CertificatePath { get; set; } = string.Empty;
    public string CertificatePassword { get; set; } = string.Empty;
    public bool UseHttps { get; set; } = false;
    public LogLevel LogLevel { get; set; } = LogLevel.Information;
}

internal static class ConfigurationSections
{
    public const string Server = nameof(Server);
    public const string AMQP = nameof(AMQP);
    public const string Queues = nameof(Queues);
}

public sealed class Configuration
{
    private const string defaultName = "config.toml";
    private static readonly string logLevelNames = string.Join(", ", Enum.GetNames<LogLevel>());
    private static readonly string userConfigPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lazvard");

    public static async Task WriteAsync(CliConfig config, string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using StreamWriter writer = File.CreateText(path);

        var toml = new TomlTable()
        {
            [ConfigurationSections.Server] =
            {

                [nameof(BrokerConfig.IP)] = new TomlString
                {
                    Value = config.IP,
                    Comment = "IP to listen on"
                },
                [nameof(BrokerConfig.Port)] = new TomlInteger
                {
                    Value = config.Port,
                    Comment = "Port to listen on"
                },
                [nameof(CliConfig.UseHttps)] = new TomlBoolean
                {
                    Value = config.UseHttps,
                    Comment = "use Https with a valid certificate, default is false"
                },
                [nameof(CliConfig.CertificatePath)] = new TomlString
                {
                    Value = config.CertificatePath,
                    Comment = "The path to trusted X.509 certificate (PFX - PKCS #12), required only when UseHttps is true"
                },
                [nameof(CliConfig.CertificatePassword)] = new TomlString
                {
                    Value = config.CertificatePassword,
                    Comment = "The certificate password, optional"
                },
                [nameof(CliConfig.LogLevel)] = new TomlString
                {
                    Value = config.LogLevel.ToString(),
                    Comment = $"The minimum log level: {logLevelNames}. Trace logs every message, default is Information"
                },
            },
            [ConfigurationSections.AMQP] =
            {
                [nameof(BrokerConfig.ConnectionIdleTimeOut)] =  new TomlInteger
                {
                    Value = config.ConnectionIdleTimeOut,
                    Comment = "Connection idle timeout in milliseconds for AMQP connection, default is 4 minutes"
                },
                [nameof(BrokerConfig.MaxFrameSize)] =  new TomlInteger
                {
                    Value = config.MaxFrameSize,
                    Comment = "Max AMQP frame size in byte, default is 64Kib"
                },
                [nameof(BrokerConfig.MaxMessageSize)] =  new TomlInteger
                {
                    Value = config.MaxMessageSize,
                    Comment = "Max AMQP message size in byte, default is 64MiB"
                },
            },
        };

        toml.WriteTo(writer);
        writer.WriteLine();

        var queues = new TomlArray
        {
            IsTableArray = true,
        };
        var topics = new TomlArray
        {
            IsTableArray = true,
        };
        toml = new TomlTable
        {
            [nameof(ConfigurationSections.Queues)] = queues,
            [nameof(BrokerConfig.Topics)] = topics,
        };

        queues.AddRange(config.Queues.Select(x => BuildEntity(x, "Queue name")));

        foreach (var topic in config.Topics)
        {
            var subscriptionsArray = new TomlArray
            {
                IsTableArray = true,
            };
            subscriptionsArray.AddRange(topic.Subscriptions.Select(x => BuildEntity(x, "Subscription name")));

            topics.Add(new TomlTable
            {
                [nameof(TopicConfig.Name)] = new TomlString
                {
                    Value = topic.Name,
                    Comment = "Topic name",
                },
                [nameof(TopicConfig.Subscriptions)] = subscriptionsArray,
            });
        }

        toml.WriteTo(writer);
        await writer.FlushAsync();
    }

    private static TomlTable BuildEntity(MessageEntityConfig config, string nameComment)
    {
        return new TomlTable
        {
            [nameof(MessageEntityConfig.Name)] = new TomlString
            {
                Value = config.Name,
                Comment = nameComment
            },
            [nameof(MessageEntityConfig.MaxDeliveryCount)] = new TomlInteger
            {
                Value = config.MaxDeliveryCount,
                Comment = "Number of maximum deliveries. The default value is 50 times"
            },
            [nameof(MessageEntityConfig.LockDuration)] = new TomlString
            {
                Value = config.LockDuration.ToString(),
                Comment = "ISO 8601 lock duration for the subscription. The default value is 1 minute"
            },
            [nameof(MessageEntityConfig.TimeToLive)] = new TomlString
            {
                Value = config.TimeToLive.ToString(),
                Comment = "ISO 8601 maximum time to live of the messages. The default value is 14 days"
            },
            [nameof(MessageEntityConfig.DeadLetteringOnMessageExpiration)] = new TomlBoolean
            {
                Value = config.DeadLetteringOnMessageExpiration,
                Comment = "Move the expired messages to the dead-letter queue instead of dropping them. The default value is false"
            },
            [nameof(MessageEntityConfig.RequiresSession)] = new TomlBoolean
            {
                Value = config.RequiresSession,
                Comment = "Only accept the messages with a session id, and deliver them to the session receivers. The default value is false"
            },
        };
    }

    public static CliConfig CreateDefaultConfig()
    {
        return new CliConfig
        {
            Queues = [new QueueConfig("queue-1")],
            Topics =
            [
                new TopicConfig("topic-1", new[]
                {
                    new TopicSubscriptionConfig("topic-1-subscription-a")
                }),
                new TopicConfig("topic-2", new[]
                {
                    new TopicSubscriptionConfig("topic-2-subscription-a"),
                    new TopicSubscriptionConfig("topic-2-subscription-b")
                }),
            ],
        };
    }

    public static (string path, bool exists) GetConfigPath(string? inputConfigPath)
    {
        if (!string.IsNullOrEmpty(inputConfigPath))
        {
            return (inputConfigPath, File.Exists(inputConfigPath));
        }
        if (File.Exists(defaultName))
        {
            return (defaultName, true);
        }
        if (File.Exists(Path.Combine(userConfigPath, defaultName)))
        {
            return (Path.Combine(userConfigPath, defaultName), true);
        }

        return (defaultName, false);
    }

    public static bool Exists(string? configPath)
    {
        if (!string.IsNullOrEmpty(configPath))
        {
            return File.Exists(configPath);
        }

        return File.Exists(defaultName)
            || File.Exists(Path.Combine(userConfigPath, defaultName));
    }

    public static Result<CliConfig> Read(string path)
    {
        try
        {
            using var configFile = File.OpenText(path);
            return ReadConfig(TOML.Parse(configFile));
        }
        catch (TomlParseException e)
        {
            return Result.Fail(string.Join(Environment.NewLine,
                e.SyntaxErrors.Select(x => $"line {x.Line}, column {x.Column}: {x.Message}")));
        }
        catch (Exception e)
        {
            return Result.Fail(e.Message);
        }
    }

    private static CliConfig ReadConfig(TomlTable config)
    {
        var defaults = new CliConfig();
        var server = config[ConfigurationSections.Server];
        var amqp = config[ConfigurationSections.AMQP];

        var topics = ReadTables(config, nameof(BrokerConfig.Topics))
            .Select(ReadTopic);
        var queues = ReadTables(config, ConfigurationSections.Queues)
            .Select(x => ReadEntity(x, new QueueConfig(ReadName(x, "queue"))));

        var result = new CliConfig
        {
            IP = ReadString(server, nameof(BrokerConfig.IP), defaults.IP),
            Port = (int)ReadInteger(server, nameof(BrokerConfig.Port), defaults.Port, 1, ushort.MaxValue),
            UseHttps = ReadBoolean(server, nameof(CliConfig.UseHttps), defaults.UseHttps),
            CertificatePath = ReadString(server, nameof(CliConfig.CertificatePath), defaults.CertificatePath),
            CertificatePassword = ReadString(server, nameof(CliConfig.CertificatePassword), defaults.CertificatePassword),
            LogLevel = ReadLogLevel(server, nameof(CliConfig.LogLevel), defaults.LogLevel),
            ConnectionIdleTimeOut = (uint)ReadInteger(amqp, nameof(BrokerConfig.ConnectionIdleTimeOut), defaults.ConnectionIdleTimeOut, 1, uint.MaxValue),
            // 512 is the minimum that is allowed by AMQP
            MaxFrameSize = (uint)ReadInteger(amqp, nameof(BrokerConfig.MaxFrameSize), defaults.MaxFrameSize, 512, uint.MaxValue),
            MaxMessageSize = (uint)ReadInteger(amqp, nameof(BrokerConfig.MaxMessageSize), defaults.MaxMessageSize, 1, uint.MaxValue),
            Queues = queues.ToArray(),
            Topics = topics.ToArray(),
        };

        ThrowIfDuplicated(result.Topics.Select(x => x.Name).Concat(result.Queues.Select(x => x.Name)), "queue or topic");

        return result;
    }

    private static TopicConfig ReadTopic(TomlNode topic)
    {
        var name = ReadName(topic, "topic");
        var subscriptions = ReadTables(topic, nameof(TopicConfig.Subscriptions))
            .Select(x => ReadEntity(x, new TopicSubscriptionConfig(ReadName(x, "subscription"))))
            .ToArray();

        ThrowIfDuplicated(subscriptions.Select(x => x.Name), $"subscription of '{name}'");

        return new TopicConfig(name, subscriptions);
    }

    /// <param name="config">It has the default values of the settings that are missing</param>
    private static T ReadEntity<T>(TomlNode node, T config) where T : MessageEntityConfig
    {
        config.LockDuration = ReadDuration(node, nameof(MessageEntityConfig.LockDuration), config.LockDuration);
        config.TimeToLive = ReadDuration(node, nameof(MessageEntityConfig.TimeToLive), config.TimeToLive);
        config.DeadLetteringOnMessageExpiration = ReadBoolean(
            node, nameof(MessageEntityConfig.DeadLetteringOnMessageExpiration), config.DeadLetteringOnMessageExpiration);
        config.MaxDeliveryCount = (int)ReadInteger(node, nameof(MessageEntityConfig.MaxDeliveryCount), config.MaxDeliveryCount, 1, int.MaxValue);
        config.RequiresSession = ReadBoolean(node, nameof(MessageEntityConfig.RequiresSession), config.RequiresSession);

        return config;
    }

    private static IEnumerable<TomlNode> ReadTables(TomlNode node, string key)
    {
        if (!node.HasKey(key)) return [];

        return node[key].IsArray
            ? node[key].AsArray.Children
            : throw new FormatException($"'{key}' should be an array of tables, like [[{key}]]");
    }

    private static string ReadName(TomlNode node, string type)
    {
        var name = ReadString(node, nameof(TopicConfig.Name), "");

        return string.IsNullOrWhiteSpace(name)
            ? throw new FormatException($"The {type} name is missing")
            : name;
    }

    private static string ReadString(TomlNode node, string key, string defaultValue)
    {
        if (!node.HasKey(key)) return defaultValue;

        return node[key].IsString
            ? node[key].AsString.Value
            : throw new FormatException($"'{key}' should be a string");
    }

    private static Duration ReadDuration(TomlNode node, string key, Duration defaultValue)
    {
        var text = ReadString(node, key, defaultValue.ToString());

        return Duration.TryParse(text, out var duration) && duration.ToTimeSpan() > TimeSpan.Zero
            ? duration
            : throw new FormatException($"'{text}' is not a valid {key}, it should be a positive ISO 8601 duration like PT1M");
    }

    private static LogLevel ReadLogLevel(TomlNode node, string key, LogLevel defaultValue)
    {
        var text = ReadString(node, key, defaultValue.ToString());

        // TryParse accepts numbers too, even if they are not defined
        return Enum.GetNames<LogLevel>().Contains(text, StringComparer.OrdinalIgnoreCase)
            ? Enum.Parse<LogLevel>(text, true)
            : throw new FormatException($"'{key}' should be one of {logLevelNames}");
    }

    private static bool ReadBoolean(TomlNode node, string key, bool defaultValue)
    {
        if (!node.HasKey(key)) return defaultValue;

        return node[key].IsBoolean
            ? node[key].AsBoolean.Value
            : throw new FormatException($"'{key}' should be true or false");
    }

    private static long ReadInteger(TomlNode node, string key, long defaultValue, long min, long max)
    {
        if (!node.HasKey(key)) return defaultValue;

        return node[key].IsInteger && node[key].AsInteger.Value is var value && value >= min && value <= max
            ? value
            : throw new FormatException($"'{key}' should be an integer between {min} and {max}");
    }

    private static void ThrowIfDuplicated(IEnumerable<string> names, string type)
    {
        var duplicated = names
            .GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(x => x.Count() > 1);

        if (duplicated is not null)
        {
            throw new FormatException($"The {type} name '{duplicated.Key}' is duplicated");
        }
    }
}
