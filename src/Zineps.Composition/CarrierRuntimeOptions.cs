namespace Zineps.Composition;

/// <summary>
/// TestMode decides which collaborators get composed for a carrier
/// (deterministic jitter/delay, etc.) - it is read once, here, at
/// composition time. It is not a flag carrier logic re-checks at runtime.
/// </summary>
public sealed class CarrierRuntimeOptions
{
    public bool TestMode { get; init; }
}
