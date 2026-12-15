using Grpc.Core;
using Scm4287.Inventory;
using Xunit;

namespace Scm4287.Inventory.Tests;

[Trait("Category", "Inventory")]
public sealed class InventoryStoreTests
{
    [Fact]
    public void Reserve_can_leave_exactly_the_protected_minimum()
    {
        var store = CreateStore();

        var result = store.Reserve("4287-R1", 4305, "boundary-reservation");

        Assert.Equal(2, result.Remaining);
    }

    [Fact]
    public void Reserve_rejects_crossing_the_protected_minimum_without_changing_stock()
    {
        var store = CreateStore();

        var exception = Assert.Throws<InventoryStoreException>(
            () => store.Reserve("4287-R1", 4306, "rejected-reservation"));

        Assert.Equal(StatusCode.FailedPrecondition, exception.StatusCode);
        Assert.Equal(4307, store.GetAvailability("4287-R1").Remaining);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Reserve_rejects_non_positive_quantity_without_changing_stock(int quantity)
    {
        var store = CreateStore();

        var exception = Assert.Throws<InventoryStoreException>(
            () => store.Reserve("4287-R1", quantity, "invalid-reservation"));

        Assert.Equal(StatusCode.InvalidArgument, exception.StatusCode);
        Assert.Equal(4307, store.GetAvailability("4287-R1").Remaining);
    }

    [Fact]
    public void Operations_reject_unknown_resources_without_changing_stock()
    {
        var store = CreateStore();

        var exception = Assert.Throws<InventoryStoreException>(
            () => store.Adjust("unknown", 1, "unknown-adjustment"));

        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
        Assert.Equal(4307, store.GetAvailability("4287-R1").Remaining);
    }

    [Fact]
    public void Adjust_rejects_zero_delta_and_protected_limit_violation_without_mutating_state()
    {
        var store = CreateStore();

        var zeroException = Assert.Throws<InventoryStoreException>(
            () => store.Adjust("4287-R1", 0, "zero-adjustment"));
        var limitException = Assert.Throws<InventoryStoreException>(
            () => store.Adjust("4287-R1", -4306, "limit-adjustment"));

        Assert.Equal(StatusCode.InvalidArgument, zeroException.StatusCode);
        Assert.Equal(StatusCode.FailedPrecondition, limitException.StatusCode);
        Assert.Equal(4307, store.GetAvailability("4287-R1").Remaining);
    }

    [Fact]
    public void Repeating_the_same_adjustment_is_idempotent()
    {
        var store = CreateStore();

        store.Adjust("4287-R2", -2, "retryable-adjustment");
        var retry = store.Adjust("4287-R2", -2, "retryable-adjustment");

        Assert.Equal(4310, retry.Remaining);
    }

    [Fact]
    public void Cancelled_adjustment_does_not_change_stock_or_consume_its_operation_id()
    {
        var store = CreateStore();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var exception = Assert.Throws<InventoryStoreException>(
            () => store.Adjust("4287-R2", -1, "cancelled-adjustment", cancellation.Token));
        Assert.Equal(StatusCode.Cancelled, exception.StatusCode);
        Assert.Equal(4312, store.GetAvailability("4287-R2").Remaining);

        var retry = store.Adjust("4287-R2", -1, "cancelled-adjustment");

        Assert.Equal(4311, retry.Remaining);
    }

    [Fact]
    public void Expired_deadline_does_not_change_stock_or_consume_its_operation_id()
    {
        var store = CreateStore();

        var exception = Assert.Throws<InventoryStoreException>(
            () => store.Adjust(
                "4287-R2",
                -1,
                "expired-adjustment",
                deadline: DateTime.UtcNow.AddSeconds(-1)));

        Assert.Equal(StatusCode.DeadlineExceeded, exception.StatusCode);
        Assert.Equal(4312, store.GetAvailability("4287-R2").Remaining);

        var retry = store.Adjust("4287-R2", -1, "expired-adjustment");

        Assert.Equal(4311, retry.Remaining);

        var duplicate = store.Adjust(
            "4287-R2",
            -1,
            "expired-adjustment",
            deadline: DateTime.UtcNow.AddSeconds(-1));

        Assert.Equal(4311, duplicate.Remaining);
    }

    [Fact]
    public void Reusing_an_adjustment_id_for_a_different_change_is_rejected_without_mutation()
    {
        var store = CreateStore();
        store.Adjust("4287-R2", -2, "reused-adjustment");

        var exception = Assert.Throws<InventoryStoreException>(
            () => store.Adjust("4287-R2", -3, "reused-adjustment"));

        Assert.Equal(StatusCode.AlreadyExists, exception.StatusCode);
        Assert.Equal(4310, store.GetAvailability("4287-R2").Remaining);
    }

    [Fact]
    public void Release_is_exactly_once_and_duplicate_release_leaves_state_unchanged()
    {
        var store = CreateStore();
        store.Reserve("4287-R2", 7, "order-1");

        var firstRelease = store.Release("order-1");
        var exception = Assert.Throws<InventoryStoreException>(() => store.Release("order-1"));

        Assert.Equal(4312, firstRelease.Remaining);
        Assert.Equal(StatusCode.AlreadyExists, exception.StatusCode);
        Assert.Equal(4312, store.GetAvailability("4287-R2").Remaining);
    }

    [Fact]
    public void Reset_restores_configured_capacities_and_clears_reservations()
    {
        var store = CreateStore();
        store.Reserve("4287-R1", 3, "order-before-reset");
        store.Adjust("4287-R2", -2, "adjust-before-reset");

        var reset = store.Reset();

        Assert.Equal(new[]
        {
            new StockSnapshot("4287-R1", 4307),
            new StockSnapshot("4287-R2", 4312),
            new StockSnapshot("4287-R3", 4317)
        }, reset);
        var exception = Assert.Throws<InventoryStoreException>(() => store.Release("order-before-reset"));
        Assert.Equal(StatusCode.NotFound, exception.StatusCode);
        Assert.Equal(4307, store.GetAvailability("4287-R1").Remaining);
    }

    [Fact]
    public async Task Concurrent_reservations_never_overdraw_capacity()
    {
        var store = CreateStore();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(index => Task.Run(() =>
        {
            try
            {
                store.Reserve("4287-R2", 500, $"reservation-{index}");
                return true;
            }
            catch (InventoryStoreException exception) when (exception.StatusCode == StatusCode.FailedPrecondition)
            {
                return false;
            }
        })));

        Assert.Equal(8, outcomes.Count(succeeded => succeeded));
        Assert.Equal(312, store.GetAvailability("4287-R2").Remaining);
    }

    private static InventoryStore CreateStore() => new(new InventorySettings
    {
        AssignmentNumber = 4287,
        Project = "Retail",
        InitialCapacity = 4307,
        RuleLimit = 2,
        ResourceCapacities = new Dictionary<string, int>
        {
            ["4287-R1"] = 4307,
            ["4287-R2"] = 4312,
            ["4287-R3"] = 4317
        }
    });
}
