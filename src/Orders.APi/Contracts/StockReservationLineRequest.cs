namespace Orders.Api.Contracts;

public record StockReservationLineRequest(int ProductId, int Quantity);