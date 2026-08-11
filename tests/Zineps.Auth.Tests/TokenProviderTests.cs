using Zineps.Auth;
using Xunit;

namespace Zineps.Auth.Tests;

public class TokenProviderTests
{
    // ---- Single-flight concurrency ----

    [Fact]
    public async Task Fifty_concurrent_callers_with_no_cached_token_trigger_exactly_one_refresh()
    {
        var authRequestCount = 0;
        // A barrier the refresh delegate waits on before returning, so every
        // caller has genuinely started and contended on the lock before the
        // first refresh completes - avoids a flaky test where the first
        // refresh finishes before the others even call GetTokenAsync.
        var releaseRefresh = new TaskCompletionSource();

        var provider = new TokenProvider(async ct =>
        {
            Interlocked.Increment(ref authRequestCount);
            await releaseRefresh.Task;
            return new TokenResponse("token-1", TimeSpan.FromMinutes(5));
        });

        // SemaphoreSlim.WaitAsync never blocks the calling thread, so all 50
        // calls reach (and queue behind) the semaphore synchronously here,
        // well before the barrier below is released - no arbitrary sleep
        // needed to force genuine contention.
        var tasks = Enumerable.Range(0, 50)
            .Select(_ => provider.GetTokenAsync())
            .ToArray();

        releaseRefresh.SetResult();

        var tokens = await Task.WhenAll(tasks);

        Assert.Equal(1, authRequestCount);
        Assert.All(tokens, t => Assert.Equal("token-1", t));
    }

    // ---- Early-refresh boundary with fake clock ----

    [Fact]
    public async Task Cached_token_is_reused_until_the_safety_margin_then_refreshed()
    {
        var start = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var authRequestCount = 0;

        var provider = new TokenProvider(
            refresh: _ =>
            {
                Interlocked.Increment(ref authRequestCount);
                return Task.FromResult(new TokenResponse("token", TimeSpan.FromMinutes(5)));
            },
            refreshSafetyMargin: TimeSpan.FromSeconds(30),
            timeProvider: clock);

        await provider.GetTokenAsync(); // issues at 12:00:00, expires 12:05:00
        Assert.Equal(1, authRequestCount);

        clock.Advance(TimeSpan.FromSeconds(4 * 60 + 29)); // 12:04:29 - still > 30s of runway
        await provider.GetTokenAsync();
        Assert.Equal(1, authRequestCount); // reused, no second refresh

        clock.Advance(TimeSpan.FromSeconds(1)); // 12:04:30 - exactly at the margin
        await provider.GetTokenAsync();
        Assert.Equal(2, authRequestCount); // refreshed
    }

    // ---- Refresh failure must not be cached ----

    [Fact]
    public async Task Failed_refresh_is_not_cached_and_the_next_caller_retries()
    {
        var attempt = 0;

        var provider = new TokenProvider(_ =>
        {
            attempt++;
            return attempt == 1
                ? throw new InvalidOperationException("auth endpoint unavailable")
                : Task.FromResult(new TokenResponse("token", TimeSpan.FromMinutes(5)));
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetTokenAsync());

        var token = await provider.GetTokenAsync();

        Assert.Equal("token", token);
        Assert.Equal(2, attempt);
    }

    // ---- Cancellation must not poison state for the next caller ----

    [Fact]
    public async Task Caller_cancellation_during_refresh_does_not_poison_state_for_next_caller()
    {
        var attempt = 0;
        var gate = new TaskCompletionSource();

        var provider = new TokenProvider(async ct =>
        {
            attempt++;
            if (attempt == 1)
            {
                // Simulate a slow refresh that the first caller cancels on
                // before it ever resolves.
                await gate.Task.WaitAsync(ct);
                throw new InvalidOperationException("should not reach here");
            }

            return new TokenResponse("token-2", TimeSpan.FromMinutes(5));
        });

        using var cts = new CancellationTokenSource();
        var firstCall = provider.GetTokenAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstCall);

        // The semaphore must still have been released via `finally`, and no
        // failed/cancelled state was cached - the next caller gets a fresh
        // attempt rather than inheriting the first caller's cancellation.
        var token = await provider.GetTokenAsync();

        Assert.Equal("token-2", token);
        Assert.Equal(2, attempt);
    }

    // ---- Stale-token invalidation must not clobber a newer token ----

    [Fact]
    public async Task InvalidateIfCurrent_ignores_a_token_that_has_already_been_replaced()
    {
        var responses = new Queue<string>(new[] { "token-1", "token-2" });
        var provider = new TokenProvider(_ => Task.FromResult(new TokenResponse(responses.Dequeue(), TimeSpan.FromMinutes(5))));

        var t1 = await provider.GetTokenAsync();
        Assert.Equal("token-1", t1);

        // Simulate another caller already having hit a 401 on token-1 and
        // refreshed to token-2 in the meantime.
        provider.InvalidateIfCurrent(t1);
        var t2 = await provider.GetTokenAsync();
        Assert.Equal("token-2", t2);

        // A late, delayed 401 for the now-stale token-1 must not clear token-2.
        provider.InvalidateIfCurrent(t1);
        var t3 = await provider.GetTokenAsync();
        Assert.Equal("token-2", t3); // still cached - no third refresh call
    }
}
