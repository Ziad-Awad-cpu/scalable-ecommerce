using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Payments.Api.Workers;
using System.Security.Cryptography;


namespace Payments.Api.IntegrationTests;

public sealed class PaymentsApiFactory(
    string? connectionString = null,
    Guid? orderId = null,
    Guid? customerId = null)
    : WebApplicationFactory<Program>
{
    public const string TestIssuer = "https://payments-tests.invalid";
    public const string TestAudience = "payments-api";
    public static readonly SymmetricSecurityKey TestSigningKey =
    new(RandomNumberGenerator.GetBytes(32));
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.UseSetting("Authentication:TokenEndpoint",
            "https://identity-tests.invalid/token");

        builder.UseSetting("Authentication:ClientId", "payments-service");

        builder.UseSetting("Authentication:ClientSecret", "test-only-secret");

        builder.UseSetting(
            "ConnectionStrings:Payments",
            connectionString ??
            "Host=localhost;Port=1;Database=unused;Username=unused;Password=unused");

        // Test Only Setting
        builder.UseSetting("SimulatedPayments:Outcome", "Succeeded");

        builder.ConfigureTestServices(services =>
        {

            var workers = services.Where(descriptor =>
                descriptor.ServiceType == typeof(IHostedService) &&
                (descriptor.ImplementationType == typeof(PendingPaymentWorker) ||
                 descriptor.ImplementationType == typeof(OrderPaymentNotificationWorker)))
                .ToList();

            foreach (var worker in workers)
            {
                services.Remove(worker);
            }

            services.AddHttpClient("Keycloak")
            .ConfigurePrimaryHttpMessageHandler(
            () => new StubKeycloakHandler());

            if (orderId.HasValue && customerId.HasValue)
            {
                services.AddHttpClient("Orders")
                    .ConfigurePrimaryHttpMessageHandler(
                        () => new StubOrdersHandler(orderId.Value, customerId.Value));
            }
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