using System.Collections.Concurrent;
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
builder.Services.AddAuthorization(); builder.Services.AddEndpointsApiExplorer(); builder.Services.AddSwaggerGen();
var app=builder.Build(); app.UseWebSockets(); app.UseDefaultFiles(); app.UseStaticFiles(); app.UseAuthentication(); app.UseAuthorization(); app.UseSwagger(); app.UseSwaggerUI();
var channel=GrpcChannel.ForAddress(Environment.GetEnvironmentVariable("INVENTORY_URL")??"http://localhost:50051");
var inventory=new InventoryApi.InventoryApiClient(channel);
var orders=new ConcurrentDictionary<string,Order>(); var gate=new SemaphoreSlim(1,1);
var sockets=new ConcurrentDictionary<WebSocket,string>();
async Task<StockReply> Adjust(string rid,int delta,string op) => await inventory.AdjustAsync(new AdjustRequest{ResourceId=rid,Delta=delta,OperationId=op});
async Task Publish(string rid,string action,int remaining)
{
    var data=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {resourceId=rid,action,remaining}));
    foreach(var pair in sockets.ToArray()) if(pair.Value==rid && pair.Key.State==WebSocketState.Open)
    { try { await pair.Key.SendAsync(data,WebSocketMessageType.Text,true,CancellationToken.None); } catch { sockets.TryRemove(pair.Key,out _); } }
}
IResult Failure(RpcException e) => Results.Problem(e.Status.Detail,statusCode:e.StatusCode switch { StatusCode.NotFound=>404,StatusCode.InvalidArgument=>400,StatusCode.FailedPrecondition=>409,StatusCode.AlreadyExists=>409,_=>503 });
app.MapGet("/health",()=>Results.Ok(new {status="ok"}));
app.MapGet("/availability/{rid}",async (string rid)=>{try {return Results.Ok(await inventory.GetAvailabilityAsync(new AvailabilityRequest{ResourceId=rid}));}catch(RpcException e){return Failure(e);}}).RequireAuthorization();
app.MapPost("/orders",async (OrderInput input)=>
{
    if(input.Quantity<=0) return Results.BadRequest("Quantity must be positive");
    await gate.WaitAsync(); try {
        var id=Guid.NewGuid().ToString();
        try {var s=await Adjust(input.ResourceId,-input.Quantity,"create:"+id); var order=new Order(id,input.ResourceId,input.Quantity,"active");orders[id]=order;await Publish(input.ResourceId,"created",s.Remaining);return Results.Created("/orders/"+id,order);}
        catch(RpcException e){return Failure(e);}
    }finally{gate.Release();}
}).RequireAuthorization();
app.MapGet("/orders/{id}",(string id)=>orders.TryGetValue(id,out var o)?Results.Ok(o):Results.NotFound()).RequireAuthorization();
app.MapPut("/orders/{id}",async (string id,OrderInput input)=>
{
    if(input.Quantity<=0)return Results.BadRequest("Quantity must be positive");
    await gate.WaitAsync();try {
        if(!orders.TryGetValue(id,out var old)||old.Status!="active")return Results.NotFound();
        try {
            StockReply updated;
            if(old.ResourceId==input.ResourceId) {
                var delta=old.Quantity-input.Quantity;
                updated=delta==0?await inventory.GetAvailabilityAsync(new AvailabilityRequest{ResourceId=input.ResourceId}):await Adjust(input.ResourceId,delta,"update:"+Guid.NewGuid());
            } else {
                updated=await Adjust(input.ResourceId,-input.Quantity,"move-reserve:"+Guid.NewGuid());
                try {var released=await Adjust(old.ResourceId,old.Quantity,"move-release:"+Guid.NewGuid());await Publish(old.ResourceId,"released",released.Remaining);}
                catch(RpcException) {try{await Adjust(input.ResourceId,input.Quantity,"compensate:"+Guid.NewGuid());}catch(RpcException){return Results.Problem("Compensation failed: manual reconciliation required",statusCode:503);}throw;}
            }
            var next=new Order(id,input.ResourceId,input.Quantity,"active");orders[id]=next;await Publish(input.ResourceId,"updated",updated.Remaining);return Results.Ok(next);
        }catch(RpcException e){return Failure(e);}
    }finally{gate.Release();}
}).RequireAuthorization(p=>p.RequireRole("admin"));
app.MapDelete("/orders/{id}",async (string id)=>
{
    await gate.WaitAsync();try {
        if(!orders.TryGetValue(id,out var old)||old.Status!="active")return Results.NotFound();
        try {var s=await Adjust(old.ResourceId,old.Quantity,"cancel:"+id);var next=old with {Status="cancelled"};orders[id]=next;await Publish(old.ResourceId,"cancelled",s.Remaining);return Results.Ok(next);}
        catch(RpcException e){return Failure(e);}
    }finally{gate.Release();}
}).RequireAuthorization(p=>p.RequireRole("admin"));
app.MapGet("/soap/wsdl",()=>Results.Text(System.IO.File.ReadAllText("inventory.wsdl"),"text/xml"));
app.MapPost("/soap",async (HttpRequest req)=>
{
    const string env="http://schemas.xmlsoap.org/soap/envelope/";
    XNamespace soap=env;XNamespace inv="urn:scm4287:inventory";
    try {
        var doc=XDocument.Load(req.Body);var rid=doc.Descendants(inv+"resourceId").FirstOrDefault()?.Value;
        if(string.IsNullOrWhiteSpace(rid))throw new ArgumentException("resourceId required");
        var s=await inventory.GetAvailabilityAsync(new AvailabilityRequest{ResourceId=rid});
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
    try {while(ws.State==WebSocketState.Open){var r=await ws.ReceiveAsync(buffer,CancellationToken.None);if(r.MessageType==WebSocketMessageType.Close)break;try {using var j=JsonDocument.Parse(buffer.AsMemory(0,r.Count));var rid=j.RootElement.GetProperty("resourceId").GetString();if(rid!=null){await inventory.GetAvailabilityAsync(new AvailabilityRequest{ResourceId=rid});sockets[ws]=rid;var ack=Encoding.UTF8.GetBytes("subscribed:"+rid);await ws.SendAsync(ack,WebSocketMessageType.Text,true,CancellationToken.None);}}catch(Exception){var msg=Encoding.UTF8.GetBytes("invalid subscription");await ws.SendAsync(msg,WebSocketMessageType.Text,true,CancellationToken.None);}}}
    finally{sockets.TryRemove(ws,out _);}
});
app.Run();
public record OrderInput(string ResourceId,int Quantity);
public record Order(string Id,string ResourceId,int Quantity,string Status);
