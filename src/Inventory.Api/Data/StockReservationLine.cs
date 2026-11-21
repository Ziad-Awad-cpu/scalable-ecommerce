namespace Inventory.Api.Data;

public sealed class StockReservationLine
{
    public Guid ReservationId { get; set; }
    
    public int ProductId { get; set; }

    public int Quantity { get; set; }
}