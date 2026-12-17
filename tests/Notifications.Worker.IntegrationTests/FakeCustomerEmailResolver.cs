using Notifications.Worker.Services;

namespace Notifications.Worker.IntegrationTests;

public sealed class FakeCustomerEmailResolver : ICustomerEmailResolver
{
    private int _callCount;

    public int CallCount => Volatile.Read(ref _callCount);

    public Func<Guid, CancellationToken, Task<string>>? OnResolve { get; set; }

    public Task<string> ResolveVerifiedEmailAsync(Guid customerId, 
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Interlocked.Increment(ref _callCount);

        if(OnResolve is null)
        {
            throw new InvalidOperationException(
                $"{nameof(FakeCustomerEmailResolver)}.{nameof(OnResolve)} is not configured.");
        }

        return OnResolve(customerId, cancellationToken);
    }
}