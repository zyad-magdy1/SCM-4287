using Grpc.Core;
using Grpc.Net.Client;
using Scm4287.Contracts;
using Xunit;

namespace Scm4287.Integration.Tests;

[Collection("Retail integration")]
[Trait("Category", "Grpc")]
public sealed class InventoryGrpcTests(RetailIntegrationFixture fixture)
{
    [Fact]
    public async Task All_five_inventory_operations_work_over_http2()
    {
        using var channel = GrpcChannel.ForAddress(fixture.InventoryAddress);
        var client = new InventoryApi.InventoryApiClient(channel);

        var reset = await client.ResetAsync(new ResetRequest());
        Assert.Equal(3, reset.Availabilities.Count);
        var initial = await client.GetAvailabilityAsync(new AvailabilityRequest { ResourceId = "4287-R1" });
        Assert.Equal(4307, initial.Remaining);

        var reservation = await client.ReserveAsync(new ReserveRequest
        {
            ResourceId = "4287-R1",
            Quantity = 4305,
            ReservationId = "grpc-boundary-reservation"
        });
        Assert.Equal(2, reservation.Remaining);

        var rejectedReservation = await Assert.ThrowsAsync<RpcException>(
            async () => await client.ReserveAsync(new ReserveRequest
            {
                ResourceId = "4287-R1",
                Quantity = 1,
                ReservationId = "grpc-rejected-reservation"
            }));
        Assert.Equal(StatusCode.FailedPrecondition, rejectedReservation.StatusCode);
        Assert.Equal(2, (await client.GetAvailabilityAsync(
            new AvailabilityRequest { ResourceId = "4287-R1" })).Remaining);

        var released = await client.ReleaseAsync(new ReleaseRequest
        {
            ReservationId = "grpc-boundary-reservation"
        });
        Assert.Equal(4307, released.Remaining);

        var duplicateRelease = await Assert.ThrowsAsync<RpcException>(
            async () => await client.ReleaseAsync(new ReleaseRequest
            {
                ReservationId = "grpc-boundary-reservation"
            }));
        Assert.Equal(StatusCode.AlreadyExists, duplicateRelease.StatusCode);
        Assert.Equal(4307, (await client.GetAvailabilityAsync(
            new AvailabilityRequest { ResourceId = "4287-R1" })).Remaining);

        var adjustment = new AdjustRequest
        {
            ResourceId = "4287-R2",
            Delta = -2,
            OperationId = "grpc-idempotent-adjustment"
        };
        Assert.Equal(4310, (await client.AdjustAsync(adjustment)).Remaining);
        Assert.Equal(4310, (await client.AdjustAsync(adjustment)).Remaining);

        var finalReset = await client.ResetAsync(new ResetRequest());
        Assert.Collection(
            finalReset.Availabilities,
            stock => Assert.Equal(("4287-R1", 4307), (stock.ResourceId, stock.Remaining)),
            stock => Assert.Equal(("4287-R2", 4312), (stock.ResourceId, stock.Remaining)),
            stock => Assert.Equal(("4287-R3", 4317), (stock.ResourceId, stock.Remaining)));
    }
}
