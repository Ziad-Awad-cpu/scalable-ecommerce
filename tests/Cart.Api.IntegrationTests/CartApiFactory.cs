using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using System.Security.Cryptography;
using static System.Net.WebRequestMethods;
namespace Cart.Api.IntegrationTests;

public sealed class CartApiFactory(string? connectionString = null)
    : WebApplicationFactory<Program>
{
    public const string TestIssuer = "https://cart-tests.invalid";
    public const string TestAudience = "cart-api";
    public static readonly SymmetricSecurityKey TestSigningKey =
    new(RandomNumberGenerator.GetBytes(32));
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting(
            "ConnectionStrings:Cart",
            connectionString ??
            "Host=localhost;Port=1;Database=unused;Username=unused;Password=unused");

        builder.ConfigureTestServices(services =>
        {

            services.AddHttpClient("Catalog")
                .ConfigurePrimaryHttpMessageHandler(
                 () => new StubCatalogHandler());

            services.Configure<JwtBearerOptions>(
                JwtBearerDefaults.AuthenticationScheme,
                options =>
                {
                    


                    var configuration = new OpenIdConnectConfiguration
                    {
                        Issuer = TestIssuer
                    };

                    configuration.SigningKeys.Add(TestSigningKey);
                    options.Configuration = configuration;

                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = TestIssuer,
                        ValidateAudience = true,
                        ValidAudience = TestAudience,
                        ValidateLifetime = true,
                        RequireExpirationTime = true,
                        RequireSignedTokens = true,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = TestSigningKey,
                        ClockSkew = TimeSpan.Zero
                    };
                });
        });
    }
}