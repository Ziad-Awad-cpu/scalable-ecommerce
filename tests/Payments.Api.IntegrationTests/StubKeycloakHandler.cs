using System.Net;
using System.Net.Http.Json;

namespace Payments.Api.IntegrationTests;

public sealed class StubKeycloakHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
    HttpRequestMessage request,
    CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath != "/token")
        {
            return Task.FromResult(new
                HttpResponseMessage(HttpStatusCode.NotFound));
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                access_token = "test-payments-service-token",
                expires_in = 300,
                token_type = "Bearer"
            })
        });
    }
}