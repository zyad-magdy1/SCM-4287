using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Scm4287.Contracts;
using System.Net.WebSockets;
using System.Text.Json;

var builder=WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["Orders:Address"] ?? builder.Configuration["urls"] ?? "http://0.0.0.0:8000");
var secret=Environment.GetEnvironmentVariable("JWT_SECRET") ?? throw new Exception("Set JWT_SECRET (at least 32 characters)");
if(Encoding.UTF8.GetByteCount(secret)<32) throw new Exception("JWT_SECRET must be at least 32 bytes");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o=>o.TokenValidationParameters=new TokenValidationParameters { ValidateIssuer=true,ValidIssuer="scm-4287",ValidateAudience=true,ValidAudience="scm-4287",ValidateIssuerSigningKey=true,IssuerSigningKey=new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),ValidateLifetime=true,ClockSkew=TimeSpan.FromSeconds(10) });
builder.Services.AddAuthorization();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddValidation();
builder.Services.AddSwaggerGen(options => options.OperationFilter<OrderExamplesOperationFilter>());
var app=builder.Build(); app.UseWebSockets(); app.UseDefaultFiles(); app.UseStaticFiles(); app.UseAuthentication(); app.UseAuthorization(); app.UseSwagger(); app.UseSwaggerUI();
var channel=GrpcChannel.ForAddress(Environment.GetEnvironmentVariable("INVENTORY_URL")??"http://localhost:50051");
var inventory=new InventoryApi.InventoryApiClient(channel);
var orders=new ConcurrentDictionary<string,OrderResponse>(); var gate=new SemaphoreSlim(1,1);
var sockets=new ConcurrentDictionary<WebSocket,string>();
async Task<StockReply> Adjust(string resourceId, int delta, string operationId, CancellationToken cancellationToken = default)
{
    var request = new AdjustRequest { ResourceId = resourceId, Delta = delta, OperationId = operationId };
    try
    {
        return await inventory.AdjustAsync(
            request,
            deadline: DateTime.UtcNow.AddSeconds(2),
            cancellationToken: cancellationToken);
    }
    catch (RpcException exception) when (exception.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Unavailable)
    {
        return await inventory.AdjustAsync(
            request,
            deadline: DateTime.UtcNow.AddSeconds(2),
            cancellationToken: cancellationToken);
    }
}

async Task<StockReply> GetAvailability(string resourceId, CancellationToken cancellationToken = default) =>
    await inventory.GetAvailabilityAsync(
        new AvailabilityRequest { ResourceId = resourceId },
        deadline: DateTime.UtcNow.AddSeconds(2),
        cancellationToken: cancellationToken);
async Task Publish(string rid,string action,int remaining)
{
    var data=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {resourceId=rid,action,remaining}));
    foreach(var pair in sockets.ToArray()) if(pair.Value==rid && pair.Key.State==WebSocketState.Open)
    { try { await pair.Key.SendAsync(data,WebSocketMessageType.Text,true,CancellationToken.None); } catch { sockets.TryRemove(pair.Key,out _); } }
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
app.MapGet("/health",()=>Results.Ok(new {status="ok"}));
app.MapGet("/availability/{rid}",async (string rid)=>{try {return Results.Ok(await GetAvailability(rid));}catch(RpcException e){return Failure(e);}}).RequireAuthorization();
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

        await Publish(input.ResourceId, "created", stock.Remaining);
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
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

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
    .ProducesProblem(StatusCodes.Status404NotFound);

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

        if (oldOrder.ResourceId == input.ResourceId && oldOrder.Quantity == input.Quantity)
        {
            return Results.Ok(oldOrder);
        }

        StockReply updatedStock;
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
                var releasedStock = await Adjust(
                    oldOrder.ResourceId,
                    oldOrder.Quantity,
                    $"move-release:{id}:{input.ResourceId}:{input.Quantity}",
                    cancellationToken);
                await Publish(oldOrder.ResourceId, "released", releasedStock.Remaining);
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
        await Publish(input.ResourceId, "updated", updatedStock.Remaining);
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
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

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
        await Publish(order.ResourceId, "cancelled", stock.Remaining);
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
    .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
app.MapGet("/soap/wsdl",()=>Results.Text(System.IO.File.ReadAllText("inventory.wsdl"),"text/xml"));
app.MapPost("/soap",async (HttpRequest req)=>
{
    const string env="http://schemas.xmlsoap.org/soap/envelope/";
    XNamespace soap=env;XNamespace inv="urn:scm4287:inventory";
    try {
        var doc=XDocument.Load(req.Body);var rid=doc.Descendants(inv+"resourceId").FirstOrDefault()?.Value;
        if(string.IsNullOrWhiteSpace(rid))throw new ArgumentException("resourceId required");
        var s=await GetAvailability(rid);
        var xml=new XDocument(new XElement(soap+"Envelope",new XAttribute(XNamespace.Xmlns+"soap",env),new XElement(soap+"Body",new XElement(inv+"GetAvailabilityResponse",new XElement(inv+"resourceId",rid),new XElement(inv+"remaining",s.Remaining)))));
        return Results.Text(xml.ToString(),"text/xml");
    }catch(Exception e) when(e is RpcException or System.Xml.XmlException or ArgumentException) {
        var xml=new XDocument(new XElement(soap+"Envelope",new XAttribute(XNamespace.Xmlns+"soap",env),new XElement(soap+"Body",new XElement(soap+"Fault",new XElement("faultcode","soap:Client"),new XElement("faultstring",e.Message)))));
        return Results.Text(xml.ToString(),"text/xml",statusCode:500);
    }
});
app.Map("/ws",async (HttpContext ctx)=>
{
    if(!ctx.WebSockets.IsWebSocketRequest){ctx.Response.StatusCode=400;return;}
    var token=ctx.Request.Query["token"].ToString();
    try {var principal=new JwtSecurityTokenHandler().ValidateToken(token,new TokenValidationParameters{ValidateIssuer=true,ValidIssuer="scm-4287",ValidateAudience=true,ValidAudience="scm-4287",ValidateIssuerSigningKey=true,IssuerSigningKey=new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),ValidateLifetime=true},out _);if(principal.Identity?.IsAuthenticated!=true)throw new Exception();}
    catch{ctx.Response.StatusCode=401;return;}
    using var ws=await ctx.WebSockets.AcceptWebSocketAsync();var buffer=new byte[4096];
    try {while(ws.State==WebSocketState.Open){var r=await ws.ReceiveAsync(buffer,CancellationToken.None);if(r.MessageType==WebSocketMessageType.Close)break;try {using var j=JsonDocument.Parse(buffer.AsMemory(0,r.Count));var rid=j.RootElement.GetProperty("resourceId").GetString();if(rid!=null){await GetAvailability(rid,ctx.RequestAborted);sockets[ws]=rid;var ack=Encoding.UTF8.GetBytes("subscribed:"+rid);await ws.SendAsync(ack,WebSocketMessageType.Text,true,CancellationToken.None);}}catch(Exception){var msg=Encoding.UTF8.GetBytes("invalid subscription");await ws.SendAsync(msg,WebSocketMessageType.Text,true,CancellationToken.None);}}}
    finally{sockets.TryRemove(ws,out _);}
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
