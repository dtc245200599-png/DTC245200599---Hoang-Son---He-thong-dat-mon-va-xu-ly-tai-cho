using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Shared.Contracts;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSignalR().AddJsonProtocol(opts =>
{
    opts.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials());
});

builder.Services.AddHostedService<NotificationRabbitConsumer>();

var app = builder.Build();
app.UseCors();

app.MapGet("/health", () => Results.Ok(new { service = "NotificationService", status = "Healthy" }));
app.MapHub<OrderNotificationHub>("/hubs/orders");

app.Run();

public class OrderNotificationHub : Hub
{
    public async Task JoinOrderGroup(string orderId)
        => await Groups.AddToGroupAsync(Context.ConnectionId, orderId);
}

public class NotificationRabbitConsumer : BackgroundService
{
    private readonly IHubContext<OrderNotificationHub> _hub;
    private readonly ILogger<NotificationRabbitConsumer> _logger;
    private readonly string _rabbitHost = Environment.GetEnvironmentVariable("RABBITMQ_HOST") ?? "localhost";
    private readonly string _rabbitUser = Environment.GetEnvironmentVariable("RABBITMQ_USER") ?? "guest";
    private readonly string _rabbitPass = Environment.GetEnvironmentVariable("RABBITMQ_PASS") ?? "guest";
    private readonly JsonSerializerOptions _jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public NotificationRabbitConsumer(IHubContext<OrderNotificationHub> hub, ILogger<NotificationRabbitConsumer> logger)
    {
        _hub = hub;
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
            catch
            {
                await Task.Delay(3000, stoppingToken);
            }
        }

        if (connection is null) return;

        using var conn = connection;
        using var channel = conn.CreateModel();

        channel.ExchangeDeclare(RabbitMqConfig.ExchangeName, ExchangeType.Topic, durable: true);
        channel.QueueDeclare(RabbitMqConfig.NotificationQueue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(RabbitMqConfig.NotificationQueue, RabbitMqConfig.ExchangeName, RabbitMqConfig.OrderStatusRoutingKey);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.Received += async (_, ea) =>
        {
            var json = Encoding.UTF8.GetString(ea.Body.ToArray());
            var evt = JsonSerializer.Deserialize<OrderStatusChangedEvent>(json, _jsonOpts);
            if (evt is not null)
            {
                _logger.LogInformation("[SignalR] Broadcast đơn {OrderId} -> {Status}", evt.OrderId, evt.Status);
                await _hub.Clients.All.SendAsync("OrderStatusChanged", evt, stoppingToken);
            }
            channel.BasicAck(ea.DeliveryTag, false);
        };

        channel.BasicConsume(RabbitMqConfig.NotificationQueue, autoAck: false, consumer: consumer);
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
