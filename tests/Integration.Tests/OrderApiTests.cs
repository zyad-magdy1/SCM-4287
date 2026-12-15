using System.Net;
using System.Net.Http.Json;
using Grpc.Net.Client;
using Scm4287.Contracts;
using Xunit;

namespace Scm4287.Integration.Tests;

[Collection("Retail integration")]
[Trait("Category", "Api")]
public sealed class OrderApiTests(RetailIntegrationFixture fixture)
{
    [Fact]
    public async Task Rest_crud_updates_and_releases_inventory_once()
    {
        await fixture.ResetAsync();

        using var createResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 3 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await ReadOrderAsync(createResponse);
        Assert.Equal($"/api/orders/{created.Id}", createResponse.Headers.Location?.OriginalString);

        using var getResponse = await fixture.SendAsync(HttpMethod.Get, $"api/orders/{created.Id}", fixture.UserToken);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal(created, await ReadOrderAsync(getResponse));
        Assert.Equal(4304, (await fixture.GetAvailabilityAsync()).Remaining);

        using var updateResponse = await fixture.SendAsync(
            HttpMethod.Put,
            $"api/orders/{created.Id}",
            fixture.AdminToken,
            new { resourceId = "4287-R2", quantity = 5 });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);
        var updated = await ReadOrderAsync(updateResponse);
        Assert.Equal("4287-R2", updated.ResourceId);
        Assert.Equal(5, updated.Quantity);
        Assert.Equal(4307, (await fixture.GetAvailabilityAsync("4287-R2")).Remaining);
        Assert.Equal(4307, (await fixture.GetAvailabilityAsync("4287-R1")).Remaining);

        using var deleteResponse = await fixture.SendAsync(
            HttpMethod.Delete,
            $"api/orders/{created.Id}",
            fixture.AdminToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);
        Assert.Equal(4312, (await fixture.GetAvailabilityAsync("4287-R2")).Remaining);

        using var duplicateDelete = await fixture.SendAsync(
            HttpMethod.Delete,
            $"api/orders/{created.Id}",
            fixture.AdminToken);
        Assert.Equal(HttpStatusCode.Conflict, duplicateDelete.StatusCode);
        Assert.Equal(4312, (await fixture.GetAvailabilityAsync("4287-R2")).Remaining);

        using var cancelledOrderResponse = await fixture.SendAsync(
            HttpMethod.Get,
            $"api/orders/{created.Id}",
            fixture.UserToken);
        Assert.Equal("cancelled", (await ReadOrderAsync(cancelledOrderResponse)).Status);

        using var missingOrderResponse = await fixture.SendAsync(
            HttpMethod.Get,
            "api/orders/not-an-order",
            fixture.UserToken);
        Assert.Equal(HttpStatusCode.NotFound, missingOrderResponse.StatusCode);
    }

    [Fact]
    public async Task Create_boundary_allows_4305_and_rejects_4306_without_mutation()
    {
        await fixture.ResetAsync();

        using var allowedResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 4305 });
        Assert.Equal(HttpStatusCode.Created, allowedResponse.StatusCode);
        Assert.Equal(2, (await fixture.GetAvailabilityAsync()).Remaining);

        await fixture.ResetAsync();

        using var rejectedResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 4306 });
        Assert.Equal(HttpStatusCode.Conflict, rejectedResponse.StatusCode);
        Assert.Equal(4307, (await fixture.GetAvailabilityAsync()).Remaining);
    }

    [Fact]
    public async Task Update_boundary_rejection_preserves_order_and_stock()
    {
        await fixture.ResetAsync();
        using var createResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 4305 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await ReadOrderAsync(createResponse);
        Assert.Equal(2, (await fixture.GetAvailabilityAsync()).Remaining);

        using var updateResponse = await fixture.SendAsync(
            HttpMethod.Put,
            $"api/orders/{created.Id}",
            fixture.AdminToken,
            new { resourceId = "4287-R1", quantity = 4306 });
        Assert.Equal(HttpStatusCode.Conflict, updateResponse.StatusCode);

        using var getResponse = await fixture.SendAsync(
            HttpMethod.Get,
            $"api/orders/{created.Id}",
            fixture.UserToken);
        var unchanged = await ReadOrderAsync(getResponse);
        Assert.Equal(4305, unchanged.Quantity);
        Assert.Equal(2, (await fixture.GetAvailabilityAsync()).Remaining);
    }

    [Fact]
    public async Task Invalid_quantity_and_insufficient_capacity_leave_stock_unchanged()
    {
        await fixture.ResetAsync();
        using var invalidResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R2", quantity = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        Assert.Equal(4312, (await fixture.GetAvailabilityAsync("4287-R2")).Remaining);

        using var insufficientResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R2", quantity = 4313 });
        Assert.Equal(HttpStatusCode.Conflict, insufficientResponse.StatusCode);
        Assert.Equal(4312, (await fixture.GetAvailabilityAsync("4287-R2")).Remaining);
    }

    [Fact]
    public async Task Grpc_deadline_failure_returns_503_and_preserves_order_and_stock()
    {
        await fixture.ResetAsync();
        using var createResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R2", quantity = 3 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await ReadOrderAsync(createResponse);
        var stockBeforeFailure = await fixture.GetAvailabilityAsync("4287-R2");
        Assert.Equal(4309, stockBeforeFailure.Remaining);

        await fixture.PauseInventoryAsync();
        try
        {
            using var failedUpdate = await fixture.SendAsync(
                HttpMethod.Put,
                $"api/orders/{created.Id}",
                fixture.AdminToken,
                new { resourceId = "4287-R2", quantity = 4 });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failedUpdate.StatusCode);
        }
        finally
        {
            await fixture.UnpauseInventoryAsync();
        }

        using var getResponse = await fixture.SendAsync(
            HttpMethod.Get,
            $"api/orders/{created.Id}",
            fixture.UserToken);
        Assert.Equal(created, await ReadOrderAsync(getResponse));
        Assert.Equal(stockBeforeFailure, await fixture.GetAvailabilityAsync("4287-R2"));

        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Equal(stockBeforeFailure, await fixture.GetAvailabilityAsync("4287-R2"));
    }

    [Fact]
    public async Task Failed_old_resource_release_compensates_new_resource_reservation()
    {
        await fixture.ResetAsync();
        using var createResponse = await fixture.SendAsync(
            HttpMethod.Post,
            "api/orders",
            fixture.UserToken,
            new { resourceId = "4287-R1", quantity = 3 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await ReadOrderAsync(createResponse);

        using var channel = GrpcChannel.ForAddress(fixture.InventoryAddress);
        var inventory = new InventoryApi.InventoryApiClient(channel);
        await inventory.AdjustAsync(
            new AdjustRequest
            {
                ResourceId = "4287-R1",
                Delta = int.MaxValue - 4304,
                OperationId = "external-adjustment-before-move",
                CommitDeadlineUnixMs = DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeMilliseconds()
            },
            deadline: DateTime.UtcNow.AddSeconds(5));

        using var updateResponse = await fixture.SendAsync(
            HttpMethod.Put,
            $"api/orders/{created.Id}",
            fixture.AdminToken,
            new { resourceId = "4287-R2", quantity = 5 });
        Assert.Equal(HttpStatusCode.Conflict, updateResponse.StatusCode);

        using var getResponse = await fixture.SendAsync(
            HttpMethod.Get,
            $"api/orders/{created.Id}",
            fixture.UserToken);
        Assert.Equal(created, await ReadOrderAsync(getResponse));
        Assert.Equal(int.MaxValue, (await fixture.GetAvailabilityAsync("4287-R1")).Remaining);
        Assert.Equal(4312, (await fixture.GetAvailabilityAsync("4287-R2")).Remaining);
    }

    private static async Task<OrderDto> ReadOrderAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<OrderDto>()
        ?? throw new InvalidOperationException("Order response was empty.");
}
