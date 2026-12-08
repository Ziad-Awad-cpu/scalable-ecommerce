using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Orders.Api.Workers;

namespace Orders.Api.IntegrationTests;

public sealed class OrdersApiFactory(string? connectionString = null)
    : WebApplicationFactory<Program>
{
    public CancellationDependencyHandler PaymentsHandler { get; } = new();
    public CancellationDependencyHandler InventoryHandler { get; } = new();
    public const string TestIssuer = "https://orders-tests.invalid";
    public const string TestAudience = "orders-api";
    public static readonly SymmetricSecurityKey TestSigningKey =
        new(RandomNumberGenerator.GetBytes(32));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("Authentication:TokenEndpoint",
            "https://identity-tests.invalid/token");

        builder.UseSetting("Authentication:ClientId", "orders-service");

        builder.UseSetting("Authentication:ClientSecret", "test-only-secret");

        builder.UseSetting(
            "ConnectionStrings:Orders",
            connectionString ??
            "Host=localhost;Port=1;Database=unused;Username=unused;Password=unused");

        builder.ConfigureTestServices(services =>
        {
            var workers = services.Where(descriptor =>
                descriptor.ServiceType == typeof(IHostedService) &&
                (descriptor.ImplementationType == typeof(PendingStockWorker) ||
                 descriptor.ImplementationType == typeof(PendingCancellationWorker ) ||
                  descriptor.ImplementationType == typeof(OutboxPublisherWorker)))
                .ToList();

            foreach (var worker in workers)
            {
                services.Remove(worker);
            }

            services.AddHttpClient("Payments")
                .ConfigurePrimaryHttpMessageHandler(() => PaymentsHandler);

            services.AddHttpClient("Inventory")
                .ConfigurePrimaryHttpMessageHandler(() => InventoryHandler);

            services.AddHttpClient("Keycloak")
                .ConfigurePrimaryHttpMessageHandler(() => new StubKeycloakHandler());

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