using Grpc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Scm4287.Contracts;
using Scm4287.Inventory;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile(
    Path.Combine(AppContext.BaseDirectory, "assignment-config.json"),
    optional: false,
    reloadOnChange: false);
builder.WebHost.UseUrls(builder.Configuration["Grpc:Address"] ?? "http://0.0.0.0:50051");
builder.WebHost.ConfigureKestrel(options =>
    options.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http2));

var settings = builder.Configuration.Get<InventorySettings>()
    ?? throw new InvalidOperationException("Could not load assignment-config.json.");

builder.Services.AddGrpc();
builder.Services.AddSingleton(new InventoryStore(settings));

var app = builder.Build();
app.MapGrpcService<InventoryRpcService>();
app.Run();

public sealed class InventoryRpcService(InventoryStore store) : InventoryApi.InventoryApiBase
{
    public override Task<StockReply> GetAvailability(AvailabilityRequest request, ServerCallContext context) =>
        Execute(context, () => store.GetAvailability(request.ResourceId));

    public override Task<StockReply> Reserve(ReserveRequest request, ServerCallContext context) =>
        Execute(context, () => store.Reserve(request.ResourceId, request.Quantity, request.ReservationId));

    public override Task<StockReply> Adjust(AdjustRequest request, ServerCallContext context)
    {
        if (request.CommitDeadlineUnixMs < 0)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Commit deadline must not be negative."));
        }

        var commitDeadline = context.Deadline;
        if (request.CommitDeadlineUnixMs > 0)
        {
            DateTime operationDeadline;
            try
            {
                operationDeadline = DateTimeOffset.FromUnixTimeMilliseconds(request.CommitDeadlineUnixMs).UtcDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Commit deadline is outside the supported range."));
            }

            if (operationDeadline < commitDeadline)
            {
                commitDeadline = operationDeadline;
            }
        }

        return Execute(context, () => store.Adjust(
            request.ResourceId,
            request.Delta,
            request.OperationId,
            context.CancellationToken,
            commitDeadline));
    }

    public override Task<StockReply> Release(ReleaseRequest request, ServerCallContext context) =>
        Execute(context, () => store.Release(request.ReservationId));

    public override Task<ResetReply> Reset(ResetRequest request, ServerCallContext context)
    {
        EnsureRequestActive(context);
        var resources = store.Reset().Select(ToReply);
        return Task.FromResult(new ResetReply { Availabilities = { resources } });
    }

    private static Task<StockReply> Execute(ServerCallContext context, Func<StockSnapshot> operation)
    {
        EnsureRequestActive(context);
        try
        {
            return Task.FromResult(ToReply(operation()));
        }
        catch (InventoryStoreException exception)
        {
            throw new RpcException(new Status(exception.StatusCode, exception.Message));
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "The request was cancelled."));
        }
    }

    private static void EnsureRequestActive(ServerCallContext context)
    {
        if (context.CancellationToken.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Cancelled, "The request was cancelled."));
        }
    }

    private static StockReply ToReply(StockSnapshot snapshot) =>
        new() { ResourceId = snapshot.ResourceId, Remaining = snapshot.Remaining };
}
