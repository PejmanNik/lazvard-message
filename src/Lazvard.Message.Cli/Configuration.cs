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

        foreach (var topic in config.Topics)
        {

            var isQueue = topic.Subscriptions.Count() == 1 && string.IsNullOrEmpty(topic.Subscriptions.First().Name);

            if (isQueue)
            {
                var queue = BuildSubscription(topic.Subscriptions.First());
                queue[nameof(TopicConfig.Name)] = new TomlString
                {
                    Value = topic.Name,
                    Comment = "Queue name",
                };

                queues.Add(queue);
            }
            else
            {
                var subscriptionsArray = new TomlArray
                {
                    IsTableArray = true,
                };
                subscriptionsArray.AddRange(topic.Subscriptions.Select(BuildSubscription));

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
        };

        toml.WriteTo(writer);
        await writer.FlushAsync();
    }

    private static TomlTable BuildSubscription(TopicSubscriptionConfig config)
    {
        return new TomlTable
        {
            [nameof(TopicSubscriptionConfig.Name)] = new TomlString
            {
                Value = config.Name,
                Comment = "Subscription name"
            },
            [nameof(TopicSubscriptionConfig.MaxDeliveryCount)] = new TomlInteger
            {
                Value = config.MaxDeliveryCount,
                Comment = "Number of maximum deliveries. The default value is 50 times"
            },
            [nameof(TopicSubscriptionConfig.LockDuration)] = new TomlString
            {
                Value = config.LockDuration.ToString(),
                Comment = "ISO 8601 lock duration for the subscription. The default value is 1 minute"
            },
            [nameof(TopicSubscriptionConfig.RequiresSession)] = new TomlBoolean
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
                new TopicConfig("queue-1", new[]
                {
                    new TopicSubscriptionConfig("")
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
            .Select(x => new TopicConfig(ReadName(x, "queue"), [ReadSubscription(x, string.Empty)]));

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
            Topics = topics.Concat(queues).ToArray(),
        };

        ThrowIfDuplicated(result.Topics.Select(x => x.Name), "queue or topic");

        return result;
    }

    private static TopicConfig ReadTopic(TomlNode topic)
    {
        var name = ReadName(topic, "topic");
        var subscriptions = ReadTables(topic, nameof(TopicConfig.Subscriptions))
            .Select(x => ReadSubscription(x, ReadName(x, "subscription")))
            .ToArray();

        ThrowIfDuplicated(subscriptions.Select(x => x.Name), $"subscription of '{name}'");

        return new TopicConfig(name, subscriptions);
    }

    private static TopicSubscriptionConfig ReadSubscription(TomlNode node, string name)
    {
        var defaults = new TopicSubscriptionConfig(name);

        var lockDurationText = ReadString(node, nameof(TopicSubscriptionConfig.LockDuration), defaults.LockDuration.ToString());
        if (!Duration.TryParse(lockDurationText, out var lockDuration) || lockDuration.ToTimeSpan() <= TimeSpan.Zero)
        {
            throw new FormatException($"'{lockDurationText}' is not a valid {nameof(TopicSubscriptionConfig.LockDuration)}, it should be a positive ISO 8601 duration like PT1M");
        }

        return new TopicSubscriptionConfig(name)
        {
            LockDuration = lockDuration,
            MaxDeliveryCount = (int)ReadInteger(node, nameof(TopicSubscriptionConfig.MaxDeliveryCount), defaults.MaxDeliveryCount, 1, int.MaxValue),
            RequiresSession = ReadBoolean(node, nameof(TopicSubscriptionConfig.RequiresSession), defaults.RequiresSession),
        };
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
