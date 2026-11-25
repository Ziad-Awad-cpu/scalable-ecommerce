namespace Payments.Api.Contracts;

public record CreatePaymentAttemptRequest(Guid AttemptId, Guid OrderId);