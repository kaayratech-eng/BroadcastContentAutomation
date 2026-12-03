using System.Net.Http.Headers;
using GiggleGarden.Shared;

namespace GiggleGarden.Uploader.Publishing;

// Regular Facebook Page video post via the Graph API's /{page-id}/videos endpoint.
//
// Originally used the Video Reels endpoint (upload_phase=start/finish), but that
// requires the Page to be eligible for Meta's Reels processing pipeline — a new
// or low-activity Page (or certain Page categories) can sit at
// processing_phase="not_started" indefinitely with no error ever surfacing, which
// is exactly what happened on this Page. The plain video-post endpoint predates
// Reels, has no such eligibility gate, and works for any Page with publish_video
// access — the tradeoff is the post lands on the Videos tab/feed rather than the
// Reels surface.
sealed class FacebookPublisher(FacebookConfig cfg, Logger log) : IPublisher
{
    public const int CaptionLimit = 2200;

    public string Platform => Platforms.Facebook;
    public bool Enabled => cfg.Enabled;
    public int MaxPerRun => cfg.MaxUploadsPerRun;

    private string Base => $"https://graph.facebook.com/{cfg.GraphVersion}";

    public bool Accepts(Sidecar sidecar, string videoPath, out string? reason)
    {
        reason = null;
        return true;
    }

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.PageId) || string.IsNullOrWhiteSpace(cfg.AccessToken))
            return PublishResult.Fatal("Facebook PageId or AccessToken is not configured.");

        using var http = MetaGraph.CreateClient(log, "facebook");

        try
        {
            // Idempotency: a previous run may have uploaded the video and died
            // before the sidecar was saved. If the recorded video is live,
            // reuse it — do not post a second video to the Page.
            if (!string.IsNullOrWhiteSpace(request.ExistingId))
            {
                var prior = await CheckPriorVideoAsync(http, request.ExistingId, ct);
                if (prior is not null) return prior;
                // null = the prior video is gone/failed — fall through to a fresh upload.
            }

            var caption = request.Sidecar.CaptionFor(Platforms.Facebook, CaptionLimit);

            log.Info($"  [facebook] uploading {Text.Bytes(request.SizeBytes)} to Page video post");

            await using var stream = File.OpenRead(request.VideoPath);
            using var fileContent = new StreamContent(stream);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");

            using var form = new MultipartFormDataContent
            {
                { new StringContent(caption), "description" },
                { new StringContent(cfg.AccessToken), "access_token" },
                { fileContent, "source", Path.GetFileName(request.VideoPath) },
            };

            using var upload = await MetaGraph.PostMultipartAsync(http, $"{Base}/{cfg.PageId}/videos", form, ct);
            var videoId = MetaGraph.RequireString(upload.RootElement, "id");

            // The video is uploaded NOW. Record the id before the processing
            // poll, so a VM restart while waiting cannot post a second video.
            if (request.OnPlatformIdAsync is not null)
            {
                try
                {
                    await request.OnPlatformIdAsync(videoId);
                }
                catch (Exception ex)
                {
                    // L13: the video is live; only the id-save failed. The
                    // callback already set the id in memory, and Program.cs
                    // saves the sidecar again after PublishAsync returns —
                    // log it and continue as a success.
                    log.Error($"  [facebook] video {videoId} is live but the id could not be recorded ({ex.GetType().Name}: {ex.Message}); continuing — the sidecar save after publish will persist it.");
                }
            }

            log.Info($"  [facebook] video {videoId} uploaded, waiting for processing");

            await MetaGraph.WaitForStatusAsync(http,
                $"{Base}/{videoId}?fields=status&access_token={Uri.EscapeDataString(cfg.AccessToken)}",
                root =>
                {
                    var phase = root.TryGetProperty("status", out var st) &&
                                st.TryGetProperty("video_status", out var vs)
                        ? vs.GetString() ?? ""
                        : "";
                    return (phase == "ready", phase is "error" or "failed", phase);
                },
                cfg.ProcessingTimeoutSeconds, log, "facebook", ct);

            // Bridge comment (Rishi 2026-11-28): same "Full story here →"
            // text as YouTube, on every Short. Best-effort — a failure here
            // never fails the publish; the reconciler retries on later runs.
            await BridgeComment.EnsureCommentAsync(Platforms.Facebook, Base, cfg.AccessToken,
                request.VideoPath, request.Sidecar, videoId, log, ct);

            // Star thumbnail (Rishi 2026-11-28): the Short's frame-0 star
            // photo as the video's preferred thumbnail. Best-effort; the
            // reconciler retries on later runs.
            await EnsureThumbnailAsync(request.VideoPath, request.Sidecar, ct, videoId);

            // AI label (Rishi 2026-11-29): the published Page video is
            // marked AI-generated via the Graph API v27.0 post-edit.
            // Best-effort like the bridge comment and thumbnail: a failure
            // never fails the publish, the flag stays false, and the
            // reconciler retries on later runs.
            await EnsureAiLabelAsync(request.VideoPath, request.Sidecar, ct, videoId);

            return PublishResult.Ok(videoId, $"https://www.facebook.com/{cfg.PageId}/videos/{videoId}");
        }
        catch (MetaGraphException ex)
        {
            return ex.Error.Permanent
                ? PublishResult.Fatal($"Facebook (code {ex.Error.Code}/{ex.Error.SubCode}): {ex.Message}")
                : PublishResult.Retry($"Facebook (code {ex.Error.Code}): {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return PublishResult.Retry($"Facebook transport error: {ex.Message}");
        }
        catch (Exception ex)
        {
            // L13: anything outside the known shapes used to escape to the
            // per-video catch and burn a crash retry. Return a target-level
            // Retry instead; a video already live is re-verified via
            // ExistingId on the next run.
            return PublishResult.Retry(
                $"Facebook unexpected error ({ex.GetType().Name}): {ex.Message}; target will retry, video already live will be re-verified via ExistingId");
        }
    }

    // Test seam: frame-0 extraction (ffmpeg). Tests set this to a fake
    // that writes a canned JPEG; production uses MediaProbe (ffmpeg).
    internal Func<string, string, bool>? FrameZeroExtractor { get; set; }

    // Reconciler entry: post the bridge comment on an already-published
    // video (publish-time attempt missed, or the video predates this code).
    // Called from Program.cs after the targets run; best-effort, never throws.
    internal Task<bool> EnsureBridgeCommentAsync(string videoPath, Sidecar sidecar, CancellationToken ct, string? justPublishedVideoId = null)
        => BridgeComment.EnsureCommentAsync(Platforms.Facebook, Base, cfg.AccessToken, videoPath, sidecar, justPublishedVideoId, log, ct);

    // Star-thumbnail rule (Rishi 2026-11-28): every Facebook video carries
    // an explicit thumbnail — the Short's frame-0 star photo (1080x1920),
    // uploaded as the video's preferred thumbnail via POST
    // /{video-id}/thumbnails (multipart source + is_preferred=true).
    // Needs pages_read_user_content + pages_manage_engagement +
    // pages_show_list — all already on the channel's Page token.
    // Best-effort like the bridge comment: a failure never fails the
    // publish, the flag stays false, and a later run retries. httpClient
    // is an injectable transport for tests; null creates a real client.
    internal async Task<bool> EnsureThumbnailAsync(string videoPath, Sidecar sidecar, CancellationToken ct,
        string? justPublishedVideoId = null, HttpClient? httpClient = null)
    {
        string? videoId = justPublishedVideoId;
        try
        {
            if (!sidecar.Channel.Equals("trendlinenow", StringComparison.OrdinalIgnoreCase))
            {
                log.Info($"  [facebook] skipping thumbnail for {Path.GetFileName(videoPath)}: channel is '{sidecar.Channel}', not trendlinenow; never applicable");
                return false;
            }
            if (!sidecar.IsVertical)
            {
                log.Info($"  [facebook] skipping thumbnail for {Path.GetFileName(videoPath)}: not a vertical Short; never applicable");
                return false;
            }
            if (sidecar.ThumbnailSetFacebook)
            {
                log.Info($"  [facebook] skipping thumbnail for {Path.GetFileName(videoPath)}: thumbnail already set; will not re-upload");
                return false;
            }
            if (videoId is null)
            {
                if (!sidecar.Publications.TryGetValue(Platforms.Facebook, out var pub)
                    || pub.Status != PublishStatus.Published
                    || string.IsNullOrWhiteSpace(pub.Id))
                {
                    log.Info($"  [facebook] skipping thumbnail for {Path.GetFileName(videoPath)}: not published on facebook yet; will retry on reconciler runs");
                    return false;
                }
                videoId = pub.Id;
            }

            // Fix 6 (Rishi 2026-12-01): the designed vertical thumb first
            // — sidecar.ThumbnailPath, else the <slug>-en-short.thumb.jpg
            // next to the Short (the same file YouTube uses, so every
            // platform shows the same star cover). Frame 0 extraction is
            // the fallback; it is the same star photo either way.
            var thumbPath = YouTubePublisher.DesignedShortThumbnailPath(videoPath, sidecar);
            if (thumbPath is null)
            {
                // Frame 0 is the clean star photo (the start-frame rule
                // guarantees it) — the same file the YouTube Shorts thumbnail
                // uses, so all platforms show the same star cover.
                var frame0Path = Path.ChangeExtension(videoPath, ".frame0.jpg");
                var extract = FrameZeroExtractor ?? ((v, o) => MediaProbe.TryExtractFrameZero(v, o, log));
                if (!extract(videoPath, frame0Path))
                {
                    log.Warn($"  [facebook] thumbnail not set for {videoId}: frame 0 extraction failed; will retry on a later run.");
                    return false;
                }
                thumbPath = frame0Path;
            }

            using var http = httpClient ?? MetaGraph.CreateClient(log, "facebook");
            await using var stream = File.OpenRead(thumbPath);
            using var fileContent = new StreamContent(stream);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            using var form = new MultipartFormDataContent
            {
                { new StringContent("true"), "is_preferred" },
                { new StringContent(cfg.AccessToken), "access_token" },
                { fileContent, "source", Path.GetFileName(thumbPath) },
            };
            using var doc = await MetaGraph.PostMultipartAsync(http, $"{Base}/{Uri.EscapeDataString(videoId)}/thumbnails", form, ct);
            // The thumbnails endpoint returns {"success": true} (no "id")
            // for Page videos — verified live 2026-11-29 on the Ariana video
            // (1136905525617479): the POST returns HTTP 200 {"success":true}
            // and the preferred thumbnail IS set (aHash 0/64 vs frame 0).
            // Requiring an "id" treated every success as a failure and
            // retried forever. Accept either response shape.
            string thumbId;
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.GetString() is { Length: > 0 } idText)
                thumbId = idText;
            else if (doc.RootElement.TryGetProperty("success", out var ok) && ok.GetBoolean())
                thumbId = "success";
            else
                throw new MetaGraphException(new MetaGraph.GraphError(0, 0,
                    "Response did not include 'id' or 'success'.", Permanent: false));

            sidecar.ThumbnailSetFacebook = true;
            await sidecar.SaveAsync(videoPath, msg => log.Warn(msg));
            log.Info($"  [facebook] set the star thumbnail on {videoId} (thumbnail {thumbId}).");
            return true;
        }
        catch (MetaGraphException ex)
        {
            log.Error($"  [facebook] thumbnail not set for {videoId} (Graph {ex.Error.Code}: {ex.Message}); will retry on a later run.");
            return false;
        }
        catch (Exception ex)
        {
            log.Error($"  [facebook] thumbnail failed for {videoId} (video still published): {ex.Message}");
            return false;
        }
    }

    // Facebook AI label (Rishi 2026-11-29, "build the automatic Facebook
    // AI label"): every trendlinenow Facebook video carries AI-generated
    // content (photorealistic FLUX stills + a realistic AI voiceover), so
    // the published Page video is marked AI-generated — no manual toggle
    // in the Facebook app after each publish. Graph API v27.0 (released
    // 2026-11-04) added an optional Boolean `is_ai_generated` to the post
    // edit endpoints (POST /{post-id} / POST /{page-post-id}): true adds
    // the disclosure, false clears it, omitting it keeps the existing
    // value. The uploader stays on v21.0 for everything else — this is a
    // TARGETED v27.0 call for the label edit only, not a migration (v27
    // is additive/non-breaking; v21.0 retires 2027-01-21). A Page video
    // post is edited by its video id (the post's object id). Needs
    // pages_manage_posts, which the channel's Page token already carries.
    // Best-effort like the bridge comment and thumbnail: a failure never
    // fails the publish, the flag stays false, and a later run retries.
    // Applies to every trendlinenow Facebook video (long-form too), not
    // just vertical Shorts — unlike the thumbnail, there is no IsVertical
    // gate. Stories are NOT covered: the v27 field is documented for
    // editing Page posts, and a Story published via video_stories is an
    // ephemeral story object, not an editable Page post.
    // httpClient is an injectable transport for tests; null creates a
    // real client.
    internal async Task<bool> EnsureAiLabelAsync(string videoPath, Sidecar sidecar, CancellationToken ct,
        string? justPublishedVideoId = null, HttpClient? httpClient = null)
    {
        string? videoId = justPublishedVideoId;
        try
        {
            if (!sidecar.Channel.Equals("trendlinenow", StringComparison.OrdinalIgnoreCase))
            {
                log.Info($"  [facebook] skipping AI label for {Path.GetFileName(videoPath)}: channel is '{sidecar.Channel}', not trendlinenow; never applicable");
                return false;
            }
            if (sidecar.AiLabelSetFacebook)
            {
                log.Info($"  [facebook] skipping AI label for {Path.GetFileName(videoPath)}: label already set; will not re-set it");
                return false;
            }
            if (videoId is null)
            {
                if (!sidecar.Publications.TryGetValue(Platforms.Facebook, out var pub)
                    || pub.Status != PublishStatus.Published
                    || string.IsNullOrWhiteSpace(pub.Id))
                {
                    log.Info($"  [facebook] skipping AI label for {Path.GetFileName(videoPath)}: not published on facebook yet; will retry on reconciler runs");
                    return false;
                }
                videoId = pub.Id;
            }

            using var http = httpClient ?? MetaGraph.CreateClient(log, "facebook");
            using var doc = await MetaGraph.PostFormAsync(http,
                $"https://graph.facebook.com/v27.0/{Uri.EscapeDataString(videoId)}",
                [
                    new("is_ai_generated", "true"),
                    new("access_token", cfg.AccessToken),
                ], ct);
            if (!doc.RootElement.TryGetProperty("success", out var ok) || !ok.GetBoolean())
            {
                log.Error($"  [facebook] AI label not set for {videoId}: Graph v27.0 edit did not return success; will retry on a later run.");
                return false;
            }

            sidecar.AiLabelSetFacebook = true;
            await sidecar.SaveAsync(videoPath, msg => log.Warn(msg));
            log.Info($"  [facebook] set the AI label on {videoId} (Graph v27.0 post-edit).");
            return true;
        }
        catch (MetaGraphException ex)
        {
            log.Error($"  [facebook] AI label not set for {videoId} (Graph {ex.Error.Code}: {ex.Message}); will retry on a later run.");
            return false;
        }
        catch (Exception ex)
        {
            log.Error($"  [facebook] AI label failed for {videoId} (video still published): {ex.Message}");
            return false;
        }
    }

    // Ask Facebook what happened to a video id recorded by a previous run that
    // died before the sidecar was saved. Ready -> reuse it; failed processing
    // -> fresh upload; still processing -> wait (Retry, burns an attempt);
    // empty/missing status -> Defer (wait WITHOUT burning an attempt — no
    // state was reported at all, so the video may be fine and the attempt
    // budget must not be spent on a lookup that said nothing); not found
    // -> fresh upload; lookup failure -> Retry (never publish blind).
    private async Task<PublishResult?> CheckPriorVideoAsync(HttpClient http, string videoId, CancellationToken ct)
    {
        try
        {
            using var doc = await MetaGraph.GetAsync(http,
                $"{Base}/{Uri.EscapeDataString(videoId)}?fields=status&access_token={Uri.EscapeDataString(cfg.AccessToken)}", ct);
            var phase = doc.RootElement.TryGetProperty("status", out var st) && st.TryGetProperty("video_status", out var vs)
                ? vs.GetString() ?? ""
                : "";
            if (phase == "ready")
                return PublishResult.Ok(videoId, $"https://www.facebook.com/{cfg.PageId}/videos/{videoId}");
            if (phase is "error" or "failed")
            {
                log.Info($"  [facebook] previously recorded video {videoId} failed processing ({phase}); uploading fresh.");
                return null;
            }
            if (string.IsNullOrWhiteSpace(phase))
            {
                // B19: an empty/missing status means Facebook reported no
                // state at all — not "processing", not "failed", nothing.
                // Returning Retry here burned one of the 3 attempts on every
                // run and landed a healthy video Abandoned. Defer instead:
                // the next run re-checks, and the attempt budget is untouched.
                log.Info($"  [facebook] previously recorded video {videoId} returned no processing status; deferring without burning an attempt.");
                return PublishResult.Defer($"Facebook video {videoId} from a previous run returned no processing status; waiting before retrying without burning an attempt.");
            }
            return PublishResult.Retry($"Facebook video {videoId} from a previous run is still processing (status: {phase}); waiting before retrying.");
        }
        catch (MetaGraphException ex) when (ex.Error.Code is 100 or 404)
        {
            // Graph error 100 / HTTP 404 = the video is gone (deleted), so a
            // fresh upload is safe.
            log.Info($"  [facebook] previously recorded video {videoId} is gone ({ex.Message}); uploading fresh.");
            return null;
        }
        catch (Exception ex)
        {
            // The lookup itself failed (transient 500, timeout, transport) —
            // the prior video may still be live, so retry instead of risking
            // a duplicate post to the Page.
            log.Info($"  [facebook] could not verify prior video {videoId} ({ex.Message}); waiting before retrying.");
            return PublishResult.Retry($"Could not verify previously recorded Facebook video {videoId}; not re-uploading blind to avoid a duplicate.");
        }
    }
}
