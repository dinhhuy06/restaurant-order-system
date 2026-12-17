using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

public class Worker : BackgroundService
{
    private const string QueueName = "order.created";
    private const string ExchangeName = "order.events";
    private const string RoutingKey = "order.status.changed";
    private const string ConnString =
        "Host=localhost;Port=5432;Database=restaurantdb;Username=restaurant;Password=restaurant123";

    private readonly ILogger<Worker> _logger;
    private readonly NpgsqlDataSource _db = NpgsqlDataSource.Create(ConnString);

    public Worker(ILogger<Worker> logger) => _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var factory = new ConnectionFactory { HostName = "localhost", UserName = "guest", Password = "guest" };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await using var pubChannel = await connection.CreateChannelAsync(cancellationToken: ct);

        await channel.QueueDeclareAsync(QueueName, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await pubChannel.ExchangeDeclareAsync(ExchangeName, ExchangeType.Topic, durable: true, cancellationToken: ct);
        await channel.BasicQosAsync(0, 1, false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                var json = Encoding.UTF8.GetString(ea.Body.ToArray());
                var orderId = JsonDocument.Parse(json).RootElement.GetProperty("orderId").GetInt32();
                _logger.LogInformation("Nhận đơn {OrderId}", orderId);

                await ProcessOrderAsync(orderId, pubChannel, ct);

                await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi xử lý, trả message về queue");
                await channel.BasicNackAsync(ea.DeliveryTag, false, true, ct);
            }
        };

        await channel.BasicConsumeAsync(QueueName, autoAck: false, consumer: consumer, cancellationToken: ct);
        _logger.LogInformation("Kitchen Worker đang chờ đơn...");
        await Task.Delay(Timeout.Infinite, ct);
    }

    private async Task ProcessOrderAsync(int orderId, IChannel pubChannel, CancellationToken ct)
    {
        if (!await SetStatusAsync(orderId, "Pending", "Preparing"))
        {
            _logger.LogWarning("Đơn {OrderId} không ở trạng thái Pending, bỏ qua", orderId);
            return;
        }
        _logger.LogInformation("Đơn {OrderId}: Preparing", orderId);
        await PublishStatusAsync(pubChannel, orderId, "Preparing", ct);

        await Task.Delay(TimeSpan.FromSeconds(8), ct);

        if (await SetStatusAsync(orderId, "Preparing", "Ready"))
        {
            _logger.LogInformation("Đơn {OrderId}: Ready", orderId);
            await PublishStatusAsync(pubChannel, orderId, "Ready", ct);
        }
    }

    private async Task PublishStatusAsync(IChannel ch, int orderId, string status, CancellationToken ct)
    {
        try
        {
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                new { orderId, status, timestamp = DateTime.UtcNow }));
            await ch.BasicPublishAsync(ExchangeName, RoutingKey, false,
                new BasicProperties { Persistent = true }, body, ct);
        }
        catch (Exception ex)
        {
            // DB đã cập nhật xong; publish lỗi chỉ ghi log
            _logger.LogError(ex, "Không publish được event cho đơn {OrderId}", orderId);
        }
    }

    private async Task<bool> SetStatusAsync(int orderId, string from, string to)
    {
        await using var conn = await _db.OpenConnectionAsync();
        var rows = await conn.ExecuteAsync(
            "UPDATE orders SET status = @to, updated_at = NOW() WHERE id = @orderId AND status = @from",
            new { orderId, from, to });
        return rows > 0;
    }
}