using Grpc.Core;

namespace Scm4287.Inventory;

public sealed class InventoryStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _initialCapacities;
    private readonly Dictionary<string, int> _remaining;
    private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Adjustment> _adjustments = new(StringComparer.Ordinal);
    private readonly string _protectedResourceId;
    private readonly int _minimumRemaining;

    public InventoryStore(InventorySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.AssignmentNumber <= 0
            || string.IsNullOrWhiteSpace(settings.Project)
            || settings.InitialCapacity < 0
            || settings.RuleLimit < 0)
        {
            throw new InvalidOperationException("Assignment number and rule limit must be valid.");
        }

        _initialCapacities = new Dictionary<string, int>(settings.ResourceCapacities, StringComparer.Ordinal);
        if (_initialCapacities.Count == 0 || _initialCapacities.Any(resource => string.IsNullOrWhiteSpace(resource.Key) || resource.Value < 0))
        {
            throw new InvalidOperationException("Resource capacities must contain valid resource IDs and non-negative capacities.");
        }

        _protectedResourceId = $"{settings.AssignmentNumber}-R1";
        _minimumRemaining = settings.RuleLimit;
        if (!_initialCapacities.TryGetValue(_protectedResourceId, out var protectedCapacity)
            || protectedCapacity != settings.InitialCapacity
            || protectedCapacity < _minimumRemaining)
        {
            throw new InvalidOperationException("The protected resource must exist and start at or above the rule limit.");
        }

        _remaining = new Dictionary<string, int>(_initialCapacities, StringComparer.Ordinal);
    }

    public StockSnapshot GetAvailability(string resourceId)
    {
        lock (_gate)
        {
            EnsureResourceExists(resourceId);
            return Snapshot(resourceId);
        }
    }

    public StockSnapshot Reserve(string resourceId, int quantity, string reservationId)
    {
        lock (_gate)
        {
            EnsureResourceExists(resourceId);
            EnsurePositiveQuantity(quantity);
            EnsureIdentifier(reservationId, "Reservation ID");
            if (_reservations.ContainsKey(reservationId))
            {
                throw new InventoryStoreException(StatusCode.AlreadyExists, "Reservation ID has already been used.");
            }

            var nextRemaining = (long)_remaining[resourceId] - quantity;
            EnsureWithinMinimum(resourceId, nextRemaining);

            _remaining[resourceId] = (int)nextRemaining;
            _reservations.Add(reservationId, new Reservation(resourceId, quantity));
            return Snapshot(resourceId);
        }
    }

    public StockSnapshot Adjust(
        string resourceId,
        int delta,
        string operationId,
        CancellationToken cancellationToken = default,
        DateTime? deadline = null)
    {
        lock (_gate)
        {
            EnsureResourceExists(resourceId);
            if (delta == 0)
            {
                throw new InventoryStoreException(StatusCode.InvalidArgument, "Adjustment must not be zero.");
            }

            EnsureIdentifier(operationId, "Operation ID");
            if (_adjustments.TryGetValue(operationId, out var previousAdjustment))
            {
                if (previousAdjustment.ResourceId != resourceId || previousAdjustment.Delta != delta)
                {
                    throw new InventoryStoreException(StatusCode.AlreadyExists, "Adjustment ID has already been used for a different change.");
                }

                return Snapshot(resourceId);
            }

            var nextRemaining = (long)_remaining[resourceId] + delta;
            EnsureWithinMinimum(resourceId, nextRemaining);
            if (nextRemaining > int.MaxValue)
            {
                throw new InventoryStoreException(StatusCode.FailedPrecondition, "Adjustment exceeds the maximum supported capacity.");
            }

            EnsureRequestCanCommit(cancellationToken, deadline);
            _remaining[resourceId] = (int)nextRemaining;
            _adjustments.Add(operationId, new Adjustment(resourceId, delta));
            return Snapshot(resourceId);
        }
    }

    public StockSnapshot Release(string reservationId)
    {
        lock (_gate)
        {
            EnsureIdentifier(reservationId, "Reservation ID");
            if (!_reservations.TryGetValue(reservationId, out var reservation))
            {
                throw new InventoryStoreException(StatusCode.NotFound, "Reservation was not found.");
            }

            if (reservation.IsReleased)
            {
                throw new InventoryStoreException(StatusCode.AlreadyExists, "Reservation has already been released.");
            }

            var nextRemaining = (long)_remaining[reservation.ResourceId] + reservation.Quantity;
            if (nextRemaining > int.MaxValue)
            {
                throw new InventoryStoreException(StatusCode.FailedPrecondition, "Release exceeds the maximum supported capacity.");
            }

            _remaining[reservation.ResourceId] = (int)nextRemaining;
            reservation.IsReleased = true;
            return Snapshot(reservation.ResourceId);
        }
    }

    public IReadOnlyList<StockSnapshot> Reset()
    {
        lock (_gate)
        {
            _remaining.Clear();
            foreach (var resource in _initialCapacities)
            {
                _remaining.Add(resource.Key, resource.Value);
            }

            _reservations.Clear();
            _adjustments.Clear();
            return _remaining
                .OrderBy(resource => resource.Key, StringComparer.Ordinal)
                .Select(resource => new StockSnapshot(resource.Key, resource.Value))
                .ToArray();
        }
    }

    private void EnsureResourceExists(string resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceId) || !_remaining.ContainsKey(resourceId))
        {
            throw new InventoryStoreException(StatusCode.NotFound, $"Unknown resource '{resourceId}'.");
        }
    }

    private static void EnsurePositiveQuantity(int quantity)
    {
        if (quantity <= 0)
        {
            throw new InventoryStoreException(StatusCode.InvalidArgument, "Quantity must be greater than zero.");
        }
    }

    private static void EnsureIdentifier(string identifier, string name)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new InventoryStoreException(StatusCode.InvalidArgument, $"{name} is required.");
        }
    }

    private void EnsureWithinMinimum(string resourceId, long nextRemaining)
    {
        var minimum = resourceId == _protectedResourceId ? _minimumRemaining : 0;
        if (nextRemaining < minimum)
        {
            throw new InventoryStoreException(StatusCode.FailedPrecondition, "Insufficient capacity or protected-resource limit would be violated.");
        }
    }

    private static void EnsureRequestCanCommit(CancellationToken cancellationToken, DateTime? deadline)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            throw new InventoryStoreException(StatusCode.Cancelled, "The request was cancelled before the adjustment was committed.");
        }

        if (deadline is not null && DateTime.UtcNow >= deadline.Value)
        {
            throw new InventoryStoreException(StatusCode.DeadlineExceeded, "The request deadline expired before the adjustment was committed.");
        }
    }

    private StockSnapshot Snapshot(string resourceId) => new(resourceId, _remaining[resourceId]);

    private sealed class Reservation(string resourceId, int quantity)
    {
        public string ResourceId { get; } = resourceId;
        public int Quantity { get; } = quantity;
        public bool IsReleased { get; set; }
    }

    private sealed record Adjustment(string ResourceId, int Delta);
}

public sealed class InventoryStoreException(StatusCode statusCode, string message) : Exception(message)
{
    public StatusCode StatusCode { get; } = statusCode;
}

public sealed record StockSnapshot(string ResourceId, int Remaining);
