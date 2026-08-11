using Zineps.Auth;
using Zineps.Carriers;

namespace Speedship.Carrier;

/// <summary>
/// ICarrierIntegration for the simulated Speedship API. Owns one-time 401
/// re-auth, bounded transient retry, and bounded label polling. Token
/// caching/single-flight refresh itself lives in Zineps.Auth's
/// TokenProvider (see Part 3) - Speedship just supplies the refresh
/// delegate and consumes tokens through it. Authentication is intentionally
/// not exposed on the public interface — it's an implementation detail.
/// </summary>
public sealed class SpeedshipCarrierIntegration : ICarrierIntegration
{
    private readonly FakeSpeedshipClient _client;
    private readonly TokenProvider _tokenProvider;
    private readonly int _maxTransientAttempts;
    private readonly int _maxLabelPolls;
    private readonly TimeSpan _labelPollDelay;
    private readonly Func<int, int> _jitterMs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public SpeedshipCarrierIntegration(
        FakeSpeedshipClient client,
        TimeSpan? tokenExpirySafetyWindow = null,
        int maxTransientAttempts = 3,
        int maxLabelPolls = 3,
        TimeSpan? labelPollDelay = null,
        Func<int, int>? jitterMs = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _client = client;
        _tokenProvider = new TokenProvider(
            refresh: async ct =>
            {
                var response = await client.RequestTokenAsync(ct);
                return new TokenResponse(response.Token, TimeSpan.FromSeconds(response.ExpiresInSeconds));
            },
            refreshSafetyMargin: tokenExpirySafetyWindow);
        _maxTransientAttempts = maxTransientAttempts;
        _maxLabelPolls = maxLabelPolls;
        _labelPollDelay = labelPollDelay ?? TimeSpan.FromMilliseconds(50);
        _jitterMs = jitterMs ?? (maxExclusive => Random.Shared.Next(0, maxExclusive));
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Composition-time seam for the "testMode" requirement: rather than
    /// scattering `if (testMode)` through the retry/polling logic below,
    /// testMode picks deterministic, no-op collaborators (zero jitter, no
    /// real delay) once, here, at construction. Everything else - retry
    /// counts, single-flight auth, idempotency - is exactly the same code
    /// path as production. Wire this into DI as
    /// `services.AddSingleton&lt;ICarrierIntegration&gt;(sp =&gt;
    /// SpeedshipCarrierIntegration.Create(sp.GetRequiredService&lt;FakeSpeedshipClient&gt;(), testMode))`.
    /// </summary>
    public static SpeedshipCarrierIntegration Create(FakeSpeedshipClient client, bool testMode) =>
        testMode
            ? new SpeedshipCarrierIntegration(client, labelPollDelay: TimeSpan.Zero, jitterMs: _ => 0, delay: (_, _) => Task.CompletedTask)
            : new SpeedshipCarrierIntegration(client);

    public async Task<CreateShipmentResult> CreateShipmentAsync(
        CreateShipmentRequest request,
        CancellationToken cancellationToken = default)
    {
        // clientRef is the carrier idempotency key. Retrying after an
        // ambiguous timeout must not create another shipment - the fake
        // (and a real Speedship) dedupes on it server-side.
        var response = await ExecuteAsync(
            token => CallCreateShipmentAsync(token, request, cancellationToken),
            cancellationToken);

        return new CreateShipmentResult(response.CarrierTrackingNumber);
    }

    public async Task<LabelResult> GetLabelAsync(
        string trackingNumber,
        CancellationToken cancellationToken = default)
    {
        // Label generation is eventually consistent: right after shipment
        // creation, Speedship may not have rendered the PDF yet. We poll a
        // bounded number of times rather than forever. This 404 is
        // deliberately NOT routed through the generic transient retry
        // policy below - it's a distinct, expected condition, not a
        // failure of the label endpoint itself.
        for (var attempt = 1; attempt <= _maxLabelPolls; attempt++)
        {
            try
            {
                var response = await ExecuteAsync(
                    token => CallGetLabelAsync(token, trackingNumber, cancellationToken),
                    cancellationToken);
                return new LabelResult(response.LabelBase64);
            }
            catch (CarrierException ex) when (ex.ErrorType == CarrierErrorType.LabelNotReady)
            {
                if (attempt == _maxLabelPolls)
                {
                    throw new CarrierException(
                        CarrierErrorType.LabelNotReady,
                        $"Label for tracking number '{trackingNumber}' was not ready after {_maxLabelPolls} polling attempts.",
                        ex);
                }

                await _delay(_labelPollDelay, cancellationToken);
            }
        }

        throw new InvalidOperationException("Unreachable: loop above always returns or throws.");
    }

    /// <summary>
    /// Acquires a token, runs the operation under the generic transient
    /// retry policy, and gives it exactly one extra attempt with a fresh
    /// token if it fails with 401. A second 401 after re-auth fails hard -
    /// there is no further retry.
    /// </summary>
    private async Task<T> ExecuteAsync<T>(Func<string, Task<T>> operation, CancellationToken cancellationToken)
    {
        var token = await _tokenProvider.GetTokenAsync(cancellationToken);

        try
        {
            return await ExecuteWithTransientRetryAsync(() => operation(token), cancellationToken);
        }
        catch (CarrierException ex) when (ex.ErrorType == CarrierErrorType.Unauthorized)
        {
            // Only invalidate if `token` is still the cached one - another
            // concurrent caller may already have refreshed past it, and a
            // delayed 401 for the old token must not discard that newer one.
            _tokenProvider.InvalidateIfCurrent(token);
            var refreshedToken = await _tokenProvider.GetTokenAsync(cancellationToken);
            return await ExecuteWithTransientRetryAsync(() => operation(refreshedToken), cancellationToken);
        }
    }

    /// <summary>
    /// Bounded retry for 429/503/timeout only. 400 and 401 propagate on
    /// the first attempt - they are not transient. With
    /// maxTransientAttempts = 3 an operation runs at most 3 times here.
    /// </summary>
    private async Task<T> ExecuteWithTransientRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= _maxTransientAttempts; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (CarrierException ex) when (IsTransient(ex.ErrorType) && attempt < _maxTransientAttempts)
            {
                var backoff = TimeSpan.FromMilliseconds(50 * Math.Pow(2, attempt - 1));
                var jitter = TimeSpan.FromMilliseconds(_jitterMs(25));
                await _delay(backoff + jitter, cancellationToken);
            }
        }

        // Final attempt: let a transient failure (or anything else) throw
        // straight through rather than being swallowed and retried again.
        return await operation();
    }

    private static bool IsTransient(CarrierErrorType type) =>
        type is CarrierErrorType.RateLimited or CarrierErrorType.Transient;

    private async Task<SpeedshipShipmentResponse> CallCreateShipmentAsync(
        string token, CreateShipmentRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.CreateShipmentAsync(token, request.ClientRef, cancellationToken);
        }
        catch (SpeedshipApiException ex)
        {
            throw MapException(ex);
        }
    }

    private async Task<SpeedshipLabelResponse> CallGetLabelAsync(
        string token, string trackingNumber, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetLabelAsync(token, trackingNumber, cancellationToken);
        }
        catch (SpeedshipApiException ex)
        {
            throw MapException(ex);
        }
    }

    private static CarrierException MapException(SpeedshipApiException ex) => ex.Status switch
    {
        SpeedshipStatus.Unauthorized => new CarrierException(CarrierErrorType.Unauthorized, "Speedship rejected the token.", ex),
        SpeedshipStatus.TooManyRequests => new CarrierException(CarrierErrorType.RateLimited, "Speedship rate-limited the request.", ex),
        SpeedshipStatus.ServiceUnavailable => new CarrierException(CarrierErrorType.Transient, "Speedship service unavailable.", ex),
        SpeedshipStatus.Timeout => new CarrierException(CarrierErrorType.Transient, "Speedship request timed out.", ex),
        SpeedshipStatus.ValidationFailure => new CarrierException(CarrierErrorType.Validation, "Speedship rejected the request payload.", ex),
        SpeedshipStatus.LabelNotReady => new CarrierException(CarrierErrorType.LabelNotReady, "Label is not ready yet.", ex),
        _ => new CarrierException(CarrierErrorType.Unknown, "Unexpected Speedship error.", ex)
    };
}
