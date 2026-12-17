using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Notifications.Worker.Services;

public sealed class KeycloakCustomerEmailResolver(IHttpClientFactory clientFactory, 
    ServiceTokenProvider serviceTokenProvider) : ICustomerEmailResolver
    
{
    private const string ClientName = "KeycloakAdmin";

    public async Task<string> ResolveVerifiedEmailAsync( Guid customerId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if(customerId == Guid.Empty)
        {
                throw new ArgumentException("Customer ID cannot be empty.", nameof(customerId));
        }

        var accessToken = await serviceTokenProvider.GetTokenAsync(cancellationToken);

        using var client = clientFactory.CreateClient(ClientName);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"users/{customerId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if(response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new CustomerEmailUnavailableException(CustomerEmailUnavailableReason.CustomerNotFound,
                $"Customer '{customerId}' was not found in Keycloak.");
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Keycloak customer lookup failed. " +
                $"URL={request.RequestUri}; " +
                $"Status={(int)response.StatusCode}; " +
                $"Challenge={response.Headers.WwwAuthenticate}",
                inner: null,
                statusCode: response.StatusCode);
        }

        var user = await response.Content.ReadFromJsonAsync<KeycloakUserRepresentation>(
            cancellationToken: cancellationToken);

        if(user is null)
        {
            throw new InvalidOperationException(
                $"Keycloak returned an empty response body for customer '{customerId}'.");
        }

        if(user.Id != customerId)
        {
            throw new InvalidOperationException(
                $"Keycloak returned user ID '{user.Id}' when requesting customer '{customerId}'.");
        }

        if (user.Enabled is null || user.EmailVerified is null)
        {
            throw new InvalidOperationException(
                $"Keycloak omitted required account flags for customer '{customerId}'.");
        }

        if (user.Enabled != true)
        {
            throw new CustomerEmailUnavailableException(
                CustomerEmailUnavailableReason.CustomerDisabled,
                $"Customer '{customerId}' is disabled in Keycloak.");
        }

        if(user.EmailVerified != true)
        {
            throw new CustomerEmailUnavailableException(
                CustomerEmailUnavailableReason.EmailNotVerified,
                $"Customer '{customerId}' does not have a verified email address in Keycloak.");
        }

        var trimmedEmail = user.Email?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedEmail) || !IsValidEmailFormat(trimmedEmail))
        {
            throw new CustomerEmailUnavailableException(
                CustomerEmailUnavailableReason.InvalidCustomerEmail,
                $"Customer '{customerId}' does not have a valid email address in Keycloak.");
        }

        return trimmedEmail;
    }

    private static bool IsValidEmailFormat(string email) =>
        System.Net.Mail.MailAddress.TryCreate(email, out var parsed) &&
        string.Equals(parsed.Address, email, StringComparison.Ordinal);



    private sealed record KeycloakUserRepresentation(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("enabled")] bool? Enabled,
        [property: JsonPropertyName("emailVerified")] bool? EmailVerified,
        [property: JsonPropertyName("email")] string? Email);
}