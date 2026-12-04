namespace Orders.Api.Contracts;

public record PaymentGateCloseResponse(
    Guid OrderId,
    bool? IsClosed,
    string? Reason);