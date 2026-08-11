namespace Speedship.Carrier;

// Raw shapes returned by the simulated Speedship endpoints.
internal sealed record SpeedshipTokenResponse(string Token, int ExpiresInSeconds);
internal sealed record SpeedshipShipmentResponse(string CarrierTrackingNumber);
internal sealed record SpeedshipLabelResponse(string LabelBase64);

/// <summary>Scripted outcome for the next /shipments call consumed by the fake.</summary>
public enum ShipmentBehavior
{
    Success,
    Unauthorized,
    TooManyRequests,
    ServiceUnavailable,
    TimeoutBeforeProcessing,
    TimeoutAfterProcessing,
    ValidationFailure
}

/// <summary>Scripted outcome for the next /labels/{tracking} call consumed by the fake.</summary>
public enum LabelBehavior
{
    Success,
    NotReady,
    Unauthorized
}

internal enum SpeedshipStatus
{
    Unauthorized,
    TooManyRequests,
    ServiceUnavailable,
    Timeout,
    ValidationFailure,
    LabelNotReady
}

internal sealed class SpeedshipApiException(SpeedshipStatus status) : Exception(status.ToString())
{
    public SpeedshipStatus Status { get; } = status;
}
