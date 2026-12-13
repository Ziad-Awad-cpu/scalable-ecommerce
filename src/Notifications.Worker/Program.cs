using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Notifications.Worker;
using Notifications.Worker.Data;
using Notifications.Worker.Services;
using Notifications.Worker.Workers;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddHostedService<Worker>();

builder.Services.AddDbContext<NotificationsDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("Notifications")
        ?? throw new InvalidOperationException(
            "ConnectionStrings:Notifications is missing.")));
builder.Services.AddScoped<OrderCancelledHandler>();

builder.Services.AddHttpClient<IEmailSender, ResendEmailSender>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddScoped<NotificationDeliveryProcessor>();

builder.Services.AddHostedService<NotificationSenderWorker>();

builder.Services.AddScoped<NotificationDeliveryReviewService>();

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