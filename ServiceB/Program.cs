
using Microsoft.AspNetCore.Server.Kestrel.Core;
using ServiceB.Services;

var builder = WebApplication.CreateBuilder(args);

// Configure gRPC to use HTTP/2 on port 5290
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(5290, listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http2;
    });
});

// Register gRPC services
builder.Services.AddGrpc();

// Register Cloud Compute Service
builder.Services.AddSingleton<CloudComputeService>();

var app = builder.Build();

// Map gRPC endpoint
app.MapGrpcService<CloudComputeService>();

// Health check endpoint
app.MapGet("/", () =>
    "Cloud Compute Service is running.");

app.Run();
