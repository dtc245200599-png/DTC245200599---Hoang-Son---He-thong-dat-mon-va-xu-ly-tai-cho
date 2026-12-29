using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RabbitMQ.Client;
using Shared.Contracts;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(opts =>
{
    opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var rabbitHost = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "localhost";
var rabbitUser = Environment.GetEnvironmentVariable("RABBITMQ_USER") ?? "guest";
var rabbitPass = Environment.GetEnvironmentVariable("RABBITMQ_PASS") ?? "guest";

builder.Services.AddSingleton(new RabbitMqPublisher(rabbitHost, rabbitUser, rabbitPass));
builder.Services.AddSingleton<OrderRepository>();

var app = builder.Build();
app.UseCors();

app.MapGet("/health", () => Results.Ok(new { service = "OrderService", status = "Healthy", timestamp = DateTime.UtcNow }));

// GET /orders - Danh sách toàn bộ đơn hàng
app.MapGet("/orders", (OrderRepository repo, OrderStatus? status) =>
{
    var list = repo.GetAll();
    if (status.HasValue)
        list = list.Where(o => o.Status == status.Value).ToList();
    return Results.Ok(list);
});

// GET /orders/{id} - Tra cứu chi tiết đơn hàng
app.MapGet("/orders/{id}", (string id, OrderRepository repo) =>
{
    var order = repo.GetById(id);
    return order is not null ? Results.Ok(order) : Results.NotFound(new { error = $"Không tìm thấy đơn hàng {id}" });
});

// POST /orders - Đặt món mới & đẩy sự kiện vào RabbitMQ
app.MapPost("/orders", (CreateOrderRequest req, OrderRepository repo, RabbitMqPublisher publisher) =>
{
    if (req.Items is null || req.Items.Count == 0)
        return Results.BadRequest(new { error = "Đơn hàng phải có ít nhất 1 món ăn." });

    var id = $"FD-{DateTime.UtcNow:HHmmss}-{Random.Shared.Next(100, 999)}";
    var total = req.Items.Sum(i => i.UnitPrice * i.Quantity);
    var now = DateTime.UtcNow;

    var order = new OrderDto(
        id,
        string.IsNullOrWhiteSpace(req.CustomerName) ? "Khách lẻ" : req.CustomerName.Trim(),
        string.IsNullOrWhiteSpace(req.TableNumber) ? "Bàn 01" : req.TableNumber.Trim(),
        req.Items,
        total,
        OrderStatus.Pending,
        now,
        now
    );

    repo.Upsert(order);

    var evt = new OrderCreatedEvent(order.Id, order.CustomerName, order.TableNumber, order.Items, order.TotalAmount, now);
    publisher.Publish(RabbitMqConfig.OrderCreatedRoutingKey, evt);

    var statusEvt = new OrderStatusChangedEvent(order.Id, order.TableNumber, OrderStatus.Pending, "Đơn mới đã được tiếp nhận và đẩy vào hàng đợi bếp.", now);
    publisher.Publish(RabbitMqConfig.OrderStatusRoutingKey, statusEvt);

    return Results.Created($"/orders/{order.Id}", order);
});

// PATCH /orders/{id}/status - Cập nhật trạng thái đơn hàng
app.MapPatch("/orders/{id}/status", (string id, UpdateOrderStatusRequest req, OrderRepository repo, RabbitMqPublisher publisher) =>
{
    var existing = repo.GetById(id);
    if (existing is null)
        return Results.NotFound(new { error = $"Không tìm thấy đơn hàng {id}" });

    var updated = existing with
    {
        Status = req.Status,
        UpdatedAtUtc = DateTime.UtcNow
    };
    repo.Upsert(updated);

    var message = req.Note ?? req.Status switch
    {
        OrderStatus.Preparing => "Bếp đã nhận đơn và đang chế biến.",
        OrderStatus.Ready => "Món ăn đã hoàn tất, sẵn sàng phục vụ!",
        OrderStatus.Cancelled => "Đơn hàng đã bị hủy.",
        _ => "Cập nhật trạng thái đơn hàng."
    };

    publisher.Publish(
        RabbitMqConfig.OrderStatusRoutingKey,
        new OrderStatusChangedEvent(updated.Id, updated.TableNumber, updated.Status, message, DateTime.UtcNow)
    );

    return Results.Ok(updated);
});

app.Run();

public class OrderRepository
{
    private readonly ConcurrentDictionary<string, OrderDto> _orders = new();

    public List<OrderDto> GetAll() => _orders.Values.OrderByDescending(o => o.CreatedAtUtc).ToList();
    public OrderDto? GetById(string id) => _orders.TryGetValue(id, out var order) ? order : null;
    public void Upsert(OrderDto order) => _orders[order.Id] = order;
}

public class RabbitMqPublisher : IDisposable
{
    private readonly ConnectionFactory _factory;
    private IConnection? _connection;
    private IModel? _channel;
    private readonly object _lock = new();
    private readonly JsonSerializerOptions _jsonOpts = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public RabbitMqPublisher(string host, string user, string pass)
    {
        _factory = new ConnectionFactory
        {
            HostName = host,
            UserName = user,
            Password = pass,
            AutomaticRecoveryEnabled = true
        };
    }

    private void EnsureConnected()
    {
        if (_connection is { IsOpen: true } && _channel is { IsOpen: true }) return;

        _connection = _factory.CreateConnection();
        _channel = _connection.CreateModel();
        _channel.ExchangeDeclare(RabbitMqConfig.ExchangeName, ExchangeType.Topic, durable: true);

        _channel.QueueDeclare(RabbitMqConfig.KitchenQueue, durable: true, exclusive: false, autoDelete: false);
        _channel.QueueBind(RabbitMqConfig.KitchenQueue, RabbitMqConfig.ExchangeName, RabbitMqConfig.OrderCreatedRoutingKey);

        _channel.QueueDeclare(RabbitMqConfig.NotificationQueue, durable: true, exclusive: false, autoDelete: false);
        _channel.QueueBind(RabbitMqConfig.NotificationQueue, RabbitMqConfig.ExchangeName, RabbitMqConfig.OrderStatusRoutingKey);
    }

    public void Publish<T>(string routingKey, T payload)
    {
        lock (_lock)
        {
            EnsureConnected();
            var json = JsonSerializer.Serialize(payload, _jsonOpts);
            var body = Encoding.UTF8.GetBytes(json);
            var props = _channel!.CreateBasicProperties();
            props.Persistent = true;
            props.ContentType = "application/json";
            _channel.BasicPublish(RabbitMqConfig.ExchangeName, routingKey, props, body);
        }
    }

    public void Dispose()
    {
        _channel?.Dispose();
        _connection?.Dispose();
    }
}
