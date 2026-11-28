namespace Payments.Api.Contracts;

public record OrderResponse(Guid Id, int Status, List<OrderLineResponse> Lines, Guid CustomerId);