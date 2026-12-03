// Fix 6 (Rishi 2026-12-01, "Fix all six"): the Instagram Reel cover
// is the designed vertical thumb (cover_url, hosted on R2) when R2 is
// configured, and stays thumb_offset=0 otherwise. Full PublishAsync
// with a canned HttpClient — no live calls. The bridge comment is
// pre-marked posted so the test never touches the real Graph API
// (BridgeComment builds its own client).
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GiggleGarden.Shared;
using GiggleGarden.Uploader.Publishing;

namespace BroadcastContentAutomation.Tests;

public class InstagramCoverTests
{
    private sealed class RoutingHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public string? ContainerBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            Bodies.Add(body);
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;

            // R2 cover PUT.
            if (uri.Host.Contains("r2.cloudflarestorage.com", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, "{}");

            // Reel container creation — capture the form fields.
            if (request.Method == HttpMethod.Post && path.EndsWith("/media", StringComparison.Ordinal))
            {
                ContainerBody = body;
                return JsonResponse(HttpStatusCode.OK,
                    "{\"id\":\"container1\",\"uri\":\"https://rupload.facebook.com/ig-api-upload/v21.0/container1\"}");
            }

            // Binary upload to rupload.
            if (uri.Host.Equals("rupload.facebook.com", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, "{}");

            // Transcode status poll.
            if (path.Contains("/container1", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, "{\"status_code\":\"FINISHED\",\"status\":\"FINISHED\"}");

            // Publish the container.
            if (path.EndsWith("/media_publish", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, "{\"id\":\"media123\"}");

            // Permalink lookup.
            if (path.Contains("/media123", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, "{\"permalink\":\"https://www.instagram.com/p/xyz/\"}");

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-ig-cover-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Set(Type type, object instance, string name, object? value)
    {
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException($"{type.Name}.{name}");
        prop.SetValue(instance, value);
    }

    private static object MakePublisher(string logDir, bool r2Configured)
    {
        var asm = ReflectionHelper.Uploader;
        var igCfgType = ReflectionHelper.FindType(asm, "InstagramConfig");
        var igCfg = Activator.CreateInstance(igCfgType)!;
        Set(igCfgType, igCfg, "Enabled", true);
        Set(igCfgType, igCfg, "IgUserId", "17841457625867299");
        Set(igCfgType, igCfg, "AccessToken", "test-token");
        Set(igCfgType, igCfg, "GraphVersion", "v21.0");
        Set(igCfgType, igCfg, "ShareToFeed", true);

        var r2CfgType = ReflectionHelper.FindType(asm, "R2Config");
        var r2Cfg = Activator.CreateInstance(r2CfgType)!;
        if (r2Configured)
        {
            Set(r2CfgType, r2Cfg, "Enabled", true);
            Set(r2CfgType, r2Cfg, "AccountId", "test-account");
            Set(r2CfgType, r2Cfg, "BucketName", "test-bucket");
            Set(r2CfgType, r2Cfg, "PublicUrlBase", "https://pub-test123.r2.dev");
            Set(r2CfgType, r2Cfg, "AccessKeyId", "test-key");
            Set(r2CfgType, r2Cfg, "SecretAccessKey", "test-secret");
        }

        var logger = new GiggleGarden.Uploader.Logger(logDir);
        var pubType = ReflectionHelper.FindType(asm, "InstagramPublisher");
        return Activator.CreateInstance(pubType, igCfg, r2Cfg, logger)!;
    }

    private static void SetHttpClient(object publisher, HttpClient http)
    {
        var prop = publisher.GetType().GetProperty("HttpClientOverride",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMemberException("InstagramPublisher.HttpClientOverride");
        prop.SetValue(publisher, http);
    }

    // Blocking call, kept out of the [Fact] body so the xUnit1031
    // analyzer stays quiet (same pattern as BridgeCommentTests).
    private static PublishResult RunPublish(object publisher, string videoPath, Sidecar sidecar)
    {
        var method = publisher.GetType().GetMethod("PublishAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException("InstagramPublisher.PublishAsync");
        var request = new PublishRequest(videoPath, sidecar);
        var task = (Task<PublishResult>)method.Invoke(publisher, [request, CancellationToken.None])!;
        return task.GetAwaiter().GetResult();
    }

    private static Sidecar WriteSidecar(string videoPath, string? thumbnailPath)
    {
        File.WriteAllText(videoPath, ""); // the video file itself is never read here
        var sidecar = new Sidecar
        {
            Title = "Short title",
            Description = "A short, catchy caption about the star. #SpotlightNow",
            Channel = "trendlinenow",
            Aspect = "vertical",
            Targets = [Platforms.Instagram],
            ThumbnailPath = thumbnailPath,
            // Skip the bridge comment: it builds its own real client.
            BridgeCommentPostedInstagram = true,
        };
        File.WriteAllText(Sidecar.PathFor(videoPath), JsonSerializer.Serialize(sidecar, Sidecar.Options));
        return sidecar;
    }

    [Fact]
    public void PublishAsync_R2Configured_SendsCoverUrlNotThumbOffset()
    {
        // Designed thumb + R2 configured: the thumb is PUT to R2 as
        // image/jpeg under covers/, and the container carries its public
        // URL as cover_url (no thumb_offset). The Reel still publishes.
        var dir = TempDir("r2");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            var thumbPath = Path.ChangeExtension(videoPath, ".thumb.jpg");
            File.WriteAllBytes(thumbPath, [0xFF, 0xD8, 0xFF, 0xE0, 0x44, 0x45, 0x53, 0x49, 0x47, 0x4E]);
            var sidecar = WriteSidecar(videoPath, thumbPath);
            var publisher = MakePublisher(logDir, r2Configured: true);

            var handler = new RoutingHandler();
            using var http = new HttpClient(handler);
            SetHttpClient(publisher, http);
            var result = RunPublish(publisher, videoPath, sidecar);

            Assert.True(result.Success, result.Error);
            Assert.Equal("media123", result.Id);

            var r2Put = handler.Requests.SingleOrDefault(r =>
                r.RequestUri!.Host.Contains("r2.cloudflarestorage.com", StringComparison.Ordinal));
            Assert.NotNull(r2Put);
            Assert.Equal(HttpMethod.Put, r2Put.Method);
            Assert.Contains("/test-bucket/covers/slug-en-short.thumb.jpg", r2Put.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            Assert.Equal("image/jpeg", r2Put.Content!.Headers.ContentType!.MediaType);

            Assert.NotNull(handler.ContainerBody);
            var containerBody = Uri.UnescapeDataString(handler.ContainerBody);
            Assert.Contains("cover_url=https://pub-test123.r2.dev/covers/slug-en-short.thumb.jpg", containerBody);
            Assert.DoesNotContain("thumb_offset", containerBody);
            Assert.Contains("is_ai_generated=true", containerBody);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_R2NotConfigured_KeepsThumbOffsetZero()
    {
        // Designed thumb present but R2 not configured: no R2 PUT is
        // attempted and the container keeps thumb_offset=0 (frame 0 is
        // the star photo, so the cover is still correct). The Reel flow
        // is otherwise unchanged.
        var dir = TempDir("no-r2");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            var thumbPath = Path.ChangeExtension(videoPath, ".thumb.jpg");
            File.WriteAllBytes(thumbPath, [0xFF, 0xD8, 0xFF, 0xE0, 0x44, 0x45, 0x53, 0x49, 0x47, 0x4E]);
            var sidecar = WriteSidecar(videoPath, thumbPath);
            var publisher = MakePublisher(logDir, r2Configured: false);

            var handler = new RoutingHandler();
            using var http = new HttpClient(handler);
            SetHttpClient(publisher, http);
            var result = RunPublish(publisher, videoPath, sidecar);

            Assert.True(result.Success, result.Error);
            Assert.Equal("media123", result.Id);
            Assert.DoesNotContain(handler.Requests, r =>
                r.RequestUri!.Host.Contains("r2.cloudflarestorage.com", StringComparison.Ordinal));

            Assert.NotNull(handler.ContainerBody);
            var containerBody = Uri.UnescapeDataString(handler.ContainerBody);
            Assert.Contains("thumb_offset=0", containerBody);
            Assert.DoesNotContain("cover_url", containerBody);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_NoDesignedThumb_KeepsThumbOffsetZero()
    {
        // No designed thumb at all (and R2 configured): no R2 PUT, the
        // container keeps thumb_offset=0.
        var dir = TempDir("no-thumb");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            var sidecar = WriteSidecar(videoPath, thumbnailPath: null);
            var publisher = MakePublisher(logDir, r2Configured: true);

            var handler = new RoutingHandler();
            using var http = new HttpClient(handler);
            SetHttpClient(publisher, http);
            var result = RunPublish(publisher, videoPath, sidecar);

            Assert.True(result.Success, result.Error);
            Assert.DoesNotContain(handler.Requests, r =>
                r.RequestUri!.Host.Contains("r2.cloudflarestorage.com", StringComparison.Ordinal));
            Assert.NotNull(handler.ContainerBody);
            Assert.Contains("thumb_offset=0", Uri.UnescapeDataString(handler.ContainerBody));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
