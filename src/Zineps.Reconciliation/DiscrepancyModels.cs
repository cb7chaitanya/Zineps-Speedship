using System.Text.Json.Serialization;

namespace Zineps.Reconciliation;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DiscrepancyType
{
    PriceMismatch,
    WeightMismatch,
    ZoneMismatch,
    CurrencyMismatch,
    MissingCarrierInvoice,
    MissingCustomerCharge,
    DuplicateCarrierBilling,
    InconsistentCarrierZone,
    InconsistentCarrierCurrency
}

/// <summary>
/// Expected/Actual are <c>object?</c> rather than a separately-typed
/// variant per discrepancy type, because the same slot legitimately holds
/// a decimal (PriceMismatch, WeightMismatch), an int (DuplicateCarrierBilling
/// count), or a string (ZoneMismatch, CurrencyMismatch). System.Text.Json
/// serializes the boxed value naturally (number vs string) to match the
/// JSON shape in the spec - a full type hierarchy for 9 flat cases would be
/// overkill here.
///
/// Convention: Expected = customer/declared value, Actual = carrier invoice
/// value. For MissingCarrierInvoice/MissingCustomerCharge only the side
/// that exists is populated; the missing side is null. For the two
/// carrier-internal-inconsistency types there is no customer-side
/// "expected" value, so Expected is null and Actual lists the conflicting
/// values found. DuplicateCarrierBilling is the one deliberate exception to
/// the customer/carrier convention: it's a carrier-side data-quality signal,
/// not a customer-vs-carrier comparison, so Expected/Actual instead hold
/// the expected line count (1) vs. the observed count.
/// </summary>
public sealed record Discrepancy(
    DiscrepancyType Type,
    string TrackingNumber,
    object? Expected,
    object? Actual,
    decimal? Magnitude,
    string? Currency,
    string? Details = null);

public sealed record DiscrepancyReport(IReadOnlyList<Discrepancy> Discrepancies)
{
    public static DiscrepancyReport From(IEnumerable<Discrepancy> discrepancies) =>
        new(discrepancies as IReadOnlyList<Discrepancy> ?? discrepancies.ToList());
}
