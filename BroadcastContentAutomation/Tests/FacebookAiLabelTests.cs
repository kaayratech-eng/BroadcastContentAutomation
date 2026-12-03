// Facebook AI label (Rishi 2026-11-29, "build the automatic Facebook
// AI label"): every trendlinenow Facebook video is marked AI-generated
// via a targeted Graph API v27.0 post-edit (POST /{video-id} with
// is_ai_generated=true) after publishing — no manual toggle in the
// Facebook app. Tests use a canned HttpClient — no live calls.
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GiggleGarden.Shared;
using GiggleGarden.Uploader.Publishing;

namespace BroadcastContentAutomation.Tests;

public class FacebookAiLabelTests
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
        var dir = Path.Combine(Path.GetTempPath(), $"tn-fb-ailabel-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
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
        (string Platform, PublishStatus Status, string? Id)[] publications, bool aiLabelSet = false)
    {
        File.WriteAllText(videoPath, ""); // the video file itself is never read here
        var sidecar = new Sidecar
        {
            Title = "Short title",
            Channel = channel,
            Aspect = aspect,
            Targets = [Platforms.Facebook],
            AiLabelSetFacebook = aiLabelSet,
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
    // tests block in helpers instead (same pattern as FacebookThumbnailTests).
    private static bool RunEnsureAiLabel(object publisher, string videoPath, Sidecar sidecar,
        HttpClient http, string? justPublishedVideoId = null)
    {
        var pubType = publisher.GetType();
        var method = pubType.GetMethod("EnsureAiLabelAsync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("FacebookPublisher.EnsureAiLabelAsync");
        var task = (Task<bool>)method.Invoke(publisher,
            [videoPath, sidecar, CancellationToken.None, justPublishedVideoId, http])!;
        return task.GetAwaiter().GetResult();
    }

    [Fact]
    public void EnsureAiLabel_PostsV27EditAndSetsFlag()
    {
        // The label edit goes to the v27.0 post-edit endpoint (NOT v21.0)
        // with is_ai_generated=true, and the flag is set on the sidecar so
        // a later run never re-sets it.
        var dir = TempDir("ok");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")]);
            var publisher = MakePublisher(logDir);

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.True(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));

            Assert.Single(handler.Requests);
            var req = handler.Requests[0];
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Contains("/v27.0/", req.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            Assert.Contains("/fb_123", req.RequestUri.AbsolutePath, StringComparison.Ordinal);
            Assert.Contains("is_ai_generated=true", handler.Bodies[0], StringComparison.Ordinal);
            Assert.DoesNotContain("/v21.0/", req.RequestUri.AbsoluteUri, StringComparison.Ordinal);
            Assert.True(LoadSidecar(videoPath).AiLabelSetFacebook);

            // Second call: flag set — no duplicate edit.
            Assert.False(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureAiLabel_AppliesToLongFormToo()
    {
        // Unlike the star thumbnail, the AI label has no IsVertical gate:
        // a landscape long-form gets labelled as well.
        var dir = TempDir("long");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en.mp4");
            WriteSidecar(videoPath, "trendlinenow", "landscape",
                [(Platforms.Facebook, PublishStatus.Published, "fb_456")]);
            var publisher = MakePublisher(logDir);

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.True(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Single(handler.Requests);
            Assert.Contains("/fb_456", handler.Requests[0].RequestUri!.AbsolutePath, StringComparison.Ordinal);
            Assert.True(LoadSidecar(videoPath).AiLabelSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureAiLabel_UsesJustPublishedVideoId()
    {
        // Publish-time call: the just-published id is edited even though
        // the sidecar carries no Facebook publication yet.
        var dir = TempDir("fresh");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical", []);
            var publisher = MakePublisher(logDir);

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.True(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http, "fb_789"));
            Assert.Single(handler.Requests);
            Assert.Contains("/fb_789", handler.Requests[0].RequestUri!.AbsolutePath, StringComparison.Ordinal);
            Assert.True(LoadSidecar(videoPath).AiLabelSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureAiLabel_SkipsWhenNotPublished()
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
            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Empty(handler.Requests);
            Assert.False(LoadSidecar(videoPath).AiLabelSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureAiLabel_FailureDoesNotFailPublish()
    {
        // A Graph error on the edit (e.g. a transient fault) returns false
        // and leaves the flag unset — it never throws, so it can never fail
        // the publish; the reconciler retries on a later run.
        var dir = TempDir("fail");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")]);
            var publisher = MakePublisher(logDir);
            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.BadRequest,
                "{\"error\":{\"message\":\"An unknown error has occurred.\",\"code\":1}}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Single(handler.Requests);
            Assert.False(LoadSidecar(videoPath).AiLabelSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureAiLabel_NoSuccessFieldDoesNotSetFlag()
    {
        // A 200 without {"success":true} (e.g. an unexpected shape) must
        // not set the flag — the reconciler retries rather than recording
        // a label that may not exist.
        var dir = TempDir("nosuccess");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")]);
            var publisher = MakePublisher(logDir);
            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.False(LoadSidecar(videoPath).AiLabelSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureAiLabel_SkipsWhenFlagAlreadySet()
    {
        // Flag already true: no duplicate edit.
        var dir = TempDir("flagged");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")], aiLabelSet: true);
            var publisher = MakePublisher(logDir);
            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureAiLabel_SkipsNonTrendlineNow()
    {
        // Other channels never get the label (their pipelines differ).
        var dir = TempDir("other");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "chronicleandchaos", "vertical",
                [(Platforms.Facebook, PublishStatus.Published, "fb_123")]);
            var publisher = MakePublisher(logDir);
            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"success\":true}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsureAiLabel(publisher, videoPath, LoadSidecar(videoPath), http));
            Assert.Empty(handler.Requests);
            Assert.False(LoadSidecar(videoPath).AiLabelSetFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
