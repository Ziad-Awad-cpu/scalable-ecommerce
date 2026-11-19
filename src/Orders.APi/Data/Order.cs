

namespace Orders.Api.Data;

public sealed class Order
{ 
    public Guid Id { get; set; }

    public Guid CustomerId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public List<OrderLine> Lines { get; set; } = new();

    public Guid? CheckoutQuoteId { get; set; }
}
