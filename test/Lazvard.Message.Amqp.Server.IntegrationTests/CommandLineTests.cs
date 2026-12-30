using Azure.Messaging.ServiceBus;
using Lazvard.Message.Cli;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Lazvard.Message.Amqp.Server.IntegrationTests;

public sealed class CommandLineTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("lazvard").FullName;

    public void Dispose() => Directory.Delete(folder, true);

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private string WriteConfig(int port)
    {
        var path = Path.Combine(folder, "config.toml");
        File.WriteAllText(path, $"[Server]\nPort = {port}\n[[Queues]]\nName = \"q\"");

        return path;
    }

    private static Task<int> RunServerAsync(string path, CancellationToken stopToken) =>
        CommandHandler.RunServer(new AMQPServerParameters(path, true, false), _ => NullLoggerFactory.Instance, stopToken);

    [Fact]
    public async Task RunServer_Canceled_ClosesTheConnectionsAndReleasesThePort()
    {
        var port = GetFreePort();
        var path = WriteConfig(port);
        using var stopSource = new CancellationTokenSource();
        var server = RunServerAsync(path, stopSource.Token);

        await using var client = new ServiceBusClient(
            $"Endpoint=sb://localhost:{port}/;SharedAccessKeyName=R;SharedAccessKey=1;UseDevelopmentEmulator=true;",
            new ServiceBusClientOptions { RetryOptions = new() { MaxRetries = 0, TryTimeout = TimeSpan.FromSeconds(2) } });
        await using var sender = client.CreateSender("q");
        await sender.SendMessageAsync(new ServiceBusMessage("a"));

        stopSource.Cancel();

        Assert.Equal(0, await server.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<ServiceBusException>(() => sender.SendMessageAsync(new ServiceBusMessage("b")));
        using var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
    }

    [Theory]
    [InlineData("", LogLevel.Information)]
    [InlineData("LogLevel = \"trace\"", LogLevel.Trace)]
    public async Task RunServer_UsesTheConfiguredLogLevel(string setting, LogLevel expected)
    {
        var path = Path.Combine(folder, "config.toml");
        File.WriteAllText(path, $"[Server]\nPort = {GetFreePort()}\n{setting}");
        LogLevel? actual = null;

        await CommandHandler.RunServer(new AMQPServerParameters(path, true, false), level =>
        {
            actual = level;
            return NullLoggerFactory.Instance;
        }, new CancellationToken(true)).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task RunServer_PortIsInUse_ReturnsError()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        var path = WriteConfig(((IPEndPoint)listener.LocalEndpoint).Port);

        Assert.Equal(1, await RunServerAsync(path, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(false, "sb://localhost:1234/", true)]
    [InlineData(true, "sb://localhost/", false)]
    public void BuildConnectionString_UsesTheEmulatorOnlyWithoutTls(bool useHttps, string endpoint, bool isEmulator)
    {
        var result = CommandHandler.BuildConnectionString(new CliConfig { Port = 1234, UseHttps = useHttps });

        Assert.Contains($"Endpoint={endpoint};", result);
        Assert.Equal(isEmulator, result.Contains("UseDevelopmentEmulator=true"));
    }

    [Theory]
    [InlineData("[missing].toml", null, "Can't find the config file")]
    [InlineData("invalid.toml", "[Server", "Can't load the config file")]
    [InlineData("tls.toml", "[Server]\nUseHttps = true\nCertificatePath = \"missing.pfx\"", "Can't load the certificate")]
    public async Task Process_InvalidConfig_ExitsWithError(string name, string? content, string error)
    {
        if (content is not null) File.WriteAllText(Path.Combine(folder, name), content);

        using var process = Process.Start(new ProcessStartInfo("dotnet",
            [typeof(CommandHandler).Assembly.Location, "-c", name, "--init-config", "false"])
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);

            Assert.Equal(1, process.ExitCode);
            Assert.Contains(error, output);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
