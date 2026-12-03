// Threads posting (Rishi 2026-11-28, "why are we not posting on threads"):
// the Short goes to Threads via the Threads API (graph.threads.net) with
// the Instagram Reel's media_url as the public video_url, and the bridge
// comment is posted as a reply. Tests use a canned HttpClient via the
// publisher's HttpClientOverride seam — no live calls.
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GiggleGarden.Shared;
using GiggleGarden.Uploader.Publishing;

namespace BroadcastContentAutomation.Tests;

public class ThreadsPublisherTests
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
        var dir = Path.Combine(Path.GetTempPath(), $"tn-threads-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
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

    private static object MakeR2Config(bool enabled)
    {
        var asm = ReflectionHelper.Uploader;
        var type = ReflectionHelper.FindType(asm, "R2Config");
        var cfg = Activator.CreateInstance(type)!;
        Set(type, cfg, "Enabled", enabled);
        Set(type, cfg, "AccountId", "testaccount123");
        Set(type, cfg, "BucketName", "test-bucket");
        Set(type, cfg, "PublicUrlBase", "https://pub-test123.r2.dev");
        Set(type, cfg, "AccessKeyId", "AKIDEXAMPLE");
        Set(type, cfg, "SecretAccessKey", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY");
        return cfg;
    }

    private static object MakePublisher(HttpClient http, string logDir, object? r2Cfg = null)
    {
        var asm = ReflectionHelper.Uploader;
        var threadsCfgType = ReflectionHelper.FindType(asm, "ThreadsConfig");
        var threadsCfg = Activator.CreateInstance(threadsCfgType)!;
        Set(threadsCfgType, threadsCfg, "Enabled", true);
        Set(threadsCfgType, threadsCfg, "ThreadsUserId", "17841409378115257");
        Set(threadsCfgType, threadsCfg, "AccessToken", "test-threads-token");

        var igCfgType = ReflectionHelper.FindType(asm, "InstagramConfig");
        var igCfg = Activator.CreateInstance(igCfgType)!;
        Set(igCfgType, igCfg, "AccessToken", "test-page-token");

        var fbCfgType = ReflectionHelper.FindType(asm, "FacebookConfig");
        var fbCfg = Activator.CreateInstance(fbCfgType)!;
        Set(fbCfgType, fbCfg, "AccessToken", "test-page-token");

        // R2 disabled by default: the existing tests exercise the
        // Instagram/Facebook fallback path. R2 tests pass an enabled config.
        var r2 = r2Cfg ?? MakeR2Config(enabled: false);

        var logger = new GiggleGarden.Uploader.Logger(logDir);
        var pubType = ReflectionHelper.FindType(asm, "ThreadsPublisher");
        var publisher = Activator.CreateInstance(pubType, threadsCfg, igCfg, fbCfg, r2, logger)!;
        var seam = pubType.GetProperty("HttpClientOverride", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMemberException("ThreadsPublisher.HttpClientOverride");
        seam.SetValue(publisher, http);
        return publisher;
    }

    private static Task<PublishResult> RunPublish(object publisher, string videoPath, Sidecar sidecar, string? existingId = null)
    {
        var pubType = publisher.GetType();
        var publish = pubType.GetMethod("PublishAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException("ThreadsPublisher.PublishAsync");
        var request = new PublishRequest(videoPath, sidecar) { ExistingId = existingId };
        return (Task<PublishResult>)publish.Invoke(publisher, [request, CancellationToken.None])!;
    }

    // Blocking calls, kept out of the [Fact] bodies so the xUnit1031
    // analyzer stays quiet — the sandbox runner never awaits a returned
    // Task, so tests block in helpers instead (same pattern as
    // BridgeCommentTests).
    private static PublishResult Publish(object publisher, string videoPath, Sidecar sidecar, string? existingId = null)
        => RunPublish(publisher, videoPath, sidecar, existingId).GetAwaiter().GetResult();

    private static bool RunEnsureBridge(object publisher, string videoPath)
    {
        var ensure = publisher.GetType().GetMethod("EnsureBridgeCommentAsync",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("ThreadsPublisher.EnsureBridgeCommentAsync");
        var task = (Task<bool>)ensure.Invoke(publisher,
            [videoPath, LoadSidecar(videoPath), CancellationToken.None, null])!;
        return task.GetAwaiter().GetResult();
    }

    // A vertical Short published on Instagram, with its long-form sibling
    // published on YouTube — the shape PublishAsync + the bridge reply need.
    private static (string Dir, string LogDir, string ShortPath) Setup(
        string tag, (string Platform, PublishStatus Status, string? Id)[] publications)
    {
        var dir = TempDir(tag);
        var channelDir = Path.Combine(dir, "trendlinenow");
        Directory.CreateDirectory(channelDir);
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);

        var shortPath = Path.Combine(channelDir, "slug-en-short.mp4");
        var longPath = Path.Combine(channelDir, "slug-en.mp4");
        File.WriteAllText(shortPath, "");
        var shortSidecar = new Sidecar
        {
            Title = "Short title",
            Description = "A short, catchy caption about the star. #SpotlightNow",
            Channel = "trendlinenow",
            Aspect = "vertical",
            Targets = [Platforms.Instagram, Platforms.Facebook, Platforms.Threads],
        };
        foreach (var (platform, status, id) in publications)
            shortSidecar.Publications[platform] = new Publication { Status = status, Id = id };
        File.WriteAllText(Sidecar.PathFor(shortPath), JsonSerializer.Serialize(shortSidecar, Sidecar.Options));

        var longSidecar = new Sidecar
        {
            Title = "Long title",
            Channel = "trendlinenow",
            Aspect = "landscape",
            Targets = [Platforms.YouTube],
            Publications = { ["youtube"] = new Publication { Status = PublishStatus.Published, Id = "long456" } },
        };
        File.WriteAllText(Sidecar.PathFor(longPath), JsonSerializer.Serialize(longSidecar, Sidecar.Options));
        return (dir, logDir, shortPath);
    }

    private static Sidecar LoadSidecar(string videoPath) =>
        Sidecar.LoadAsync(videoPath).GetAwaiter().GetResult()!;

    private static string RunBuildPostText(Sidecar sidecar, string? longFormId)
    {
        var text = ReflectionHelper.Invoke<string>(ReflectionHelper.Uploader, "BuildPostText", sidecar, longFormId);
        return text;
    }

    [Fact]
    public void BuildPostText_Fits500WithLink()
    {
        var sidecar = new Sidecar
        {
            Description = new string('x', 600) + " #SpotlightNow",
            Channel = "trendlinenow",
            Aspect = "vertical",
        };
        var text = RunBuildPostText(sidecar, "long456");
        Assert.True(text.Length <= 500, $"post text is {text.Length} chars, over the 500 cap");
        Assert.EndsWith("Full story here → https://youtu.be/long456", text);
        Assert.Contains("…", text); // the caption was truncated
    }

    [Fact]
    public void BuildPostText_NoLongForm_CaptionOnly()
    {
        var sidecar = new Sidecar
        {
            Description = "Short caption, no long-form live yet.",
            Channel = "trendlinenow",
            Aspect = "vertical",
        };
        var text = RunBuildPostText(sidecar, null);
        Assert.Equal("Short caption, no long-form live yet.", text);
        Assert.DoesNotContain("youtu.be", text);
    }

    [Fact]
    public void PublishAsync_NoInstagramOrFacebookLive_DefersWithoutAttempt()
    {
        // Instagram failed (retryable), Facebook not published: Threads has
        // no public video_url yet, so it defers — no HTTP, no attempt burned.
        var (dir, logDir, shortPath) = Setup("defer",
            [(Platforms.Instagram, PublishStatus.Failed, null)]);
        try
        {
            var handler = new CannedHandler(_ => throw new InvalidOperationException("no HTTP expected on a defer"));
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir);
            var result = Publish(publisher, shortPath, LoadSidecar(shortPath));

            Assert.False(result.Success);
            Assert.True(result.IsDeferred);
            Assert.Empty(handler.Requests);
            Assert.Contains("not published yet", result.Error);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_BothPrerequisitesTerminal_Fatal()
    {
        // Instagram abandoned, Facebook skipped: no public video_url will
        // ever exist, so this is Fatal (not an endless defer that stalls
        // the video in the watch dir).
        var (dir, logDir, shortPath) = Setup("fatal",
            [(Platforms.Instagram, PublishStatus.Abandoned, null),
             (Platforms.Facebook, PublishStatus.Skipped, null)]);
        try
        {
            var handler = new CannedHandler(_ => throw new InvalidOperationException("no HTTP expected on a fatal"));
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir);
            var result = Publish(publisher, shortPath, LoadSidecar(shortPath));

            Assert.False(result.Success);
            Assert.True(result.Permanent);
            Assert.Contains("no public video_url", result.Error, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_Idempotency_LivePostReused()
    {
        // A previous run recorded a post id: the lookup finds it live, so
        // the publisher reuses it and never creates a second post.
        var (dir, logDir, shortPath) = Setup("idem",
            [(Platforms.Instagram, PublishStatus.Published, "ig1")]);
        try
        {
            var handler = new CannedHandler(req =>
                req.RequestUri!.ToString().Contains("/post999?")
                    ? JsonResponse(HttpStatusCode.OK, "{\"id\":\"post999\"}")
                    : throw new InvalidOperationException($"unexpected request: {req.RequestUri}"));
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir);
            var result = Publish(publisher, shortPath, LoadSidecar(shortPath), existingId: "post999");

            Assert.True(result.Success);
            Assert.Equal("post999", result.Id);
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_FullFlow_PostsVideoAndReply()
    {
        // The whole flow against canned HTTP: IG media_url -> video container
        // -> status FINISHED -> threads_publish -> permalink -> TEXT reply
        // container -> threads_publish. The bridge-reply flag is set and no
        // duplicate reply is posted.
        var (dir, logDir, shortPath) = Setup("full",
            [(Platforms.Instagram, PublishStatus.Published, "ig1")]);
        try
        {
            CannedHandler? handler = null;
            HttpResponseMessage Respond(HttpRequestMessage req)
            {
                var url = req.RequestUri!.ToString();
                // The CannedHandler records the body before invoking Respond,
                // so Bodies[^1] is this request's body (no blocking read here —
                // the xUnit1031 analyzer flags one inside a [Fact]).
                var body = handler!.Bodies[^1];
                if (url.Contains("graph.facebook.com") && url.Contains("/ig1?"))
                    return JsonResponse(HttpStatusCode.OK, "{\"media_url\":\"https://cdn.example/video.mp4\"}");
                if (url.Contains("graph.threads.net") && url.EndsWith("/threads") && body.Contains("media_type=VIDEO"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"container1\"}");
                if (url.Contains("/container1?") && url.Contains("fields=status"))
                    return JsonResponse(HttpStatusCode.OK, "{\"status\":\"FINISHED\"}");
                if (url.EndsWith("/threads_publish") && body.Contains("creation_id=container1"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"post123\"}");
                if (url.Contains("/post123?") && url.Contains("fields=permalink"))
                    return JsonResponse(HttpStatusCode.OK, "{\"permalink\":\"https://www.threads.com/@spotlightnowofficial/post/post123\"}");
                if (url.Contains("graph.threads.net") && url.EndsWith("/threads") && body.Contains("media_type=TEXT"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"replycontainer\"}");
                if (url.EndsWith("/threads_publish") && body.Contains("creation_id=replycontainer"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"reply456\"}");
                throw new InvalidOperationException($"unexpected request: {req.Method} {url} body={body}");
            }

            handler = new CannedHandler(Respond);
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir);
            var result = Publish(publisher, shortPath, LoadSidecar(shortPath));

            Assert.True(result.Success, result.Error ?? "no error");
            Assert.Equal("post123", result.Id);
            Assert.Equal("https://www.threads.com/@spotlightnowofficial/post/post123", result.Url);

            // The video container carried the IG media_url and the caption + link.
            var videoBody = handler.Bodies.First(b => b.Contains("media_type=VIDEO"));
            Assert.Contains("video_url=https%3A%2F%2Fcdn.example%2Fvideo.mp4", videoBody);
            Assert.Contains("youtu.be%2Flong456", videoBody);
            Assert.Contains("Full+story+here", videoBody);

            // The reply went to the published post with the exact bridge text.
            var replyBody = handler.Bodies.First(b => b.Contains("media_type=TEXT"));
            Assert.Contains("reply_to_id=post123", replyBody);
            Assert.Contains("Full+story+here", replyBody);
            Assert.Contains("youtu.be%2Flong456", replyBody);

            Assert.True(LoadSidecar(shortPath).BridgeCommentPostedThreads);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureBridgeComment_AlreadyPosted_NoDuplicate()
    {
        var (dir, logDir, shortPath) = Setup("nodup",
            [(Platforms.Instagram, PublishStatus.Published, "ig1"),
             (Platforms.Threads, PublishStatus.Published, "post123")]);
        try
        {
            var sidecar = LoadSidecar(shortPath);
            sidecar.BridgeCommentPostedThreads = true;
            File.WriteAllText(Sidecar.PathFor(shortPath), JsonSerializer.Serialize(sidecar, Sidecar.Options));

            var handler = new CannedHandler(_ => throw new InvalidOperationException("no HTTP expected when the flag is set"));
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir);
            Assert.False(RunEnsureBridge(publisher, shortPath));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_R2Configured_FullFlow_UsesR2UrlAndDeletesAfterPost()
    {
        // R2 enabled: the Short is uploaded to R2 BEFORE the container,
        // the container carries the R2 public URL (not the IG signed
        // link), and the R2 object is deleted after the post goes live.
        var (dir, logDir, shortPath) = Setup("r2-full",
            [(Platforms.Instagram, PublishStatus.Published, "ig1")]);
        try
        {
            CannedHandler? handler = null;
            HttpResponseMessage Respond(HttpRequestMessage req)
            {
                var url = req.RequestUri!.ToString();
                var body = handler!.Bodies[^1];
                if (url.StartsWith("https://testaccount123.r2.cloudflarestorage.com/") && req.Method == HttpMethod.Put)
                    return JsonResponse(HttpStatusCode.OK, "{}");
                if (url.StartsWith("https://testaccount123.r2.cloudflarestorage.com/") && req.Method == HttpMethod.Delete)
                    return JsonResponse(HttpStatusCode.OK, "{}");
                if (url.Contains("graph.threads.net") && url.EndsWith("/threads") && body.Contains("media_type=VIDEO"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"container1\"}");
                if (url.Contains("/container1?") && url.Contains("fields=status"))
                    return JsonResponse(HttpStatusCode.OK, "{\"status\":\"FINISHED\"}");
                if (url.EndsWith("/threads_publish") && body.Contains("creation_id=container1"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"post123\"}");
                if (url.Contains("/post123?") && url.Contains("fields=permalink"))
                    return JsonResponse(HttpStatusCode.OK, "{\"permalink\":\"https://www.threads.com/@spotlightnowofficial/post/post123\"}");
                if (url.Contains("graph.threads.net") && url.EndsWith("/threads") && body.Contains("media_type=TEXT"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"replycontainer\"}");
                if (url.EndsWith("/threads_publish") && body.Contains("creation_id=replycontainer"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"reply456\"}");
                throw new InvalidOperationException($"unexpected request: {req.Method} {url} body={body}");
            }

            handler = new CannedHandler(Respond);
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir, MakeR2Config(enabled: true));
            var result = Publish(publisher, shortPath, LoadSidecar(shortPath));

            Assert.True(result.Success, result.Error ?? "no error");
            Assert.Equal("post123", result.Id);

            // The R2 PUT went first, to the right bucket/key.
            var put = handler.Requests.First(r => r.Method == HttpMethod.Put);
            Assert.Equal("https://testaccount123.r2.cloudflarestorage.com/test-bucket/threads/slug-en-short.mp4",
                put.RequestUri!.ToString());

            // The video container carried the R2 public URL, NOT the IG link.
            var videoBody = handler.Bodies.First(b => b.Contains("media_type=VIDEO"));
            Assert.Contains("video_url=https%3A%2F%2Fpub-test123.r2.dev%2Fthreads%2Fslug-en-short.mp4", videoBody);
            Assert.DoesNotContain("cdn.example", videoBody);

            // The R2 object was deleted after the post went live.
            var delete = handler.Requests.First(r => r.Method == HttpMethod.Delete);
            Assert.Equal("https://testaccount123.r2.cloudflarestorage.com/test-bucket/threads/slug-en-short.mp4",
                delete.RequestUri!.ToString());
            Assert.True(handler.Requests.IndexOf(delete) > handler.Requests.IndexOf(
                handler.Requests.First(r => r.RequestUri!.ToString().EndsWith("/threads_publish"))));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_R2UploadFails_DefersWithoutAttempt()
    {
        // R2 configured but the upload fails (403): the target DEFERS —
        // no Threads container is created, no attempt is burned, and the
        // known-broken signed link is NOT fallen back to.
        var (dir, logDir, shortPath) = Setup("r2-defer",
            [(Platforms.Instagram, PublishStatus.Published, "ig1")]);
        try
        {
            var handler = new CannedHandler(req =>
            {
                if (req.RequestUri!.ToString().StartsWith("https://testaccount123.r2.cloudflarestorage.com/"))
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("{\"error\":\"forbidden\"}", Encoding.UTF8, "application/json"),
                    };
                throw new InvalidOperationException($"no Threads request expected on an R2 defer: {req.RequestUri}");
            });
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir, MakeR2Config(enabled: true));
            var result = Publish(publisher, shortPath, LoadSidecar(shortPath));

            Assert.False(result.Success);
            Assert.True(result.IsDeferred);
            Assert.Contains("R2 upload failed", result.Error);
            Assert.Single(handler.Requests); // only the R2 PUT; no Threads call
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PublishAsync_R2NotConfigured_FallsBackToInstagramWithoutR2Call()
    {
        // R2 disabled (the not-yet-wired state): no R2 request at all,
        // the container carries the IG media_url as before.
        var (dir, logDir, shortPath) = Setup("r2-fallback",
            [(Platforms.Instagram, PublishStatus.Published, "ig1")]);
        try
        {
            CannedHandler? handler = null;
            HttpResponseMessage Respond(HttpRequestMessage req)
            {
                var url = req.RequestUri!.ToString();
                var body = handler!.Bodies[^1];
                Assert.DoesNotContain("r2.cloudflarestorage.com", url);
                if (url.Contains("graph.facebook.com") && url.Contains("/ig1?"))
                    return JsonResponse(HttpStatusCode.OK, "{\"media_url\":\"https://cdn.example/video.mp4\"}");
                if (url.Contains("graph.threads.net") && url.EndsWith("/threads") && body.Contains("media_type=VIDEO"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"container1\"}");
                if (url.Contains("/container1?") && url.Contains("fields=status"))
                    return JsonResponse(HttpStatusCode.OK, "{\"status\":\"FINISHED\"}");
                if (url.EndsWith("/threads_publish") && body.Contains("creation_id=container1"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"post123\"}");
                if (url.Contains("/post123?") && url.Contains("fields=permalink"))
                    return JsonResponse(HttpStatusCode.OK, "{\"permalink\":\"https://www.threads.com/@spotlightnowofficial/post/post123\"}");
                if (url.Contains("graph.threads.net") && url.EndsWith("/threads") && body.Contains("media_type=TEXT"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"replycontainer\"}");
                if (url.EndsWith("/threads_publish") && body.Contains("creation_id=replycontainer"))
                    return JsonResponse(HttpStatusCode.OK, "{\"id\":\"reply456\"}");
                throw new InvalidOperationException($"unexpected request: {req.Method} {url} body={body}");
            }

            handler = new CannedHandler(Respond);
            using var http = new HttpClient(handler);
            var publisher = MakePublisher(http, logDir, MakeR2Config(enabled: false));
            var result = Publish(publisher, shortPath, LoadSidecar(shortPath));

            Assert.True(result.Success, result.Error ?? "no error");
            var videoBody = handler.Bodies.First(b => b.Contains("media_type=VIDEO"));
            Assert.Contains("video_url=https%3A%2F%2Fcdn.example%2Fvideo.mp4", videoBody);
            Assert.DoesNotContain("r2.dev", videoBody);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
