using System.Diagnostics;
using RapidPost.Carrier;
using Speedship.Carrier;
using Xunit;
using Zineps.Carriers;
using Zineps.Composition;

namespace Zineps.Composition.Tests;

public class CrossCarrierTests
{
    // Stand-in for real "business/calling code": it depends only on
    // ICarrierIntegration and has no idea which carrier it received.
    private static Task<CreateShipmentResult> Ship(ICarrierIntegration carrier, CreateShipmentRequest request) =>
        carrier.CreateShipmentAsync(request);

    public static IEnumerable<object[]> BothCarriers()
    {
        var options = new CarrierRuntimeOptions { TestMode = true };
        yield return new object[] { CarrierComposition.CreateSpeedship(new FakeSpeedshipClient(), options) };
        yield return new object[] { CarrierComposition.CreateRapidPost(new FakeRapidPostClient(), options) };
    }

    // The most important Part 4 test: the same calling code (`Ship`) works
    // against either carrier with zero branching on carrier type/name.
    [Theory]
    [MemberData(nameof(BothCarriers))]
    public async Task Same_calling_code_ships_through_either_carrier(ICarrierIntegration carrier)
    {
        var request = new CreateShipmentRequest("order-99", "1 Test St, Testville", 2.0m);

        var result = await Ship(carrier, request);

        Assert.False(string.IsNullOrWhiteSpace(result.TrackingNumber));
    }

    [Fact]
    public async Task TestMode_composes_a_deterministic_side_effect_free_Speedship()
    {
        var client = new FakeSpeedshipClient();
        var carrier = CarrierComposition.CreateSpeedship(client, new CarrierRuntimeOptions { TestMode = true });

        // With testMode's zero-jitter/no-op-delay collaborators, a transient
        // failure retries and resolves without any real waiting - this
        // would otherwise sleep for a randomized backoff, which has no
        // place in a deterministic CI run. Asserting only the result would
        // pass just as well if testMode were silently ignored (the retry
        // would simply take the real ~50-75ms backoff instead) - measured:
        // testMode:true consistently ~2ms, testMode:false consistently
        // ~55-75ms for this exact scenario, so the elapsed-time assertion
        // below is what actually distinguishes "composed deterministically"
        // from "happened to succeed slowly".
        client.EnqueueShipmentBehavior(ShipmentBehavior.ServiceUnavailable);

        var stopwatch = Stopwatch.StartNew();
        var result = await carrier.CreateShipmentAsync(new CreateShipmentRequest("order-1", "Addr", 1.0m));
        stopwatch.Stop();

        Assert.False(string.IsNullOrWhiteSpace(result.TrackingNumber));
        Assert.True(stopwatch.ElapsedMilliseconds < 30,
            $"Expected testMode's no-op delay/zero jitter to resolve near-instantly, took {stopwatch.ElapsedMilliseconds}ms.");
    }

    [Fact]
    public async Task TestMode_composes_a_deterministic_side_effect_free_RapidPost()
    {
        // RapidPost's fake has no artificial delay/randomness to begin
        // with, so testMode composes the exact same collaborators either
        // way - this test proves that going through the composition root
        // still produces a working, deterministic carrier, not that
        // anything was actually swapped.
        var carrier = CarrierComposition.CreateRapidPost(new FakeRapidPostClient(), new CarrierRuntimeOptions { TestMode = true });

        var result = await carrier.CreateShipmentAsync(new CreateShipmentRequest("order-2", "Addr", 1.0m));

        Assert.False(string.IsNullOrWhiteSpace(result.TrackingNumber));
    }
}
