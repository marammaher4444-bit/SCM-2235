using Microsoft.AspNetCore.Server.Kestrel.Core;
using ServiceB.Services;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(5290, listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http2;
    });
});

builder.Services.AddGrpc();

// Keep one shared instance so credits and reservations persist between requests.
builder.Services.AddSingleton<CloudComputeService>();

var app = builder.Build();

app.MapGrpcService<CloudComputeService>();

app.MapGet("/", () => "SCM-2235 Compute Credits gRPC Service is running.");

app.Run();
