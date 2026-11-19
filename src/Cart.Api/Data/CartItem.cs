namespace Cart.Api.Data;

public sealed class CartItem
{
   
    public Guid CartId { get; set; }

    public int ProductId { get; set; }

    public int Quantity { get; set; }
    public required string ProductNameAtAdd { get; set; }
    public decimal UnitPriceAtAdd { get; set; }
    public required string CurrencyAtAdd { get; set; }
}