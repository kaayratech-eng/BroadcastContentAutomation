using System.Text.Json;
using GiggleGarden.Shared;

namespace GiggleGarden.Uploader.Publishing;

// Threads video posts via the Threads API (graph.threads.net, v1.0).
//
// Requires: the "Trendline Now" Meta app with the Threads use case and
// threads_basic + threads_content_publish (+ threads_manage_replies for the
// bridge-comment reply), and a Threads user access token — long-lived, 60
// days, refreshed via th_refresh_token. A Facebook Page token does NOT work
// on graph.threads.net. Account: @spotlightnowofficial, user id
// 17841409378115257.
//
// Publish is the same two-step container flow as Instagram: create a
// container -> poll until it finishes -> threads_publish. The difference
// that shapes this publisher: Threads has NO binary upload. The container
// takes a PUBLIC video_url, which Threads fetches server-side. The
// preferred URL is a Cloudflare R2 public link (R2VideoStore): the
// uploader uploads the Short to R2 before creating the container, so
// Threads fetches a stable, unsigned URL. The Instagram Reel's media_url
// (Facebook video source as fallback) is used only when R2 is not
// configured — both are SIGNED CDN links that expire mid-processing, and
// Threads fails in ~5–9s on every attempt with them. If R2 is configured
// but the upload fails, the target DEFERS (no attempt burned) instead of
// falling back to the known-broken signed link. Without a live Reel/video
// it DEFERS (no attempt consumed) to a later run; if both are terminally
// failed/skipped there will never be a URL, so it is Fatal.
//
// Post text is capped at 500 characters: the caption is fitted to what
// remains after the "Full story here →" link line. The bridge comment is a
// TEXT reply to the published post (reply_to_id), same text as YouTube/IG/
// FB — the comment-everywhere rule (Rishi 2026-11-28) applies to Threads
// too. Best-effort: a reply failure never fails the publish; the flag is
// set only after a successful reply, so the reconciler retries on later
// runs. Long-forms never get a Threads target (landscape_targets is
// YouTube-only); the long-form link rides in the post text and the reply.
sealed class ThreadsPublisher(ThreadsConfig cfg, InstagramConfig igCfg, FacebookConfig fbCfg, R2Config r2Cfg, Logger log) : IPublisher
{
    // Threads post text cap (500 characters, link included).
    public const int PostTextLimit = 500;

    // Threads video cap: 5 minutes.
    public const int MaxVideoSeconds = 300;

    // Stable hosting for the video_url (R2). Constructed once per
    // publisher; the HttpClient is passed in per call (the publisher's
    // own client — canned in tests, MetaGraph.CreateClient in production).
    private readonly R2VideoStore _r2 = new(r2Cfg, log);

    public string Platform => Platforms.Threads;
    public bool Enabled => cfg.Enabled;
    public int MaxPerRun => cfg.MaxUploadsPerRun;

    private string Base => $"https://graph.threads.net/{cfg.ApiVersion}";
    private string FbBase => $"https://graph.facebook.com/{igCfg.GraphVersion}";

    // Test seam (same rationale as BridgeComment's httpClient parameter):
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
        return MetaGraph.CreateClient(log, "threads");
    }

    public bool Accepts(Sidecar sidecar, string videoPath, out string? reason)
    {
        if (!sidecar.IsVertical)
        {
            reason = "Threads only takes the 9:16 Short.";
            return false;
        }

        reason = null;
        return true;
    }

    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.ThreadsUserId) || string.IsNullOrWhiteSpace(cfg.AccessToken))
            return PublishResult.Fatal("Threads ThreadsUserId or AccessToken is not configured.");

        var http = CreateHttpClient(out var owned);
        try
        {
            // Idempotency: a previous run may have published the post and
            // died before the sidecar was saved. If the recorded post is
            // live, reuse it — do not post a second one.
            if (!string.IsNullOrWhiteSpace(request.ExistingId))
            {
                var lookup = await MetaGraph.MediaExistsAsync(http, Base, request.ExistingId, cfg.AccessToken, ct, log);
                if (lookup == MediaLookup.Found)
                    return PublishResult.Ok(request.ExistingId);
                if (lookup == MediaLookup.Unknown)
                    return PublishResult.Retry(
                        $"Could not verify previously recorded Threads post {request.ExistingId}; " +
                        "not re-publishing blind to avoid a duplicate post.");
                log.Info($"  [threads] previously recorded post {request.ExistingId} not found; publishing fresh.");
            }

            var preflight = PreflightCheck(request.VideoPath);
            if (preflight is not null)
                return PublishResult.Fatal(preflight);

            var urlOutcome = await ResolveVideoUrlAsync(http, request, ct);
            if (urlOutcome.Url is null)
            {
                if (urlOutcome.FatalReason is not null)
                    return PublishResult.Fatal(urlOutcome.FatalReason);
                return PublishResult.Defer(urlOutcome.DeferReason!);
            }
            var videoUrl = urlOutcome.Url;
            var r2Key = urlOutcome.R2Key;

            // The long-form id for the link line. A Short-first video has no
            // long-form yet: the post still goes out (caption only) and the
            // bridge reply retries on later runs once the long-form is live.
            var longFormId = await BridgeComment.FindLongFormYouTubeIdAsync(request.VideoPath, log);
            var postText = BuildPostText(request.Sidecar, longFormId);

            // 1. Video container (media_type=VIDEO + the public video_url).
            // Cover: the Threads API has NO cover/thumbnail parameter
            // (verified 2026-11-28 — Emplifi docs, PostProxy, GoHighLevel:
            // "The Threads API does not support custom thumbnails for
            // videos"; the platform auto-selects a frame). The cover is the
            // video's first frame, and the start-frame rule guarantees
            // frame 0 is the clean star photo — so nothing is sent here.
            using var container = await MetaGraph.PostFormAsync(http, $"{Base}/{cfg.ThreadsUserId}/threads",
                [
                    new("media_type", "VIDEO"),
                    new("video_url", videoUrl),
                    new("text", postText),
                    new("access_token", cfg.AccessToken),
                ], ct);

            var containerId = MetaGraph.RequireString(container.RootElement, "id");
            log.Info($"  [threads] container {containerId}, waiting for Threads to fetch the video");

            // 2. Wait for Threads to fetch/process the video.
            await MetaGraph.WaitForStatusAsync(http,
                $"{Base}/{containerId}?fields=status&access_token={Uri.EscapeDataString(cfg.AccessToken)}",
                root =>
                {
                    var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
                    return (status == "FINISHED", status is "ERROR" or "EXPIRED", status);
                },
                cfg.ProcessingTimeoutSeconds, log, "threads", ct);

            // 3. Publish the container.
            using var published = await MetaGraph.PostFormAsync(http, $"{Base}/{cfg.ThreadsUserId}/threads_publish",
                [
                    new("creation_id", containerId),
                    new("access_token", cfg.AccessToken),
                ], ct);

            var postId = MetaGraph.RequireString(published.RootElement, "id");

            // The post is live NOW. Record the id before the permalink
            // lookup, so a VM restart in that window cannot post a second one.
            if (request.OnPlatformIdAsync is not null)
            {
                try
                {
                    await request.OnPlatformIdAsync(postId);
                }
                catch (Exception ex)
                {
                    log.Error($"  [threads] post {postId} is live but the id could not be recorded ({ex.GetType().Name}: {ex.Message}); continuing — the sidecar save after publish will persist it.");
                }
            }

            var permalink = await TryPermalinkAsync(http, postId, ct);

            // Bridge comment as a reply (Rishi 2026-11-28): same "Full story
            // here →" text as YouTube, on every Short. Best-effort — a
            // failure here never fails the publish; the reconciler retries
            // on later runs.
            await EnsureBridgeCommentAsync(request.VideoPath, request.Sidecar, ct, postId);

            // The R2 object is no longer needed — Threads already fetched
            // the video (the container reached FINISHED). Delete it so the
            // bucket working set stays small. Best-effort: a delete failure
            // never fails the publish (the object is harmless in the bucket).
            if (r2Key is not null)
            {
                try
                {
                    await _r2.DeleteAsync(http, r2Key, ct);
                }
                catch (Exception ex)
                {
                    log.Warn($"  [threads] R2 delete of {r2Key} failed after the post went live ({ex.GetType().Name}: {ex.Message}); the object stays in the bucket, post unaffected.");
                }
            }

            return PublishResult.Ok(postId, permalink);
        }
        catch (MetaGraphException ex)
        {
            return ex.Error.Permanent
                ? PublishResult.Fatal($"Threads (code {ex.Error.Code}/{ex.Error.SubCode}): {ex.Message}")
                : PublishResult.Retry($"Threads (code {ex.Error.Code}): {ex.Message}");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return PublishResult.Retry($"Threads transport error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return PublishResult.Retry(
                $"Threads unexpected error ({ex.GetType().Name}): {ex.Message}; target will retry, a post already live will be re-verified via ExistingId");
        }
        finally
        {
            if (owned) http.Dispose();
        }
    }

    // The post text: the video caption fitted to what remains of the
    // 500-character cap after the "Full story here →" link line. No
    // long-form id (Short-first, long-form not live yet): caption only.
    //
    // Fix 5 (Rishi 2026-12-01): reserve hashtag room BEFORE fitting.
    // The old code fitted the whole caption to the budget and truncated
    // from the end, so the trailing hashtags — which sit at the end —
    // were the first casualty. The caption is split into body +
    // trailing hashtags, the body is fitted to budget − hashtag length,
    // and the hashtags are appended last, so a CaptionOverrides
    // ["threads"] override (maxHashtags 4–5, maxLength 500) keeps its
    // hashtags through the fit. CaptionFor fits to maxLength, so the
    // full caption is fetched unfitted first — fitting first would cut
    // the hashtags before they can be reserved.
    internal static string BuildPostText(Sidecar sidecar, string? longFormId)
    {
        var caption = sidecar.CaptionFor(Platforms.Threads, int.MaxValue);
        if (longFormId is null)
            return FitCaptionReservingHashtags(caption, PostTextLimit);

        var link = YouTubePublisher.FullStoryCommentText(longFormId);
        var budget = PostTextLimit - link.Length - 2;
        return FitCaptionReservingHashtags(caption, budget) + "\n\n" + link;
    }

    // Split a caption into its body and its trailing run of #hashtags
    // ("Check this out #SpotlightNow #Hollywood" -> body "Check this
    // out", hashtags "#SpotlightNow #Hollywood"). Only the trailing run
    // counts — a #tag mid-caption stays part of the body. A token is a
    // hashtag when it starts with '#' followed by a letter, digit, or
    // underscore (the same shape as the canonical-hashtag regex); a bare
    // '#' is not one.
    internal static (string Body, string Hashtags) SplitTrailingHashtags(string text)
    {
        var tokens = (text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var i = tokens.Length;
        while (i > 0 && IsHashtagToken(tokens[i - 1])) i--;
        if (i == tokens.Length) return (text ?? "", "");
        return (string.Join(" ", tokens[..i]), string.Join(" ", tokens[i..]));
    }

    private static bool IsHashtagToken(string token) =>
        token.Length > 1 && token[0] == '#'
        && (char.IsLetterOrDigit(token[1]) || token[1] == '_');

    // Fit a caption to a budget with the trailing hashtags reserved:
    // the body is fitted to budget − hashtag length and the hashtags
    // are appended last, so they survive the fit. A caption with no
    // trailing hashtags behaves exactly like Text.Fit. Last resort when
    // the hashtags alone exceed the budget: fit the hashtags themselves
    // (the 500-char cap is hard, so something has to give — but it is
    // the hashtags, not the body, that get cut).
    internal static string FitCaptionReservingHashtags(string caption, int budget)
    {
        var text = (caption ?? "").Trim();
        if (text.Length <= budget) return text;
        var (body, hashtags) = SplitTrailingHashtags(text);
        if (hashtags.Length == 0) return Text.Fit(text, budget);
        if (body.Length == 0) return Text.Fit(hashtags, budget);
        var bodyBudget = budget - hashtags.Length - 1; // the space before the hashtags
        if (bodyBudget <= 0)
            return Text.Fit(hashtags, budget);
        return Text.Fit(body, bodyBudget) + " " + hashtags;
    }

    // Reconciler entry: post the bridge reply on an already-published
    // Threads post (publish-time attempt missed, or the post predates this
    // code). Called from Program.cs after the targets run; best-effort,
    // never throws.
    internal async Task<bool> EnsureBridgeCommentAsync(string videoPath, Sidecar sidecar, CancellationToken ct, string? justPublishedPostId = null)
    {
        string? postId = justPublishedPostId;
        var http = CreateHttpClient(out var owned);
        try
        {
            if (!sidecar.Channel.Equals("trendlinenow", StringComparison.OrdinalIgnoreCase))
            {
                log.Info($"  [threads] skipping bridge reply for {Path.GetFileName(videoPath)}: channel is '{sidecar.Channel}', not trendlinenow; never applicable");
                return false;
            }
            if (!sidecar.IsVertical)
            {
                log.Info($"  [threads] skipping bridge reply for {Path.GetFileName(videoPath)}: not a vertical Short; never applicable");
                return false;
            }
            if (sidecar.BridgeCommentPostedThreads)
            {
                log.Info($"  [threads] skipping bridge reply for {Path.GetFileName(videoPath)}: reply already posted; will not re-post");
                return false;
            }
            if (postId is null)
            {
                if (!sidecar.Publications.TryGetValue(Platforms.Threads, out var pub)
                    || pub.Status != PublishStatus.Published
                    || string.IsNullOrWhiteSpace(pub.Id))
                {
                    log.Info($"  [threads] skipping bridge reply for {Path.GetFileName(videoPath)}: not published on threads yet; will retry on reconciler runs");
                    return false;
                }
                postId = pub.Id;
            }
            var longFormId = await BridgeComment.FindLongFormYouTubeIdAsync(videoPath, log);
            if (longFormId is null)
                return false;

            var replyId = await PostReplyAsync(http, postId, YouTubePublisher.FullStoryCommentText(longFormId), ct);
            sidecar.BridgeCommentPostedThreads = true;
            await sidecar.SaveAsync(videoPath, msg => log.Warn(msg));
            log.Info($"  [threads] posted the \"Full story here\" reply on {postId} (reply {replyId}; the API cannot pin).");
            return true;
        }
        catch (MetaGraphException ex)
        {
            // The usual causes: the post is gone (100), a bad token (190),
            // or a missing permission (200/403 — the token lacks
            // threads_manage_replies for the reply). Never a publish
            // failure — the post is already live; the flag stays false so
            // a later run retries.
            log.Error($"  [threads] bridge reply not posted for {postId} (Threads {ex.Error.Code}: {ex.Message}); will retry on a later run.");
            return false;
        }
        catch (Exception ex)
        {
            log.Error($"  [threads] bridge reply failed for {postId} (post still published): {ex.Message}");
            return false;
        }
        finally
        {
            if (owned) http.Dispose();
        }
    }

    // A reply is a TEXT container with reply_to_id, then threads_publish.
    // Text containers publish immediately (no status poll). Needs
    // threads_manage_replies in addition to threads_content_publish.
    internal async Task<string> PostReplyAsync(HttpClient http, string postId, string message, CancellationToken ct)
    {
        using var container = await MetaGraph.PostFormAsync(http, $"{Base}/{cfg.ThreadsUserId}/threads",
            [
                new("media_type", "TEXT"),
                new("text", message),
                new("reply_to_id", postId),
                new("access_token", cfg.AccessToken),
            ], ct);
        var containerId = MetaGraph.RequireString(container.RootElement, "id");

        using var published = await MetaGraph.PostFormAsync(http, $"{Base}/{cfg.ThreadsUserId}/threads_publish",
            [
                new("creation_id", containerId),
                new("access_token", cfg.AccessToken),
            ], ct);
        return MetaGraph.RequireString(published.RootElement, "id");
    }

    private async Task<string?> TryPermalinkAsync(HttpClient http, string postId, CancellationToken ct)
    {
        try
        {
            using var doc = await MetaGraph.GetAsync(http,
                $"{Base}/{postId}?fields=permalink&access_token={Uri.EscapeDataString(cfg.AccessToken)}", ct);
            return doc.RootElement.TryGetProperty("permalink", out var p) ? p.GetString() : null;
        }
        catch (Exception ex)
        {
            log.Info($"  [threads] permalink fetch failed for post {postId}: {ex.Message}; permalink left empty, post already recorded");
            return null;
        }
    }

    // The public video URL Threads fetches server-side. R2 FIRST (the
    // stable, unsigned URL Threads needs): the Short is uploaded to R2
    // before the container is created. R2 not configured -> fall back to
    // the Instagram Reel's media_url, then the Facebook video's source
    // (the pre-R2 behaviour; both are signed links that Threads fails on,
    // so configure R2 for a stable URL). R2 configured but the upload
    // fails -> DEFER (no attempt consumed): falling back to the
    // known-broken signed link would burn one of 3 attempts on a link
    // that fails in 5–9s. Neither live yet -> Defer. Both terminally
    // failed/skipped -> Fatal (there will never be a URL, and deferring
    // forever would stall the video in the watch dir).
    //
    // R2Key is the R2 object key when the URL came from R2 (null
    // otherwise) — the publisher deletes the object after the post
    // succeeds. It is carried on the outcome so the delete happens in
    // exactly the runs that uploaded.
    private sealed record VideoUrlOutcome(string? Url, string? DeferReason, string? FatalReason, string? R2Key = null);

    private async Task<VideoUrlOutcome> ResolveVideoUrlAsync(HttpClient http, PublishRequest request, CancellationToken ct)
    {
        var sidecar = request.Sidecar;

        if (_r2.IsConfigured)
        {
            var upload = await _r2.UploadAsync(http, request.VideoPath, ct);
            if (upload.Url is not null)
            {
                log.Info($"  [threads] using the R2 public URL for {Path.GetFileName(request.VideoPath)} (stable, unsigned).");
                return new VideoUrlOutcome(upload.Url, null, null, upload.Key);
            }
            return new VideoUrlOutcome(null,
                $"R2 upload failed ({upload.Error ?? "unknown error"}); deferring so no Threads attempt is burned — will retry on a later run.",
                null);
        }
        log.Info($"  [threads] R2 is not configured for {Path.GetFileName(request.VideoPath)}; using the Instagram/Facebook signed URL (known to fail on Threads — configure R2 for a stable URL).");

        if (sidecar.Publications.TryGetValue(Platforms.Instagram, out var igPub)
            && igPub.Status == PublishStatus.Published
            && !string.IsNullOrWhiteSpace(igPub.Id))
        {
            var mediaUrl = await TryInstagramMediaUrlAsync(http, igPub.Id, ct);
            if (!string.IsNullOrWhiteSpace(mediaUrl))
                return new VideoUrlOutcome(mediaUrl, null, null);
            log.Warn($"  [threads] Instagram Reel {igPub.Id} is live but returned no media_url; falling back to the Facebook video.");
        }

        if (sidecar.Publications.TryGetValue(Platforms.Facebook, out var fbPub)
            && fbPub.Status == PublishStatus.Published
            && !string.IsNullOrWhiteSpace(fbPub.Id))
        {
            var source = await TryFacebookVideoSourceAsync(http, fbPub.Id, ct);
            if (!string.IsNullOrWhiteSpace(source))
                return new VideoUrlOutcome(source, null, null);
            log.Warn($"  [threads] Facebook video {fbPub.Id} is live but returned no source URL; no video URL available yet.");
        }

        var igTerminal = sidecar.Publications.TryGetValue(Platforms.Instagram, out var ig)
            && ig.Status is PublishStatus.Abandoned or PublishStatus.Skipped;
        var fbTerminal = sidecar.Publications.TryGetValue(Platforms.Facebook, out var fb)
            && fb.Status is PublishStatus.Abandoned or PublishStatus.Skipped;
        if (igTerminal && fbTerminal)
            return new VideoUrlOutcome(null, null,
                "no public video_url: neither the Instagram Reel nor the Facebook video published (both failed or were skipped) — no URL will ever exist for this video.");

        return new VideoUrlOutcome(null,
            "Instagram Reel / Facebook video not published yet; Threads needs a public video_url from one of them — deferring to a later run.",
            null);
    }

    private async Task<string?> TryInstagramMediaUrlAsync(HttpClient http, string mediaId, CancellationToken ct)
    {
        using var doc = await MetaGraph.GetAsync(http,
            $"{FbBase}/{Uri.EscapeDataString(mediaId)}?fields=media_url&access_token={Uri.EscapeDataString(igCfg.AccessToken)}", ct);
        return doc.RootElement.TryGetProperty("media_url", out var m) ? m.GetString() : null;
    }

    private async Task<string?> TryFacebookVideoSourceAsync(HttpClient http, string videoId, CancellationToken ct)
    {
        using var doc = await MetaGraph.GetAsync(http,
            $"{FbBase}/{Uri.EscapeDataString(videoId)}?fields=source&access_token={Uri.EscapeDataString(fbCfg.AccessToken)}", ct);
        return doc.RootElement.TryGetProperty("source", out var s) ? s.GetString() : null;
    }

    // Encoding pre-flight (fail fast, before any API call): the pipeline
    // renders H.264/AAC 1080x1920 30fps, and Threads caps video at 5 minutes
    // and 1 GB. Returns the Fatal error message, or null when the file passes
    // (or cannot be probed — a missing ffprobe must not block a publish by
    // itself, so that case only warns).
    private string? PreflightCheck(string videoPath)
    {
        var probe = MediaProbe.Probe(videoPath, log);
        if (probe is null)
        {
            log.Warn($"  [threads] pre-flight probe unavailable for {Path.GetFileName(videoPath)}; publishing without it.");
            return null;
        }

        if (probe.DurationSeconds <= 0)
            return $"Threads pre-flight: {Path.GetFileName(videoPath)} has no readable duration — refusing to publish a broken file.";
        if (probe.DurationSeconds > MaxVideoSeconds)
            return $"Threads pre-flight: {Path.GetFileName(videoPath)} is {probe.DurationSeconds:0.#}s, over Threads' {MaxVideoSeconds}s video cap — refusing to publish.";
        if (new FileInfo(videoPath).Length > MetaGraph.MaxReelBytes)
            return $"Threads pre-flight: {Path.GetFileName(videoPath)} is over Threads' 1 GB video cap — refusing to publish.";
        if (!string.Equals(probe.VideoCodec, "h264", StringComparison.OrdinalIgnoreCase))
            return $"Threads pre-flight: video codec is {probe.VideoCodec ?? "unknown"}, expected H.264 — refusing to publish a file Threads will not transcode.";
        if (probe.Width != 1080 || probe.Height != 1920)
            return $"Threads pre-flight: dimensions are {probe.Width}x{probe.Height}, expected 1080x1920 for a vertical post — refusing to publish.";
        if (probe.Fps is < 29 or > 31)
            return $"Threads pre-flight: frame rate is {probe.Fps:0.##} fps, expected ~30 — refusing to publish.";
        if (probe.AudioCodec is not null && !string.Equals(probe.AudioCodec, "aac", StringComparison.OrdinalIgnoreCase))
            return $"Threads pre-flight: audio codec is {probe.AudioCodec}, expected AAC — refusing to publish a file Threads will not transcode.";
        if (probe.AudioCodec is null)
            log.Warn($"  [threads] pre-flight: no audio stream found in {Path.GetFileName(videoPath)}; publishing anyway.");

        return null;
    }
}
