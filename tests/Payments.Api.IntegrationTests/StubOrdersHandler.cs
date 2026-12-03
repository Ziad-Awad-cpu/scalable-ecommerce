using System.Net;
using System.Net.Http.Json;

namespace Payments.Api.IntegrationTests;

public sealed class StubOrdersHandler(Guid orderId, Guid customerId)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Method != HttpMethod.Get ||
            request.RequestUri?.AbsolutePath !=
                $"/internal/orders/{orderId}/payment-details")
        {
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                id = orderId,
                customerId,
                status = 1,
                lines = new[]
                        {
                    new
                    {
                        quantity = 1,
                        unitPrice = 1100,
                        currency = "EGP"
                    }
                }
            })
        });
    }
}