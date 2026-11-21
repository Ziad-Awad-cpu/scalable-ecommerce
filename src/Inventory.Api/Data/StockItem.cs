namespace Inventory.Api.Data;

public sealed class StockItem
{
    public int ProductId { get; set; }

    public int OnHandQuantity { get; set; }

    public int ReservedQuantity { get; set; }
}