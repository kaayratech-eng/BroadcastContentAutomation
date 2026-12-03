using System.Net.Http.Headers;
using System.Security.Cryptography;
using GiggleGarden.Shared;

namespace GiggleGarden.Uploader.Publishing;

// Cloudflare R2 stable hosting for Threads (Rishi 2026-11-29: R2 free tier
// under his existing Cloudflare account).
//
// Why: Threads has no binary upload — it fetches the video server-side from
// a public video_url. The Instagram Reel media_url and Facebook video
// source are SIGNED CDN links that expire mid-processing, so Threads fails
// in ~5–9s ("Processing failed: ERROR") on every attempt (6 containers so
// far). R2 gives a stable, unsigned public URL
// (https://pub-xxxx.r2.dev/<key>) that never expires.
//
// Flow: the Threads publisher uploads the Short to R2 BEFORE creating the
// container, hands Threads the R2 public URL, and deletes the object from
// R2 after the post succeeds (the working set stays small — one file per
// in-flight Short). R2 is S3-compatible; upload/delete are S3 PUT/DELETE
// with AWS SigV4 signing (see S3Signer — no AWS SDK dependency).
//
// The secret is NEVER logged and NEVER stored anywhere except the uploader
// config (local-only, never pushed to GitHub). If R2 is not configured
// (Enabled=false or any field missing), the publisher falls back to the
// Instagram/Facebook signed URL; if the R2 upload fails, the Threads
// target DEFERS (no attempt burned) — the signed link is known-broken, so
// falling back to it would burn an attempt for nothing.
//
// The HttpClient is passed in by the caller (the Threads publisher's own
// client — MetaGraph.CreateClient, 30-min timeout, in production; canned
// in tests). A >8 MB body gets a single attempt from the RetryHandler by
// design (large bodies are not retried), which is what an upload wants.
sealed class R2VideoStore(R2Config cfg, Logger log)
{
    // R2's S3 endpoint + SigV4 scope. Region "auto" is what Cloudflare
    // documents for R2.
    public const string Region = "auto";

    public string Endpoint => $"https://{cfg.AccountId}.r2.cloudflarestorage.com";

    // True only when every field the upload needs is present. A partially
    // filled R2 section is treated as "not configured" (fall back), never
    // as a crash — the bucket + token arrive later from Rishi.
    public bool IsConfigured =>
        cfg.Enabled
        && !string.IsNullOrWhiteSpace(cfg.AccountId)
        && !string.IsNullOrWhiteSpace(cfg.BucketName)
        && !string.IsNullOrWhiteSpace(cfg.PublicUrlBase)
        && !string.IsNullOrWhiteSpace(cfg.AccessKeyId)
        && !string.IsNullOrWhiteSpace(cfg.SecretAccessKey);

    // The object key for a video file. One flat "threads/" prefix keeps
    // the bucket tidy; the file name is already unique per video.
    public static string KeyFor(string videoPath) => "threads/" + Path.GetFileName(videoPath);

    public string PublicUrlFor(string key) => cfg.PublicUrlBase.TrimEnd('/') + "/" + key;

    // Uploads the file and returns the public URL + key, or an error (the
    // reason is logged; the caller decides what to do — the Threads
    // publisher defers). Never throws for a transport/HTTP failure.
    public async Task<UploadResult> UploadAsync(HttpClient http, string videoPath, CancellationToken ct)
    {
        var key = KeyFor(videoPath);
        var url = $"{Endpoint}/{cfg.BucketName}/{key}";
        try
        {
            // The payload hash goes in the signed headers, so the file is
            // hashed first, then streamed for the upload (two opens).
            string payloadHash;
            await using (var hashStream = File.OpenRead(videoPath))
                payloadHash = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, ct)).ToLowerInvariant();

            using var request = new HttpRequestMessage(HttpMethod.Put, url);
            request.Content = new StreamContent(File.OpenRead(videoPath));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            S3Signer.SignRequest(request, cfg.AccessKeyId, cfg.SecretAccessKey, Region, payloadHash);
            using var resp = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                var error = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} {Truncate(body)}";
                log.Error($"  [r2] upload of {Path.GetFileName(videoPath)} failed: {error}; Threads will defer, no attempt burned.");
                return new UploadResult(null, null, error);
            }
            var publicUrl = PublicUrlFor(key);
            log.Info($"  [r2] uploaded {Path.GetFileName(videoPath)} to {publicUrl}");
            return new UploadResult(publicUrl, key, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            var error = $"{ex.GetType().Name}: {ex.Message}";
            log.Error($"  [r2] upload of {Path.GetFileName(videoPath)} failed ({error}); Threads will defer, no attempt burned.");
            return new UploadResult(null, null, error);
        }
    }

    // Deletes the object (best-effort — a failure is logged, never thrown).
    // Called after a successful Threads post; the object is no longer
    // needed once Threads has fetched the video. A leftover object is
    // harmless (10 GB free tier, ~170 Shorts) but should be cleaned up
    // manually if it ever accumulates.
    public async Task<bool> DeleteAsync(HttpClient http, string key, CancellationToken ct)
    {
        var url = $"{Endpoint}/{cfg.BucketName}/{key}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, url);
            S3Signer.SignRequest(request, cfg.AccessKeyId, cfg.SecretAccessKey, Region, S3Signer.EmptyPayloadHash);
            using var resp = await http.SendAsync(request, ct);
            if (!resp.IsSuccessStatusCode)
            {
                log.Warn($"  [r2] delete of {key} failed: HTTP {(int)resp.StatusCode}; the object stays in the bucket (harmless — 10 GB free tier).");
                return false;
            }
            log.Info($"  [r2] deleted {key} after the Threads post went live.");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            log.Warn($"  [r2] delete of {key} failed ({ex.GetType().Name}: {ex.Message}); the object stays in the bucket.");
            return false;
        }
    }

    public sealed record UploadResult(string? Url, string? Key, string? Error);

    private static string Truncate(string s) => s.Length <= 200 ? s : s[..200] + "…";
}
