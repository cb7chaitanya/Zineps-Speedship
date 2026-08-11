namespace Zineps.Reconciliation;

public sealed record CarrierInvoiceLine(
    string TrackingNumber,
    decimal Amount,
    decimal Weight,
    string Zone,
    string Currency);

public sealed record CustomerCharge(
    string TrackingNumber,
    decimal BilledAmount,
    decimal DeclaredWeight,
    string Zone,
    string Currency);

/// <summary>
/// A difference exactly equal to the tolerance is noise, not a discrepancy -
/// only differences strictly greater than the tolerance are flagged.
/// </summary>
public sealed record ReconciliationOptions(decimal PriceTolerance, decimal WeightTolerance)
{
    public static readonly ReconciliationOptions Default = new(PriceTolerance: 0.01m, WeightTolerance: 0.010m);
}
