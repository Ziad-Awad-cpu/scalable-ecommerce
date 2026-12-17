using OpenTelemetry.Resources;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));


// Connect to OpenTelmetry
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource =>
        resource.AddService("gateway-api"))
    .WithTracing(tracing => tracing
        .AddSource("Yarp.ReverseProxy")
        .AddAspNetCoreInstrumentation() // captures requests entering Orders from Postman
        .AddHttpClientInstrumentation() 
        .AddOtlpExporter(options =>
        {
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.Endpoint =
                new Uri("http://localhost:4318/v1/traces");
        }));
}

var app = builder.Build();

app.MapReverseProxy();

app.Run();