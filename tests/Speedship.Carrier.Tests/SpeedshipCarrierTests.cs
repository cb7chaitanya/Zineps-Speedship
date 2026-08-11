using Speedship.Carrier;
using Xunit;
using Zineps.Carriers;

namespace Speedship.Carrier.Tests;

public class SpeedshipCarrierTests
{
    private static CreateShipmentRequest Request(string clientRef) =>
        new(clientRef, "1 Test St, Testville", 1.5m);

    private static SpeedshipCarrierIntegration NewIntegration(FakeSpeedshipClient client) =>
        new(client, maxTransientAttempts: 3, maxLabelPolls: 3, labelPollDelay: TimeSpan.FromMilliseconds(5));

    // ---- Auth: caching ----

    [Fact]
    public async Task Sequential_requests_reuse_cached_token()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        await carrier.CreateShipmentAsync(Request("ref-1"));
        await carrier.CreateShipmentAsync(Request("ref-2"));
        await carrier.CreateShipmentAsync(Request("ref-3"));

        Assert.Equal(1, client.AuthRequestCount);
    }

    // ---- Auth: single-flight ----

    [Fact]
    public async Task Fifty_concurrent_calls_with_no_cached_token_trigger_exactly_one_auth_call()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        // FakeSpeedshipClient's methods all resolve via Task.FromResult (no
        // real suspension), so `.Select(i => carrier.CreateShipmentAsync(...))`
        // alone would run each call to full synchronous completion, one at a
        // time, on this single thread before the next one even starts -
        // "50 concurrent calls" in name only, with zero genuine overlap.
        // Task.Run forces each call onto its own thread-pool thread so they
        // can genuinely race on TokenProvider's cache check/semaphore.
        var tasks = Enumerable.Range(0, 50)
            .Select(i => Task.Run(() => carrier.CreateShipmentAsync(Request($"ref-{i}"))))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, client.AuthRequestCount);
    }

    // ---- Idempotency ----

    [Fact]
    public async Task Same_clientRef_twice_returns_same_tracking_number()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        var first = await carrier.CreateShipmentAsync(Request("dup-ref"));
        var second = await carrier.CreateShipmentAsync(Request("dup-ref"));

        Assert.Equal(first.TrackingNumber, second.TrackingNumber);
        Assert.Equal(1, client.CreatedShipmentCount);
    }

    [Fact]
    public async Task Many_concurrent_calls_with_same_clientRef_create_exactly_one_shipment()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        // Task.Run, not a plain `.Select`, for the same reason as the
        // single-flight-auth test above: without it every call would run to
        // completion synchronously and sequentially, never actually
        // contending on the ConcurrentDictionary<string, Lazy<T>> below.
        var tasks = Enumerable.Range(0, 50)
            .Select(_ => Task.Run(() => carrier.CreateShipmentAsync(Request("shared-ref"))))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, client.CreatedShipmentCount);
        Assert.All(results, r => Assert.Equal(results[0].TrackingNumber, r.TrackingNumber));
    }

    // ---- Lost response ----

    [Fact]
    public async Task Shipment_created_but_response_lost_then_retry_returns_same_shipment()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        // First attempt: Speedship creates the shipment server-side but the
        // caller only ever observes a timeout (lost ack).
        client.EnqueueShipmentBehavior(ShipmentBehavior.TimeoutAfterProcessing);
        client.EnqueueShipmentBehavior(ShipmentBehavior.TimeoutAfterProcessing);
        client.EnqueueShipmentBehavior(ShipmentBehavior.TimeoutAfterProcessing);

        await Assert.ThrowsAsync<CarrierException>(() => carrier.CreateShipmentAsync(Request("lost-ack-ref")));

        // Caller times out and retries with the same clientRef.
        var result = await carrier.CreateShipmentAsync(Request("lost-ack-ref"));

        Assert.Equal(1, client.CreatedShipmentCount);
        Assert.NotNull(result.TrackingNumber);
    }

    // ---- Re-auth ----

    [Fact]
    public async Task Unauthorized_then_refresh_then_success()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        client.EnqueueShipmentBehavior(ShipmentBehavior.Unauthorized);

        var result = await carrier.CreateShipmentAsync(Request("reauth-ref"));

        Assert.NotNull(result.TrackingNumber);
        Assert.Equal(2, client.AuthRequestCount); // initial token + one refresh
        Assert.Equal(1, client.CreatedShipmentCount);
    }

    [Fact]
    public async Task Unauthorized_then_refresh_then_unauthorized_again_fails()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        client.EnqueueShipmentBehavior(ShipmentBehavior.Unauthorized);
        client.EnqueueShipmentBehavior(ShipmentBehavior.Unauthorized);

        var ex = await Assert.ThrowsAsync<CarrierException>(() => carrier.CreateShipmentAsync(Request("reauth-fail-ref")));

        Assert.Equal(CarrierErrorType.Unauthorized, ex.ErrorType);
        Assert.Equal(2, client.AuthRequestCount); // initial token + one refresh, no more
    }

    // ---- Transient failures ----

    [Fact]
    public async Task ServiceUnavailable_then_success_retries_transparently()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        client.EnqueueShipmentBehavior(ShipmentBehavior.ServiceUnavailable);

        var result = await carrier.CreateShipmentAsync(Request("transient-ref"));

        Assert.NotNull(result.TrackingNumber);
        Assert.Equal(1, client.CreatedShipmentCount);
    }

    [Fact]
    public async Task ValidationFailure_is_not_retried()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        client.EnqueueShipmentBehavior(ShipmentBehavior.ValidationFailure);

        var ex = await Assert.ThrowsAsync<CarrierException>(() => carrier.CreateShipmentAsync(Request("bad-ref")));

        Assert.Equal(CarrierErrorType.Validation, ex.ErrorType);
        Assert.Equal(1, client.ShipmentRequestCount); // exactly one attempt, no retry
    }

    [Fact]
    public async Task Transient_failure_succeeds_exactly_on_the_final_allowed_attempt()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        // maxTransientAttempts = 3: two failures use up attempts 1 and 2,
        // success must come from attempt 3 - the last one allowed.
        client.EnqueueShipmentBehavior(ShipmentBehavior.ServiceUnavailable);
        client.EnqueueShipmentBehavior(ShipmentBehavior.TooManyRequests);

        var result = await carrier.CreateShipmentAsync(Request("boundary-ref"));

        Assert.NotNull(result.TrackingNumber);
        Assert.Equal(3, client.ShipmentRequestCount);
    }

    [Fact]
    public async Task Three_consecutive_transient_failures_exhaust_the_budget_with_no_fourth_attempt()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        client.EnqueueShipmentBehavior(ShipmentBehavior.ServiceUnavailable);
        client.EnqueueShipmentBehavior(ShipmentBehavior.ServiceUnavailable);
        client.EnqueueShipmentBehavior(ShipmentBehavior.ServiceUnavailable);
        // No 4th enqueued behavior - if the implementation attempted a 4th
        // time, it would get the default Success and this test would fail
        // its exception-thrown assertion instead of its count assertion.

        var ex = await Assert.ThrowsAsync<CarrierException>(() => carrier.CreateShipmentAsync(Request("exhaust-ref")));

        Assert.Equal(CarrierErrorType.Transient, ex.ErrorType);
        Assert.Equal(3, client.ShipmentRequestCount);
    }

    [Fact]
    public async Task Worst_case_401_then_transient_retries_is_at_most_four_shipment_requests()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);

        // 1 Unauthorized (consumes the whole first attempt), then 2
        // transient failures on the re-authed retry budget, succeeding on
        // its 3rd/final attempt - 1 + 3 = 4 total calls to /shipments,
        // matching the README's stated worst-case bound exactly.
        client.EnqueueShipmentBehavior(ShipmentBehavior.Unauthorized);
        client.EnqueueShipmentBehavior(ShipmentBehavior.ServiceUnavailable);
        client.EnqueueShipmentBehavior(ShipmentBehavior.TooManyRequests);

        var result = await carrier.CreateShipmentAsync(Request("worst-case-ref"));

        Assert.NotNull(result.TrackingNumber);
        Assert.Equal(4, client.ShipmentRequestCount);
        Assert.Equal(2, client.AuthRequestCount);
    }

    // ---- Label eventual consistency ----

    [Fact]
    public async Task Label_not_ready_twice_then_success()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);
        var shipment = await carrier.CreateShipmentAsync(Request("label-ref"));

        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);

        var label = await carrier.GetLabelAsync(shipment.TrackingNumber);

        Assert.False(string.IsNullOrWhiteSpace(label.LabelBase64));
    }

    [Fact]
    public async Task Label_never_ready_fails_with_bounded_LabelNotReady()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);
        var shipment = await carrier.CreateShipmentAsync(Request("label-ref-2"));

        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);

        var ex = await Assert.ThrowsAsync<CarrierException>(() => carrier.GetLabelAsync(shipment.TrackingNumber));

        Assert.Equal(CarrierErrorType.LabelNotReady, ex.ErrorType);
    }

    [Fact]
    public async Task Label_polling_never_exceeds_the_configured_cap()
    {
        var client = new FakeSpeedshipClient();
        var carrier = NewIntegration(client);
        var shipment = await carrier.CreateShipmentAsync(Request("cap-ref"));

        // Exactly maxLabelPolls (3) NotReady responses, then a Success that
        // must never be reached if polling correctly stops at the cap. If
        // it polled a 4th time, it would dequeue this Success and wrongly
        // return instead of throwing - this is what actually distinguishes
        // "stops at exactly 3" from "stops at 3-or-more".
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.NotReady);
        client.EnqueueLabelBehavior(LabelBehavior.Success);

        var ex = await Assert.ThrowsAsync<CarrierException>(() => carrier.GetLabelAsync(shipment.TrackingNumber));

        Assert.Equal(CarrierErrorType.LabelNotReady, ex.ErrorType);
    }
}
