using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using GiggleGarden.Shared;

namespace GiggleGarden.Uploader.Publishing;

// Instagram Reels via the Instagram Graph API.
//
// Requires: an Instagram Business or Creator account linked to a Facebook Page, a
// Meta app with instagram_content_publish granted, and a Page access token.
//
// Publish is four steps: create a resumable container -> POST the bytes to
// rupload.facebook.com -> poll until the container finishes transcoding ->
// media_publish. Reels are capped at 50 published posts per 24 hours per account.
sealed class InstagramPublisher(InstagramConfig cfg, Logger log) : IPublisher
{
    // R2 cover upload (Fix 6, Rishi 2026-12-01): the 2-arg ctor keeps
    // the pre-R2 shape (PermalinkTests constructs it via reflection
    // with (cfg, logger), and R2 defaults to unconfigured, so the Reel
    // cover stays thumb_offset=0); Program.cs uses the 3-arg ctor so
    // the Reel cover can be the designed vertical thumb hosted on R2.
    public InstagramPublisher(InstagramConfig cfg, R2Config r2Cfg, Logger log) : this(cfg, log)
    {
        _r2Cfg = r2Cfg;
    }

    private readonly R2Config _r2Cfg = new();

    // Test seam (same rationale as ThreadsPublisher's HttpClientOverride):
    // when set, the publisher uses this client instead of creating a real
    // one. Only a client created here is disposed.
    internal HttpClient? HttpClientOverride { get; set; }

    private HttpClient CreateHttpClient(out bool owned)
    {
        if (HttpClientOverride is not null)
        {
            owned = false;
            return HttpClientOverride;
        }
        owned = true;
        return MetaGraph.CreateClient(log, "instagram");
    }

    public const int CaptionLimit = 2200;

    public string Platform => Platforms.Instagram;
    public bool Enabled => cfg.Enabled;
    public int MaxPerRun => cfg.MaxUploadsPerRun;

    private string Base => $"https://graph.facebook.com/{cfg.GraphVersion}";

    public bool Accepts(Sidecar sidecar, string videoPath, out string? reason)
    {
        if (!sidecar.IsVertical)
        {
            reason = "Instagram Reels only accepts the 9:16 render.";
            return false;
        }

        reason = null;
        return true;
    }

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.IgUserId) || string.IsNullOrWhiteSpace(cfg.AccessToken))
            return PublishResult.Fatal("Instagram IgUserId or AccessToken is not configured.");

        var http = CreateHttpClient(out var owned);

        try
        {
            // Idempotency: a previous run may have published the Reel and died
            // before the sidecar was saved. If the recorded media is live,
            // reuse it — do not post a second Reel.
            if (!string.IsNullOrWhiteSpace(request.ExistingId))
            {
                var lookup = await MetaGraph.MediaExistsAsync(http, Base, request.ExistingId, cfg.AccessToken, ct, log);
                if (lookup == MediaLookup.Found)
                    return PublishResult.Ok(request.ExistingId);
                if (lookup == MediaLookup.Unknown)
                    return PublishResult.Retry(
                        $"Could not verify previously recorded Instagram media {request.ExistingId}; " +
                        "not re-publishing blind to avoid a duplicate Reel.");
                log.Info($"  [instagram] previously recorded media {request.ExistingId} not found; uploading fresh.");
            }

            // Pre-flight: fail fast on a bad encode instead of burning a
            // container + a 26 MB upload + a transcode wait before Meta
            // rejects it. A file that fails this check will not pass on retry,
            // so it is Fatal, not Retry.
            var preflight = PreflightCheck(request.VideoPath);
            if (preflight is not null)
                return PublishResult.Fatal(preflight);

            var caption = request.Sidecar.CaptionFor(Platforms.Instagram, CaptionLimit);

            // Fix 6: the Reel cover is the designed vertical thumb when R2
            // can host it (cover_url needs a public URL); otherwise
            // thumb_offset=0 (frame 0 is the star photo, so the cover is
            // still correct). A cover-upload failure never fails the
            // publish — it falls back to thumb_offset=0.
            var coverUrl = await TryUploadCoverAsync(http, request.VideoPath, request.Sidecar, ct);

            // 1. Container with upload_type=resumable — this is what lets us send the
            //    file directly instead of hosting it at a public URL.
            //    Fix #6 (b): InstagramContainerFields adds is_ai_generated=true
            //    (Meta AI info label) to every container.
            using var container = await MetaGraph.PostFormAsync(http, $"{Base}/{cfg.IgUserId}/media",
                MetaGraph.InstagramContainerFields("REELS", caption, cfg.ShareToFeed, cfg.AccessToken, coverUrl), ct);

            var containerId = MetaGraph.RequireString(container.RootElement, "id");

            var uploadUrl = container.RootElement.TryGetProperty("uri", out var uri)
                ? uri.GetString()!
                : $"https://rupload.facebook.com/ig-api-upload/{cfg.GraphVersion}/{containerId}";

            log.Info($"  [instagram] container {containerId}, uploading {Text.Bytes(request.SizeBytes)}");

            // 2. Binary upload
            await MetaGraph.UploadBinaryAsync(http, uploadUrl, cfg.AccessToken, request.VideoPath, ct,
                m => log.Info($"  [instagram] {m}"));

            // 3. Wait for transcode
            await MetaGraph.WaitForStatusAsync(http,
                $"{Base}/{containerId}?fields=status_code,status&access_token={Uri.EscapeDataString(cfg.AccessToken)}",
                root =>
                {
                    var code = root.TryGetProperty("status_code", out var sc) ? sc.GetString() ?? "" : "";
                    var detail = root.TryGetProperty("status", out var st) ? st.GetString() ?? code : code;
                    return (code == "FINISHED", code is "ERROR" or "EXPIRED", detail);
                },
                cfg.ProcessingTimeoutSeconds, log, "instagram", ct);

            // 4. Publish
            using var published = await MetaGraph.PostFormAsync(http, $"{Base}/{cfg.IgUserId}/media_publish",
            [
                new("creation_id", containerId),
                new("access_token", cfg.AccessToken),
            ], ct);

            var mediaId = MetaGraph.RequireString(published.RootElement, "id");

            // The Reel is live NOW. Record the media id before the permalink
            // lookup, so a VM restart in that window cannot post a second Reel.
            if (request.OnPlatformIdAsync is not null)
            {
                try
                {
                    await request.OnPlatformIdAsync(mediaId);
                }
                catch (Exception ex)
                {
                    // L13: the Reel is live; only the id-save failed. The
                    // callback already set the id in memory, and Program.cs
                    // saves the sidecar again after PublishAsync returns —
                    // log it and continue as a success.
                    log.Error($"  [instagram] Reel {mediaId} is live but the id could not be recorded ({ex.GetType().Name}: {ex.Message}); continuing — the sidecar save after publish will persist it.");
                }
            }

            var permalink = await TryPermalinkAsync(http, mediaId, ct);

            // Bridge comment (Rishi 2026-11-28): same "Full story here →"
            // text as YouTube, on every Short. Best-effort — a failure here
            // never fails the publish; the reconciler retries on later runs.
            await BridgeComment.EnsureCommentAsync(Platforms.Instagram, Base, cfg.AccessToken,
                request.VideoPath, request.Sidecar, mediaId, log, ct);

            return PublishResult.Ok(mediaId, permalink);
        }
        catch (MetaGraphException ex)
        {
            return ex.Error.Permanent
                ? PublishResult.Fatal($"Instagram (code {ex.Error.Code}/{ex.Error.SubCode}): {ex.Message}")
                : PublishResult.Retry($"Instagram (code {ex.Error.Code}): {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return PublishResult.Retry($"Instagram transport error: {ex.Message}");
        }
        catch (Exception ex)
        {
            // L13: anything outside the known shapes used to escape to the
            // per-video catch and burn a crash retry. Return a target-level
            // Retry instead; a Reel already live is re-verified via
            // ExistingId on the next run.
            return PublishResult.Retry(
                $"Instagram unexpected error ({ex.GetType().Name}): {ex.Message}; target will retry, video already live will be re-verified via ExistingId");
        }
        finally
        {
            if (owned) http.Dispose();
        }
    }

    // Fix 6: host the designed vertical thumb on R2 and return its public
    // URL for the Reel container's cover_url. Returns null (caller keeps
    // thumb_offset=0) when there is no designed thumb, when R2 is not
    // configured, or when the upload fails — a cover-upload failure never
    // fails the publish. The object is deliberately NOT deleted after
    // publish (unlike the Threads video): Meta may fetch the cover
    // lazily, and a ~100–300 KB JPEG in a 10 GB free tier is harmless.
    // R2VideoStore itself is video-shaped (video/mp4 content type,
    // "threads/" key), so the PUT is done here with S3Signer directly —
    // same signing, image/jpeg content type, "covers/" key prefix.
    internal async Task<string?> TryUploadCoverAsync(HttpClient http, string videoPath, Sidecar sidecar, CancellationToken ct)
    {
        var thumbPath = YouTubePublisher.DesignedShortThumbnailPath(videoPath, sidecar);
        if (thumbPath is null)
            return null;

        var r2 = new R2VideoStore(_r2Cfg, log);
        if (!r2.IsConfigured)
        {
            log.Info($"  [instagram] R2 is not configured; Reel cover stays thumb_offset=0 (frame 0 is the star photo).");
            return null;
        }

        var key = "covers/" + Path.GetFileName(thumbPath);
        try
        {
            string payloadHash;
            await using (var hashStream = File.OpenRead(thumbPath))
                payloadHash = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, ct)).ToLowerInvariant();

            using var request = new HttpRequestMessage(HttpMethod.Put, $"{r2.Endpoint}/{_r2Cfg.BucketName}/{key}");
            request.Content = new StreamContent(File.OpenRead(thumbPath));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            S3Signer.SignRequest(request, _r2Cfg.AccessKeyId, _r2Cfg.SecretAccessKey, R2VideoStore.Region, payloadHash);
            using var resp = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                log.Warn($"  [instagram] R2 cover upload of {Path.GetFileName(thumbPath)} failed (HTTP {(int)resp.StatusCode} {Text.Tail(body, 200)}); Reel cover stays thumb_offset=0.");
                return null;
            }
            var publicUrl = r2.PublicUrlFor(key);
            log.Info($"  [instagram] uploaded the Reel cover to {publicUrl}");
            return publicUrl;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            log.Warn($"  [instagram] R2 cover upload of {Path.GetFileName(thumbPath)} failed ({ex.GetType().Name}: {ex.Message}); Reel cover stays thumb_offset=0.");
            return null;
        }
    }

    // Reconciler entry: post the bridge comment on an already-published Reel
    // (publish-time attempt missed, or the Reel predates this code). Called
    // from Program.cs after the targets run; best-effort, never throws.
    internal Task<bool> EnsureBridgeCommentAsync(string videoPath, Sidecar sidecar, CancellationToken ct, string? justPublishedMediaId = null)
        => BridgeComment.EnsureCommentAsync(Platforms.Instagram, Base, cfg.AccessToken, videoPath, sidecar, justPublishedMediaId, log, ct);

    private async Task<string?> TryPermalinkAsync(HttpClient http, string mediaId, CancellationToken ct)
    {
        try
        {
            using var doc = await MetaGraph.GetAsync(http,
                $"{Base}/{mediaId}?fields=permalink&access_token={Uri.EscapeDataString(cfg.AccessToken)}", ct);
            return doc.RootElement.TryGetProperty("permalink", out var p) ? p.GetString() : null;
        }
        catch (Exception ex)
        {
            // The post is live; a missing permalink is cosmetic and must not
            // turn a successful publish into a retry that double-posts.
            // L74: log the failure anyway — an empty Permalink in the
            // analytics log needs an explanation, not silence.
            log.Info($"  [instagram] permalink fetch failed for media {mediaId}: {ex.Message}; permalink left empty, upload already recorded");
            return null;
        }
    }

    // Encoding pre-flight (fail fast, before any bytes are sent): the pipeline
    // renders H.264/AAC 1080x1920 30fps, and a file that is not that will never
    // transcode no matter how often it is retried. Returns the Fatal error
    // message, or null when the file passes (or cannot be probed — a missing
    // ffprobe must not block an upload by itself, so that case only warns).
    private string? PreflightCheck(string videoPath)
    {
        var probe = MediaProbe.Probe(videoPath, log);
        if (probe is null)
        {
            log.Warn($"  [instagram] pre-flight probe unavailable for {Path.GetFileName(videoPath)}; uploading without it.");
            return null;
        }

        if (probe.DurationSeconds <= 0)
            return $"Instagram pre-flight: {Path.GetFileName(videoPath)} has no readable duration — refusing to upload a broken file.";
        if (!string.Equals(probe.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
            return $"Instagram pre-flight: video codec is {probe.VideoCodec ?? "unknown"}, expected H.264 — refusing to upload a file Meta will not transcode.";
        if (probe.Width != 1080 || probe.Height != 1920)
            return $"Instagram pre-flight: dimensions are {probe.Width}x{probe.Height}, expected 1080x1920 for a Reel — refusing to upload.";
        if (probe.Fps is < 29 or > 31)
            return $"Instagram pre-flight: frame rate is {probe.Fps:0.##} fps, expected ~30 — refusing to upload.";
        if (probe.AudioCodec is not null && !string.Equals(probe.AudioCodec, "aac", StringComparison.OrdinalIgnoreCase))
            return $"Instagram pre-flight: audio codec is {probe.AudioCodec}, expected AAC — refusing to upload a file Meta will not transcode.";
        if (probe.AudioCodec is null)
            log.Warn($"  [instagram] pre-flight: no audio stream found in {Path.GetFileName(videoPath)}; uploading anyway.");

        return null;
    }
}
