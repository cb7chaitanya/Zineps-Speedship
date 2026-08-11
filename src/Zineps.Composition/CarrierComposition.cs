using RapidPost.Carrier;
using Speedship.Carrier;
using Zineps.Carriers;

namespace Zineps.Composition;

/// <summary>
/// The one place that knows about concrete carrier types. Everything else
/// in the codebase - business/calling code, Zineps.Reconciliation, tests
/// that just want "a carrier" - depends only on ICarrierIntegration.
/// Composition knows concrete carriers; business logic never switches on
/// carrier name/type.
///
/// This is also the single point where CarrierRuntimeOptions.TestMode is
/// consulted, so "which collaborators are deterministic" is decided once
/// here rather than scattered as `if (testMode)` checks inside carrier
/// logic. Speedship has jitter/delay to swap for determinism (see
/// SpeedshipCarrierIntegration.Create); RapidPost's fake has no artificial
/// delay or randomness to begin with, so testMode has nothing to swap
/// there - but the decision still routes through this one method for
/// consistency, rather than each caller deciding ad hoc.
/// </summary>
public static class CarrierComposition
{
    public static ICarrierIntegration CreateSpeedship(FakeSpeedshipClient client, CarrierRuntimeOptions options) =>
        SpeedshipCarrierIntegration.Create(client, options.TestMode);

    public static ICarrierIntegration CreateRapidPost(FakeRapidPostClient client, CarrierRuntimeOptions options) =>
        new RapidPostCarrierIntegration(client);
}
