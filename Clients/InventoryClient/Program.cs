using Grpc.Core;
using Grpc.Net.Client;
using Scm4287.Contracts;

var address = Environment.GetEnvironmentVariable("INVENTORY_URL") ?? "http://localhost:50051";
using var channel = GrpcChannel.ForAddress(address);
var client = new InventoryApi.InventoryApiClient(channel);

try
{
    switch (args)
    {
        case ["get", var resourceId]:
        {
            var stock = await client.GetAvailabilityAsync(new AvailabilityRequest { ResourceId = resourceId });
            Console.WriteLine($"{stock.ResourceId}: {stock.Remaining}");
            break;
        }
        case ["adjust", var resourceId, var deltaText, var operationId]
            when int.TryParse(deltaText, out var delta):
        {
            var stock = await client.AdjustAsync(new AdjustRequest
            {
                ResourceId = resourceId,
                Delta = delta,
                OperationId = operationId
            });
            Console.WriteLine($"{stock.ResourceId}: {stock.Remaining}");
            break;
        }
        case ["reset"]:
        {
            var result = await client.ResetAsync(new ResetRequest());
            foreach (var stock in result.Availabilities)
            {
                Console.WriteLine($"{stock.ResourceId}: {stock.Remaining}");
            }

            break;
        }
        default:
            Console.Error.WriteLine("Usage: InventoryClient get <resourceId> | adjust <resourceId> <delta> <operationId> | reset");
            return 2;
    }
}
catch (RpcException exception)
{
    Console.Error.WriteLine($"{exception.StatusCode}: {exception.Status.Detail}");
    return 1;
}

return 0;
