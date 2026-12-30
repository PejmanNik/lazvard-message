namespace Lazvard.Message.Amqp.Server.IntegrationTests;

public sealed class ClientFixture : IAsyncDisposable
{
    public readonly ServiceBusClient Client;

    public ClientFixture()
    {
        Client = new(GetConnectionString(ServerFixture.Port));
    }

    public static string GetConnectionString(int port) =>
        $"Endpoint=sb://localhost:{port}/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=1;UseDevelopmentEmulator=true;";

    public ValueTask DisposeAsync()
    {
        return Client.DisposeAsync();
    }
}

public interface IClientFixture : IClassFixture<ClientFixture>
{
}
