using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GiggleGarden.Uploader.Publishing;

// AWS Signature Version 4 signing for S3-compatible APIs (Cloudflare R2).
//
// R2 is S3-compatible, but the uploader has no AWS SDK dependency (no
// AWSSDK.S3 in the local NuGet cache, and adding a package would need a
// network restore), so signing is implemented here on the BCL only
// (HMACSHA256 / SHA256). R2 uses region "auto" in the SigV4 scope (what
// Cloudflare documents). The payload hash is computed by the caller — the
// file is hashed before upload, since the hash goes in the headers — and
// passed in; the signer never reads the file.
//
// Correctness is pinned by a known-answer test (R2VideoStoreTests):
// the signature for a fixed PUT is asserted against a value computed
// independently with Python's hmac/hashlib, so a drift in the canonical
// request or the HMAC chain fails loudly instead of producing a 403 at
// upload time.
internal static class S3Signer
{
    // SHA-256 of an empty payload (the DELETE object body).
    public const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    // Signs an S3 request in place: sets x-amz-date, x-amz-content-sha256
    // and the Authorization header. The Host header is NOT set here —
    // HttpClient sends it from the URI, and the canonical request uses
    // uri.Host, so the two agree. timestamp is injectable for tests
    // (production always signs with the current UTC time).
    public static void SignRequest(
        HttpRequestMessage request,
        string accessKey,
        string secretKey,
        string region,
        string payloadHashHex,
        DateTimeOffset? timestamp = null)
    {
        var now = timestamp ?? DateTimeOffset.UtcNow;
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var uri = request.RequestUri ?? throw new InvalidOperationException("S3Signer: request has no URI.");
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonicalHeaders = $"host:{uri.Host}\nx-amz-content-sha256:{payloadHashHex}\nx-amz-date:{amzDate}\n";
        var canonicalRequest = string.Join("\n",
            request.Method.Method,
            CanonicalUri(uri),
            CanonicalQueryString(uri),
            canonicalHeaders,
            signedHeaders,
            payloadHashHex);
        var scope = $"{dateStamp}/{region}/s3/aws4_request";
        var stringToSign = string.Join("\n",
            "AWS4-HMAC-SHA256",
            amzDate,
            scope,
            Sha256Hex(canonicalRequest));
        var signingKey = GetSigningKey(secretKey, dateStamp, region);
        var signature = HmacHex(signingKey, stringToSign);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHashHex);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }

    // S3 canonical URI: each path segment RFC 3986-encoded, '/' preserved.
    // Uri.AbsolutePath is NOT used — .NET leaves some sub-delims unescaped
    // that S3 expects encoded, so segment-by-segment escaping is the safe
    // form. The leading '/' is always present.
    internal static string CanonicalUri(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join("/", segments.Select(Uri.EscapeDataString));
    }

    // S3 canonical query string: parameters sorted by name, RFC 3986
    // encoded. Our PUT/DELETE calls carry no query parameters, so this is
    // normally empty — implemented generally so a future presigned-URL use
    // does not silently sign the wrong string.
    internal static string CanonicalQueryString(Uri uri)
    {
        var query = uri.Query;
        if (string.IsNullOrEmpty(query))
            return "";
        var pairs = query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                var eq = p.IndexOf('=');
                return eq < 0
                    ? (Uri.EscapeDataString(Uri.UnescapeDataString(p)), "")
                    : (Uri.EscapeDataString(Uri.UnescapeDataString(p[..eq])),
                       Uri.EscapeDataString(Uri.UnescapeDataString(p[(eq + 1)..])));
            })
            .OrderBy(p => p.Item1, StringComparer.Ordinal)
            .ThenBy(p => p.Item2, StringComparer.Ordinal);
        return string.Join("&", pairs.Select(p => $"{p.Item1}={p.Item2}"));
    }

    internal static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    internal static byte[] GetSigningKey(string secretKey, string dateStamp, string region)
    {
        var kDate = Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        var kRegion = Hmac(kDate, region);
        var kService = Hmac(kRegion, "s3");
        return Hmac(kService, "aws4_request");
    }

    private static string HmacHex(byte[] key, string data) =>
        Convert.ToHexString(Hmac(key, data)).ToLowerInvariant();

    private static byte[] Hmac(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }
}
