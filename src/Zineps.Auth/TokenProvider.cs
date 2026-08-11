namespace Zineps.Auth;

/// <summary>
/// Result of a refresh delegate: the token value and how long it's valid
/// for, measured from the moment of issuance (not an absolute instant),
/// since that's what an auth endpoint typically returns.
/// </summary>
public sealed record TokenResponse(string Token, TimeSpan ExpiresIn);

/// <summary>
/// Caches and refreshes a bearer-style token for a single upstream auth
/// endpoint. Not part of any carrier's public contract - a helper for
/// carrier adapters that happen to use token auth. Extracted from Part 1's
/// SpeedshipCarrierIntegration, which had this same caching/single-flight
/// logic embedded directly; the behavior here is unchanged, just reusable.
///
/// The common valid-token path does not wait on the semaphore. Only
/// callers that need a refresh enter the single-flight slow path.
/// </summary>
public sealed class TokenProvider
{
    private readonly Func<CancellationToken, Task<TokenResponse>> _refresh;
    private readonly TimeSpan _refreshSafetyMargin;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    // Token and expiry are published as one immutable snapshot so readers
    // never observe a token paired with another token's expiry.
    private CachedToken? _cached;

    private sealed record CachedToken(string Value, DateTimeOffset ExpiresAt);

    public TokenProvider(
        Func<CancellationToken, Task<TokenResponse>> refresh,
        TimeSpan? refreshSafetyMargin = null,
        TimeProvider? timeProvider = null)
    {
        _refresh = refresh;
        _refreshSafetyMargin = refreshSafetyMargin ?? TimeSpan.FromSeconds(30);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        // Fast path: read without the semaphore. Volatile.Read guarantees
        // this thread observes the most recently published snapshot from
        // whichever thread last held the refresh lock, without paying for
        // a lock on every call.
        var cached = Volatile.Read(ref _cached);
        if (IsValid(cached))
        {
            return cached!.Value;
        }

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            // Double-check after acquiring the semaphore: another caller
            // may have refreshed the token while this caller was waiting.
            // This is what turns "N concurrent callers, no cached token"
            // into exactly one refresh instead of N.
            cached = Volatile.Read(ref _cached);
            if (IsValid(cached))
            {
                return cached!.Value;
            }

            // If _refresh throws, control never reaches the Volatile.Write
            // below - a failed refresh is deliberately not cached, so the
            // next caller gets a fresh opportunity to authenticate. The
            // semaphore is still released via `finally`.
            var response = await _refresh(cancellationToken);
            var fresh = new CachedToken(response.Token, _timeProvider.GetUtcNow() + response.ExpiresIn);
            Volatile.Write(ref _cached, fresh);
            return fresh.Value;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>
    /// Only invalidates if this is still the cached token. A concurrent
    /// caller may already have replaced it with a newer token - e.g. a
    /// delayed 401 for an old token must not discard a newer token another
    /// caller already refreshed to. Interlocked.CompareExchange makes this
    /// check-and-clear atomic, so a refresh racing in right between the
    /// read and the write can't have its result clobbered.
    /// </summary>
    public void InvalidateIfCurrent(string token)
    {
        var cached = Volatile.Read(ref _cached);
        if (cached is not null && cached.Value == token)
        {
            Interlocked.CompareExchange(ref _cached, null, cached);
        }
    }

    private bool IsValid(CachedToken? token) =>
        token is not null && token.ExpiresAt - _refreshSafetyMargin > _timeProvider.GetUtcNow();
}
