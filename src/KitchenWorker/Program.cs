using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shared.Contracts;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<KitchenBackgroundWorker>();
var host = builder.Build();
host.Run();

public class KitchenBackgroundWorker : BackgroundService
{
    private readonly ILogger<KitchenBackgroundWorker> _logger;
    private readonly HttpClient _http = new();
    private readonly string _rabbitHost = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "localhost";
    private readonly string _rabbitUser = Environment.GetEnvironmentVariable("RABBITMQ_USER") ?? "guest";
    private readonly string _rabbitPass = Environment.GetEnvironmentVariable("RABBITMQ_PASS") ?? "guest";
    private readonly string _orderServiceUrl = Environment.GetEnvironmentVariable("ORDER_SERVICE_URL") ?? "http://order-service:8080";
    private readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public KitchenBackgroundWorker(ILogger<KitchenBackgroundWorker> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = _rabbitHost,
            UserName = _rabbitUser,
            Password = _rabbitPass,
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true
        };

        IConnection? connection = null;
        while (!stoppingToken.IsCancellationRequested && connection is null)
        {
            try
            {
                connection = factory.CreateConnection();
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Đang chờ kết nối RabbitMQ ({Host})... {Msg}", _rabbitHost, ex.Message);
                await Task.Delay(3000, stoppingToken);
            }
        }

        if (connection is null) return;

        using var conn = connection;
        using var channel = conn.CreateModel();

        channel.ExchangeDeclare(RabbitMqConfig.ExchangeName, ExchangeType.Topic, durable: true);
        channel.QueueDeclare(RabbitMqConfig.KitchenQueue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(RabbitMqConfig.KitchenQueue, RabbitMqConfig.ExchangeName, RabbitMqConfig.OrderCreatedRoutingKey);
        channel.BasicQos(prefetchSize: 0, prefetchCount: 2, global: false);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.Received += async (_, ea) =>
        {
            try
            {
                var body = Encoding.UTF8.GetString(ea.Body.ToArray());
                var evt = JsonSerializer.Deserialize<OrderCreatedEvent>(body, _jsonOpts);
                if (evt is not null)
                {
                    _logger.LogInformation("[Bếp] Nhận đơn {OrderId} ({Table}) gồm {Count} món", evt.OrderId, evt.TableNumber, evt.Items.Count);

                    // Bước 1: Chuyển sang Preparing
                    await UpdateStatusAsync(evt.OrderId, OrderStatus.Preparing, "Đầu bếp đang chế biến món ăn...", stoppingToken);

                    // Mô phỏng thời gian nấu tại bếp (6 giây)
                    await Task.Delay(TimeSpan.FromSeconds(6), stoppingToken);

                    // Bước 2: Chuyển sang Ready
                    await UpdateStatusAsync(evt.OrderId, OrderStatus.Ready, "Món ăn đã ra đĩa, sẵn sàng phục vụ!", stoppingToken);
                    _logger.LogInformation("[Bếp] Hoàn thành đơn {OrderId}", evt.OrderId);
                }

                // Manual ACK để đảm bảo chịu lỗi (Fault Tolerance): chỉ xóa khỏi queue khi xử lý thành công
                channel.BasicAck(ea.DeliveryTag, multiple: false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lỗi xử lý đơn hàng tại bếp, trả lại message vào queue.");
                channel.BasicNack(ea.DeliveryTag, multiple: false, requeue: true);
            }
        };

        channel.BasicConsume(queue: RabbitMqConfig.KitchenQueue, autoAck: false, consumer: consumer);
        _logger.LogInformation("KitchenWorker đã sẵn sàng lắng nghe hàng đợi {Queue}", RabbitMqConfig.KitchenQueue);

        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private async Task UpdateStatusAsync(string orderId, OrderStatus status, string note, CancellationToken ct)
    {
        var req = new UpdateOrderStatusRequest(status, note);
        var resp = await _http.PatchAsJsonAsync($"{_orderServiceUrl}/orders/{orderId}/status", req, _jsonOpts, ct);
        resp.EnsureSuccessStatusCode();
    }
}
