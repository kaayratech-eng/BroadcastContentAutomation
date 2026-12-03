// Facebook video thumbnail (star-thumbnail rule, Rishi 2026-11-28):
// every Facebook video carries an explicit thumbnail — the Short's
// frame-0 star photo, uploaded as the video's preferred thumbnail via
// POST /{video-id}/thumbnails (multipart source + is_preferred=true).
// Tests use a canned HttpClient + a fake frame-0 extractor — no live calls.
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GiggleGarden.Shared;
using GiggleGarden.Uploader.Publishing;

namespace BroadcastContentAutomation.Tests;

public class FacebookThumbnailTests
{
    private sealed class CannedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public CannedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "");
            return Task.FromResult(_respond(request));
        }
    }

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-fb-thumb-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static void Set(Type type, object instance, string name, object? value)
    {
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException($"{type.Name}.{name}");
        prop.SetValue(instance, value);
    }

    private static Sidecar WriteSidecar(string videoPath, string channel, string aspect,
        (string Platform, PublishStatus Status, string? Id)[] publications, string? thumbnailPath = null)
    {
        File.WriteAllText(videoPath, ""); // the video file itself is never read here
        var sidecar = new Sidecar
        {
            Title = "Short title",
            Channel = channel,
            Aspect = aspect,
            Targets = [Platforms.Facebook],
            ThumbnailPath = thumbnailPath,
        };
        foreach (var (platform, status, id) in publications)
            sidecar.Publications[platform] = new Publication { Status = status, Id = id };
        File.WriteAllText(Sidecar.PathFor(videoPath), JsonSerializer.Serialize(sidecar, Sidecar.Options));
        return sidecar;
    }

    private static Sidecar LoadSidecar(string videoPath) =>
        Sidecar.LoadAsync(videoPath).GetAwaiter().GetResult()!;

    private static object MakePublisher(string logDir)
    {
        var asm = ReflectionHelper.Uploader;
        var cfgType = ReflectionHelper.FindType(asm, "FacebookConfig");
        var cfg = Activator.CreateInstance(cfgType)!;
        Set(cfgType, cfg, "Enabled", true);
        Set(cfgType, cfg, "PageId", "1562748773579800");
        Set(cfgType, cfg, "AccessToken", "test-page-token");
        Set(cfgType, cfg, "GraphVersion", "v21.0");

        var logger = new GiggleGarden.Uploader.Logger(logDir);
        var pubType = ReflectionHelper.FindType(asm, "FacebookPublisher");
        return Activator.CreateInstance(pubType, cfg, logger)!;
    }

    // Blocking call, kept out of the [Fact] body so the xUnit1031 analyzer
    // stays quiet — the sandbox runner never awaits a returned Task, so
    // tests block in helpers instead (same pattern as BridgeCommentTests).
    private static bool RunEnsureThumbnail(object publisher, string videoPath, Sidecar sidecar,
        HttpClient http, string? justPublishedVideoId = null)
    {
        var pubType = publisher.GetType();
        var method = pubType.GetMethod("EnsureThumbnailAsync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("FacebookPublisher.EnsureThumbnailAsync");
        var task = (Task<bool>)method.Invoke(publisher,
            [videoPath, sidecar, CancellationToken.None, justPublishedVideoId, http])!;
        return task.GetAwaiter().GetResult();
    }

    [Fact]
    public void EnsureThumbnail_PostsFrameZeroAsPreferredAndSetsFlag()
    {
        // The thumbnail POST goes to /{video-id}/thumbnails with the
        // frame-0 JPEG as `source` and is_preferred=true, and the flag is
        // set on the sidecar so a later run never re-uploads it.
        var dir = TempDir("ok");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")]);
            var publisher = MakePublisher(logDir);
            var pubType = publisher.GetType();
            var seam = pubType.GetProperty("FrameZeroExtractor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMemberException("FacebookPublisher.FrameZeroExtractor");
            var frame0Bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x46, 0x52, 0x41, 0x4D, 0x45, 0x30 };
            seam.SetValue(publisher, (Func<string, string, bool>)((_, outPath) =>
            {
                File.WriteAllBytes(outPath, frame0Bytes);
                return true;
            }));

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"id\":\"thumb_1\"}"));
            using var http = new HttpClient(handler);
            Assert.True(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath), http));

            Assert.Single(handler.Requests);
            var req = handler.Requests[0];
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Contains("/fb_123/thumbnails", req.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            Assert.Contains("is_preferred", handler.Bodies[0], StringComparison.Ordinal);
            Assert.Contains("frame0.jpg", handler.Bodies[0], StringComparison.Ordinal);
            Assert.True(LoadSidecar(videoPath).ThumbnailSetFacebook);

            // Second call: flag set — no duplicate upload.
            Assert.False(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureThumbnail_AcceptsSuccessTrueWithoutId()
    {
        // Live 2026-11-29: POST /{video-id}/thumbnails returns HTTP 200
        // {"success":true} (no "id") for Page videos, and the preferred
        // thumbnail IS set (verified on the Ariana video 1136905525617479:
        // the preferred thumbnail matches frame 0 at aHash 0/64). The old
        // code required an "id" and treated every success as a failure,
        // retrying forever with ThumbnailSetFacebook stuck false.
        var dir = TempDir("success");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")]);
            var publisher = MakePublisher(logDir);
            var pubType = publisher.GetType();
            var seam = pubType.GetProperty("FrameZeroExtractor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMemberException("FacebookPublisher.FrameZeroExtractor");
            var frame0Bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x46, 0x52, 0x41, 0x4D, 0x45, 0x30 };
            seam.SetValue(publisher, (Func<string, string, bool>)((_, outPath) =>
            {
                File.WriteAllBytes(outPath, frame0Bytes);
                return true;
            }));

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.True(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Single(handler.Requests);
            Assert.True(LoadSidecar(videoPath).ThumbnailSetFacebook);

            // Second call: flag set — no duplicate upload.
            Assert.False(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureThumbnail_SkipsWhenNotPublished()
    {
        // No Facebook publication yet: nothing is posted, nothing is set.
        var dir = TempDir("skip");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical", []);
            var publisher = MakePublisher(logDir);
            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"id\":\"thumb_1\"}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Empty(handler.Requests);
            Assert.False(LoadSidecar(videoPath).ThumbnailSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Fix 6 (Rishi 2026-12-01): the designed vertical thumb wins over
    // frame-0 extraction — the <slug>-en-short.thumb.jpg next to the
    // Short is the same file YouTube uses, so every platform shows the
    // same star cover. The frame-0 extractor must not even run.
    [Fact]
    public void EnsureThumbnail_PrefersDesignedThumbOverFrameZero()
    {
        var dir = TempDir("designed");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")]);
            // The designed vertical thumb next to the Short.
            File.WriteAllBytes(Path.ChangeExtension(videoPath, ".thumb.jpg"),
                [0xFF, 0xD8, 0xFF, 0xE0, 0x44, 0x45, 0x53, 0x49, 0x47, 0x4E]);
            var publisher = MakePublisher(logDir);
            var pubType = publisher.GetType();
            var seam = pubType.GetProperty("FrameZeroExtractor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMemberException("FacebookPublisher.FrameZeroExtractor");
            var extractorCalled = false;
            seam.SetValue(publisher, (Func<string, string, bool>)((_, _) =>
            {
                extractorCalled = true;
                return false;
            }));

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.True(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath), http));

            Assert.Single(handler.Requests);
            Assert.Contains("slug-en-short.thumb.jpg", handler.Bodies[0], StringComparison.Ordinal);
            Assert.DoesNotContain("frame0.jpg", handler.Bodies[0], StringComparison.Ordinal);
            Assert.False(extractorCalled);
            Assert.True(LoadSidecar(videoPath).ThumbnailSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Fix 6: sidecar.ThumbnailPath outranks even the direct file — it is
    // where VideoGen records the designed thumb when it lives elsewhere.
    [Fact]
    public void EnsureThumbnail_PrefersSidecarThumbnailPath()
    {
        var dir = TempDir("sidecar-path");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            var customThumb = Path.Combine(dir, "custom-cover.jpg");
            File.WriteAllBytes(customThumb, [0xFF, 0xD8, 0xFF, 0xE0, 0x43, 0x55, 0x53, 0x54, 0x4F, 0x4D]);
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")], thumbnailPath: customThumb);
            var publisher = MakePublisher(logDir);
            var pubType = publisher.GetType();
            var seam = pubType.GetProperty("FrameZeroExtractor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMemberException("FacebookPublisher.FrameZeroExtractor");
            var extractorCalled = false;
            seam.SetValue(publisher, (Func<string, string, bool>)((_, _) =>
            {
                extractorCalled = true;
                return false;
            }));

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.True(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath), http));

            Assert.Single(handler.Requests);
            Assert.Contains("custom-cover.jpg", handler.Bodies[0], StringComparison.Ordinal);
            Assert.False(extractorCalled);
            Assert.True(LoadSidecar(videoPath).ThumbnailSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
