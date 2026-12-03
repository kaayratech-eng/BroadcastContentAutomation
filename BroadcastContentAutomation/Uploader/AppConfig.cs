namespace GiggleGarden.Uploader;

public record AppConfig
{
    public string WatchDirectory { get; init; } = @"D:\Business\Videos";
    public string LogDirectory { get; init; } = @"D:\Business\Videos\logs";

    // Linux port: when set, TopicHistory is read/written here instead of its
    // hardcoded Windows path. Empty = original Windows behaviour.
    public string TopicHistoryDirectory { get; init; } = "";

    // Per-channel done/failed folders, alongside that channel's own live videos
    // under WatchDirectory\<channel>\ (see "Per-channel path segregation" in
    // tasks/todo.md). LogDirectory above stays flat/shared on purpose - every log
    // line is already channel-prefixed, so splitting it would only fragment one
    // run's story across files with no real benefit.
    public string DoneDirFor(string channel) => Path.Combine(WatchDirectory, channel, "done");
    public string FailedDirFor(string channel) => Path.Combine(WatchDirectory, channel, "failed");

    public bool RequireApproval { get; init; } = true;

    // How many times a single platform may fail on one video before it is abandoned.
    public int MaxAttemptsPerPlatform { get; init; } = 3;

    // A file younger than this is assumed to still be written by a concurrent FFmpeg
    // run. Without the guard the publisher happily uploads a half-muxed mp4.
    public int MinFileAgeSeconds { get; init; } = 90;

    // Optional pause between posts so a batch does not look like a burst to any
    // platform's spam heuristics. 0 disables.
    public int StaggerSecondsBetweenPosts { get; init; }

    // A video whose per-video processing throws (as opposed to a single platform
    // failing, which is handled per-target above) gets this many crash attempts,
    // spread across separate scheduled runs, before it is moved to \failed. State is
    // persisted to a `.retry.json` marker next to the video since the Uploader is not
    // a long-running process — it exits after each Task Scheduler invocation.
    public int MaxCrashRetries { get; init; } = 3;

    // Minimum wait between crash attempts for the same video, so a transient outage
    // (e.g. a platform API blip) gets a real chance to clear before the next attempt.
    public int CrashRetryBackoffMinutes { get; init; } = 30;

    // One credential set per ContentProfile/channel (keyed by profile Id, e.g.
    // "trendlinenow", "chronicleandchaos"), so two channels can publish in the
    // same run without sharing tokens. Sidecar.Channel selects which entry a
    // given video routes through; DefaultChannel covers sidecar-less videos
    // dropped in manually with no channel signal at all.
    public Dictionary<string, PlatformsConfig> Channels { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string DefaultChannel { get; init; } = "trendlinenow";

    // L84: fail fast at startup with a named field instead of dying later
    // in an unrelated-looking error (e.g. a scan over an empty watch dir,
    // or an auth failure mid-publish for a missing token file). Called from
    // Program.cs right after the config loads, before the lock/scan, so a
    // bad field exits 1 with the field named. Only enabled publishers are
    // checked — a disabled publisher's token path is never read. (The
    // plan's "SidecarDir" has no such field in this config: sidecars live
    // next to their video via Sidecar.PathFor, so there is nothing to
    // validate there.)
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(WatchDirectory))
            throw new InvalidOperationException(
                "appsettings.json: WatchDirectory is empty; set it to the folder holding the videos — fix appsettings.json and re-run");
        foreach (var (name, platforms) in Channels)
        {
            if (platforms.YouTube.Enabled)
            {
                if (string.IsNullOrWhiteSpace(platforms.YouTube.ClientSecretPath))
                    throw new InvalidOperationException(
                        $"appsettings.json: Channels.{name}.YouTube.ClientSecretPath is empty; fix appsettings.json and re-run");
                if (string.IsNullOrWhiteSpace(platforms.YouTube.TokenStorePath))
                    throw new InvalidOperationException(
                        $"appsettings.json: Channels.{name}.YouTube.TokenStorePath is empty; fix appsettings.json and re-run");
            }
            if (platforms.TikTok.Enabled && string.IsNullOrWhiteSpace(platforms.TikTok.TokenStorePath))
                throw new InvalidOperationException(
                    $"appsettings.json: Channels.{name}.TikTok.TokenStorePath is empty; fix appsettings.json and re-run");
            if (platforms.Threads.Enabled)
            {
                if (string.IsNullOrWhiteSpace(platforms.Threads.ThreadsUserId))
                    throw new InvalidOperationException(
                        $"appsettings.json: Channels.{name}.Threads.ThreadsUserId is empty; fix appsettings.json and re-run");
                if (string.IsNullOrWhiteSpace(platforms.Threads.AccessToken))
                    throw new InvalidOperationException(
                        $"appsettings.json: Channels.{name}.Threads.AccessToken is empty; fix appsettings.json and re-run");
            }
        }
    }
}

public record PlatformsConfig
{
    public YouTubeConfig YouTube { get; init; } = new();
    public InstagramConfig Instagram { get; init; } = new();
    public FacebookConfig Facebook { get; init; } = new();
    public TikTokConfig TikTok { get; init; } = new();
    public ThreadsConfig Threads { get; init; } = new();
    public R2Config R2 { get; init; } = new();
}

public record YouTubeConfig
{
    public bool Enabled { get; init; } = true;
    public string ClientSecretPath { get; init; } = "";
    public string TokenStorePath { get; init; } = "";
    public string PrivacyStatus { get; init; } = "private";
    public string CategoryId { get; init; } = "24";        // Entertainment
    public int MaxUploadsPerRun { get; init; } = 3;        // ~1600 quota units each
    // Optional playlist to add every upload to (free API call, 50 quota).
    // Empty = no playlist assignment.
    public string PlaylistId { get; init; } = "";
}

// Meta Graph API. Instagram Reels and Facebook Reels share the app and, usually,
// the Page access token — the IG account must be a Business/Creator account linked
// to the Page. Credentials are uploaded as binary via rupload.facebook.com, so no
// publicly reachable file URL is required.
public record InstagramConfig
{
    public bool Enabled { get; init; }
    public string IgUserId { get; init; } = "";
    public string AccessToken { get; init; } = "";
    public string GraphVersion { get; init; } = "v21.0";
    public bool ShareToFeed { get; init; } = true;
    public int MaxUploadsPerRun { get; init; } = 5;
    public int ProcessingTimeoutSeconds { get; init; } = 600;
}

public record FacebookConfig
{
    public bool Enabled { get; init; }
    public string PageId { get; init; } = "";
    public string AccessToken { get; init; } = "";
    public string GraphVersion { get; init; } = "v21.0";
    public int MaxUploadsPerRun { get; init; } = 5;
    public int ProcessingTimeoutSeconds { get; init; } = 600;
}

public record TikTokConfig
{
    public bool Enabled { get; init; }
    public string ClientKey { get; init; } = "";
    public string ClientSecret { get; init; } = "";

    // Where the rotating refresh token is persisted. TikTok issues a NEW refresh
    // token on every refresh and invalidates the old one, so this file must be
    // writable and backed up — losing it means re-running the OAuth consent flow.
    public string TokenStorePath { get; init; } = @"C:\Secure\SpotlightNow\tiktok-token.json";

    // Direct Post requires an audited app with the video.publish scope. Until that
    // audit passes, leave this false: the video lands in the creator's TikTok inbox
    // (drafts) for manual publish, which only needs video.upload.
    public bool DirectPost { get; init; }

    // TikTok rejects a direct post whose privacy level is not in the creator's
    // allowed set; unaudited apps are restricted to SELF_ONLY.
    public string PrivacyLevel { get; init; } = "SELF_ONLY";
    public bool DisableComment { get; init; } = true;
    public bool DisableDuet { get; init; } = true;
    public bool DisableStitch { get; init; } = true;

    public int MaxUploadsPerRun { get; init; } = 5;
    public int ProcessingTimeoutSeconds { get; init; } = 600;
}

// Cloudflare R2 stable hosting for Threads (Rishi 2026-11-29: R2 free
// tier under his existing Cloudflare account).
//
// Threads fetches the video server-side from a public video_url, and the
// Instagram Reel media_url / Facebook video source are SIGNED CDN links
// that expire mid-processing — Threads fails in ~5–9s on every attempt.
// R2 gives a stable, unsigned public URL (https://pub-xxxx.r2.dev/<key>).
// The uploader uploads each Short to R2 before creating the Threads
// container and deletes the object after the post succeeds.
//
// The R2 API token is an S3-compatible access key + secret (created in
// the Cloudflare dashboard: R2 -> Manage R2 API Tokens). The secret is
// NEVER logged and lives only in this config (local-only, never pushed
// to GitHub). Enabled=false (or any field empty) means "not configured":
// the Threads publisher falls back to the Instagram/Facebook signed URL
// and logs that R2 is not configured — it never crashes on a missing
// bucket/token, because the token arrives later from Rishi.
public record R2Config
{
    public bool Enabled { get; init; }
    public string AccountId { get; init; } = "";
    public string BucketName { get; init; } = "";
    public string PublicUrlBase { get; init; } = "";
    public string AccessKeyId { get; init; } = "";
    public string SecretAccessKey { get; init; } = "";
    public int UploadTimeoutSeconds { get; init; } = 300;
}

// Threads (Rishi 2026-11-28, "why are we not posting on threads").
//
// The Threads API (graph.threads.net) is a separate Meta surface from the
// Instagram/Facebook Graph API: its own host, its own token (a Threads user
// token — long-lived, 60 days, refreshed via th_refresh_token; a Facebook
// Page token does NOT work here), and its own scopes (threads_basic,
// threads_content_publish, threads_manage_replies for the bridge-comment
// reply). The account is @spotlightnowofficial, Threads user id
// 17841409378115257.
//
// Video publishing is a two-step container flow (POST /{user-id}/threads
// then POST /{user-id}/threads_publish) — but unlike Instagram there is NO
// binary upload: the container takes a PUBLIC video_url, which Threads
// fetches server-side. The uploader reuses the Instagram Reel's media_url
// (Facebook video source as fallback), so Threads publishes after Instagram
// in the same run; without a live Reel/video it defers to a later run.
public record ThreadsConfig
{
    public bool Enabled { get; init; }
    public string ThreadsUserId { get; init; } = "";
    public string AccessToken { get; init; } = "";
    public string ApiVersion { get; init; } = "v1.0";
    public int MaxUploadsPerRun { get; init; } = 5;
    public int ProcessingTimeoutSeconds { get; init; } = 600;
}
