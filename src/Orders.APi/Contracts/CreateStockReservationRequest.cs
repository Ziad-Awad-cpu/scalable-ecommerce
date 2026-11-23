namespace Orders.Api.Contracts;

public record CreateStockReservationRequest (Guid OrderId, List<StockReservationLineRequest> Lines);