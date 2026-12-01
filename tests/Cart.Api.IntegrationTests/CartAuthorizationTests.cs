using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Xunit;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
using System.Net.Http.Headers;
namespace Cart.Api.IntegrationTests;

public sealed class CartAuthorizationTests
{
    [Theory]
    [InlineData("GET", "/cart/items")]
    [InlineData("POST", "/cart/items")]
    [InlineData("DELETE", "/cart/items/2")]
    public async Task CartEndpoints_WithoutToken_ReturnUnauthorized(string method, string path)
    {
        await using var factory = new CartApiFactory();
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(new HttpMethod(method), path);

        if (HttpMethods.IsPost(method))
        {
            request.Content = JsonContent.Create(new
            {
                productId = 2,
                quantity = 1
            });
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
    [Fact]
    public async Task GetCart_WithExpiredToken_ReturnsUnauthorized()
    {
        await using var factory = new CartApiFactory();
        using var client = factory.CreateClient();

        var now = DateTime.UtcNow;

        var token = new JwtSecurityToken(
            issuer: CartApiFactory.TestIssuer,
            audience: CartApiFactory.TestAudience,
            claims:
            [
                new Claim("sub", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
            ],
            notBefore: now.AddMinutes(-10),
            expires: now.AddMinutes(-5),
            signingCredentials: new SigningCredentials(
                CartApiFactory.TestSigningKey,
                SecurityAlgorithms.HmacSha256));

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/cart/items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetCart_WithValidTokenButInvalidCustomerId_ReturnsForbidden()
    {
        await using var factory = new CartApiFactory();
        using var client = factory.CreateClient();

        var now = DateTime.UtcNow;

        var token = new JwtSecurityToken(
            issuer: CartApiFactory.TestIssuer,
            audience: CartApiFactory.TestAudience,
            claims:
            [
                new Claim("sub", "not-a-guid")
            ],
            notBefore: now.AddMinutes(-1),
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                CartApiFactory.TestSigningKey,
                SecurityAlgorithms.HmacSha256));

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/cart/items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetCart_WithWrongAudience_ReturnsUnauthorized()
    {
        await using var factory = new CartApiFactory();
        using var client = factory.CreateClient();

        var now = DateTime.UtcNow;

        var token = new JwtSecurityToken(
            issuer: CartApiFactory.TestIssuer,
            audience: "payments-api",
            claims:
            [
                new Claim("sub", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
            ],
            notBefore: now.AddMinutes(-1),
            expires: now.AddMinutes(5),
            signingCredentials: new SigningCredentials(
                CartApiFactory.TestSigningKey,
                SecurityAlgorithms.HmacSha256));

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/cart/items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetCart_WithWrongSigningKey_ReturnsUnauthorized()
    {
        await using var factory = new CartApiFactory();
        using var client = factory.CreateClient();

        var now = DateTime.UtcNow;

        var untrustedKey = new SymmetricSecurityKey(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var token = new JwtSecurityToken(
           issuer: CartApiFactory.TestIssuer,
           audience: CartApiFactory.TestAudience,
           claims:
           [
               new Claim("sub", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
           ],
           notBefore: now.AddMinutes(-1),
           expires: now.AddMinutes(5),
           signingCredentials: new SigningCredentials(
               untrustedKey,
               SecurityAlgorithms.HmacSha256));

        var accessToken = new JwtSecurityTokenHandler().WriteToken(token);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/cart/items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

}
