using System.Collections.Concurrent;
using System.Text;

namespace Speedship.Carrier;

/// <summary>
/// In-memory, controllable stand-in for the real Speedship HTTP API. Tests
/// script outcomes via EnqueueShipmentBehavior/EnqueueLabelBehavior instead
/// of relying on randomness, so failure scenarios are deterministic.
/// </summary>
public sealed class FakeSpeedshipClient
{
    private readonly ConcurrentQueue<ShipmentBehavior> _shipmentBehaviors = new();
    private readonly ConcurrentQueue<LabelBehavior> _labelBehaviors = new();
    private readonly ConcurrentDictionary<string, Lazy<SpeedshipShipmentResponse>> _shipmentsByClientRef = new();

    private int _authRequestCount;
    private int _shipmentRequestCount;
    private int _createdShipmentCount;

    private volatile string? _currentValidToken;

    public int AuthRequestCount => _authRequestCount;
    public int ShipmentRequestCount => _shipmentRequestCount;
    public int CreatedShipmentCount => _createdShipmentCount;

    public int TokenExpiresInSeconds { get; set; } = 3600;

    public void EnqueueShipmentBehavior(ShipmentBehavior behavior) => _shipmentBehaviors.Enqueue(behavior);
    public void EnqueueLabelBehavior(LabelBehavior behavior) => _labelBehaviors.Enqueue(behavior);

    internal Task<SpeedshipTokenResponse> RequestTokenAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _authRequestCount);
        var token = Guid.NewGuid().ToString("N");
        _currentValidToken = token; // issuing a new token revokes the previous one
        return Task.FromResult(new SpeedshipTokenResponse(token, TokenExpiresInSeconds));
    }

    internal Task<SpeedshipShipmentResponse> CreateShipmentAsync(string token, string clientRef, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _shipmentRequestCount);

        var behavior = _shipmentBehaviors.TryDequeue(out var scripted) ? scripted : ShipmentBehavior.Success;

        if (behavior == ShipmentBehavior.Unauthorized || token != _currentValidToken)
        {
            throw new SpeedshipApiException(SpeedshipStatus.Unauthorized);
        }

        switch (behavior)
        {
            case ShipmentBehavior.TooManyRequests:
                throw new SpeedshipApiException(SpeedshipStatus.TooManyRequests);
            case ShipmentBehavior.ServiceUnavailable:
                throw new SpeedshipApiException(SpeedshipStatus.ServiceUnavailable);
            case ShipmentBehavior.TimeoutBeforeProcessing:
                throw new SpeedshipApiException(SpeedshipStatus.Timeout);
            case ShipmentBehavior.ValidationFailure:
                throw new SpeedshipApiException(SpeedshipStatus.ValidationFailure);
        }

        // GetOrAdd's value factory can run more than once under contention,
        // but here the factory only ever constructs a cheap Lazy<T> wrapper.
        // The expensive/side-effecting work is inside .Value, which Lazy<T>
        // guarantees runs exactly once even if multiple threads race to
        // read it. This is what makes clientRef -> shipment creation safe
        // without a racy "if (!exists) create" check-then-act.
        var lazyShipment = _shipmentsByClientRef.GetOrAdd(clientRef, _ => new Lazy<SpeedshipShipmentResponse>(() =>
        {
            Interlocked.Increment(ref _createdShipmentCount);
            var trackingNumber = $"SS{Guid.NewGuid():N}"[..14].ToUpperInvariant();
            return new SpeedshipShipmentResponse(trackingNumber);
        }));

        var result = lazyShipment.Value;

        if (behavior == ShipmentBehavior.TimeoutAfterProcessing)
        {
            // The shipment was created (it's in the dictionary above) but
            // the caller never sees this response, simulating a lost ack.
            // A retry with the same clientRef will hit the cached Lazy
            // above and return the same tracking number instead of
            // creating a second shipment.
            throw new SpeedshipApiException(SpeedshipStatus.Timeout);
        }

        return Task.FromResult(result);
    }

    internal Task<SpeedshipLabelResponse> GetLabelAsync(string token, string trackingNumber, CancellationToken cancellationToken)
    {
        if (token != _currentValidToken)
        {
            throw new SpeedshipApiException(SpeedshipStatus.Unauthorized);
        }

        var behavior = _labelBehaviors.TryDequeue(out var scripted) ? scripted : LabelBehavior.Success;

        return behavior switch
        {
            LabelBehavior.NotReady => throw new SpeedshipApiException(SpeedshipStatus.LabelNotReady),
            LabelBehavior.Unauthorized => throw new SpeedshipApiException(SpeedshipStatus.Unauthorized),
            _ => Task.FromResult(new SpeedshipLabelResponse(
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"label-for-{trackingNumber}"))))
        };
    }
}
