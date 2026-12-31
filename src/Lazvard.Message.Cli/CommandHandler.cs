using Lazvard.Message.Amqp.Server;
using Lazvard.Message.Amqp.Server.Helpers;
using Microsoft.Azure.Amqp;
using Spectre.Console;
using System.CommandLine;

namespace Lazvard.Message.Cli;

public static class CommandHandler
{
    public static Task<int> Handle(string[] args, Func<LogLevel, ILoggerFactory> createLoggerFactory)
    {
        var rootCommand = new RootCommand("Lazvard Message Command Line");

        var initConfigOption = new Option<bool>("--init-config", "-ic")
        {
            Description = "Create config file",
            Required = true,
            DefaultValueFactory = (_) => true
        };

        var silentOption = new Option<bool>("--silent", "-s")
        {
            Description = "Suppress all user input prompt",
            Required = false,
        };

        var configOption = new Option<string?>("--config", "-c")
        {
            Description = "The TOML config file path",
            Required = false,
        };

        rootCommand.Options.Add(configOption);
        rootCommand.Options.Add(silentOption);
        rootCommand.Options.Add(initConfigOption);

        rootCommand.SetAction((parsed, stopToken) => RunServer(new AMQPServerParameters(
                parsed.GetValue(configOption),
                parsed.GetValue(silentOption),
                parsed.GetValue(initConfigOption)),
            createLoggerFactory, stopToken));

        var parseResult = rootCommand.Parse(args);
        return parseResult.InvokeAsync();
    }

    public static async Task<int> RunServer(AMQPServerParameters parameters, Func<LogLevel, ILoggerFactory> createLoggerFactory, CancellationToken stopToken)
    {
        var (config, certificate) = await AMQPServerHandler.StartAsync(parameters);
        using var loggerFactory = createLoggerFactory(config.LogLevel);

        var nodeFactory = new NodeFactory(loggerFactory, stopToken);
        var server = new Server(nodeFactory, loggerFactory);
        Broker broker;
        try
        {
            broker = server.Start(config, certificate);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Can't listen at {Markup.Escape($"{config.IP}:{config.Port}")}[/]");
            AnsiConsole.MarkupLine($"[red]Error: {Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        Console.WriteLine($"Lajvard ServiceBus service is successfully listening at {(config.UseHttps ? "amqps" : "amqp")}://{config.IP}:{config.Port}");
        Console.WriteLine();

        var connectionStringPanel =
            new Panel(
                $"ConnectionString: {BuildConnectionString(config)}")
            {
                Border = BoxBorder.Double,
                Padding = new Padding(1, 1, 1, 1)
            };
        AnsiConsole.Write(connectionStringPanel);
        AnsiConsole.WriteLine();

        if (config.UseHttps && config.Port != AmqpConstants.DefaultSecurePort)
        {
            Console.WriteLine($"The Azure SDK ignores the port of a secure endpoint, set the CustomEndpointAddress client option to sb://{config.IP}:{config.Port}");
            Console.WriteLine();
        }

        // it's canceled by Ctrl+C or a termination signal
        var exitEvent = new AsyncManualResetEvent(false);
        using var registration = stopToken.Register(exitEvent.Set);
        await exitEvent.WaitAsync(CancellationToken.None);

        Console.WriteLine("Lajvard ServiceBus service is closing");
        broker.Stop();

        Console.WriteLine("Lajvard ServiceBus service successfully closed");
        return 0;
    }

    internal static string BuildConnectionString(CliConfig config)
    {
        const string credential = "SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=1;";

        // UseDevelopmentEmulator turns off TLS in the client
        return config.UseHttps
            ? $"Endpoint=sb://{config.IP}/;{credential}"
            : $"Endpoint=sb://{config.IP}:{config.Port}/;{credential}UseDevelopmentEmulator=true;";
    }
}
