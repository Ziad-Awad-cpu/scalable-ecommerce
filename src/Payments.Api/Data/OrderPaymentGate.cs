namespace Payments.Api.Data;


public sealed class OrderPaymentGate
{
public Guid OrderId { get; set; }

public bool IsClosed { get; set; }

}