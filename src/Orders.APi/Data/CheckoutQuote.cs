namespace Orders.Api.Data;

public sealed class CheckoutQuote
{ 
    public Guid Id { get; set; }

    public Guid CustomerId { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset ExpiresAtUtc { get; set; }

    public QuoteStatus Status { get; set; } = QuoteStatus.Pending;

    public List<CheckoutQuoteLine> Lines { get; set; } = new();


}