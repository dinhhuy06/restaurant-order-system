using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

public class Worker : BackgroundService
{
    private const string QueueName = "order.created";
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

        await channel.QueueDeclareAsync(QueueName, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await channel.BasicQosAsync(0, 1, false, ct);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, ea) =>
        {
            try
            {
                var json = Encoding.UTF8.GetString(ea.Body.ToArray());
                var orderId = JsonDocument.Parse(json).RootElement.GetProperty("orderId").GetInt32();
                _logger.LogInformation("Nhận đơn {OrderId}", orderId);

                await ProcessOrderAsync(orderId, ct);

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

    private async Task ProcessOrderAsync(int orderId, CancellationToken ct)
    {
        var changed = await SetStatusAsync(orderId, "Pending", "Preparing");
        if (!changed) { _logger.LogWarning("Đơn {OrderId} không ở trạng thái Pending, bỏ qua", orderId); return; }

        _logger.LogInformation("Đơn {OrderId}: Preparing", orderId);
        await Task.Delay(TimeSpan.FromSeconds(8), ct);

        if (await SetStatusAsync(orderId, "Preparing", "Ready"))
            _logger.LogInformation("Đơn {OrderId}: Ready", orderId);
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