using Zineps.Reconciliation;
using Xunit;

namespace Zineps.Reconciliation.Tests;

public class ReconcilerTests
{
    private static readonly ReconciliationOptions Options = ReconciliationOptions.Default;

    private static List<Discrepancy> Reconcile(
        IEnumerable<CarrierInvoiceLine> carrier, IEnumerable<CustomerCharge> customer, ReconciliationOptions? options = null) =>
        Reconciler.Reconcile(carrier, customer, options ?? Options).ToList();

    [Fact]
    public void Multi_parcel_carrier_lines_aggregate_before_comparison()
    {
        var carrier = new[]
        {
            new CarrierInvoiceLine("TRK1", 5.00m, 1.0m, "A", "EUR"),
            new CarrierInvoiceLine("TRK1", 7.50m, 2.0m, "A", "EUR"),
        };
        var customer = new[] { new CustomerCharge("TRK1", 12.50m, 3.0m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        Assert.Empty(result); // 5.00 + 7.50 == 12.50, 1.0 + 2.0 == 3.0 - aggregate matches exactly
    }

    [Fact]
    public void Carrier_only_and_customer_only_tracking_numbers_produce_distinct_discrepancy_types()
    {
        var carrier = new[] { new CarrierInvoiceLine("TRK-A", 10.00m, 1.0m, "A", "EUR") };
        var customer = new[] { new CustomerCharge("TRK-B", 10.00m, 1.0m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        Assert.Equal(2, result.Count);
        var missingCustomer = Assert.Single(result, d => d.TrackingNumber == "TRK-A");
        Assert.Equal(DiscrepancyType.MissingCustomerCharge, missingCustomer.Type);
        var missingCarrier = Assert.Single(result, d => d.TrackingNumber == "TRK-B");
        Assert.Equal(DiscrepancyType.MissingCarrierInvoice, missingCarrier.Type);
    }

    [Fact]
    public void Differences_exactly_at_tolerance_produce_no_discrepancy()
    {
        var carrier = new[] { new CarrierInvoiceLine("TRK1", 10.01m, 1.010m, "A", "EUR") };
        var customer = new[] { new CustomerCharge("TRK1", 10.00m, 1.000m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        Assert.Empty(result); // diff == tolerance (0.01 / 0.010) is noise, not flagged
    }

    [Fact]
    public void Differences_beyond_tolerance_produce_discrepancies()
    {
        var carrier = new[] { new CarrierInvoiceLine("TRK1", 10.02m, 1.011m, "A", "EUR") };
        var customer = new[] { new CustomerCharge("TRK1", 10.00m, 1.000m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        var price = Assert.Single(result, d => d.Type == DiscrepancyType.PriceMismatch);
        Assert.Equal(10.00m, price.Expected);
        Assert.Equal(10.02m, price.Actual);
        Assert.Equal(0.02m, price.Magnitude);
        Assert.Equal("EUR", price.Currency);

        var weight = Assert.Single(result, d => d.Type == DiscrepancyType.WeightMismatch);
        Assert.Equal(1.000m, weight.Expected);
        Assert.Equal(1.011m, weight.Actual);
    }

    [Fact]
    public void Duplicate_carrier_billing_is_detected_and_excluded_from_aggregate_total()
    {
        var carrier = new[]
        {
            new CarrierInvoiceLine("TRK1", 5.00m, 1.0m, "A", "EUR"),
            new CarrierInvoiceLine("TRK1", 5.00m, 1.0m, "A", "EUR"), // identical - suspected duplicate
        };
        var customer = new[] { new CustomerCharge("TRK1", 5.00m, 1.0m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        var duplicate = Assert.Single(result);
        Assert.Equal(DiscrepancyType.DuplicateCarrierBilling, duplicate.Type);
        Assert.Equal(2, duplicate.Actual);
        Assert.Equal(5.00m, duplicate.Magnitude); // (2 - 1) * 5.00 = suspected overcharge
        // No PriceMismatch/WeightMismatch: the duplicate was excluded from
        // the aggregate total instead of inflating it against the customer charge.
    }

    [Fact]
    public void Zone_mismatch_carries_expected_and_actual_values()
    {
        var carrier = new[] { new CarrierInvoiceLine("TRK1", 10.00m, 1.0m, "B", "EUR") };
        var customer = new[] { new CustomerCharge("TRK1", 10.00m, 1.0m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        var zone = Assert.Single(result);
        Assert.Equal(DiscrepancyType.ZoneMismatch, zone.Type);
        Assert.Equal("A", zone.Expected);
        Assert.Equal("B", zone.Actual);
        Assert.Null(zone.Magnitude); // categorical - magnitude is not applicable
    }

    [Fact]
    public void Inconsistent_zone_within_a_carrier_group_is_surfaced_not_silently_resolved()
    {
        var carrier = new[]
        {
            new CarrierInvoiceLine("TRK1", 5.00m, 1.0m, "A", "EUR"),
            new CarrierInvoiceLine("TRK1", 5.00m, 1.0m, "B", "EUR"), // conflicting zone, same tracking number
        };
        var customer = new[] { new CustomerCharge("TRK1", 10.00m, 2.0m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        var inconsistency = Assert.Single(result);
        Assert.Equal(DiscrepancyType.InconsistentCarrierZone, inconsistency.Type);
        Assert.Equal("A, B", inconsistency.Actual);
        // ZoneMismatch against the customer is deliberately skipped - the
        // aggregate zone is ambiguous, not simply different from the customer's.
    }

    [Fact]
    public void Inconsistent_currency_within_a_carrier_group_is_surfaced_and_skips_price_comparison()
    {
        var carrier = new[]
        {
            new CarrierInvoiceLine("TRK1", 5.00m, 1.0m, "A", "EUR"),
            new CarrierInvoiceLine("TRK1", 5.00m, 1.0m, "A", "USD"), // conflicting currency
        };
        var customer = new[] { new CustomerCharge("TRK1", 10.00m, 2.0m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        var inconsistency = Assert.Single(result, d => d.Type == DiscrepancyType.InconsistentCarrierCurrency);
        Assert.Equal("EUR, USD", inconsistency.Actual);
        Assert.DoesNotContain(result, d => d.Type is DiscrepancyType.PriceMismatch or DiscrepancyType.CurrencyMismatch);
    }

    [Fact]
    public void Cross_stream_currency_mismatch_skips_price_comparison_instead_of_diffing_raw_decimals()
    {
        var carrier = new[] { new CarrierInvoiceLine("TRK1", 10.00m, 1.0m, "A", "USD") };
        var customer = new[] { new CustomerCharge("TRK1", 10.00m, 1.0m, "A", "EUR") };

        var result = Reconcile(carrier, customer);

        var mismatch = Assert.Single(result);
        Assert.Equal(DiscrepancyType.CurrencyMismatch, mismatch.Type);
        Assert.Equal("EUR", mismatch.Expected);
        Assert.Equal("USD", mismatch.Actual);
    }

    [Fact]
    public void Out_of_order_input_fails_fast_instead_of_silently_misreconciling()
    {
        var carrier = new[]
        {
            new CarrierInvoiceLine("TRK2", 1.00m, 1.0m, "A", "EUR"),
            new CarrierInvoiceLine("TRK1", 1.00m, 1.0m, "A", "EUR"), // out of order
        };
        var customer = Array.Empty<CustomerCharge>();

        Assert.Throws<InvalidOperationException>(() => Reconcile(carrier, customer));
    }

    [Fact]
    public void Out_of_order_input_partway_through_the_stream_still_fails_fast()
    {
        // The ordering guard tracks the last key seen per stream, not just
        // the first pair - this proves it catches a violation that occurs
        // after several correctly-ordered entries, not only at position 0.
        var carrier = new[]
        {
            new CarrierInvoiceLine("TRK1", 1m, 1m, "A", "EUR"),
            new CarrierInvoiceLine("TRK3", 1m, 1m, "A", "EUR"),
            new CarrierInvoiceLine("TRK2", 1m, 1m, "A", "EUR"), // violates ordering mid-stream
        };

        Assert.Throws<InvalidOperationException>(() => Reconcile(carrier, Array.Empty<CustomerCharge>()));
    }

    [Fact]
    public void Both_inputs_empty_produce_no_discrepancies()
    {
        var result = Reconcile(Array.Empty<CarrierInvoiceLine>(), Array.Empty<CustomerCharge>());

        Assert.Empty(result);
    }

    [Fact]
    public void One_side_entirely_empty_reports_every_record_on_the_other_side_as_missing()
    {
        var carrier = new[] { new CarrierInvoiceLine("TRK1", 1m, 1m, "A", "EUR") };
        var customer = new[] { new CustomerCharge("TRK9", 1m, 1m, "A", "EUR") };

        var carrierOnly = Reconcile(carrier, Array.Empty<CustomerCharge>());
        var customerOnly = Reconcile(Array.Empty<CarrierInvoiceLine>(), customer);

        Assert.Equal(DiscrepancyType.MissingCustomerCharge, Assert.Single(carrierOnly).Type);
        Assert.Equal(DiscrepancyType.MissingCarrierInvoice, Assert.Single(customerOnly).Type);
    }

    [Theory]
    [InlineData(5.00, 1.0, "A", "EUR", 6.00, 1.0, "A", "EUR")] // different amount
    [InlineData(5.00, 1.0, "A", "EUR", 5.00, 2.0, "A", "EUR")] // different weight
    [InlineData(5.00, 1.0, "A", "EUR", 5.00, 1.0, "B", "EUR")] // different zone
    [InlineData(5.00, 1.0, "A", "EUR", 5.00, 1.0, "A", "USD")] // different currency
    public void Lines_differing_in_any_single_field_are_not_flagged_as_duplicates(
        decimal amount1, decimal weight1, string zone1, string currency1,
        decimal amount2, decimal weight2, string zone2, string currency2)
    {
        // The duplicate heuristic groups by the full (amount, weight, zone,
        // currency) tuple - this proves a difference in any one field alone
        // is enough to keep two lines from being (mis)treated as duplicates
        // of each other.
        var carrier = new[]
        {
            new CarrierInvoiceLine("TRK1", amount1, weight1, zone1, currency1),
            new CarrierInvoiceLine("TRK1", amount2, weight2, zone2, currency2),
        };
        var customer = new[] { new CustomerCharge("TRK1", amount1 + amount2, weight1 + weight2, zone1, currency1) };

        var result = Reconcile(carrier, customer);

        Assert.DoesNotContain(result, d => d.Type == DiscrepancyType.DuplicateCarrierBilling);
    }
}
