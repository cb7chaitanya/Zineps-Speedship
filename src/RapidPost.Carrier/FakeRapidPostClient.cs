using System.Text;

namespace RapidPost.Carrier;

/// <summary>
/// In-memory, deterministic stand-in for RapidPost's HTTP API. No network
/// calls, no randomness, no artificial delay - unlike Speedship's fake
/// there is no queued-behavior script here, because Part 4 only needs to
/// prove the seam (create + label + signature verification), not
/// reimplement every failure mode from Part 1.
///
/// Deliberately holds no "created consignments" store: the consignment
/// code and label are pure functions of their inputs, so there is nothing
/// stateful to keep side-effect-free under concurrency or across test runs.
/// </summary>
public sealed class FakeRapidPostClient
{
    private readonly string _secret;
    private int _createConsignmentRequestCount;
    private int _getLabelRequestCount;

    public FakeRapidPostClient(string secret = RapidPostDefaults.Secret) => _secret = secret;

    public int CreateConsignmentRequestCount => _createConsignmentRequestCount;
    public int GetLabelRequestCount => _getLabelRequestCount;

    internal Task<RapidPostCreateConsignmentResponse> CreateConsignmentAsync(
        RapidPostCreateConsignmentRequest request, long timestamp, string signature, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _createConsignmentRequestCount);

        var body = RapidPostRequestSigning.CanonicalBody(request);
        if (!RapidPostRequestSigning.Verify(
                _secret, timestamp, RapidPostRequestSigning.CreateConsignmentMethod, RapidPostRequestSigning.CreateConsignmentPath, body, signature))
        {
            throw new RapidPostApiException("Signature verification failed.");
        }

        var consignmentCode = $"RP-{request.Reference}";
        return Task.FromResult(new RapidPostCreateConsignmentResponse(consignmentCode));
    }

    internal Task<RapidPostGetLabelResponse> GetLabelAsync(
        string consignmentCode, long timestamp, string signature, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _getLabelRequestCount);

        var path = RapidPostRequestSigning.GetLabelPath(consignmentCode);
        if (!RapidPostRequestSigning.Verify(
                _secret, timestamp, RapidPostRequestSigning.GetLabelMethod, path, consignmentCode, signature))
        {
            throw new RapidPostApiException("Signature verification failed.");
        }

        var labelDocument = Convert.ToBase64String(Encoding.UTF8.GetBytes($"label-for-{consignmentCode}"));
        return Task.FromResult(new RapidPostGetLabelResponse(labelDocument));
    }
}

/// <summary>
/// Test/demo-only default shared secret. A real integration would source
/// this from configuration/secret storage, never a hardcoded constant -
/// this exists purely so tests can construct a matched client+integration
/// pair without repeating the same literal everywhere.
/// </summary>
internal static class RapidPostDefaults
{
    public const string Secret = "rapidpost-test-shared-secret";
}
