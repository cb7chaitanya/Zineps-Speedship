namespace Zineps.Carriers;

// Extension seam: a carrier with different auth (e.g. HMAC-signed requests
// instead of bearer tokens) or different payload shapes is added as a new
// class implementing ICarrierIntegration (e.g. RapidPostCarrierIntegration
// alongside SpeedshipCarrierIntegration) plus its own composition-root
// registration, not by adding branches/flags to an existing carrier. Each
// carrier owns its own auth strategy and retry/idempotency quirks behind
// this same contract.
//
// This interface and the shared models below deliberately live in their
// own project, not inside Speedship.Carrier: any carrier can depend on
// them without depending on Speedship, and Speedship depends on them like
// every other carrier does rather than owning them.
public interface ICarrierIntegration
{
    Task<CreateShipmentResult> CreateShipmentAsync(
        CreateShipmentRequest request,
        CancellationToken cancellationToken = default);

    Task<LabelResult> GetLabelAsync(
        string trackingNumber,
        CancellationToken cancellationToken = default);
}
