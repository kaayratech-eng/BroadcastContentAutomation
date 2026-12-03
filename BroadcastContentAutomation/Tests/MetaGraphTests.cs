// L31 (failure-logging plan): MetaGraph's bare catches collapsed every
// cause into "Unknown" (media-exists) / null (offset probe) with no log —
// a transient 500, a bad token, and a transport failure were
// indistinguishable. Both catches now log the exception type + message
// (the Unknown / null result is unchanged: retry, never re-publish blind).
//
// L35 (same plan): WaitForStatusAsync logged nothing for a failed status
// poll, so a poll throwing on attempt 1 vs attempt 20 was
// indistinguishable. Each failed poll now logs its attempt number + last
// status and the retry deadline, and polling continues until the deadline.
using System.Net;
using System.Text;
using System.Text.Json;
using GiggleGarden.Uploader.Publishing;

namespace BroadcastContentAutomation.Tests;

public class MetaGraphTests
{
    private sealed class CannedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public CannedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(_respond(request));
    }

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-metagraph-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string ReadLog(string logDir)
    {
        var logFile = Directory.GetFiles(logDir, "upload-*.log").Single();
        return File.ReadAllText(logFile);
    }

    [Fact]
    public async Task MediaExists_TransportFailure_LogsReasonAndReturnsUnknown()
    {
        // The request never reaches Meta at all: the result must still be
        // Unknown (never publish blind), but the log must now name the
        // transport failure instead of collapsing it silently.
        var dir = TempDir("lookup");
        var logDir = Path.Combine(dir, "logs");
        try
        {
            var logger = new GiggleGarden.Uploader.Logger(logDir);
            var handler = new CannedHandler(_ => throw new HttpRequestException("Connection reset by peer"));
            using var http = new HttpClient(handler);
            var task = ReflectionHelper.Invoke<Task<MediaLookup>>(ReflectionHelper.Uploader, "MediaExistsAsync",
                http, "https://graph.facebook.com/v21.0", "123456789", "test-token", CancellationToken.None, logger);
            var result = await task;

            Assert.Equal(MediaLookup.Unknown, result);
            var text = ReadLog(logDir);
            Assert.Contains("media-exists check failed for 123456789", text);
            Assert.Contains("HttpRequestException", text);
            Assert.Contains("Connection reset by peer", text);
            Assert.Contains("treating as Unknown", text);
            Assert.Contains("will retry not re-publish", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task WaitForStatus_PollFailure_LogsAttemptAndContinues()
    {
        // L35: polls 1–2 fail (transport), poll 3 succeeds. The log must
        // carry two Warn lines with attempt numbers, and the call must
        // return the final status instead of throwing on the first failure.
        // (The poll loop waits 5s, then 7.5s, then 11.25s between polls,
        // so this test takes ~24s.)
        var dir = TempDir("wait-status");
        var logDir = Path.Combine(dir, "logs");
        try
        {
            var logger = new GiggleGarden.Uploader.Logger(logDir);
            var calls = 0;
            var handler = new CannedHandler(_ =>
            {
                calls++;
                if (calls <= 2) throw new HttpRequestException("Connection reset by peer");
                return JsonResponse(HttpStatusCode.OK, """{"status_code":"FINISHED","status":"done"}""");
            });
            using var http = new HttpClient(handler);
            Func<JsonElement, (bool Done, bool Failed, string Detail)> read = root =>
            {
                var code = root.TryGetProperty("status_code", out var sc) ? sc.GetString() ?? "" : "";
                var detail = root.TryGetProperty("status", out var st) ? st.GetString() ?? code : code;
                return (code == "FINISHED", code is "ERROR" or "EXPIRED", detail);
            };
            var task = ReflectionHelper.Invoke<Task<string>>(ReflectionHelper.Uploader, "WaitForStatusAsync",
                http, "https://graph.facebook.com/v21.0/123?fields=status_code,status", read, 120, logger,
                "instagram", CancellationToken.None);
            var detail = await task;

            Assert.Equal("done", detail);
            var text = ReadLog(logDir);
            Assert.Contains("status poll failed (attempt 1, last status unknown)", text);
            Assert.Contains("status poll failed (attempt 2, last status unknown)", text);
            Assert.Contains("HttpRequestException", text);
            Assert.Contains("retrying until", text);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Fix #6 (b): every Instagram container must carry the AI disclosure
    // field, or the Reel/Story publishes without the AI info label.
    // MetaGraph is internal, so the tests reach the helper via reflection
    // (same pattern as the MediaExists/WaitForStatus tests above).
    [Fact]
    public void InstagramContainerFields_Reels_SendsIsAiGenerated()
    {
        var fields = ReflectionHelper.Invoke<List<KeyValuePair<string, string>>>(
                ReflectionHelper.Uploader, "InstagramContainerFields", "REELS", "caption text", true, "tok", null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("REELS", fields["media_type"]);
        Assert.Equal("resumable", fields["upload_type"]);
        Assert.Equal("true", fields["is_ai_generated"]);
        Assert.Equal("caption text", fields["caption"]);
        Assert.Equal("true", fields["share_to_feed"]);
        Assert.Equal("tok", fields["access_token"]);
    }

    [Fact]
    public void InstagramContainerFields_Stories_SendsIsAiGeneratedWithoutCaption()
    {
        var fields = ReflectionHelper.Invoke<List<KeyValuePair<string, string>>>(
                ReflectionHelper.Uploader, "InstagramContainerFields", "STORIES", null, null, "tok", null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("STORIES", fields["media_type"]);
        Assert.Equal("true", fields["is_ai_generated"]);
        Assert.False(fields.ContainsKey("caption"));
        Assert.False(fields.ContainsKey("share_to_feed"));
    }

    // Star-thumbnail rule (Rishi 2026-11-28): the Reel's cover must be
    // the clean star photo, and the Short's frame 0 IS that photo — so
    // the container pins the cover to frame 0 (thumb_offset=0) instead
    // of relying on the default. cover_url (Fix 6, R2-hosted designed
    // thumb) replaces the offset when the caller has one — see the
    // WithCoverUrl test below.
    [Fact]
    public void InstagramContainerFields_Reels_SendsThumbOffsetZero()
    {
        var fields = ReflectionHelper.Invoke<List<KeyValuePair<string, string>>>(
                ReflectionHelper.Uploader, "InstagramContainerFields", "REELS", "caption text", true, "tok", null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("0", fields["thumb_offset"]);
    }

    [Fact]
    public void InstagramContainerFields_Stories_SendsNoThumbOffset()
    {
        var fields = ReflectionHelper.Invoke<List<KeyValuePair<string, string>>>(
                ReflectionHelper.Uploader, "InstagramContainerFields", "STORIES", null, null, "tok", null)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.False(fields.ContainsKey("thumb_offset"));
    }

    // Fix 6 (Rishi 2026-12-01): when the uploader has a public URL for
    // the designed vertical thumb (hosted on R2), the Reel container
    // carries cover_url — and cover_url REPLACES thumb_offset (the two
    // are alternative cover mechanisms), so the frame-0 pin must not
    // stack on top of it.
    [Fact]
    public void InstagramContainerFields_Reels_WithCoverUrl_SendsCoverUrlNotThumbOffset()
    {
        var fields = ReflectionHelper.Invoke<List<KeyValuePair<string, string>>>(
                ReflectionHelper.Uploader, "InstagramContainerFields", "REELS", "caption text", true, "tok",
                "https://pub-abc123.r2.dev/covers/slug-en-short.thumb.jpg")
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal("https://pub-abc123.r2.dev/covers/slug-en-short.thumb.jpg", fields["cover_url"]);
        Assert.False(fields.ContainsKey("thumb_offset"));
        Assert.Equal("true", fields["is_ai_generated"]);
    }

    // cover_url is a REELS-only field: a Story container never carries
    // it, even when the caller passes one.
    [Fact]
    public void InstagramContainerFields_Stories_WithCoverUrl_IgnoresIt()
    {
        var fields = ReflectionHelper.Invoke<List<KeyValuePair<string, string>>>(
                ReflectionHelper.Uploader, "InstagramContainerFields", "STORIES", null, null, "tok",
                "https://pub-abc123.r2.dev/covers/slug-en-short.thumb.jpg")
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.False(fields.ContainsKey("cover_url"));
        Assert.False(fields.ContainsKey("thumb_offset"));
    }
}
