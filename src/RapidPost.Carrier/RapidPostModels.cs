namespace RapidPost.Carrier;

// RapidPost's own wire shapes - deliberately different field names/types
// from Speedship's CarrierInvoiceLine/SpeedshipShipmentResponse equivalents
// (e.g. grams instead of kg, "consignment" instead of "shipment"), to prove
// the adapter is doing real mapping rather than passing shared models
// straight through.
public sealed record RapidPostCreateConsignmentRequest(string Reference, string Destination, long PackageWeightGrams);

public sealed record RapidPostCreateConsignmentResponse(string ConsignmentCode);

public sealed record RapidPostGetLabelResponse(string LabelDocumentBase64);

internal sealed class RapidPostApiException(string message) : Exception(message);
