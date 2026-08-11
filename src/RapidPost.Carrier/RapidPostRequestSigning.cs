using System.Security.Cryptography;
using System.Text;

namespace RapidPost.Carrier;

/// <summary>
/// RapidPost's own HMAC signing scheme: signature = HMACSHA256(secret,
/// timestamp + method + path + body). Internal to this project - RapidPost
/// owns its auth behavior rather than implementing some shared
/// IRequestSigner abstraction, since no other carrier needs this (Speedship
/// uses bearer tokens via TokenProvider, a structurally different scheme).
/// Used by both RapidPostCarrierIntegration (sign) and FakeRapidPostClient
/// (verify) so the two sides can't drift apart on message construction.
/// </summary>
internal static class RapidPostRequestSigning
{
    public const string CreateConsignmentMethod = "POST";
    public const string CreateConsignmentPath = "/consignments";
    public const string GetLabelMethod = "GET";

    public static string GetLabelPath(string consignmentCode) => $"/consignments/{consignmentCode}/label";

    public static string CanonicalBody(RapidPostCreateConsignmentRequest request) =>
        $"{request.Reference}|{request.Destination}|{request.PackageWeightGrams}";

    public static string Sign(string secret, long timestamp, string method, string path, string body)
    {
        var message = $"{timestamp}{method}{path}{body}";
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(message));
        return Convert.ToHexString(hash);
    }

    // Constant-time comparison: a timing side-channel on signature checks
    // would otherwise leak how many leading bytes matched.
    public static bool Verify(string secret, long timestamp, string method, string path, string body, string signature)
    {
        var expected = Sign(secret, timestamp, method, path, body);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(signature));
    }
}
