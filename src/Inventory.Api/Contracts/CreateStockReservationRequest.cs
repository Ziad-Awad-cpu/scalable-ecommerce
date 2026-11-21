namespace Inventory.Api.Contracts;

public sealed record CreateStockReservationRequest(Guid OrderId, List<StockReservationLineRequest> Lines);

public sealed record StockReservationLineRequest(int ProductId, int Quantity);
