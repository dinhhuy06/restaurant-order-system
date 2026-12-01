using System.Text;
using System.Text.Json;
using RabbitMQ.Client;

public class OrderPublisher : IAsyncDisposable
{
    public const string QueueName = "order.created";

    private readonly ConnectionFactory _factory = new()
    {
        HostName = "localhost",
        UserName = "guest",
        Password = "guest"
    };
    private IConnection? _connection;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private async Task<IConnection> GetConnectionAsync()
    {
        if (_connection is { IsOpen: true }) return _connection;
        await _lock.WaitAsync();
        try
        {
            if (_connection is not { IsOpen: true })
                _connection = await _factory.CreateConnectionAsync();
            return _connection;
        }
        finally { _lock.Release(); }
    }

    public async Task PublishOrderCreatedAsync(int orderId)
    {
        var connection = await GetConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        await channel.QueueDeclareAsync(
            queue: QueueName, durable: true, exclusive: false, autoDelete: false);

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { orderId }));
        var props = new BasicProperties { Persistent = true };

        await channel.BasicPublishAsync(
            exchange: "", routingKey: QueueName,
            mandatory: false, basicProperties: props, body: body);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null) await _connection.DisposeAsync();
    }
}