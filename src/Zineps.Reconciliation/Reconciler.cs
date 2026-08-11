namespace Zineps.Reconciliation;

/// <summary>
/// Pure, deterministic reconciliation between carrier invoice lines and
/// customer charges. No current time, randomness, logging, or I/O - the
/// same inputs always produce the same discrepancies in the same order.
///
/// Streaming merge-join over both inputs, each assumed ordered by
/// trackingNumber (ordinal string comparison). Neither input is sorted or
/// materialized into a dictionary/global GroupBy here - both are walked
/// once via IEnumerator, consuming one trackingNumber's worth of carrier
/// lines at a time. Time is O(N + M); the matching algorithm's own working
/// memory is O(G), where G is the largest number of carrier lines sharing
/// one trackingNumber - this excludes whatever the caller does with the
/// returned (lazy) discrepancy sequence, e.g. materializing it is a
/// separate O(D) (see README for the full complexity discussion and the
/// ordering contract).
/// </summary>
public static class Reconciler
{
    public static IEnumerable<Discrepancy> Reconcile(
        IEnumerable<CarrierInvoiceLine> carrierLines,
        IEnumerable<CustomerCharge> customerCharges,
        ReconciliationOptions options)
    {
        using var carrier = carrierLines.GetEnumerator();
        using var customer = customerCharges.GetEnumerator();

        var hasCarrier = carrier.MoveNext();
        var hasCustomer = customer.MoveNext();

        string? lastCarrierKey = null;
        string? lastCustomerKey = null;

        while (hasCarrier || hasCustomer)
        {
            if (hasCarrier && (!hasCustomer || string.CompareOrdinal(carrier.Current.TrackingNumber, customer.Current.TrackingNumber) < 0))
            {
                // Carrier key has no matching customer key at this point in
                // either stream - carrier billed a shipment Zineps never
                // charged for.
                var key = carrier.Current.TrackingNumber;
                ValidateAscending(ref lastCarrierKey, key, "carrier");

                var (aggregate, groupDiscrepancies) = AggregateCarrierGroup(carrier, key, ref hasCarrier);
                foreach (var d in groupDiscrepancies)
                {
                    yield return d;
                }

                yield return MissingCustomerCharge(aggregate);
            }
            else if (hasCustomer && (!hasCarrier || string.CompareOrdinal(customer.Current.TrackingNumber, carrier.Current.TrackingNumber) < 0))
            {
                // Customer key has no matching carrier key - Zineps charged
                // for a shipment the carrier never invoiced.
                var key = customer.Current.TrackingNumber;
                ValidateAscending(ref lastCustomerKey, key, "customer");

                yield return MissingCarrierInvoice(customer.Current);
                hasCustomer = customer.MoveNext();
            }
            else
            {
                // Equal keys on both sides: aggregate the carrier group and
                // compare it against the single customer charge.
                var key = carrier.Current.TrackingNumber;
                ValidateAscending(ref lastCarrierKey, key, "carrier");
                ValidateAscending(ref lastCustomerKey, key, "customer");

                var (aggregate, groupDiscrepancies) = AggregateCarrierGroup(carrier, key, ref hasCarrier);
                foreach (var d in groupDiscrepancies)
                {
                    yield return d;
                }

                var customerCharge = customer.Current;
                hasCustomer = customer.MoveNext();

                foreach (var d in Compare(aggregate, customerCharge, options))
                {
                    yield return d;
                }
            }
        }
    }

    /// <summary>
    /// Consumes every consecutive carrier line for one trackingNumber,
    /// aggregates amount/weight, and surfaces (rather than silently
    /// resolving) any internal zone/currency conflict or suspected
    /// duplicate billing within the group. Bounded by G, the group size -
    /// this is the only place per-tracking-number state is held.
    /// </summary>
    private static (CarrierAggregate Aggregate, List<Discrepancy> Discrepancies) AggregateCarrierGroup(
        IEnumerator<CarrierInvoiceLine> carrier, string trackingNumber, ref bool hasCarrier)
    {
        var lines = new List<CarrierInvoiceLine>();
        while (hasCarrier && carrier.Current.TrackingNumber == trackingNumber)
        {
            lines.Add(carrier.Current);
            hasCarrier = carrier.MoveNext();
        }

        var discrepancies = new List<Discrepancy>();
        decimal totalAmount = 0m;
        decimal totalWeight = 0m;

        // Suspected-duplicate heuristic: carrier lines for this tracking
        // number that are identical across amount/weight/zone/currency.
        // The input has no parcel/invoice-line ID, so this is the best
        // available signal, not a guarantee - two genuinely distinct
        // parcels that happen to share every field would be (incorrectly)
        // treated as one duplicate group. In production, preserve the
        // carrier's own invoice-line ID and key duplicate detection on
        // that durable identifier instead.
        foreach (var group in lines.GroupBy(l => (l.Amount, l.Weight, l.Zone, l.Currency)))
        {
            // Each distinct (amount, weight, zone, currency) combination
            // counts once toward the aggregate, whether it appears once or
            // several times. This is a deliberate choice: excluding the
            // extra copies from the total avoids turning a known/suspected
            // duplicate into a misleading PriceMismatch against the
            // customer charge. The exclusion itself is reported separately
            // via DuplicateCarrierBilling below, so it isn't silently lost.
            totalAmount += group.Key.Amount;
            totalWeight += group.Key.Weight;

            var count = group.Count();
            if (count > 1)
            {
                discrepancies.Add(new Discrepancy(
                    DiscrepancyType.DuplicateCarrierBilling,
                    trackingNumber,
                    Expected: 1,
                    Actual: count,
                    Magnitude: group.Key.Amount * (count - 1),
                    Currency: group.Key.Currency,
                    Details: $"{count} identical carrier lines (amount={group.Key.Amount}, weight={group.Key.Weight}, zone={group.Key.Zone}); only one counted toward the aggregate total."));
            }
        }

        var distinctZones = lines.Select(l => l.Zone).Distinct().ToList();
        var distinctCurrencies = lines.Select(l => l.Currency).Distinct().ToList();

        if (distinctZones.Count > 1)
        {
            discrepancies.Add(new Discrepancy(
                DiscrepancyType.InconsistentCarrierZone,
                trackingNumber,
                Expected: null,
                Actual: string.Join(", ", distinctZones),
                Magnitude: null,
                Currency: null,
                Details: "Carrier invoice lines for this tracking number report conflicting zones; not silently resolved to the first value."));
        }

        if (distinctCurrencies.Count > 1)
        {
            discrepancies.Add(new Discrepancy(
                DiscrepancyType.InconsistentCarrierCurrency,
                trackingNumber,
                Expected: null,
                Actual: string.Join(", ", distinctCurrencies),
                Magnitude: null,
                Currency: null,
                Details: "Carrier invoice lines for this tracking number report conflicting currencies; not silently resolved to the first value."));
        }

        var aggregate = new CarrierAggregate(
            trackingNumber,
            totalAmount,
            totalWeight,
            distinctZones.Count == 1 ? distinctZones[0] : null,
            distinctCurrencies.Count == 1 ? distinctCurrencies[0] : null);

        return (aggregate, discrepancies);
    }

    private static IEnumerable<Discrepancy> Compare(CarrierAggregate carrier, CustomerCharge customer, ReconciliationOptions options)
    {
        if (carrier.Currency is not null && !string.Equals(carrier.Currency, customer.Currency, StringComparison.Ordinal))
        {
            // Cross-currency reconciliation is out of scope; amounts are
            // only directly compared when currencies match. Flag it and
            // skip the price comparison rather than diffing raw decimals
            // across currencies.
            yield return new Discrepancy(
                DiscrepancyType.CurrencyMismatch,
                carrier.TrackingNumber,
                Expected: customer.Currency,
                Actual: carrier.Currency,
                Magnitude: null,
                Currency: null,
                Details: "Cross-currency reconciliation is out of scope; amounts were not compared.");
        }
        else if (carrier.Currency is not null)
        {
            var priceDiff = carrier.TotalAmount - customer.BilledAmount;
            if (Math.Abs(priceDiff) > options.PriceTolerance)
            {
                yield return new Discrepancy(
                    DiscrepancyType.PriceMismatch,
                    carrier.TrackingNumber,
                    Expected: customer.BilledAmount,
                    Actual: carrier.TotalAmount,
                    Magnitude: Math.Abs(priceDiff),
                    Currency: customer.Currency);
            }
        }
        // else: carrier.Currency is null because the group itself had
        // conflicting currencies - already reported as
        // InconsistentCarrierCurrency, so price comparison is skipped
        // rather than comparing against an ambiguous aggregate.

        var weightDiff = carrier.TotalWeight - customer.DeclaredWeight;
        if (Math.Abs(weightDiff) > options.WeightTolerance)
        {
            yield return new Discrepancy(
                DiscrepancyType.WeightMismatch,
                carrier.TrackingNumber,
                Expected: customer.DeclaredWeight,
                Actual: carrier.TotalWeight,
                Magnitude: Math.Abs(weightDiff),
                Currency: null);
        }

        if (carrier.Zone is not null && !string.Equals(carrier.Zone, customer.Zone, StringComparison.Ordinal))
        {
            yield return new Discrepancy(
                DiscrepancyType.ZoneMismatch,
                carrier.TrackingNumber,
                Expected: customer.Zone,
                Actual: carrier.Zone,
                Magnitude: null,
                Currency: null);
        }
        // else if carrier.Zone is null: already reported as InconsistentCarrierZone.
    }

    private static Discrepancy MissingCustomerCharge(CarrierAggregate aggregate) =>
        new(
            DiscrepancyType.MissingCustomerCharge,
            aggregate.TrackingNumber,
            Expected: null,
            Actual: aggregate.TotalAmount,
            Magnitude: null,
            Currency: aggregate.Currency,
            Details: "Carrier invoice line(s) exist for this tracking number but no matching customer charge was found.");

    private static Discrepancy MissingCarrierInvoice(CustomerCharge customer) =>
        new(
            DiscrepancyType.MissingCarrierInvoice,
            customer.TrackingNumber,
            Expected: customer.BilledAmount,
            Actual: null,
            Magnitude: null,
            Currency: customer.Currency,
            Details: "Customer was charged for this tracking number but no carrier invoice line was found.");

    /// <summary>
    /// Fails fast on out-of-order input rather than silently producing
    /// wrong reconciliation results. O(1) per distinct key, so it doesn't
    /// change the O(N + M) bound.
    /// </summary>
    private static void ValidateAscending(ref string? lastKey, string currentKey, string streamName)
    {
        if (lastKey is not null && string.CompareOrdinal(currentKey, lastKey) < 0)
        {
            throw new InvalidOperationException(
                $"Reconcile requires the {streamName} stream to be ordered by trackingNumber (ordinal comparison). " +
                $"Found '{currentKey}' after '{lastKey}'.");
        }

        lastKey = currentKey;
    }

    private sealed record CarrierAggregate(
        string TrackingNumber,
        decimal TotalAmount,
        decimal TotalWeight,
        string? Zone,
        string? Currency);
}
