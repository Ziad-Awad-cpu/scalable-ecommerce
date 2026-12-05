namespace Orders.Api.IntegrationTests;

public sealed class CancellationDependencyHandler : HttpMessageHandler
{
    // Backing field for thread-safe request counting across concurrent or async calls.
    private int requestCount;

    // Volatile read ensures tests observe the latest count without stale cached values.
    public int RequestCount => Volatile.Read(ref requestCount);

    public Func<HttpRequestMessage, CancellationToken,
    Task<HttpResponseMessage>>? Responder
    { get; set; }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Interlocked.Increment(ref requestCount);

        // Fail loudly when a test did not configure a response, catching unintended calls.
        if (Responder is null)
        {
            throw new InvalidOperationException($"Unexpected dependency call: {request.Method} {request.RequestUri}");
        }

        // Delegate response creation to the test-provided callback.
        return Responder(request, cancellationToken);
    }
}