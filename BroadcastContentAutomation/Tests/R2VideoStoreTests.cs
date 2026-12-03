// Cloudflare R2 stable hosting for Threads (Rishi 2026-11-29): the
// uploader uploads each Short to R2 (S3-compatible PUT with AWS SigV4
// signing — no AWS SDK dependency) and hands Threads the stable public
// URL. Tests use a canned HttpClient — no live R2 calls. The SigV4
// signature is pinned to a known-answer value computed independently
// with Python's hmac/hashlib for a fixed PUT, so a drift in the
// canonical request or the HMAC chain fails loudly.
using System.Net;
using System.Reflection;
using System.Text;
using GiggleGarden.Shared;

namespace BroadcastContentAutomation.Tests;

public class R2VideoStoreTests
{
    private sealed class CannedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<HttpRequestMessage> Requests { get; } = [];
        public CannedHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_respond(request));
        }
    }

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-r2-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static HttpResponseMessage Ok(string body = "{}") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static void Set(Type type, object instance, string name, object? value)
    {
        var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException($"{type.Name}.{name}");
        prop.SetValue(instance, value);
    }

    private static object MakeR2Config(bool enabled = true)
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

    private static object MakeStore(object r2Cfg, string logDir)
    {
        var asm = ReflectionHelper.Uploader;
        var type = ReflectionHelper.FindType(asm, "R2VideoStore");
        var logger = new GiggleGarden.Uploader.Logger(logDir);
        return Activator.CreateInstance(type, r2Cfg, logger)!;
    }

    private static bool IsConfigured(object store)
    {
        var prop = store.GetType().GetProperty("IsConfigured", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMemberException("R2VideoStore.IsConfigured");
        return (bool)prop.GetValue(store)!;
    }

    private static string KeyFor(object store, string videoPath)
    {
        var method = store.GetType().GetMethod("KeyFor", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException("R2VideoStore.KeyFor");
        return (string)method.Invoke(null, [videoPath])!;
    }

    private static string PublicUrlFor(object store, string key)
    {
        var method = store.GetType().GetMethod("PublicUrlFor", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException("R2VideoStore.PublicUrlFor");
        return (string)method.Invoke(store, [key])!;
    }

    // Blocking calls, kept out of the [Fact] bodies so the xUnit1031
    // analyzer stays quiet (same pattern as ThreadsPublisherTests).
    private static (string? Url, string? Key, string? Error) Upload(object store, HttpClient http, string videoPath)
    {
        var method = store.GetType().GetMethod("UploadAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException("R2VideoStore.UploadAsync");
        var task = (Task)method.Invoke(store, [http, videoPath, CancellationToken.None])!;
        task.GetAwaiter().GetResult();
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var t = result.GetType();
        return (
            (string?)t.GetProperty("Url")!.GetValue(result),
            (string?)t.GetProperty("Key")!.GetValue(result),
            (string?)t.GetProperty("Error")!.GetValue(result));
    }

    private static bool Delete(object store, HttpClient http, string key)
    {
        var method = store.GetType().GetMethod("DeleteAsync", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new MissingMethodException("R2VideoStore.DeleteAsync");
        var task = (Task<bool>)method.Invoke(store, [http, key, CancellationToken.None])!;
        return task.GetAwaiter().GetResult();
    }

    [Fact]
    public void S3Signer_KnownAnswer_MatchesIndependentPythonComputation()
    {
        // Fixed PUT, fixed timestamp, fixed keys. The expected signature
        // was computed independently with Python's hmac/hashlib (not by
        // this code), so this test pins the canonical request, the scope,
        // and the HMAC chain end to end.
        var asm = ReflectionHelper.Uploader;
        var signer = ReflectionHelper.FindType(asm, "S3Signer");
        var sign = signer.GetMethod("SignRequest", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException("S3Signer.SignRequest");
        using var request = new HttpRequestMessage(HttpMethod.Put,
            "https://testaccount123.r2.cloudflarestorage.com/test-bucket/threads/test-short.mp4");
        const string payloadHash = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824"; // SHA-256("hello")
        var timestamp = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        sign.Invoke(null, [request, "AKIDEXAMPLE", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY", "auto", payloadHash, timestamp]);

        Assert.Equal("20261129T120000Z", request.Headers.GetValues("x-amz-date").Single());
        Assert.Equal(payloadHash, request.Headers.GetValues("x-amz-content-sha256").Single());
        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20261129/auto/s3/aws4_request, " +
            "SignedHeaders=host;x-amz-content-sha256;x-amz-date, " +
            "Signature=2b96dc505a464995a4548ad7795831d1940856f92d1d5217ecb91c70065afa67",
            request.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public void S3Signer_DeterministicAndSecretSensitive()
    {
        // Same inputs -> same signature; a different secret -> a different
        // signature (proves the secret is actually in the HMAC chain).
        var asm = ReflectionHelper.Uploader;
        var signer = ReflectionHelper.FindType(asm, "S3Signer");
        var sign = signer.GetMethod("SignRequest", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException("S3Signer.SignRequest");
        var timestamp = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        const string payloadHash = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";

        string SignWith(string secret)
        {
            using var req = new HttpRequestMessage(HttpMethod.Put,
                "https://testaccount123.r2.cloudflarestorage.com/test-bucket/threads/test-short.mp4");
            sign.Invoke(null, [req, "AKIDEXAMPLE", secret, "auto", payloadHash, timestamp]);
            return req.Headers.GetValues("Authorization").Single();
        }

        Assert.Equal(SignWith("wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY"), SignWith("wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY"));
        Assert.NotEqual(
            SignWith("wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY"),
            SignWith("a-different-secret"));
    }

    [Fact]
    public void IsConfigured_AllFieldsPresent_True()
    {
        var dir = TempDir("cfg-ok");
        try
        {
            Assert.True(IsConfigured(MakeStore(MakeR2Config(enabled: true), dir)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void IsConfigured_DisabledOrMissingField_False()
    {
        var dir = TempDir("cfg-no");
        try
        {
            Assert.False(IsConfigured(MakeStore(MakeR2Config(enabled: false), dir)));

            var asm = ReflectionHelper.Uploader;
            var type = ReflectionHelper.FindType(asm, "R2Config");
            foreach (var field in new[] { "AccountId", "BucketName", "PublicUrlBase", "AccessKeyId", "SecretAccessKey" })
            {
                var cfg = Activator.CreateInstance(type)!;
                Set(type, cfg, "Enabled", true);
                Set(type, cfg, "AccountId", "testaccount123");
                Set(type, cfg, "BucketName", "test-bucket");
                Set(type, cfg, "PublicUrlBase", "https://pub-test123.r2.dev");
                Set(type, cfg, "AccessKeyId", "AKIDEXAMPLE");
                Set(type, cfg, "SecretAccessKey", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY");
                Set(type, cfg, field, "");
                Assert.False(IsConfigured(MakeStore(cfg, dir)), $"IsConfigured should be false when {field} is empty");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void KeyForAndPublicUrlFor_Shape()
    {
        var dir = TempDir("url");
        try
        {
            var store = MakeStore(MakeR2Config(), dir);
            Assert.Equal("threads/slug-en-short.mp4", KeyFor(store, "/some/dir/slug-en-short.mp4"));
            Assert.Equal("https://pub-test123.r2.dev/threads/slug-en-short.mp4",
                PublicUrlFor(store, "threads/slug-en-short.mp4"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UploadAsync_Success_PutsFileAndReturnsPublicUrl()
    {
        var dir = TempDir("up-ok");
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            File.WriteAllText(videoPath, "hello");
            var store = MakeStore(MakeR2Config(), dir);

            CannedHandler? handler = null;
            handler = new CannedHandler(req =>
            {
                Assert.Equal(HttpMethod.Put, req.Method);
                Assert.Equal("https://testaccount123.r2.cloudflarestorage.com/test-bucket/threads/slug-en-short.mp4",
                    req.RequestUri!.ToString());
                Assert.Equal("video/mp4", req.Content!.Headers.ContentType!.MediaType);
                // The payload hash is SHA-256("hello") — the signer hashed
                // the file before upload.
                Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824",
                    req.Headers.GetValues("x-amz-content-sha256").Single());
                var auth = req.Headers.GetValues("Authorization").Single();
                Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/", auth);
                Assert.Contains("SignedHeaders=host;x-amz-content-sha256;x-amz-date", auth);
                return Ok();
            });
            using var http = new HttpClient(handler);
            var (url, key, error) = Upload(store, http, videoPath);

            Assert.Null(error);
            Assert.Equal("threads/slug-en-short.mp4", key);
            Assert.Equal("https://pub-test123.r2.dev/threads/slug-en-short.mp4", url);
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UploadAsync_HttpFailure_ReturnsErrorWithoutThrowing()
    {
        var dir = TempDir("up-fail");
        try
        {
            var videoPath = Path.Combine(dir, "slug-en-short.mp4");
            File.WriteAllText(videoPath, "hello");
            var store = MakeStore(MakeR2Config(), dir);
            var handler = new CannedHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("{\"error\":\"forbidden\"}", Encoding.UTF8, "application/json"),
            });
            using var http = new HttpClient(handler);
            var (url, key, error) = Upload(store, http, videoPath);

            Assert.Null(url);
            Assert.Null(key);
            Assert.NotNull(error);
            Assert.Contains("403", error);
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DeleteAsync_Success_DeletesObject()
    {
        var dir = TempDir("del-ok");
        try
        {
            var store = MakeStore(MakeR2Config(), dir);
            var handler = new CannedHandler(req =>
            {
                Assert.Equal(HttpMethod.Delete, req.Method);
                Assert.Equal("https://testaccount123.r2.cloudflarestorage.com/test-bucket/threads/slug-en-short.mp4",
                    req.RequestUri!.ToString());
                // Empty payload hash for a DELETE (SHA-256 of the empty
                // string; S3Signer.EmptyPayloadHash — internal, so the
                // literal is asserted here).
                Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
                    req.Headers.GetValues("x-amz-content-sha256").Single());
                Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/",
                    req.Headers.GetValues("Authorization").Single());
                return Ok();
            });
            using var http = new HttpClient(handler);
            Assert.True(Delete(store, http, "threads/slug-en-short.mp4"));
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void DeleteAsync_HttpFailure_ReturnsFalseWithoutThrowing()
    {
        var dir = TempDir("del-fail");
        try
        {
            var store = MakeStore(MakeR2Config(), dir);
            var handler = new CannedHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            using var http = new HttpClient(handler);
            Assert.False(Delete(store, http, "threads/slug-en-short.mp4"));
            Assert.Single(handler.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
