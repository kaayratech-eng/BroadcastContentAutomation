using GiggleGarden.Shared;

namespace GiggleGarden.Uploader.Publishing;

// The "Full story here →" bridge comment on every short-form video, on
// every platform (Rishi 2026-11-28 — clickable or not, on every Short).
// YouTube posts it via commentThreads.insert (YouTubePublisher); Instagram
// and Facebook post it here via the Graph API POST /{object-id}/comments.
// TikTok has NO comment endpoint in its public API, and the video only
// exists after Rishi posts the draft from the app — so TikTok is a browser
// step in the trendline-uploader-morning / trendline-uploader-evening
// crons, not code here.
//
// The API cannot PIN a comment on any platform (verified: YouTube Data API
// v3, Instagram Graph API v21.0, Facebook Graph API v21.0 expose no pin
// endpoint). Pinning is the post-dispatch browser step in the
// trendline-uploader-morning / trendline-uploader-evening crons. Long-forms get NO bridge comment — they ARE
// the full story.
static class BridgeComment
{
    // Post the bridge comment on a Meta object (IG media id or FB video id).
    // Returns the new comment's id. The caller owns best-effort handling.
    // IG needs instagram_manage_comments; FB needs pages_manage_posts — both
    // verified live on the channel's Page token 2026-11-28 (the comments
    // read edge returned 200 on a live Reel and the live Ariana FB video).
    internal static async Task<string> PostCommentAsync(
        HttpClient http, string baseUrl, string objectId, string accessToken,
        string message, CancellationToken ct)
    {
        using var doc = await MetaGraph.PostFormAsync(http, $"{baseUrl}/{Uri.EscapeDataString(objectId)}/comments",
            [
                new("message", message),
                new("access_token", accessToken),
            ], ct);
        return MetaGraph.RequireString(doc.RootElement, "id");
    }

    // The long-form's YouTube id for this Short (the link the comment points
    // at), or null when the long-form sidecar is missing or its YouTube
    // publication is not live yet.
    internal static async Task<string?> FindLongFormYouTubeIdAsync(string videoPath, Logger log)
    {
        var sibling = await YouTubePublisher.FindSiblingSidecarAsync(videoPath, wantShort: false, msg => log.Warn(msg));
        if (sibling is null)
        {
            log.Info("  [bridge-comment] no long-form sidecar found; skipping the comment.");
            return null;
        }
        var (longForm, _) = sibling.Value;
        if (!longForm.Publications.TryGetValue(Platforms.YouTube, out var lfPub)
            || lfPub.Status != PublishStatus.Published
            || string.IsNullOrWhiteSpace(lfPub.Id))
        {
            log.Info("  [bridge-comment] long-form is not published on YouTube yet; skipping the comment.");
            return null;
        }
        return lfPub.Id;
    }

    // Post the bridge comment on one platform's published Short, best-effort.
    // platform is Platforms.Instagram or Platforms.Facebook; objectId is the
    // live media/video id — from the sidecar publication, or
    // justPublishedObjectId at publish time (the sidecar's Publication status
    // is only set to Published by Program.cs AFTER PublishAsync returns, so
    // reading the sidecar at publish time would always no-op — the same
    // shape as YouTubePublisher.EnsurePinnedCommentAsync's justPublishedShortId).
    // The per-platform flag is set only after a successful POST, so a later
    // run never posts a duplicate. A failure NEVER throws — it logs and
    // returns false, so the publish (or reconciliation) continues and the
    // next run retries. httpClient is an injectable transport for tests;
    // null creates a real Meta client.
    internal static async Task<bool> EnsureCommentAsync(
        string platform, string baseUrl, string accessToken,
        string videoPath, Sidecar sidecar, string? justPublishedObjectId,
        Logger log, CancellationToken ct, HttpClient? httpClient = null)
    {
        string? objectId = justPublishedObjectId;
        try
        {
            if (!sidecar.Channel.Equals("trendlinenow", StringComparison.OrdinalIgnoreCase))
            {
                log.Info($"  [{platform}] skipping bridge comment for {Path.GetFileName(videoPath)}: channel is '{sidecar.Channel}', not trendlinenow; never applicable");
                return false;
            }
            if (!sidecar.IsVertical)
            {
                log.Info($"  [{platform}] skipping bridge comment for {Path.GetFileName(videoPath)}: not a vertical Short; never applicable");
                return false;
            }
            if (IsCommentPosted(sidecar, platform))
            {
                log.Info($"  [{platform}] skipping bridge comment for {Path.GetFileName(videoPath)}: comment already posted; will not re-post");
                return false;
            }
            if (objectId is null)
            {
                if (!sidecar.Publications.TryGetValue(platform, out var pub)
                    || pub.Status != PublishStatus.Published
                    || string.IsNullOrWhiteSpace(pub.Id))
                {
                    log.Info($"  [{platform}] skipping bridge comment for {Path.GetFileName(videoPath)}: not published on {platform} yet; will retry on reconciler runs");
                    return false;
                }
                objectId = pub.Id;
            }
            var longFormId = await FindLongFormYouTubeIdAsync(videoPath, log);
            if (longFormId is null)
                return false;

            using var http = httpClient ?? MetaGraph.CreateClient(log, platform);
            var commentId = await PostCommentAsync(http, baseUrl, objectId, accessToken,
                YouTubePublisher.FullStoryCommentText(longFormId), ct);

            SetCommentPosted(sidecar, platform);
            // L82: wire the helper's log sink into the run log.
            await sidecar.SaveAsync(videoPath, msg => log.Warn(msg));
            log.Info($"  [{platform}] posted the \"Full story here\" comment on {objectId} (comment {commentId}; pin it in the app/browser — the API cannot pin).");
            return true;
        }
        catch (MetaGraphException ex)
        {
            // The usual causes: the object is gone (100), a bad token (190),
            // or a missing permission (200/403 — the token lacks
            // instagram_manage_comments or pages_manage_posts). Never a
            // publish failure — the video is already live; the flag stays
            // false so a later run retries.
            log.Error($"  [{platform}] bridge comment not posted for {objectId} (Graph {ex.Error.Code}: {ex.Message}); will retry on a later run.");
            return false;
        }
        catch (Exception ex)
        {
            log.Error($"  [{platform}] bridge comment failed for {objectId} (video still published): {ex.Message}");
            return false;
        }
    }

    private static bool IsCommentPosted(Sidecar sidecar, string platform) => platform switch
    {
        Platforms.Instagram => sidecar.BridgeCommentPostedInstagram,
        Platforms.Facebook => sidecar.BridgeCommentPostedFacebook,
        _ => true, // unknown platform: never post
    };

    private static void SetCommentPosted(Sidecar sidecar, string platform)
    {
        if (platform == Platforms.Instagram) sidecar.BridgeCommentPostedInstagram = true;
        else if (platform == Platforms.Facebook) sidecar.BridgeCommentPostedFacebook = true;
    }
}
