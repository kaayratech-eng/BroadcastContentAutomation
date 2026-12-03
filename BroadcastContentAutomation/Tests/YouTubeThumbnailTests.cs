// Fix 2 (Rishi 2026-12-01, "Fix all six" — closes the Rock gap):
// the YouTube Short thumbnail is healed on reconciler runs, and a Short
// NEVER gets a 16:9 landscape thumb. Tests use a canned YouTubeService +
// a fake frame-0 extractor — no live calls.
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using GiggleGarden.Shared;
using GiggleGarden.Uploader.Publishing;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;

namespace BroadcastContentAutomation.Tests;

public class YouTubeThumbnailTests
{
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
            ApplicationName = "yt-thumb-test",
        });

    // Records the thumbnails.set POST bodies. The body is read inside
    // SendAsync (awaited) so no blocking call lives in a [Fact] body
    // (xUnit1031) — same pattern as YouTubePublisherTests.
    private sealed class RecordingThumbHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ =>
            new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<byte[]> Bodies { get; } = [];
        public List<HttpRequestMessage> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsByteArrayAsync(ct));
            return Respond(request);
        }
    }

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

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-yt-thumb-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Set(Type type, object instance, string name, object? value)
    {
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException($"{type.Name}.{name}");
        prop.SetValue(instance, value);
    }

    private static object MakePublisher(string logDir, string? clientSecretPath = null, string? tokenStorePath = null)
    {
        var asm = ReflectionHelper.Uploader;
        var cfgType = ReflectionHelper.FindType(asm, "YouTubeConfig");
        var cfg = Activator.CreateInstance(cfgType)!;
        Set(cfgType, cfg, "Enabled", true);
        if (clientSecretPath is not null) Set(cfgType, cfg, "ClientSecretPath", clientSecretPath);
        if (tokenStorePath is not null) Set(cfgType, cfg, "TokenStorePath", tokenStorePath);
        var logger = new GiggleGarden.Uploader.Logger(logDir);
        var pubType = ReflectionHelper.FindType(asm, "YouTubePublisher");
        return Activator.CreateInstance(pubType, cfg, logger)!;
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
            Targets = [Platforms.YouTube],
            ThumbnailPath = thumbnailPath,
        };
        foreach (var (platform, status, id) in publications)
            sidecar.Publications[platform] = new Publication { Status = status, Id = id };
        File.WriteAllText(Sidecar.PathFor(videoPath), JsonSerializer.Serialize(sidecar, Sidecar.Options));
        return sidecar;
    }

    private static Sidecar LoadSidecar(string videoPath) =>
        Sidecar.LoadAsync(videoPath).GetAwaiter().GetResult()!;

    private static string ReadLog(string logDir)
    {
        var logFile = Directory.GetFiles(logDir, "upload-*.log").Single();
        return File.ReadAllText(logFile);
    }

    // Blocking calls, kept out of the [Fact] bodies so the xUnit1031
    // analyzer stays quiet — the sandbox runner never awaits a returned
    // Task, so tests block in helpers instead (same pattern as
    // BridgeCommentTests).
    private static void SetFrameZeroExtractor(object publisher, Func<string, string, bool> extractor)
    {
        var pubType = publisher.GetType();
        var seam = pubType.GetProperty("FrameZeroExtractor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMemberException("YouTubePublisher.FrameZeroExtractor");
        seam.SetValue(publisher, extractor);
    }

    private static bool RunEnsureThumbnailWithService(object publisher, YouTubeService youtube,
        string videoPath, Sidecar sidecar)
    {
        var method = publisher.GetType().GetMethod("EnsureThumbnailWithServiceAsync",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("YouTubePublisher.EnsureThumbnailWithServiceAsync");
        var task = (Task<bool>)method.Invoke(publisher,
            [youtube, videoPath, sidecar, CancellationToken.None])!;
        return task.GetAwaiter().GetResult();
    }

    private static void RunTrySetThumbnail(object publisher, YouTubeService youtube,
        string videoId, string videoPath, Sidecar sidecar)
    {
        var method = publisher.GetType().GetMethod("TrySetThumbnailAsync",
                BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new MissingMethodException("YouTubePublisher.TrySetThumbnailAsync");
        var task = (Task)method.Invoke(publisher,
            [youtube, videoId, videoPath, sidecar, CancellationToken.None])!;
        task.GetAwaiter().GetResult();
    }

    private static bool RunEnsureThumbnail(object publisher, string videoPath, Sidecar sidecar)
    {
        var method = publisher.GetType().GetMethod("EnsureThumbnailAsync",
                BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException("YouTubePublisher.EnsureThumbnailAsync");
        var task = (Task<bool>)method.Invoke(publisher,
            [videoPath, sidecar, CancellationToken.None])!;
        return task.GetAwaiter().GetResult();
    }

    private static readonly byte[] Frame0Bytes = [0xFF, 0xD8, 0xFF, 0xE1, 0x46, 0x52, 0x41, 0x4D, 0x45, 0x30];
    private static readonly byte[] DesignBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x44, 0x45, 0x53, 0x49, 0x47, 0x4E];

    private static HttpResponseMessage ThumbSetOk() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"kind\":\"youtube#thumbnailSetResponse\"}", Encoding.UTF8, "application/json"),
    };

    [Fact]
    public void EnsureThumbnail_HealsMissedShortThumbnail()
    {
        // The Rock gap: a Short published on YouTube (e.g. via the
        // PublishAsync early return on an already-live ExistingId, which
        // skips the thumbnail step) with ThumbnailSetYouTube false gets
        // its frame-0 star photo set on the reconciler run, and the flag
        // is recorded so a later run never re-uploads it.
        var dir = TempDir("heal");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.YouTube, PublishStatus.Published, "vid123")]);
            var publisher = MakePublisher(logDir);
            SetFrameZeroExtractor(publisher, (_, outPath) =>
            {
                File.WriteAllBytes(outPath, Frame0Bytes);
                return true;
            });

            var handler = new RecordingThumbHandler { Respond = _ => ThumbSetOk() };
            var youtube = CannedYouTube(handler);
            Assert.True(RunEnsureThumbnailWithService(publisher, youtube, videoPath, LoadSidecar(videoPath)));

            Assert.Single(handler.Requests);
            Assert.Contains("/youtube/v3/thumbnails/set", handler.Requests[0].RequestUri!.AbsolutePath, StringComparison.Ordinal);
            Assert.Contains("videoId=vid123", handler.Requests[0].RequestUri!.Query, StringComparison.Ordinal);
            Assert.Equal(Frame0Bytes, handler.Bodies.Single());
            Assert.True(LoadSidecar(videoPath).ThumbnailSetYouTube);

            // Second call: flag set — no duplicate upload.
            Assert.False(RunEnsureThumbnailWithService(publisher, youtube, videoPath, LoadSidecar(videoPath)));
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
        // No YouTube publication yet: nothing is posted, no attempt is
        // burned, and the flag stays false for a later run.
        var dir = TempDir("skip");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical", []);
            var publisher = MakePublisher(logDir);
            var handler = new RecordingThumbHandler { Respond = _ => ThumbSetOk() };
            var youtube = CannedYouTube(handler);
            Assert.False(RunEnsureThumbnailWithService(publisher, youtube, videoPath, LoadSidecar(videoPath)));
            Assert.Empty(handler.Requests);
            Assert.False(LoadSidecar(videoPath).ThumbnailSetYouTube);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureThumbnail_SkipsWhenFlagAlreadySet()
    {
        var dir = TempDir("already");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            var sidecar = WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.YouTube, PublishStatus.Published, "vid123")]);
            sidecar.ThumbnailSetYouTube = true;
            File.WriteAllText(Sidecar.PathFor(videoPath), JsonSerializer.Serialize(sidecar, Sidecar.Options));
            var publisher = MakePublisher(logDir);
            var handler = new RecordingThumbHandler { Respond = _ => ThumbSetOk() };
            var youtube = CannedYouTube(handler);
            Assert.False(RunEnsureThumbnailWithService(publisher, youtube, videoPath, LoadSidecar(videoPath)));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureThumbnail_SkipsNonTrendlinenowChannel()
    {
        var dir = TempDir("channel");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "otherchannel", "vertical",
                [(Platforms.YouTube, PublishStatus.Published, "vid123")]);
            var publisher = MakePublisher(logDir);
            var handler = new RecordingThumbHandler { Respond = _ => ThumbSetOk() };
            var youtube = CannedYouTube(handler);
            Assert.False(RunEnsureThumbnailWithService(publisher, youtube, videoPath, LoadSidecar(videoPath)));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureThumbnail_PublicEntry_ReturnsFalseWhenAuthFails()
    {
        // The public entry builds the service itself: a missing
        // client-secrets file must degrade to a Warn + false, never
        // throw into the reconciler (which would fail the video's run).
        var dir = TempDir("auth");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.YouTube, PublishStatus.Published, "vid123")]);
            var publisher = MakePublisher(logDir,
                clientSecretPath: Path.Combine(dir, "no-such-secrets.json"),
                tokenStorePath: Path.Combine(dir, "token.json"));
            Assert.False(RunEnsureThumbnail(publisher, videoPath, LoadSidecar(videoPath)));

            var text = ReadLog(logDir);
            Assert.Contains("thumbnail reconciliation skipped for slug-en-short.mp4", text);
            Assert.Contains("could not authorize YouTube", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TrySetThumbnail_PrefersDesignedThumbOverFrameZero()
    {
        // Fix 2: the designed vertical thumb (<slug>-en-short.thumb.jpg
        // next to the Short) is tried BEFORE frame-0 extraction — and the
        // extractor must not even run when the designed file is present.
        var dir = TempDir("designed");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            File.WriteAllText(videoPath, "");
            File.WriteAllBytes(Path.ChangeExtension(videoPath, ".thumb.jpg"), DesignBytes);
            var publisher = MakePublisher(logDir);
            var extractorCalled = false;
            SetFrameZeroExtractor(publisher, (_, _) =>
            {
                extractorCalled = true;
                return false;
            });

            var handler = new RecordingThumbHandler { Respond = _ => ThumbSetOk() };
            var youtube = CannedYouTube(handler);
            RunTrySetThumbnail(publisher, youtube, "vid123", videoPath, new Sidecar());

            Assert.Single(handler.Requests);
            Assert.Equal(DesignBytes, handler.Bodies.Single());
            Assert.False(extractorCalled);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TrySetThumbnail_PrefersSidecarThumbnailPath()
    {
        var dir = TempDir("sidecar-path");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            File.WriteAllText(videoPath, "");
            var customThumb = Path.Combine(dir, "custom-cover.jpg");
            File.WriteAllBytes(customThumb, DesignBytes);
            var publisher = MakePublisher(logDir);
            var extractorCalled = false;
            SetFrameZeroExtractor(publisher, (_, _) =>
            {
                extractorCalled = true;
                return false;
            });

            var handler = new RecordingThumbHandler { Respond = _ => ThumbSetOk() };
            var youtube = CannedYouTube(handler);
            var sidecar = new Sidecar { ThumbnailPath = customThumb };
            RunTrySetThumbnail(publisher, youtube, "vid123", videoPath, sidecar);

            Assert.Single(handler.Requests);
            Assert.Equal(DesignBytes, handler.Bodies.Single());
            Assert.False(extractorCalled);
            Assert.True(sidecar.ThumbnailSetYouTube);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TrySetThumbnail_NeverSetsLandscapeSiblingForShort()
    {
        // The landscape sibling <slug>-en.thumb.jpg (and the done/ copy
        // after the long-form moved) is the WRONG shape for a Short. When
        // frame 0 also fails, the Short ships with YouTube's auto-picked
        // frame — no thumbnails.set is sent at all, the log names the
        // video loudly, and the flag stays false for the reconciler.
        var dir = TempDir("landscape");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            WriteSidecar(videoPath, "trendlinenow", "vertical",
                [(Platforms.YouTube, PublishStatus.Published, "vid123")]);
            File.WriteAllBytes(Path.Combine(dir, "slug-en.thumb.jpg"),
                [0xFF, 0xD8, 0xFF, 0xE0, 0x4C, 0x41, 0x4E, 0x44]);
            var doneThumb = Path.Combine(dir, "done", "slug-en", "slug-en.thumb.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(doneThumb)!);
            File.WriteAllBytes(doneThumb, [0xFF, 0xD8, 0xFF, 0xE0, 0x4C, 0x41, 0x4E, 0x44]);
            var publisher = MakePublisher(logDir);
            SetFrameZeroExtractor(publisher, (_, _) => false);

            var handler = new RecordingThumbHandler { Respond = _ => ThumbSetOk() };
            var youtube = CannedYouTube(handler);
            var sidecar = LoadSidecar(videoPath);
            RunTrySetThumbnail(publisher, youtube, "vid123", videoPath, sidecar);

            Assert.Empty(handler.Requests);
            Assert.False(sidecar.ThumbnailSetYouTube);
            var text = ReadLog(logDir);
            Assert.Contains("no custom thumbnail set for slug-en-short.mp4", text);
            Assert.Contains("will retry on reconciler runs", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TrySetThumbnail_FailedSet_LeavesFlagFalse()
    {
        // A thumbnails.set failure (403 quota) must not set the flag —
        // the reconciler retries on a later run instead of believing
        // the thumbnail is set.
        var dir = TempDir("failed-set");
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            File.WriteAllText(videoPath, "");
            var publisher = MakePublisher(logDir);
            SetFrameZeroExtractor(publisher, (_, outPath) =>
            {
                File.WriteAllBytes(outPath, Frame0Bytes);
                return true;
            });

            var youtube = CannedYouTube(new Thumb403Handler());
            var sidecar = new Sidecar();
            RunTrySetThumbnail(publisher, youtube, "vid123", videoPath, sidecar);

            Assert.False(sidecar.ThumbnailSetYouTube);
            var text = ReadLog(logDir);
            Assert.Contains("frame-0 thumbnail upload failed for vid123", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ResolveThumbnailPath_ShortNeverReturnsLandscapeSibling()
    {
        // Direct pin on the guard: with only landscape siblings present,
        // a Short resolves to null (frame 0 is the fallback, never
        // landscape); with the designed file present it resolves to it;
        // a long-form still resolves to its landscape sibling.
        var dir = TempDir("resolve");
        try
        {
            var shortPath = Path.Combine(dir, "slug-en-short.mp4");
            File.WriteAllText(shortPath, "");
            File.WriteAllBytes(Path.Combine(dir, "slug-en.thumb.jpg"),
                [0xFF, 0xD8, 0xFF, 0xE0]);
            var doneThumb = Path.Combine(dir, "done", "slug-en", "slug-en.thumb.jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(doneThumb)!);
            File.WriteAllBytes(doneThumb, [0xFF, 0xD8, 0xFF, 0xE0]);

            var method = ReflectionHelper.FindMethod(ReflectionHelper.Uploader, "ResolveThumbnailPath");
            var shortResolved = (string?)method.Invoke(null, [shortPath, new Sidecar()]);
            Assert.Null(shortResolved);

            File.WriteAllBytes(Path.ChangeExtension(shortPath, ".thumb.jpg"), DesignBytes);
            shortResolved = (string?)method.Invoke(null, [shortPath, new Sidecar()]);
            Assert.Equal(Path.ChangeExtension(shortPath, ".thumb.jpg"), shortResolved);

            var longPath = Path.Combine(dir, "slug-en.mp4");
            File.WriteAllText(longPath, "");
            var longResolved = (string?)method.Invoke(null, [longPath, new Sidecar()]);
            Assert.Equal(Path.Combine(dir, "slug-en.thumb.jpg"), longResolved);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Sidecar_ThumbnailSetYouTube_DefaultFalseAndRoundTrips()
    {
        Assert.False(new Sidecar().ThumbnailSetYouTube);
        var sidecar = new Sidecar { ThumbnailSetYouTube = true };
        var json = JsonSerializer.Serialize(sidecar, Sidecar.Options);
        var reloaded = JsonSerializer.Deserialize<Sidecar>(json, Sidecar.Options)!;
        Assert.True(reloaded.ThumbnailSetYouTube);
    }
}
