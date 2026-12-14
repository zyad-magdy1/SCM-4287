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
        case ["reserve", var resourceId, var quantityText, var reservationId]
            when int.TryParse(quantityText, out var quantity):
        {
            var stock = await client.ReserveAsync(new ReserveRequest
            {
                ResourceId = resourceId,
                Quantity = quantity,
                ReservationId = reservationId
            });
            Console.WriteLine($"{stock.ResourceId}: {stock.Remaining}");
            break;
        }
        case ["release", var reservationId]:
        {
            var stock = await client.ReleaseAsync(new ReleaseRequest { ReservationId = reservationId });
            Console.WriteLine($"{stock.ResourceId}: {stock.Remaining}");
            break;
        }
        default:
            Console.Error.WriteLine("Usage: OrderClient reserve <resourceId> <quantity> <reservationId> | release <reservationId>");
            return 2;
    }
}
catch (RpcException exception)
{
    Console.Error.WriteLine($"{exception.StatusCode}: {exception.Status.Detail}");
    return 1;
}

return 0;
