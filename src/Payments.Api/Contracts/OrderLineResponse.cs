namespace Payments.Api.Contracts;

public record OrderLineResponse(int Quantity, decimal UnitPrice, string Currency);