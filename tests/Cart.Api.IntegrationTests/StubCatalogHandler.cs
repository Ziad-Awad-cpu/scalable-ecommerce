using System.Net;
using System.Net.Http.Json;

namespace Cart.Api.IntegrationTests;

public sealed class StubCatalogHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Method != HttpMethod.Get ||
            request.RequestUri?.AbsolutePath != "/products/2")
        {
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                id = 2,
                name = "Xbox",
                price = 1100m,
                currency = "EGP"
            })
        });
    }
}