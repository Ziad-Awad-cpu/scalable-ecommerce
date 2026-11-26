namespace Orders.Api.Contracts;

public record PaymentAttemptResponse(
    Guid AttemptId,
    Guid OrderId,
    decimal Amount,
    string Currency,
    int Status);