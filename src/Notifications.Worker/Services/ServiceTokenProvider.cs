using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Notifications.Worker.Services;

public sealed class ServiceTokenProvider(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration)
{
    private readonly SemaphoreSlim tokenLock = new(1, 1);
    private string? cachedToken;
    private DateTimeOffset refreshAtUtc;

    public async Task<string> GetTokenAsync(
        CancellationToken cancellationToken)
    {
        await tokenLock.WaitAsync(cancellationToken);

        try
        {
            if (cachedToken is not null &&
                DateTimeOffset.UtcNow < refreshAtUtc)
            {
                return cachedToken;
            }

            var endpoint = configuration["Authentication:TokenEndpoint"]
                ?? throw new InvalidOperationException("Missing token endpoint.");

            var clientId = configuration["Authentication:ClientId"]
                ?? throw new InvalidOperationException("Missing client ID.");

            var clientSecret = configuration["Authentication:ClientSecret"]
                ?? throw new InvalidOperationException("Missing client secret.");

            using var client = httpClientFactory.CreateClient("Keycloak");

            using var content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret
                });

            var requestedAtUtc = DateTimeOffset.UtcNow;

            using var response = await client.PostAsync(
                endpoint, content, cancellationToken);

            response.EnsureSuccessStatusCode();

            var token = await response.Content
                .ReadFromJsonAsync<TokenResponse>(
                    cancellationToken: cancellationToken);

            if (token is null ||
                string.IsNullOrWhiteSpace(token.AccessToken) ||
                token.ExpiresIn <= 0)
            {
                throw new InvalidOperationException(
                    "Keycloak returned an invalid token response.");
            }

            cachedToken = token.AccessToken;
            refreshAtUtc = requestedAtUtc.AddSeconds(
                Math.Max(0, token.ExpiresIn - 30));

            return cachedToken;
        }
        finally
        {
            tokenLock.Release();
        }
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}