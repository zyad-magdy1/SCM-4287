using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using CoreWCF;
using CoreWCF.Configuration;
using CoreWCF.Description;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.OpenApi.Models;
using Microsoft.IdentityModel.Tokens;
using Scm4287.Contracts;
using System.Net.WebSockets;
using System.Text.Json;

var builder=WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["Orders:Address"] ?? builder.Configuration["urls"] ?? "http://0.0.0.0:8000");
var secret=Environment.GetEnvironmentVariable("JWT_SECRET") ?? throw new InvalidOperationException("Set JWT_SECRET (at least 32 bytes).");
if(Encoding.UTF8.GetByteCount(secret)<32) throw new InvalidOperationException("JWT_SECRET must be at least 32 bytes.");
var tokenValidationParameters = new TokenValidationParameters
{
    ValidateIssuer = true,
    ValidIssuer = "scm-4287",
    ValidateAudience = true,
    ValidAudience = "scm-4287",
    ValidateIssuerSigningKey = true,
    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
    ValidateLifetime = true,
    RequireExpirationTime = true,
    RequireSignedTokens = true,
    ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
    RoleClaimType = ClaimTypes.Role,
    ClockSkew = TimeSpan.FromSeconds(10)
};
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options => options.TokenValidationParameters = tokenValidationParameters);
builder.Services.AddAuthorization(options =>
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("admin")));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddValidation();
builder.Services.AddSwaggerGen(options =>
{
    options.OperationFilter<OrderExamplesOperationFilter>();
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Enter a signed JWT as: Bearer {token}",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme
        {
            Reference = new OpenApiReference
            {
                Type = ReferenceType.SecurityScheme,
                Id = "Bearer"
            }
        }] = Array.Empty<string>()
    });
});
var channel=GrpcChannel.ForAddress(Environment.GetEnvironmentVariable("INVENTORY_URL")??"http://localhost:50051");
var inventory=new InventoryApi.InventoryApiClient(channel);
builder.Services.AddSingleton(channel);
builder.Services.AddSingleton(inventory);
builder.Services.AddServiceModelServices();
builder.Services.AddServiceModelMetadata();
builder.Services.AddSingleton<AvailabilitySoapService>();
builder.Services.AddSingleton<IServiceBehavior, UseRequestHeadersForMetadataAddressBehavior>();
var app=builder.Build(); app.UseWebSockets(); app.UseDefaultFiles(); app.UseStaticFiles(); app.UseAuthentication(); app.UseAuthorization(); app.UseSwagger(); app.UseSwaggerUI();
var metadata = app.Services.GetRequiredService<ServiceMetadataBehavior>();
metadata.HttpGetEnabled = true;
metadata.HttpsGetEnabled = false;
app.UseServiceModel(serviceBuilder =>
{
    serviceBuilder.AddService<AvailabilitySoapService>();
    serviceBuilder.AddServiceEndpoint<AvailabilitySoapService, IAvailabilitySoapService>(
        new BasicHttpBinding(),
        "/soap");
});
var orders=new ConcurrentDictionary<string,OrderResponse>(); var gate=new SemaphoreSlim(1,1);
var sockets=new ConcurrentDictionary<WebSocket,WebSocketSubscriber>();
async Task<StockReply> Adjust(string resourceId, int delta, string operationId, CancellationToken cancellationToken = default)
{
    var deadline = DateTime.UtcNow.AddSeconds(2);
    var request = new AdjustRequest
    {
        ResourceId = resourceId,
        Delta = delta,
        OperationId = operationId,
        CommitDeadlineUnixMs = new DateTimeOffset(deadline).ToUnixTimeMilliseconds()
    };
    try
    {
        return await inventory.AdjustAsync(
            request,
            deadline: deadline,
            cancellationToken: cancellationToken);
    }
    catch (RpcException exception) when (exception.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unavailable)
    {
        var retryDeadline = DateTime.UtcNow.AddSeconds(2);
        try
        {
            return await inventory.AdjustAsync(
                request,
                deadline: retryDeadline,
                cancellationToken: cancellationToken);
        }
        catch (RpcException retryException) when (retryException.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unavailable)
        {
            var remaining = retryDeadline - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining);
            }

            throw;
        }
    }
}

async Task<StockReply> GetAvailability(string resourceId, CancellationToken cancellationToken = default) =>
    await inventory.GetAvailabilityAsync(
        new AvailabilityRequest { ResourceId = resourceId },
        deadline: DateTime.UtcNow.AddSeconds(2),
        cancellationToken: cancellationToken);
async Task ResetInventory(CancellationToken cancellationToken)
{
    var request = new ResetRequest();
    try
    {
        await inventory.ResetAsync(
            request,
            deadline: DateTime.UtcNow.AddSeconds(2),
            cancellationToken: cancellationToken);
    }
    catch (RpcException exception) when (exception.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unavailable)
    {
        await inventory.ResetAsync(
            request,
            deadline: DateTime.UtcNow.AddSeconds(2),
            cancellationToken: cancellationToken);
    }
}
async Task SendSocketMessage(WebSocketSubscriber subscriber, object message, CancellationToken cancellationToken)
{
    var data = JsonSerializer.SerializeToUtf8Bytes(message);
    await subscriber.SendLock.WaitAsync(cancellationToken);
    try
    {
        if (subscriber.Socket.State == WebSocketState.Open)
        {
            await subscriber.Socket.SendAsync(data, WebSocketMessageType.Text, true, cancellationToken);
        }
    }
    finally
    {
        subscriber.SendLock.Release();
    }
}

async Task Publish(string transactionId, string resourceId, string eventType, int remainingCapacity)
{
    var message = new { transactionId, resourceId, eventType, remainingCapacity };
    foreach (var subscriber in sockets.Values)
    {
        if (subscriber.ResourceId != resourceId || subscriber.Socket.State != WebSocketState.Open)
        {
            continue;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendSocketMessage(subscriber, message, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            app.Logger.LogWarning(exception, "Removing a disconnected WebSocket subscriber for resource {ResourceId}.", resourceId);
            sockets.TryRemove(subscriber.Socket, out _);
        }
    }
}
IResult Failure(RpcException exception)
{
    var statusCode = exception.StatusCode switch
    {
        StatusCode.NotFound => StatusCodes.Status404NotFound,
        StatusCode.InvalidArgument => StatusCodes.Status400BadRequest,
        StatusCode.FailedPrecondition or StatusCode.AlreadyExists => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status503ServiceUnavailable
    };

    return Results.Problem(statusCode: statusCode, detail: exception.Status.Detail);
}
app.MapGet("/health", () => Results.Ok(new { status = "ok" }))
    .Produces(StatusCodes.Status200OK)
    .Produces(StatusCodes.Status401Unauthorized)
    .RequireAuthorization();
app.MapGet("/availability/{rid}", async (string rid, CancellationToken cancellationToken) =>
{
    try
    {
        return Results.Ok(await GetAvailability(rid, cancellationToken));
    }
    catch (RpcException exception)
    {
        return Failure(exception);
    }
})
    .Produces(StatusCodes.Status200OK)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
    .Produces(StatusCodes.Status401Unauthorized)
    .RequireAuthorization();
app.MapPost("/api/orders", async Task<IResult> (CreateOrderRequest input, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(input.ResourceId))
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [nameof(input.ResourceId)] = ["ResourceId is required."]
        });
    }

    await gate.WaitAsync(cancellationToken);
    try
    {
        var id = Guid.NewGuid().ToString("D");
        StockReply stock;
        try
        {
            stock = await Adjust(input.ResourceId, -input.Quantity, $"create:{id}", cancellationToken);
        }
        catch (RpcException exception)
        {
            return Failure(exception);
        }

        var order = new OrderResponse(id, input.ResourceId, input.Quantity, "active");
        if (!orders.TryAdd(id, order))
        {
            try
            {
                await Adjust(input.ResourceId, input.Quantity, $"compensate:create:{id}", cancellationToken);
            }
            catch (RpcException compensationException)
            {
                app.Logger.LogError(compensationException, "Failed to compensate stock for order {OrderId}.", id);
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Stock compensation failed",
                    detail: "The order was not saved; inventory requires reconciliation.");
            }

            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Conflict",
                detail: "An order with this ID already exists.");
        }

        await Publish(id, input.ResourceId, "created", stock.Remaining);
        return Results.Created($"/api/orders/{id}", order);
    }
    finally
    {
        gate.Release();
    }
})
    .WithName("CreateOrder")
    .WithSummary("Create an order")
    .WithDescription("Adjusts inventory through InventoryService and returns the created order.")
    .Produces<OrderResponse>(StatusCodes.Status201Created)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
    .Produces(StatusCodes.Status401Unauthorized)
    .RequireAuthorization();

app.MapGet("/api/orders/{id}", IResult (string id) =>
{
    return orders.TryGetValue(id, out var order)
        ? Results.Ok(order)
        : Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Order not found",
            detail: "No order exists with the supplied ID.");
})
    .WithName("GetOrderById")
    .WithSummary("Get an order by ID")
    .WithDescription("Returns the order, including its current active or cancelled status.")
    .Produces<OrderResponse>(StatusCodes.Status200OK)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .Produces(StatusCodes.Status401Unauthorized)
    .RequireAuthorization();

app.MapPut("/api/orders/{id}", async Task<IResult> (string id, UpdateOrderRequest input, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(input.ResourceId))
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [nameof(input.ResourceId)] = ["ResourceId is required."]
        });
    }

    await gate.WaitAsync(cancellationToken);
    try
    {
        if (!orders.TryGetValue(id, out var oldOrder))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Order not found",
                detail: "No order exists with the supplied ID.");
        }

        if (oldOrder.Status != "active")
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Conflict",
                detail: "A cancelled order cannot be updated.");
        }

        var transactionId = Guid.NewGuid().ToString("D");
        if (oldOrder.ResourceId == input.ResourceId && oldOrder.Quantity == input.Quantity)
        {
            StockReply currentStock;
            try
            {
                currentStock = await GetAvailability(input.ResourceId, cancellationToken);
            }
            catch (RpcException exception)
            {
                return Failure(exception);
            }

            await Publish(transactionId, input.ResourceId, "updated", currentStock.Remaining);
            return Results.Ok(oldOrder);
        }

        StockReply updatedStock;
        StockReply? releasedStock = null;
        if (oldOrder.ResourceId == input.ResourceId)
        {
            try
            {
                updatedStock = await Adjust(
                    input.ResourceId,
                    oldOrder.Quantity - input.Quantity,
                    $"update:{id}:{input.ResourceId}:{input.Quantity}",
                    cancellationToken);
            }
            catch (RpcException exception)
            {
                return Failure(exception);
            }
        }
        else
        {
            var reserveOperationId = $"move-reserve:{id}:{input.ResourceId}:{input.Quantity}";
            try
            {
                updatedStock = await Adjust(
                    input.ResourceId,
                    -input.Quantity,
                    reserveOperationId,
                    cancellationToken);
            }
            catch (RpcException exception)
            {
                return Failure(exception);
            }

            try
            {
                releasedStock = await Adjust(
                    oldOrder.ResourceId,
                    oldOrder.Quantity,
                    $"move-release:{id}:{input.ResourceId}:{input.Quantity}",
                    cancellationToken);
            }
            catch (RpcException exception)
            {
                try
                {
                    await Adjust(
                        input.ResourceId,
                        input.Quantity,
                        $"compensate:{reserveOperationId}",
                        cancellationToken);
                }
                catch (RpcException compensationException)
                {
                    app.Logger.LogError(
                        compensationException,
                        "Failed to restore inventory after update of order {OrderId} failed.",
                        id);
                    return Results.Problem(
                        statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Stock compensation failed",
                        detail: "The order was not updated; inventory requires reconciliation.");
                }

                return Failure(exception);
            }
        }

        var updatedOrder = new OrderResponse(id, input.ResourceId, input.Quantity, "active");
        orders[id] = updatedOrder;
        if (releasedStock is not null)
        {
            await Publish(transactionId, oldOrder.ResourceId, "updated", releasedStock.Remaining);
        }

        await Publish(transactionId, input.ResourceId, "updated", updatedStock.Remaining);
        return Results.Ok(updatedOrder);
    }
    finally
    {
        gate.Release();
    }
})
    .WithName("UpdateOrder")
    .WithSummary("Update an order")
    .WithDescription("Adjusts inventory before saving the updated order; compensates the new resource if the old resource cannot be released.")
    .Produces<OrderResponse>(StatusCodes.Status200OK)
    .ProducesValidationProblem(StatusCodes.Status400BadRequest)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
    .Produces(StatusCodes.Status401Unauthorized)
    .Produces(StatusCodes.Status403Forbidden)
    .RequireAuthorization("AdminOnly");

app.MapDelete("/api/orders/{id}", async Task<IResult> (string id, CancellationToken cancellationToken) =>
{
    await gate.WaitAsync(cancellationToken);
    try
    {
        if (!orders.TryGetValue(id, out var order))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Order not found",
                detail: "No order exists with the supplied ID.");
        }

        if (order.Status != "active")
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Conflict",
                detail: "The order has already been cancelled.");
        }

        StockReply stock;
        try
        {
            stock = await Adjust(order.ResourceId, order.Quantity, $"cancel:{id}", cancellationToken);
        }
        catch (RpcException exception)
        {
            return Failure(exception);
        }

        var cancelledOrder = order with { Status = "cancelled" };
        orders[id] = cancelledOrder;
        await Publish(Guid.NewGuid().ToString("D"), order.ResourceId, "cancelled", stock.Remaining);
        return Results.NoContent();
    }
    finally
    {
        gate.Release();
    }
})
    .WithName("DeleteOrder")
    .WithSummary("Cancel an order")
    .WithDescription("Releases the order's inventory once and returns no content.")
    .Produces(StatusCodes.Status204NoContent)
    .ProducesProblem(StatusCodes.Status404NotFound)
    .ProducesProblem(StatusCodes.Status409Conflict)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
    .Produces(StatusCodes.Status401Unauthorized)
    .Produces(StatusCodes.Status403Forbidden)
    .RequireAuthorization("AdminOnly");

app.MapPost("/api/reset", async Task<IResult> (CancellationToken cancellationToken) =>
{
    await gate.WaitAsync(cancellationToken);
    try
    {
        try
        {
            await ResetInventory(cancellationToken);
        }
        catch (RpcException exception)
        {
            return Failure(exception);
        }

        orders.Clear();
        return Results.NoContent();
    }
    finally
    {
        gate.Release();
    }
})
    .WithName("ResetInventoryAndOrders")
    .WithSummary("Reset inventory and clear all orders")
    .Produces(StatusCodes.Status204NoContent)
    .Produces(StatusCodes.Status401Unauthorized)
    .Produces(StatusCodes.Status403Forbidden)
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
    .RequireAuthorization("AdminOnly");

app.MapGet("/soap/wsdl", () => Results.Redirect("/soap?wsdl")).ExcludeFromDescription();
app.Map("/ws", async (HttpContext ctx) =>
{
    if (!ctx.WebSockets.IsWebSocketRequest)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (ctx.User.Identity?.IsAuthenticated != true)
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
    var subscriber = new WebSocketSubscriber(socket);
    sockets.TryAdd(socket, subscriber);
    var buffer = new byte[1024];

    try
    {
        while (socket.State == WebSocketState.Open)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult receiveResult;
            var messageTooLarge = false;

            do
            {
                receiveResult = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ctx.RequestAborted);
                if (receiveResult.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseOutputAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "Connection closed",
                        CancellationToken.None);
                    return;
                }

                if (message.Length + receiveResult.Count > 4096)
                {
                    messageTooLarge = true;
                }
                else if (!messageTooLarge)
                {
                    message.Write(buffer, 0, receiveResult.Count);
                }
            }
            while (!receiveResult.EndOfMessage);

            if (messageTooLarge)
            {
                await SendSocketMessage(
                    subscriber,
                    new { type = "error", message = "Subscription message is too large." },
                    ctx.RequestAborted);
                continue;
            }

            if (receiveResult.MessageType != WebSocketMessageType.Text)
            {
                await SendSocketMessage(
                    subscriber,
                    new { type = "error", message = "Subscription messages must be text JSON." },
                    ctx.RequestAborted);
                continue;
            }

            JsonDocument request;
            try
            {
                request = JsonDocument.Parse(message.ToArray());
            }
            catch (JsonException)
            {
                await SendSocketMessage(
                    subscriber,
                    new { type = "error", message = "Subscription message must contain valid JSON." },
                    ctx.RequestAborted);
                continue;
            }

            using (request)
            {
                var root = request.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("action", out var action)
                    || action.ValueKind != JsonValueKind.String
                    || action.GetString() != "subscribe")
                {
                    await SendSocketMessage(
                        subscriber,
                        new { type = "error", message = "Action must be 'subscribe'." },
                        ctx.RequestAborted);
                    continue;
                }

                if (!root.TryGetProperty("resourceId", out var resourceIdElement)
                    || resourceIdElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(resourceIdElement.GetString()))
                {
                    await SendSocketMessage(
                        subscriber,
                        new { type = "error", message = "A resourceId is required." },
                        ctx.RequestAborted);
                    continue;
                }

                var resourceId = resourceIdElement.GetString()!;
                try
                {
                    await GetAvailability(resourceId, ctx.RequestAborted);
                }
                catch (RpcException exception) when (exception.StatusCode == StatusCode.NotFound)
                {
                    await SendSocketMessage(
                        subscriber,
                        new { type = "error", message = "Unknown resourceId." },
                        ctx.RequestAborted);
                    continue;
                }
                catch (RpcException exception)
                {
                    app.Logger.LogWarning(exception, "Could not validate WebSocket subscription for {ResourceId}.", resourceId);
                    await SendSocketMessage(
                        subscriber,
                        new { type = "error", message = "InventoryService is unavailable." },
                        ctx.RequestAborted);
                    continue;
                }

                await subscriber.SendLock.WaitAsync(ctx.RequestAborted);
                try
                {
                    var acknowledgement = JsonSerializer.SerializeToUtf8Bytes(
                        new { type = "ack", action = "subscribe", resourceId });
                    await socket.SendAsync(
                        acknowledgement,
                        WebSocketMessageType.Text,
                        true,
                        ctx.RequestAborted);
                    subscriber.ResourceId = resourceId;
                }
                finally
                {
                    subscriber.SendLock.Release();
                }
            }
        }
    }
    finally
    {
        sockets.TryRemove(socket, out _);
    }
});
app.Run();

/// <summary>Payload for creating an order against an inventory resource.</summary>
public sealed record CreateOrderRequest
{
    [Required]
    [StringLength(32, MinimumLength = 1)]
    public required string ResourceId { get; init; }

    [Range(1, int.MaxValue)]
    public int Quantity { get; init; }
}

/// <summary>Payload for replacing an order's resource and quantity.</summary>
public sealed record UpdateOrderRequest
{
    [Required]
    [StringLength(32, MinimumLength = 1)]
    public required string ResourceId { get; init; }

    [Range(1, int.MaxValue)]
    public int Quantity { get; init; }
}

/// <summary>An order returned by the REST API.</summary>
public sealed record OrderResponse(string Id, string ResourceId, int Quantity, string Status);

internal sealed class WebSocketSubscriber(WebSocket socket)
{
    public WebSocket Socket { get; } = socket;
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    public volatile string? ResourceId;
}
