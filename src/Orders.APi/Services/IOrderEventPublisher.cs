using Ecommerce.Contracts.Orders;

namespace Orders.Api.Services;

public interface IOrderEventPublisher
{
    Task PublishAsync(
        OrderCancelled message, CancellationToken cancellationToken
        );
}