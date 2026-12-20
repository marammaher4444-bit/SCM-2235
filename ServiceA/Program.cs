using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CoreWCF;
using CoreWCF.Configuration;
using CoreWCF.Description;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using ServiceA.Services;
using ServiceA.Soap;
using ServiceB;

var builder = WebApplication.CreateBuilder(args);

// ---------------- JWT configuration (secret comes from the environment) ----------------
var jwtSecret = builder.Configuration["Jwt:Secret"]
    ?? Environment.GetEnvironmentVariable("Jwt__Secret");

if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
{
    throw new InvalidOperationException(
        "JWT Secret must be at least 32 characters.");
}

var jwtIssuer = builder.Configuration["Jwt:Issuer"];
var jwtAudience = builder.Configuration["Jwt:Audience"];

if (string.IsNullOrWhiteSpace(jwtIssuer) ||
    string.IsNullOrWhiteSpace(jwtAudience))
{
    throw new InvalidOperationException(
        "JWT Issuer and Audience must be configured.");
}

builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.IncludeErrorDetails = builder.Environment.IsDevelopment();

        // Keep claim names exactly as they appear in the token ("role", "name")
        options.MapInboundClaims = false;

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,

            ValidateAudience = true,
            ValidAudience = jwtAudience,

            ValidateLifetime = true,
            RequireExpirationTime = true,

            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtSecret)),

            NameClaimType = "name",
            RoleClaimType = "role",

            ClockSkew = TimeSpan.Zero
        };

        options.Events = new JwtBearerEvents
        {
            // Browsers cannot set headers on a WebSocket handshake,
            // so the token may also arrive as ?access_token= (only for /ws).
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];

                if (!string.IsNullOrEmpty(accessToken) &&
                    context.HttpContext.Request.Path.StartsWithSegments("/ws"))
                {
                    context.Token = accessToken;
                }

                return Task.CompletedTask;
            },

            OnAuthenticationFailed = context =>
            {
                if (builder.Environment.IsDevelopment())
                {
                    Console.WriteLine(
                        $"JWT Authentication Failed: {context.Exception.GetType().Name}");
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

// ---------------- gRPC client (address supplied at runtime) ----------------
builder.Services.AddGrpcClient<CloudCompute.CloudComputeClient>(options =>
{
    options.Address = new Uri(
        builder.Configuration["Grpc:Address"] ?? "http://localhost:5290");
});

// ---------------- SOAP ----------------
builder.Services.AddServiceModelServices();
builder.Services.AddServiceModelMetadata();

builder.Services.AddSingleton<AvailabilitySoapService>();
builder.Services.AddSingleton<ResourceWebSocketManager>();

var app = builder.Build();

var metadata = app.Services.GetRequiredService<ServiceMetadataBehavior>();
metadata.HttpGetEnabled = true; // WSDL at /Soap/Availability?wsdl

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi(); // /openapi/v1.json
}

app.UseAuthentication();
app.UseAuthorization();

app.UseWebSockets();

// ---------------- WebSocket ----------------
static async Task SendJsonAsync(WebSocket socket, object payload)
{
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));

    await socket.SendAsync(
        new ArraySegment<byte>(bytes),
        WebSocketMessageType.Text,
        true,
        CancellationToken.None);
}

static async Task RejectAsync(WebSocket socket, string message)
{
    // JSON validation error first, then close
    await SendJsonAsync(socket, new { type = "error", message });

    await socket.CloseAsync(
        WebSocketCloseStatus.InvalidPayloadData,
        message,
        CancellationToken.None);
}

app.Map("/ws", async context =>
{
    if (context.User.Identity?.IsAuthenticated != true)
    {
        context.Response.StatusCode = 401;
        return;
    }

    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();

    var buffer = new byte[4096];

    var received = await socket.ReceiveAsync(
        new ArraySegment<byte>(buffer),
        CancellationToken.None);

    if (received.MessageType != WebSocketMessageType.Text)
    {
        await RejectAsync(socket, "JSON text message required.");
        return;
    }

    string? resourceId;

    try
    {
        using var data = JsonDocument.Parse(
            Encoding.UTF8.GetString(buffer, 0, received.Count));

        if (data.RootElement.ValueKind != JsonValueKind.Object ||
            !data.RootElement.TryGetProperty("resourceId", out var idElement) ||
            idElement.ValueKind != JsonValueKind.String)
        {
            await RejectAsync(socket, "resourceId is required.");
            return;
        }

        resourceId = idElement.GetString();
    }
    catch (JsonException)
    {
        await RejectAsync(socket, "Invalid JSON.");
        return;
    }

    if (string.IsNullOrWhiteSpace(resourceId))
    {
        await RejectAsync(socket, "resourceId is required.");
        return;
    }

    var grpcClient = context.RequestServices
        .GetRequiredService<CloudCompute.CloudComputeClient>();

    try
    {
        await grpcClient.GetAvailabilityAsync(
            new AvailabilityRequest { ResourceId = resourceId });
    }
    catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
    {
        await RejectAsync(socket, "Invalid resource ID.");
        return;
    }
    catch (RpcException)
    {
        await RejectAsync(socket, "Availability service unavailable.");
        return;
    }

    var manager = context.RequestServices
        .GetRequiredService<ResourceWebSocketManager>();

    manager.Subscribe(resourceId, socket);

    try
    {
        await SendJsonAsync(socket, new
        {
            type = "subscribed",
            resourceId
        });

        while (socket.State == WebSocketState.Open)
        {
            received = await socket.ReceiveAsync(
                new ArraySegment<byte>(buffer),
                CancellationToken.None);

            if (received.MessageType == WebSocketMessageType.Close)
                break;
        }
    }
    catch (WebSocketException)
    {
        // client disconnected abruptly
    }
    finally
    {
        manager.Unsubscribe(resourceId, socket);

        if (socket.State == WebSocketState.CloseReceived)
        {
            await socket.CloseOutputAsync(
                WebSocketCloseStatus.NormalClosure,
                "Connection closed",
                CancellationToken.None);
        }
    }
});

// ---------------- SOAP endpoint (internal; reach it with kubectl port-forward) ----------------
app.UseServiceModel(serviceBuilder =>
{
    serviceBuilder.AddService<AvailabilitySoapService>();

    serviceBuilder.AddServiceEndpoint<
        AvailabilitySoapService,
        IAvailabilitySoap
    >(
        new BasicHttpBinding(),
        "/Soap/Availability");
});

// All REST controller endpoints require a valid JWT
app.MapControllers().RequireAuthorization();

app.Run();
