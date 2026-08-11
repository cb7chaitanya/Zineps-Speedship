using Zineps.Carriers;

namespace RapidPost.Carrier;

/// <summary>
/// ICarrierIntegration for the simulated RapidPost API. Structurally
/// different from Speedship on purpose: HMAC-signed requests instead of a
/// bearer token (no TokenProvider involved at all), and its own DTO shapes
/// mapped to/from the shared business models. This is the proof that
/// ICarrierIntegration is a real seam - nothing here required touching
/// Speedship or the interface itself.
/// </summary>
public sealed class RapidPostCarrierIntegration : ICarrierIntegration
{
    private readonly FakeRapidPostClient _client;
    private readonly string _secret;

    public RapidPostCarrierIntegration(FakeRapidPostClient client, string secret = RapidPostDefaults.Secret)
    {
        _client = client;
        _secret = secret;
    }

    public async Task<CreateShipmentResult> CreateShipmentAsync(
        CreateShipmentRequest request,
        CancellationToken cancellationToken = default)
    {
        // Shared business model -> RapidPost's own consignment DTO. Grams,
        // not kg; "Reference"/"Destination", not "ClientRef"/"DestinationAddress" -
        // a real mapping, not a renamed pass-through.
        var dto = new RapidPostCreateConsignmentRequest(
            Reference: request.ClientRef,
            Destination: request.DestinationAddress,
            PackageWeightGrams: (long)Math.Round(request.WeightKg * 1000m));

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = RapidPostRequestSigning.CanonicalBody(dto);
        var signature = RapidPostRequestSigning.Sign(
            _secret, timestamp, RapidPostRequestSigning.CreateConsignmentMethod, RapidPostRequestSigning.CreateConsignmentPath, body);

        RapidPostCreateConsignmentResponse response;
        try
        {
            response = await _client.CreateConsignmentAsync(dto, timestamp, signature, cancellationToken);
        }
        catch (RapidPostApiException ex)
        {
            throw MapException(ex);
        }

        return new CreateShipmentResult(response.ConsignmentCode);
    }

    public async Task<LabelResult> GetLabelAsync(
        string trackingNumber,
        CancellationToken cancellationToken = default)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var path = RapidPostRequestSigning.GetLabelPath(trackingNumber);
        var signature = RapidPostRequestSigning.Sign(
            _secret, timestamp, RapidPostRequestSigning.GetLabelMethod, path, trackingNumber);

        RapidPostGetLabelResponse response;
        try
        {
            response = await _client.GetLabelAsync(trackingNumber, timestamp, signature, cancellationToken);
        }
        catch (RapidPostApiException ex)
        {
            throw MapException(ex);
        }

        return new LabelResult(response.LabelDocumentBase64);
    }

    // RapidPost has no concept of token refresh - a rejected signature is
    // not a "log in again and retry" condition the way a 401 is for
    // Speedship, it means the request itself was never valid. Mapped
    // straight to the shared Unauthorized error rather than retried.
    private static CarrierException MapException(RapidPostApiException ex) =>
        new(CarrierErrorType.Unauthorized, "RapidPost rejected the request signature.", ex);
}
