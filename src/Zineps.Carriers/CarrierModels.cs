namespace Zineps.Carriers;

/// <summary>
/// ClientRef is the caller-supplied idempotency key. The same clientRef
/// must always resolve to the same logical shipment, even across retries.
/// </summary>
public sealed record CreateShipmentRequest(string ClientRef, string DestinationAddress, decimal WeightKg);

public sealed record CreateShipmentResult(string TrackingNumber);

public sealed record LabelResult(string LabelBase64);

public enum CarrierErrorType
{
    Validation,
    Unauthorized,
    RateLimited,
    Transient,
    LabelNotReady,
    Unknown
}

/// <summary>
/// Carrier-independent error surfaced through ICarrierIntegration. Keeps
/// any single carrier's own status codes/exceptions out of the public
/// contract - every carrier maps its own failures onto this shared enum.
/// </summary>
public sealed class CarrierException : Exception
{
    public CarrierErrorType ErrorType { get; }

    public CarrierException(CarrierErrorType errorType, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorType = errorType;
    }
}
