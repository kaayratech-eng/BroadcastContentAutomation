// Bridge comment on Instagram + Facebook (Rishi 2026-11-28, "comment on
// every video on all platforms"): the same "Full story here →" text as
// YouTube, posted via the Graph API POST /{object-id}/comments at publish
// time and healed by the reconciler on later runs.
using System.Net;
using System.Text;
using System.Text.Json;
using GiggleGarden.Shared;
using GiggleGarden.Uploader.Publishing;

namespace BroadcastContentAutomation.Tests;

public class BridgeCommentTests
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
        var dir = Path.Combine(Path.GetTempPath(), $"tn-bridge-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static Sidecar WriteSidecar(string videoPath, string title, string channel, string aspect,
        (string Platform, PublishStatus Status, string? Id)[] publications)
    {
        File.WriteAllText(videoPath, ""); // the video file itself is never read here
        var sidecar = new Sidecar
        {
            Title = title,
            Channel = channel,
            Aspect = aspect,
            Targets = [Platforms.Instagram, Platforms.Facebook],
        };
        foreach (var (platform, status, id) in publications)
            sidecar.Publications[platform] = new Publication { Status = status, Id = id };
        File.WriteAllText(Sidecar.PathFor(videoPath), JsonSerializer.Serialize(sidecar, Sidecar.Options));
        return sidecar;
    }

    private static Sidecar LoadSidecar(string videoPath) =>
        Sidecar.LoadAsync(videoPath).GetAwaiter().GetResult()!;

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // Two sidecars in a temp channel dir: a vertical Short published on
    // Instagram/Facebook, and its long-form sibling published on YouTube.
    // Returns (dir, logDir, shortPath, handler, http).
    private static (string Dir, string LogDir, string ShortPath, CannedHandler Handler, HttpClient Http) Setup(
        string tag, string platform, string objectId)
    {
        var dir = TempDir(tag);
        var channelDir = Path.Combine(dir, "trendlinenow");
        Directory.CreateDirectory(channelDir);
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);

        var shortPath = Path.Combine(channelDir, "slug-en-short.mp4");
        var longPath = Path.Combine(channelDir, "slug-en.mp4");
        WriteSidecar(shortPath, "Short title", "trendlinenow", "vertical",
            [(platform, PublishStatus.Published, objectId)]);
        WriteSidecar(longPath, "Long title", "trendlinenow", "landscape",
            [("youtube", PublishStatus.Published, "long456")]);

        var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"id\":\"cmt_123\"}"));
        var http = new HttpClient(handler);
        return (dir, logDir, shortPath, handler, http);
    }

    private static bool RunEnsure(string platform, string shortPath, HttpClient http, string logDir)
    {
        var logger = new GiggleGarden.Uploader.Logger(logDir);
        var task = ReflectionHelper.Invoke<Task<bool>>(ReflectionHelper.Uploader, "EnsureCommentAsync",
            platform, "https://graph.facebook.com/v21.0", "test-token", shortPath, LoadSidecar(shortPath),
            null, logger, CancellationToken.None, http);
        return task.GetAwaiter().GetResult();
    }

    // Blocking call, kept out of the [Fact] body so the xUnit1031 analyzer
    // stays quiet — the sandbox runner never awaits a returned Task, so
    // tests block in helpers instead.
    private static string RunPostComment(HttpClient http, string objectId, string message)
    {
        var task = ReflectionHelper.Invoke<Task<string>>(ReflectionHelper.Uploader, "PostCommentAsync",
            http, "https://graph.facebook.com/v21.0", objectId, "test-token",
            message, CancellationToken.None);
        return task.GetAwaiter().GetResult();
    }

    [Fact]
    public void PostComment_PostsExactTextAndReturnsId()
    {
        // The raw POST: /{object-id}/comments with the exact bridge text.
        var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"id\":\"cmt_9\"}"));
        using var http = new HttpClient(handler);
        Assert.Equal("cmt_9", RunPostComment(http, "17889293595652648",
            "Full story here → https://youtu.be/long456"));

        Assert.Single(handler.Requests);
        Assert.Equal("https://graph.facebook.com/v21.0/17889293595652648/comments",
            handler.Requests[0].RequestUri!.ToString());
        Assert.Contains("message=Full+story+here", handler.Bodies[0]);
        Assert.Contains("youtu.be%2Flong456", handler.Bodies[0]);
    }

    [Fact]
    public void EnsureComment_Instagram_PostsOnceAndSetsFlag()
    {
        var (dir, logDir, shortPath, handler, http) = Setup("ig-once", Platforms.Instagram, "17889293595652648");
        try
        {
            using (http)
            {
                Assert.True(RunEnsure(Platforms.Instagram, shortPath, http, logDir));
            }
            Assert.Single(handler.Requests);
            Assert.Contains("Full+story+here", handler.Bodies[0]);
            Assert.True(LoadSidecar(shortPath).BridgeCommentPostedInstagram);
            Assert.False(LoadSidecar(shortPath).BridgeCommentPostedFacebook);

            // Second run: the flag stops a duplicate comment.
            var handler2 = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"id\":\"cmt_2\"}"));
            using var http2 = new HttpClient(handler2);
            Assert.False(RunEnsure(Platforms.Instagram, shortPath, http2, logDir));
            Assert.Empty(handler2.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureComment_Facebook_PostsOnceAndSetsFlag()
    {
        var (dir, logDir, shortPath, handler, http) = Setup("fb-once", Platforms.Facebook, "1136905525617479");
        try
        {
            using (http)
            {
                Assert.True(RunEnsure(Platforms.Facebook, shortPath, http, logDir));
            }
            Assert.Single(handler.Requests);
            Assert.Equal("https://graph.facebook.com/v21.0/1136905525617479/comments",
                handler.Requests[0].RequestUri!.ToString());
            Assert.True(LoadSidecar(shortPath).BridgeCommentPostedFacebook);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureComment_LongFormNotPublishedYet_NoPost()
    {
        // The long-form exists as a sidecar but is not published on YouTube
        // yet: no comment (there is no long-form URL to point at), no crash,
        // flag stays false so a later run retries.
        var dir = TempDir("notyet");
        var channelDir = Path.Combine(dir, "trendlinenow");
        Directory.CreateDirectory(channelDir);
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var shortPath = Path.Combine(channelDir, "slug-en-short.mp4");
            var longPath = Path.Combine(channelDir, "slug-en.mp4");
            WriteSidecar(shortPath, "Short title", "trendlinenow", "vertical",
                [(Platforms.Instagram, PublishStatus.Published, "17889293595652648")]);
            WriteSidecar(longPath, "Long title", "trendlinenow", "landscape", []);

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"id\":\"cmt_1\"}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsure(Platforms.Instagram, shortPath, http, logDir));
            Assert.Empty(handler.Requests);
            Assert.False(LoadSidecar(shortPath).BridgeCommentPostedInstagram);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EnsureComment_NotPublishedOnPlatform_NoPost()
    {
        // The Reel failed (Instagram publication is Failed, not Published):
        // no comment attempt — the reconciler retries once the Reel is live.
        var dir = TempDir("notpub");
        var channelDir = Path.Combine(dir, "trendlinenow");
        Directory.CreateDirectory(channelDir);
        var logDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(logDir);
        try
        {
            var shortPath = Path.Combine(channelDir, "slug-en-short.mp4");
            var longPath = Path.Combine(channelDir, "slug-en.mp4");
            WriteSidecar(shortPath, "Short title", "trendlinenow", "vertical",
                [(Platforms.Instagram, PublishStatus.Failed, null)]);
            WriteSidecar(longPath, "Long title", "trendlinenow", "landscape",
                [("youtube", PublishStatus.Published, "long456")]);

            var handler = new CannedHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"id\":\"cmt_1\"}"));
            using var http = new HttpClient(handler);
            Assert.False(RunEnsure(Platforms.Instagram, shortPath, http, logDir));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
