# Zineps Backend Assessment

A .NET 10 / C# implementation of a carrier-integration platform: a business-facing
`ICarrierIntegration` contract implemented by two structurally different carriers
(bearer-token and HMAC), a concurrency-safe token provider extracted as a reusable
component, and a pure streaming reconciliation engine for matching carrier invoices
against customer charges. The second carrier exists specifically to prove the
abstraction holds under a real extension, not just in theory.

## Setup

```bash
dotnet restore
dotnet build
dotnet test
```

Docker (runs restore, build, and the full test suite as part of the image build —
`docker build .` fails if any test fails):

```bash
docker build .
```

Verified while preparing this submission: **44 tests, 0 failures**, both via `dotnet test`
and inside a clean `docker build --no-cache .`.

## Project structure

```text
src/
  Zineps.Carriers       ICarrierIntegration + shared business models. Carrier-neutral,
                         no auth/transport concerns. Both carriers depend on it; it
                         depends on nothing.
  Speedship.Carrier     Bearer-token carrier: 401 handling, transient retry, label
                         polling. Auth delegated entirely to Zineps.Auth.
  RapidPost.Carrier     HMAC-signed carrier: own DTOs, own signing, no TokenProvider.
  Zineps.Auth           TokenProvider — concurrency-safe token cache / single-flight
                         refresh. Reusable by any bearer-token carrier.
  Zineps.Reconciliation Pure streaming reconciliation engine. No dependency on any
                         carrier project.
  Zineps.Composition    The one place that knows both concrete carrier types, and
                         where testMode is decided.
```

```text
                     ICarrierIntegration
                    /                   \
             Speedship                RapidPost
                  |                       |
            bearer token               HMAC
                  |
            TokenProvider
```

`ICarrierIntegration` exposes two methods — `CreateShipmentAsync`, `GetLabelAsync` —
and nothing about how a carrier authenticates or what its wire format looks like.

## Key engineering decisions

### Carrier abstraction

`ICarrierIntegration` describes business capabilities only. Speedship authenticates
with a cached bearer token; RapidPost signs each request with HMAC and has no token
at all. Adding RapidPost required zero changes to the interface and zero changes to
Speedship's logic. The only change *anywhere* in Speedship's project was one `using`
line, because the shared contract and models live in their own `Zineps.Carriers`
project rather than inside Speedship's (avoiding "RapidPost depends on a project
called Speedship just to get an interface"). That's the actual proof the seam holds,
not a claim about it. See `CrossCarrierTests`.

### Idempotency and ambiguous failure

`clientRef` identifies the logical shipment operation, not a specific HTTP attempt.
If a shipment is created but the response is lost — the classic "did it work?"
timeout — retrying with the same `clientRef` must return the original shipment, not
create a second one. The fake carrier enforces this server-side. The way a real
carrier would.

`ConcurrentDictionary<string, Lazy<T>>` makes this safe under concurrent duplicate
calls too: the dictionary factory constructs only the `Lazy` wrapper, never the
shipment itself, because `GetOrAdd`'s factory can run more than once under
contention. Putting the actual side effect there would risk creating two shipments.
The real work happens inside the winning `Lazy`'s `.Value`, which is guaranteed to
run exactly once regardless of how many threads race to read it.

### Authentication and single-flight refresh

A valid cached token is a lock-free read. No semaphore touched. A missing or
near-expiry token (30s safety margin by default) goes through a `SemaphoreSlim` with
double-checked locking, so N concurrent callers with no valid token produce exactly
one refresh call, not N. Token and expiry are published together as one immutable
snapshot, never as two separately-mutable fields, so a reader can never see a token
paired with the wrong expiry. Failed refreshes are never cached. A stale 401 for an
old token can't invalidate a newer token another caller already refreshed to
(`Interlocked.CompareExchange`-based check-and-clear).

Single-flight is per `TokenProvider` instance. Per process, not distributed across
hosts. That's a deliberate scope boundary, not an oversight.

### Retry discipline

| Failure | Behavior |
|---|---|
| 429 / 503 / timeout | bounded retry with backoff + jitter |
| 401 | invalidate token, refresh, retry exactly once |
| second 401 | fail |
| validation / 400 | do not retry |
| label-not-ready 404 | bounded label polling only |

These are separate policies because they represent different failure semantics.
a bad credential, a transient server hiccup, a permanently invalid request, and
"not ready yet" all call for different responses. Folding them into one generic
retry loop would make the maximum possible request count for any given call much
harder to state and reason about.

### Reconciliation

Pure, deterministic, no I/O. Same input always produces the same output. Both
input streams must already be ordered by `trackingNumber`; the engine walks them
once as a streaming merge-join, never sorts internally, and never loads the full
input into a dictionary. Carrier lines for one tracking number are aggregated
(summed) before any comparison against the customer charge, never compared line by
line. Configurable price/weight tolerances. Missing-on-carrier and
missing-on-customer are distinct discrepancy types. Suspected duplicate carrier
billing is detected and excluded from the aggregate total rather than silently
inflating it. Zone and currency conflicts, within a carrier group, or between
carrier and customer, are surfaced as discrepancies rather than resolved by
picking the first value seen.

```text
Time:                    O(N + M)
Matching working memory: O(G). G = largest single tracking-number carrier group
Materialized report:     O(D). D = number of discrepancies
```

`O(G)` is the engine's own working memory. If the caller materializes the full
discrepancy report (rather than streaming it), that's an additional `O(D)` — the
two are not the same number and the total is not just `O(G)`.

## Assumptions

- Reconciliation inputs are pre-ordered by `trackingNumber` (ordinal comparison).
  the engine validates this and fails fast rather than silently misreconciling.
- At most one `CustomerCharge` exists per `trackingNumber`. The assignment only
  specifies one-to-many on the carrier side; violating this produces a
  misclassified discrepancy rather than a crash. A known, documented edge case.
- A reconciliation batch is single-currency; no FX conversion. Mismatches are
  surfaced, never subtracted across currencies.
- Duplicate carrier billing detection is heuristic, because the given schema has no
  parcel/invoice-line identifier to key on.
- The caller supplies a stable `clientRef` across retries of the same logical
  shipment.
- `TokenProvider` single-flight is per process/instance, not distributed.

## Intentional trade-offs / what I did not build

**No real carrier HTTP.** The assignment calls for simulated integrations, so both
carrier clients are in-memory fakes. The adapters are shaped so a real
`HttpClient`-based client could replace the fake without touching business-facing
callers.

**No generic authentication framework.** Bearer-token lifecycle and HMAC signing
are different problems with different failure modes. I kept them inside their
respective adapters rather than inventing an `IAuthStrategy` to generalize an
implementation detail that only two carriers happen to share superficially.

**No distributed token single-flight.** `TokenProvider` coordinates within one
process. Global coordination (Redis, SQL-backed locks) adds real operational
complexity and should only be introduced if "one refresh per host" is actually a
problem at the target scale — not by default.

**No FX conversion.** Currency identity is retained through every aggregate, and
mismatches are surfaced as their own discrepancy type instead of subtracting
incomparable monetary values. Conversion rates/policy are a business decision
outside this task's scope.

**Duplicate detection is heuristic.** Without a carrier parcel/invoice-line ID,
two genuinely distinct parcels that happen to share every field are
indistinguishable from a duplicate. Production ingestion should preserve the
carrier's own line ID and key on that instead.

**No HMAC replay protection.** RapidPost's signature proves real
sign/verify, timestamp is part of the signed payload, but there's no
replay-window or nonce enforcement. Not required to prove the auth-strategy
difference, and adding it wouldn't change what Part 4 is actually testing.

**No full resilience stack for RapidPost.** RapidPost doesn't replicate
Speedship's entire failure-simulation surface (transient retry, idempotency
dictionary, lost-response modeling). It exists to prove the carrier abstraction
extends cleanly, not to be a second full implementation.

**Bounded label polling, not event-driven completion.** Simple for the caller,
appropriate for this assessment. At scale, label generation transitioning through
a `pending` state with webhook/background completion would avoid tying request
latency to eventual consistency.

## Scaling reconciliation

Don't load a week's 1M+ rows into application dictionaries. Stream both sides
already ordered by `trackingNumber`. In SQL, an indexed query with
`ORDER BY tracking_number` and a forward-only reader, not an in-memory sort. For
parallel processing, partition both carrier and customer records by a stable hash
of `trackingNumber`; every record for a given tracking number must land in the
same partition, and each partition reconciles independently with the same
streaming algorithm. Not implemented here — this is the shape the production
version would take.

## Exactly-once reconciliation on Azure Functions

I'd assume Azure Functions / queue delivery is at-least-once, not exactly-once —
duplicate deliveries are expected, not exceptional. The function itself does not
execute exactly once; the *effects* do:

```text
stable run key, e.g. (carrierId, invoiceId)
        ↓
SQL unique constraint / transactional claim
        ↓
perform reconciliation + idempotent result writes
        ↓
mark run completed
```

A duplicate delivery either loses the unique-constraint race and should return the
already-completed run's result instead of redoing the work, or arrives before the
first attempt finished and can safely resume it, because the writes underneath
are themselves idempotent, keyed on the same run key. The queue owns delivery; the
SQL constraint owns correctness. Not implemented in code. `Zineps.Reconciliation`
stays a pure function; this is how it would be wrapped.

## Carrier isolation

Resilience budgets should be scoped per carrier, not shared: concurrency limits,
timeouts, circuit breakers, retry budgets, rate limits, and separate queue/worker
partitions where volume justifies it. A failing carrier should exhaust its own
capacity, not the platform's. If RapidPost starts timing out, its concurrency
budget fills and its breaker opens. Speedship, UPS, DPD, PostNL keep processing
on their own budgets. Not implemented as infrastructure here (this assessment has
no real concurrency-limiting middleware); it's the reasoning that would justify
adding one per carrier instead of a single global limiter.

## Testing

Tests focus on failure modes and invariants, not happy-path volume. 44 total,
concentrated on the properties that are easy to claim and easy to get wrong.

- concurrent callers with no cached token produce exactly one auth refresh
  (genuinely concurrent, via `Task.Run`, not just many tasks queued on one thread)
- concurrent duplicate `clientRef` calls create exactly one shipment
- a lost response, retried with the same `clientRef`, returns the original shipment
- 401 gets exactly one re-auth retry; a second 401 fails, no loop
- transient retry/backoff is bounded to an exact, provable request count
- token expiry boundary tested exactly, via a fake clock, no real waiting needed
- a failed token refresh is never cached; the next caller gets a clean attempt
- a stale token invalidation can't clear a newer token another caller refreshed to
- multi-parcel carrier lines aggregate before comparison
- price/weight tolerance boundaries (exactly-at vs. beyond)
- duplicate / missing-carrier / missing-customer reconciliation cases
- the same calling code works against Speedship and RapidPost with zero branching
- RapidPost rejects a request signed with the wrong secret

## testMode

Test mode is selected at composition time (`Zineps.Composition.CarrierComposition`),
not scattered through business logic. Nondeterministic collaborators — retry jitter,
backoff delay — are swapped there, once, per carrier. There is no `if (testMode)`
anywhere inside retry, auth, or reconciliation logic. RapidPost's fake has no
jitter or delay to begin with, so `testMode` has nothing to swap for it — it still
routes through the same composition method, for consistency, not because it needs
to. The principle: **test mode changes composition, not business behavior.**

## What I would do with more time

1. Replace the in-memory fakes with real `HttpClient`-based carrier clients behind
   the same adapters.
2. Add durable, SQL-backed idempotency and reconciliation-run state.
3. Add production per-carrier bulkheads, circuit breakers, and rate limits.
4. Add metrics/tracing: retry counts, auth refresh rate, latency, reconciliation
   discrepancy rates, per-carrier health.
5. Add real secret management (Azure Key Vault) for RapidPost's HMAC key instead
   of a hardcoded test default.
6. Preserve carrier parcel/invoice-line IDs so duplicate detection stops being
   heuristic; extend reconciliation to mixed-currency/FX if the product needs it.
7. Move label completion toward webhook/event-driven delivery instead of polling.

## Engineering culture

I do my best work on teams with high ownership and low ego, where people say what
they actually think instead of managing each other's feelings around a decision.
I like engineers who care about correctness but also know when a simple solution
is the right call, and who'll push back openly on reasoning they think is wrong
rather than let it slide. The one thing I ask of the people I work with is honest,
direct feedback, and I keep an open communication channel for this. If something I built 
or argued for is weak, tell me early and tell me why, and I'll do the same in return.  
