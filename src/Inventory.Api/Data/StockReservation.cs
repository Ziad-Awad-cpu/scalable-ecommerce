namespace Inventory.Api.Data;

public sealed class StockReservation
{
    public Guid Id { get; set; }

    public Guid OrderId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public List<StockReservationLine> Lines { get; set; } = new();

    public ReservationStatus Status { get; set; } = ReservationStatus.Active;
}