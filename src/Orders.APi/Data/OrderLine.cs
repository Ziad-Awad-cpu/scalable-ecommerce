namespace Orders.Api.Data;

public sealed class OrderLine
{
    public Guid OrderId { get; set; }
    public int ProductId { get; set; }

    public required string ProductName { get; set; }

    public decimal UnitPrice { get; set; }

    public required string Currency { get; set; }

    public int Quantity { get; set; }


}