namespace Notifications.Worker.Services;


public interface ICustomerEmailResolver
{
    Task<string> ResolveVerifiedEmailAsync(
    Guid customerId,
    CancellationToken cancellationToken);
}