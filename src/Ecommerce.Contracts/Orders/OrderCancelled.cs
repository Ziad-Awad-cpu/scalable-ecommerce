namespace Ecommerce.Contracts.Orders;

public sealed record OrderCancelled(
    Guid EventId,
    Guid OrderId,
    Guid CustomerId,
    DateTimeOffset CancelledAtUtc
    );