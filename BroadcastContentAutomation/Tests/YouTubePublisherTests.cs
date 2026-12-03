// L13 — PublishAsync must not let an unexpected exception escape to the
// per-video catch: it returns a target-level Retry naming the exception
// type, and a live video is never reported as failed.
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GiggleGarden.Shared;
using GiggleGarden.Uploader.Publishing;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;

namespace BroadcastContentAutomation.Tests;

public class YouTubePublisherTests
{
    // Canned YouTube for the L32 thumbnail test: thumbnails.set answers
    // 403 with a real API error body.
    private sealed class Thumb403Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.Contains("/youtube/v3/thumbnails/set", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        """{"error":{"code":403,"message":"The request cannot be completed because you have exceeded your quota."}}""",
                        Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class CannedHttpClientFactory : Google.Apis.Http.IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public CannedHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public Google.Apis.Http.ConfigurableHttpClient CreateHttpClient(Google.Apis.Http.CreateHttpClientArgs args) =>
            new(new Google.Apis.Http.ConfigurableMessageHandler(_handler));
    }

    private static YouTubeService CannedYouTube(HttpMessageHandler handler) =>
        new(new BaseClientService.Initializer
        {
            HttpClientFactory = new CannedHttpClientFactory(handler),
            ApplicationName = "l32-test",
        });

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "production", "finish-chunks.py")))
                dir = dir.Parent;
            return dir?.FullName
                ?? throw new DirectoryNotFoundException("Could not locate repo root (production/finish-chunks.py).");
        }
    }

    [Fact]
    public async Task ReconcileFailure_LogNamesVideoAndNextAction()
    {
        // L34: forcing GetServiceAsync to throw (no client-secrets file)
        // must log a Warn naming the video file and the next action, not
        // a bare "reconciliation failed" with no video.
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"l34-reconcile-{Guid.NewGuid():N}")).FullName;
        var logDir = Path.Combine(dir, "logs");
        try
        {
            var videoPath = Path.Combine(dir, "my-video-en.mp4");
            File.WriteAllText(videoPath, "");
            var sidecar = new Sidecar
            {
                Title = "Test video",
                Description = "Test description.",
                Channel = "trendlinenow",
                Aspect = "landscape",
                Targets = [Platforms.YouTube],
            };
            sidecar.Publications[Platforms.YouTube] = new Publication
            {
                Status = PublishStatus.Published,
                Id = "vid123",
            };

            var asm = ReflectionHelper.Uploader;
            var cfgType = ReflectionHelper.FindType(asm, "YouTubeConfig");
            var cfg = Activator.CreateInstance(cfgType)!;
            Set(cfgType, cfg, "ClientSecretPath", Path.Combine(dir, "no-such-secrets.json"));
            Set(cfgType, cfg, "TokenStorePath", Path.Combine(dir, "token.json"));
            Set(cfgType, cfg, "Enabled", true);
            var logger = new GiggleGarden.Uploader.Logger(logDir);
            var pubType = ReflectionHelper.FindType(asm, "YouTubePublisher");
            var publisher = Activator.CreateInstance(pubType, cfg, logger)!;
            var method = pubType.GetMethod("ReconcileCrossLinksAsync", BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingMethodException("YouTubePublisher.ReconcileCrossLinksAsync");
            var task = (Task)method.Invoke(publisher, [videoPath, sidecar, CancellationToken.None])!;
            await task;

            var text = ReadLog(logDir);
            Assert.Contains("cross-link reconciliation skipped for my-video-en.mp4", text);
            Assert.Contains("could not authorize YouTube", text);
            Assert.Contains("descriptions unchanged", text);
            Assert.Contains("will retry next run", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PinnedComment_AlreadyPosted_LogsSkipReason()
    {
        // L33: the PinnedCommentPosted early return used to be silent —
        // the caller could not distinguish "not a Short" from "already
        // posted". The skip line must name the video + Short id + reason.
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"l33-pin-posted-{Guid.NewGuid():N}")).FullName;
        var logDir = Path.Combine(dir, "logs");
        try
        {
            var channelDir = Path.Combine(dir, "trendlinenow");
            Directory.CreateDirectory(channelDir);
            var shortPath = Path.Combine(channelDir, "slug-en-short.mp4");
            var sidecar = WriteSidecar(shortPath, "Short title", "Short desc.", "trendlinenow", "vertical",
                [("youtube", PublishStatus.Published, "short123")], pinnedCommentPosted: true);

            var publisher = YouTubePublisherWith(logDir);
            var result = RunEnsureComment(publisher, null!, shortPath, sidecar, "short123");
            Assert.False(result);

            var text = ReadLog(logDir);
            Assert.Contains("skipping Short comment for slug-en-short.mp4", text);
            Assert.Contains("short123", text);
            Assert.Contains("comment already posted", text);
            Assert.Contains("will not re-post", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task PinnedComment_Forbidden403_LogNamesShortId()
    {
        // L33: the 403 line used to omit the Short id. A token predating
        // the youtube.force-ssl scope must fail with the Short id in the
        // log, and the flag must stay false so a later run retries.
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"l33-pin-403-{Guid.NewGuid():N}")).FullName;
        var logDir = Path.Combine(dir, "logs");
        try
        {
            var channelDir = Path.Combine(dir, "trendlinenow");
            Directory.CreateDirectory(channelDir);
            var shortPath = Path.Combine(channelDir, "slug-en-short.mp4");
            var longPath = Path.Combine(channelDir, "slug-en.mp4");
            WriteSidecar(shortPath, "Short title", "Short desc.", "trendlinenow", "vertical",
                [("youtube", PublishStatus.Published, "short123")]);
            WriteSidecar(longPath, "Long title", "Long desc.", "trendlinenow", "landscape",
                [("youtube", PublishStatus.Published, "long456")]);

            var publisher = YouTubePublisherWith(logDir);
            var youtube = CannedYouTube(new Comment403Handler());
            var sidecar = (await Sidecar.LoadAsync(shortPath))!;
            var result = RunEnsureComment(publisher, youtube, shortPath, sidecar, "short123");
            Assert.False(result);
            Assert.False((await Sidecar.LoadAsync(shortPath))!.PinnedCommentPosted);

            var text = ReadLog(logDir);
            Assert.Contains("Short comment not posted for short123", text);
            Assert.Contains("403", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class Comment403Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.Contains("/youtube/v3/commentThreads", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent(
                        """{"error":{"code":403,"message":"The request cannot be completed because you have exceeded your quota."}}""",
                        Encoding.UTF8, "application/json"),
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }
    }

    private static object YouTubePublisherWith(string logDir)
    {
        var asm = ReflectionHelper.Uploader;
        var cfgType = ReflectionHelper.FindType(asm, "YouTubeConfig");
        var cfg = Activator.CreateInstance(cfgType)!;
        var logger = new GiggleGarden.Uploader.Logger(logDir);
        var pubType = ReflectionHelper.FindType(asm, "YouTubePublisher");
        return Activator.CreateInstance(pubType, cfg, logger)!;
    }

    private static bool RunEnsureComment(object publisher, YouTubeService youtube, string videoPath, Sidecar sidecar,
        string? justPublishedShortId = null)
    {
        var method = publisher.GetType().GetMethod("EnsurePinnedCommentAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("YouTubePublisher.EnsurePinnedCommentAsync");
        var task = (Task<bool>)method.Invoke(publisher,
            [youtube, videoPath, sidecar, CancellationToken.None, justPublishedShortId])!;
        return task.GetAwaiter().GetResult();
    }

    private static Sidecar WriteSidecar(string videoPath, string title, string description, string channel,
        string aspect, (string Platform, PublishStatus Status, string? Id)[] publications,
        bool pinnedCommentPosted = false)
    {
        File.WriteAllText(videoPath, "");
        var sidecar = new Sidecar
        {
            Title = title,
            Description = description,
            Channel = channel,
            Aspect = aspect,
            Targets = [Platforms.YouTube],
            PinnedCommentPosted = pinnedCommentPosted,
        };
        foreach (var (platform, status, id) in publications)
            sidecar.Publications[platform] = new Publication { Status = status, Id = id };
        File.WriteAllText(Sidecar.PathFor(videoPath), JsonSerializer.Serialize(sidecar, Sidecar.Options));
        return sidecar;
    }

    private static string ReadLog(string logDir)
    {
        var logFile = Directory.GetFiles(logDir, "upload-*.log").Single();
        return File.ReadAllText(logFile);
    }

    [Fact]
    public async Task ThumbnailFailure_LogNamesVideoId()
    {
        // L32: a failed post-publish thumbnail used to log with no video
        // id, so the line could not be tied to a video. Fail thumbnails.set
        // and assert the error line names the video id.
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"l32-thumb-{Guid.NewGuid():N}")).FullName;
        var logDir = Path.Combine(dir, "logs");
        try
        {
            var videoPath = Path.Combine(dir, "my-video-en.mp4");
            File.WriteAllText(videoPath, "");
            File.WriteAllBytes(Path.ChangeExtension(videoPath, ".thumb.jpg"), [0xFF, 0xD8, 0xFF, 0xE0]);

            var asm = ReflectionHelper.Uploader;
            var cfgType = ReflectionHelper.FindType(asm, "YouTubeConfig");
            var cfg = Activator.CreateInstance(cfgType)!;
            Set(cfgType, cfg, "Enabled", true);
            var logger = new GiggleGarden.Uploader.Logger(logDir);
            var pubType = ReflectionHelper.FindType(asm, "YouTubePublisher");
            var publisher = Activator.CreateInstance(pubType, cfg, logger)!;
            var method = pubType.GetMethod("TrySetThumbnailAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMethodException("YouTubePublisher.TrySetThumbnailAsync");
            var youtube = CannedYouTube(new Thumb403Handler());
            var task = (Task)method.Invoke(publisher,
                [youtube, "vid123", videoPath, new Sidecar(), CancellationToken.None])!;
            await task;

            var logFile = Directory.GetFiles(logDir, "upload-*.log").Single();
            var text = File.ReadAllText(logFile);
            Assert.Contains("thumbnail upload failed for vid123", text);
            Assert.Contains("video still published", text);
            Assert.Contains("[ERROR]", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ShortThumbnail_UsesFrameZeroNotLandscapeThumb()
    {
        // Star-thumbnail rule (Rishi 2026-11-28): a Short's thumbnail is
        // a VERTICAL (1080x1920) star photo, and the Short's frame 0 IS
        // that photo. Verified live on the Ariana Short (thumbnails.set
        // with its frame-0 JPEG returned youtube#thumbnailSetResponse and
        // the shortsAspectRatio thumb came back identical, aHash 0/64).
        // The landscape .thumb.jpg next to the Short is the WRONG shape
        // — it was what the uploader set before this rule. Assert the
        // thumbnails.set body is the frame-0 bytes, not the landscape
        // thumb bytes.
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"l32-short-thumb-{Guid.NewGuid():N}")).FullName;
        var logDir = Path.Combine(dir, "logs");
        try
        {
            var videoPath = Path.Combine(dir, "my-video-en-short.mp4");
            File.WriteAllText(videoPath, "");
            // The 16:9 landscape bytes live at the LONG-FORM sibling
            // (my-video-en.thumb.jpg) — the real 16:9 source. They must
            // NOT live at my-video-en-short.thumb.jpg: that filename is
            // the designed vertical thumb (fix #6) and is tried before
            // frame 0 by design, so landscape bytes there would (correctly)
            // win over frame 0.
            var landscapeThumb = Path.Combine(dir, "my-video-en.thumb.jpg");
            File.WriteAllBytes(landscapeThumb, [0xFF, 0xD8, 0xFF, 0xE0, 0x4C, 0x41, 0x4E, 0x44]); // landscape bytes
            var frame0Bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x46, 0x52, 0x41, 0x4D, 0x45, 0x30 };

            byte[]? postedBody = null;
            var handler = new RecordingThumbHandler();
            handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"kind\":\"youtube#thumbnailSetResponse\"}", Encoding.UTF8, "application/json"),
            };
            var asm = ReflectionHelper.Uploader;
            var cfgType = ReflectionHelper.FindType(asm, "YouTubeConfig");
            var cfg = Activator.CreateInstance(cfgType)!;
            Set(cfgType, cfg, "Enabled", true);
            var logger = new GiggleGarden.Uploader.Logger(logDir);
            var pubType = ReflectionHelper.FindType(asm, "YouTubePublisher");
            var publisher = Activator.CreateInstance(pubType, cfg, logger)!;
            var seam = pubType.GetProperty("FrameZeroExtractor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMemberException("YouTubePublisher.FrameZeroExtractor");
            seam.SetValue(publisher, (Func<string, string, bool>)((_, outPath) =>
            {
                File.WriteAllBytes(outPath, frame0Bytes);
                return true;
            }));
            var method = pubType.GetMethod("TrySetThumbnailAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new MissingMethodException("YouTubePublisher.TrySetThumbnailAsync");
            var youtube = CannedYouTube(handler);
            var task = (Task)method.Invoke(publisher,
                [youtube, "vid123", videoPath, new Sidecar(), CancellationToken.None])!;
            await task;

            // The handler read the body inside SendAsync (awaited), so no
            // blocking call lives in the [Fact] body (xUnit1031).
            postedBody = handler.Bodies.SingleOrDefault();
            Assert.NotNull(postedBody);
            Assert.Equal(frame0Bytes, postedBody);
            Assert.True(File.Exists(Path.ChangeExtension(videoPath, ".frame0.jpg")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Records the thumbnails.set POST bodies for the Short-thumbnail test.
    // The body is read inside SendAsync (awaited) so no blocking call
    // lives in the [Fact] body (xUnit1031).
    private sealed class RecordingThumbHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ =>
            new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<byte[]> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsByteArrayAsync(ct));
            return Respond(request);
        }
    }

    [Fact]
    public void PostPublishLines_NameVideoIdAndStallIsWarn()
    {
        // L32 source guard for the other three lines the behavioral test
        // does not drive: the upload-stall line (promoted Info → Warn,
        // with the filename) and the playlist + caption failure lines
        // (with the video id).
        var publisher = File.ReadAllText(Path.Combine(RepoRoot,
            "BroadcastContentAutomation", "Uploader", "Publishing", "YouTubePublisher.cs"));
        Assert.Contains("log.Warn($\"  [youtube] upload attempt {attempt}/4 for {Path.GetFileName(request.VideoPath)} stalled", publisher);
        Assert.Contains("log.Error($\"  [youtube] playlist add failed for {id} (video still published)", publisher);
        Assert.Contains("log.Error($\"  [youtube] caption upload failed for {videoId} (video still published)", publisher);
    }

    [Fact]
    public async Task UnexpectedException_ReturnsRetryNotThrow()
    {
        // A client-secrets file with no installed/web section makes
        // credential setup throw InvalidOperationException — an unexpected
        // shape the old catches did not cover, so it used to escape to the
        // per-video catch and burn a crash retry.
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"youtube-unexpected-{Guid.NewGuid():N}")).FullName;
        try
        {
            var secretsPath = Path.Combine(dir, "client-secrets.json");
            File.WriteAllText(secretsPath, "{}");
            var video = Path.Combine(dir, "my-video-en.mp4");
            await File.WriteAllTextAsync(video, string.Empty);

            // YouTubePublisher / YouTubeConfig are internal to Uploader —
            // construct them via reflection (same pattern as the
            // TikTokPublisher test).
            var asm = ReflectionHelper.Uploader;
            var cfgType = ReflectionHelper.FindType(asm, "YouTubeConfig");
            var cfg = Activator.CreateInstance(cfgType)!;
            Set(cfgType, cfg, "ClientSecretPath", secretsPath);
            Set(cfgType, cfg, "TokenStorePath", Path.Combine(dir, "token.json"));
            Set(cfgType, cfg, "Enabled", true);
            var logger = new GiggleGarden.Uploader.Logger(Path.Combine(dir, "logs"));
            var pubType = ReflectionHelper.FindType(asm, "YouTubePublisher");
            var publisher = Activator.CreateInstance(pubType, cfg, logger)!;
            var publish = pubType.GetMethod("PublishAsync", BindingFlags.Public | BindingFlags.Instance)
                ?? throw new MissingMethodException("YouTubePublisher.PublishAsync");
            var request = new PublishRequest(video, new Sidecar());
            var task = (Task<PublishResult>)publish.Invoke(publisher, [request, CancellationToken.None])!;
            var result = await task;

            Assert.False(result.Success);
            Assert.False(result.Permanent);
            Assert.Contains("YouTube unexpected error", result.Error);
            Assert.Contains("InvalidOperationException", result.Error);
            Assert.Contains("re-verified via ExistingId", result.Error);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Fix #6: the videos.insert metadata body must carry
    // status.containsSyntheticMedia=true on every trendlinenow upload
    // (photorealistic FLUX images of real celebrities in scenes that
    // never happened), and must NOT carry it for any other channel.
    // Drives PublishAsync end-to-end against a canned resumable upload:
    // the initiation POST carries the Video JSON, the chunk PUT answers
    // with the published id.
    private sealed class ResumableUploadHandler : HttpMessageHandler
    {
        public string? CapturedInsertBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.Contains("/upload/youtube/v3/videos", StringComparison.Ordinal))
            {
                // The Google client gzip-compresses the initiation body.
                var raw = request.Content is null
                    ? null
                    : await request.Content.ReadAsByteArrayAsync(ct);
                if (raw is not null && request.Content!.Headers.ContentEncoding.Contains("gzip"))
                {
                    using var gz = new System.IO.Compression.GZipStream(
                        new MemoryStream(raw), System.IO.Compression.CompressionMode.Decompress);
                    using var reader = new StreamReader(gz, Encoding.UTF8);
                    CapturedInsertBody = await reader.ReadToEndAsync(ct);
                }
                else
                {
                    CapturedInsertBody = raw is null ? null : Encoding.UTF8.GetString(raw);
                }
                var session = new HttpResponseMessage(HttpStatusCode.OK);
                session.Headers.Location =
                    new Uri("https://www.googleapis.com/upload/youtube/v3/videos?uploadType=resumable&upload_id=fix6-test");
                return session;
            }
            if (request.Method == HttpMethod.Put
                && request.RequestUri!.AbsolutePath.Contains("/upload/youtube/v3/videos", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"kind":"youtube#video","id":"testvid123"}""",
                        Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static async Task<(PublishResult Result, string? InsertBody)> PublishWithCannedUploadAsync(
        string dir, string channel, ResumableUploadHandler handler)
    {
        var videoPath = Path.Combine(dir, "my-video-en.mp4");
        await File.WriteAllBytesAsync(videoPath, new byte[1024]);
        var sidecar = new Sidecar
        {
            Title = "Test video",
            Description = "Test description.",
            Channel = channel,
            Aspect = "landscape",
            Targets = [Platforms.YouTube],
        };

        var asm = ReflectionHelper.Uploader;
        var cfgType = ReflectionHelper.FindType(asm, "YouTubeConfig");
        var cfg = Activator.CreateInstance(cfgType)!;
        Set(cfgType, cfg, "Enabled", true);
        // PublishAsync guards on these before GetServiceAsync; the injected
        // canned service means they are never read.
        Set(cfgType, cfg, "ClientSecretPath", Path.Combine(dir, "client-secrets.json"));
        Set(cfgType, cfg, "TokenStorePath", Path.Combine(dir, "token.json"));
        var logger = new GiggleGarden.Uploader.Logger(Path.Combine(dir, "logs"));
        var pubType = ReflectionHelper.FindType(asm, "YouTubePublisher");
        var publisher = Activator.CreateInstance(pubType, cfg, logger)!;
        // Bypass credential loading: GetServiceAsync returns the cached
        // service when _service is already set.
        var serviceField = pubType.GetField("_service", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingFieldException("YouTubePublisher._service");
        serviceField.SetValue(publisher, CannedYouTube(handler));

        var publish = pubType.GetMethod("PublishAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException("YouTubePublisher.PublishAsync");
        var request = new PublishRequest(videoPath, sidecar);
        var task = (Task<PublishResult>)publish.Invoke(publisher, [request, CancellationToken.None])!;
        var result = await task;
        return (result, handler.CapturedInsertBody);
    }

    [Fact]
    public async Task Insert_SetsContainsSyntheticMedia_ForTrendlinenow()
    {
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"fix6-insert-{Guid.NewGuid():N}")).FullName;
        try
        {
            var handler = new ResumableUploadHandler();
            var (result, body) = await PublishWithCannedUploadAsync(dir, "trendlinenow", handler);

            Assert.True(result.Success, $"publish failed: {result.Error}");
            Assert.Equal("testvid123", result.Id);
            Assert.NotNull(body);
            Assert.Contains("\"containsSyntheticMedia\":true", body);
            Assert.Contains("\"title\":\"Test video\"", body);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Insert_OmitsContainsSyntheticMedia_ForOtherChannel()
    {
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), $"fix6-insert-other-{Guid.NewGuid():N}")).FullName;
        try
        {
            var handler = new ResumableUploadHandler();
            var (result, body) = await PublishWithCannedUploadAsync(dir, "chronicleandchaos", handler);

            Assert.True(result.Success, $"publish failed: {result.Error}");
            Assert.Equal("testvid123", result.Id);
            Assert.NotNull(body);
            Assert.DoesNotContain("containsSyntheticMedia", body);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void Set(Type type, object instance, string name, object? value)
    {
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException($"YouTubeConfig.{name}");
        prop.SetValue(instance, value);
    }
}
