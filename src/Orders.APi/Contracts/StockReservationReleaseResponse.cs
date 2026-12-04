namespace Orders.Api.Contracts;

public sealed record StockReservationReleaseResponse(
    Guid ReservationId,
    string? Status);