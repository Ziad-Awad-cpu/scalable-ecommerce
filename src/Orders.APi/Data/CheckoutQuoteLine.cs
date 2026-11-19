namespace Orders.Api.Data;

public sealed class CheckoutQuoteLine
{
    public Guid QuoteId { get; set; }

    public int ProductId { get; set; }

    public required string ProductName { get; set; }

    public int Quantity { get; set; }

    public decimal UnitPrice { get; set; }
    
    public required string Currency { get; set; }
}