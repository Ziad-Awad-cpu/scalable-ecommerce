using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Notifications.Worker;
using Notifications.Worker.Data;
using Notifications.Worker.Services;
using Notifications.Worker.Workers;
using OpenTelemetry.Exporter;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();

builder.Services.AddDbContext<NotificationsDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("Notifications")
        ?? throw new InvalidOperationException(
            "ConnectionStrings:Notifications is missing.")));
builder.Services.AddScoped<OrderCancelledHandler>();

var mailpitBaseUrl = builder.Configuration["Mailpit:BaseUrl"];

if (builder.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(mailpitBaseUrl))
{
    builder.Services.AddHttpClient<IEmailSender, MailpitEmailSender>(client =>
    {
        client.BaseAddress = new Uri(mailpitBaseUrl, UriKind.Absolute);
        client.Timeout = TimeSpan.FromSeconds(10);
    });
}
else
{
    builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
    });
}

builder.Services.AddScoped<NotificationDeliveryProcessor>();

builder.Services.AddHostedService<NotificationSenderWorker>();

builder.Services.AddScoped<NotificationDeliveryReviewService>();

builder.Services.AddHttpClient("Keycloak", client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddSingleton<ServiceTokenProvider>();

builder.Services.AddHttpClient("KeycloakAdmin", client =>
{
    client.BaseAddress = new Uri(
        builder.Configuration["KeycloakAdmin:BaseUrl"]
        ?? throw new InvalidOperationException(
            "KeycloakAdmin:BaseUrl is missing."));

    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddScoped<ICustomerEmailResolver, KeycloakCustomerEmailResolver>();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource =>
            resource.AddService("notifications-worker"))
        .WithTracing(tracing => tracing
            .AddSource(
                NotificationDeliveryProcessor.ActivitySourceName,
                Notifications.Worker.Worker.ActivitySourceName)
            .AddHttpClientInstrumentation()
            .AddOtlpExporter(options =>
            {
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
                options.Endpoint =
                    new Uri("http://localhost:4318/v1/traces");
            }));
}


using var host = builder.Build();

var sendDeliveryIdRaw = host.Services.GetRequiredService<IConfiguration>()["SendDeliveryId"];

if (!string.IsNullOrWhiteSpace(sendDeliveryIdRaw))
{
    var environment = host.Services.GetRequiredService<IHostEnvironment>();
    if (!environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "SendDeliveryId is only allowed in Development environments.");
    }

    if (!Guid.TryParse(sendDeliveryIdRaw, out var deliveryId) || deliveryId == Guid.Empty)
    {
        throw new ArgumentException(
            $"SendDeliveryId '{sendDeliveryIdRaw}' must be a valid nonempty GUID.",
            nameof(sendDeliveryIdRaw));
    }

    await using var scope = host.Services.CreateAsyncScope();
    var processor = scope.ServiceProvider.GetRequiredService<NotificationDeliveryProcessor>();

    await processor.ProcessAsync(deliveryId, CancellationToken.None);

    Console.WriteLine($"Processed notification delivery {deliveryId} successfully.");
    return;
}

await host.RunAsync();