namespace Shared.Contracts;

public enum OrderStatus
{
    Pending,
    Preparing,
    Ready,
    Cancelled
}

public record OrderItemDto(
    string DishId,
    string Name,
    int Quantity,
    decimal UnitPrice,
    string SpiceLevel = "Vừa",
    string Note = ""
);

public record CreateOrderRequest(
    string CustomerName,
    string TableNumber,
    List<OrderItemDto> Items
);

public record UpdateOrderStatusRequest(
    OrderStatus Status,
    string? Note = null
);

public record OrderDto(
    string Id,
    string CustomerName,
    string TableNumber,
    List<OrderItemDto> Items,
    decimal TotalAmount,
    OrderStatus Status,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc
);

public record OrderCreatedEvent(
    string OrderId,
    string CustomerName,
    string TableNumber,
    List<OrderItemDto> Items,
    decimal TotalAmount,
    DateTime CreatedAtUtc
);

public record OrderStatusChangedEvent(
    string OrderId,
    string TableNumber,
    OrderStatus Status,
    string Message,
    DateTime TimestampUtc
);

public static class RabbitMqConfig
{
    public const string ExchangeName = "kitchen.orders.exchange";
    public const string KitchenQueue = "kitchen.orders.queue";
    public const string NotificationQueue = "kitchen.notifications.status";
    public const string OrderCreatedRoutingKey = "order.created";
    public const string OrderStatusRoutingKey = "order.status.changed";
}
