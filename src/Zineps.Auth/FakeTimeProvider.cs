namespace Zineps.Auth;

/// <summary>
/// Minimal controllable clock for deterministic expiry tests. TimeProvider
/// is already the .NET abstraction for "current time" (net8+), so this is
/// just the smallest subclass that lets a test move the clock forward -
/// no need to invent a separate IClock interface.
/// </summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset start) => _utcNow = start;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan duration) => _utcNow += duration;
}
