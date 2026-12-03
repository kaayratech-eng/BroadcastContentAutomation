using System.Net.Http.Headers;
using System.Text.Json;
using GiggleGarden.Shared;

namespace GiggleGarden.Uploader.Publishing;

// Shared Meta Graph plumbing for Instagram Reels and Facebook Reels.
//
// Both use the same two-part shape: create a container/session on graph.facebook.com,
// then POST the raw bytes to rupload.facebook.com. That binary path is why neither
// platform needs a publicly reachable file URL — the older `video_url` parameter,
// which does, is not used here.
static class MetaGraph
{
    public const long MaxReelBytes = 1024L * 1024 * 1024;   // 1 GB, both surfaces
    private const long LargeUploadWarningBytes = 30L * 1024 * 1024;

    public sealed record GraphError(int Code, int SubCode, string Message, bool Permanent);

    public static HttpClient CreateClient(Logger log, string tag) =>
        new(new RetryHandler(log: m => log.Info($"  [{tag}] {m}")))
        {
            Timeout = TimeSpan.FromMinutes(30),
        };

    public static async Task<JsonDocument> PostFormAsync(
        HttpClient http, string url, IEnumerable<KeyValuePair<string, string>> fields, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(fields);
        var resp = await http.PostAsync(url, content, ct);
        return await ReadAsync(resp, ct);
    }

    // Fix #6 (b) Meta AI disclosure: every Instagram container (Reel or
    // Story) carries is_ai_generated=true, so Meta applies the AI info
    // label. Meta added the field to the Content Publishing API on 2026-06-22
    // ("set is_ai_generated to true when creating a media container"); it
    // applies to all Graph versions, and was verified live on v21.0 on
    // 2026-11-28 (container creation accepted the field, nothing published).
    // The channel's videos need it: photorealistic FLUX stills plus a
    // realistic AI voiceover. Stories take no caption and no share_to_feed.
    //
    // coverUrl is the designed vertical thumb's PUBLIC URL (Fix 6, Rishi
    // 2026-12-01): when the caller has one (the uploader hosts the thumb
    // on R2), the Reel's cover is that image; otherwise the container pins
    // the cover to frame 0 (thumb_offset=0) instead of relying on the
    // default. The two are alternative cover mechanisms, so cover_url
    // REPLACES the offset rather than stacking on it. STORIES take neither.
    public static List<KeyValuePair<string, string>> InstagramContainerFields(
        string mediaType, string? caption, bool? shareToFeed, string accessToken, string? coverUrl = null)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("media_type", mediaType),
            new("upload_type", "resumable"),
            new("is_ai_generated", "true"),
        };
        // Star-thumbnail rule (Rishi 2026-11-28): the Reel's cover must be
        // the clean star photo. The Short's frame 0 IS that photo (the
        // start-frame rule guarantees it), so pin the cover to frame 0
        // explicitly instead of relying on the default. cover_url would
        // also work but needs a PUBLIC image URL — the uploader has one
        // only when R2 is configured (InstagramPublisher uploads the
        // designed thumb there); without R2, thumb_offset needs no
        // hosting. (STORIES take no thumb_offset; their cover is the
        // video's first frame too.)
        if (string.Equals(mediaType, "REELS", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(coverUrl))
                fields.Add(new("cover_url", coverUrl));
            else
                fields.Add(new("thumb_offset", "0"));
        }
        if (caption is not null)
            fields.Add(new("caption", caption));
        if (shareToFeed is not null)
            fields.Add(new("share_to_feed", shareToFeed.Value ? "true" : "false"));
        fields.Add(new("access_token", accessToken));
        return fields;
    }

    public static async Task<JsonDocument> GetAsync(HttpClient http, string url, CancellationToken ct)
    {
        var resp = await http.GetAsync(url, ct);
        return await ReadAsync(resp, ct);
    }

    public static async Task<JsonDocument> PostMultipartAsync(
        HttpClient http, string url, MultipartFormDataContent content, CancellationToken ct)
    {
        var resp = await http.PostAsync(url, content, ct);
        return await ReadAsync(resp, ct);
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        var body = await resp.Content.ReadAsStringAsync(ct);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch (JsonException)
        {
            throw new MetaGraphException(new GraphError((int)resp.StatusCode, 0,
                $"Non-JSON response ({(int)resp.StatusCode}): {Text.Tail(body, 300)}", Permanent: false));
        }

        if (doc.RootElement.TryGetProperty("error", out var error))
        {
            var parsed = ParseError(error);
            doc.Dispose();
            throw new MetaGraphException(parsed);
        }

        if (!resp.IsSuccessStatusCode)
        {
            // Meta answers a transcode that fell over with a bare 400 carrying
            // debug_info.type = ProcessingFailedError and no `error` object, and it
            // self-reports as retriable:false. Empirically that is wrong: the same
            // encoder settings that fail one minute upload cleanly the next. Treating
            // it as permanent abandoned a perfectly valid render after one attempt,
            // so it is retried like any other transient fault.
            var processingFailed = body.Contains("ProcessingFailedError", StringComparison.Ordinal);

            doc.Dispose();
            throw new MetaGraphException(new GraphError((int)resp.StatusCode, 0,
                $"HTTP {(int)resp.StatusCode}: {Text.Tail(body, 300)}",
                Permanent: !processingFailed && (int)resp.StatusCode is >= 400 and < 500 and not 429));
        }

        return doc;
    }

    public static string RequireString(JsonElement root, string property)
    {
        if (root.TryGetProperty(property, out var value) && value.GetString() is { Length: > 0 } text)
            return text;

        throw new MetaGraphException(new GraphError(0, 0,
            $"Response did not include '{property}'.", Permanent: false));
    }

    private static GraphError ParseError(JsonElement error)
    {
        var code = error.TryGetProperty("code", out var c) ? c.GetInt32() : 0;
        var sub = error.TryGetProperty("error_subcode", out var s) ? s.GetInt32() : 0;
        var message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        if (error.TryGetProperty("error_user_msg", out var um) && um.GetString() is { Length: > 0 } userMessage)
            message = $"{message} — {userMessage}";

        // 4 / 17 / 32 / 613 are rate limits; 1 and 2 are transient platform faults.
        // 190 (bad token) and 100 (bad parameter) will never succeed on retry.
        //
        // Code -1 is Meta's catch-all ("Create media fail, please try to re-create
        // media", subcodes 2207001/2207032 for container creation). It is NOT a
        // permanent rejection: Meta's own guidance for it is to create a new
        // container and retry, and the message says so itself. Treating it as
        // permanent abandoned video #2's Instagram Story after a single attempt.
        var transient = code is -1 or 1 or 2 or 4 or 17 or 32 or 341 or 613;
        return new GraphError(code, sub, message, Permanent: !transient);
    }

    // Meta's resumable protocol, as the server actually enforces it (verified
    // live 2026-11-13): a POST must span from its `offset` to the END of the
    // file. A shorter "chunk" is answered 206 PartialRequestError and its
    // bytes are DISCARDED — the server's accepted offset stays 0, so a later
    // chunk at a higher offset is rejected 412 OffsetInvalidError ("Maximum
    // accepted offset: 0"). Sending the file in fixed 4 MB chunks therefore
    // can never complete. The working shape is: POST the REMAINDER
    // [offset, EOF) in one stream; if that stream stalls or breaks, ask the
    // server where it got to (a POST at an overshoot offset is rejected 412
    // and the message names the maximum accepted offset), then re-POST the
    // shorter remainder from there. Each attempt is a fresh connection, so a
    // stalled stream costs one retry, not the whole file.
    public static async Task UploadBinaryAsync(
        HttpClient http, string uploadUrl, string accessToken, string filePath, CancellationToken ct,
        Action<string>? log = null)
    {
        var info = new FileInfo(filePath);
        if (info.Length > MaxReelBytes)
            throw new MetaGraphException(new GraphError(0, 0,
                $"File is {Text.Bytes(info.Length)}; Meta's limit is {Text.Bytes(MaxReelBytes)}.", Permanent: true));

        var total = info.Length;
        long offset = 0;

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var remaining = total - offset;
            try
            {
                await using var stream = File.OpenRead(filePath);
                stream.Seek(offset, SeekOrigin.Begin);
                using var content = new StreamContent(stream);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Headers.ContentLength = remaining;

                using var request = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = content };
                request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {accessToken}");
                request.Headers.TryAddWithoutValidation("offset", offset.ToString());
                request.Headers.TryAddWithoutValidation("file_size", total.ToString());

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(TimeSpan.FromMinutes(10));

                var resp = await http.SendAsync(request, attemptCts.Token);
                using var doc = await ReadAsync(resp, attemptCts.Token);

                if (doc.RootElement.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.False)
                    throw new MetaGraphException(new GraphError(0, 0, "Upload reported success=false.", Permanent: false));

                log?.Invoke($"  uploaded {Text.Bytes(total)} (offset {Text.Bytes(offset)} -> done)");
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or MetaGraphException)
            {
                // The stream broke before the server had the whole remainder.
                // Ask the server how much it kept, then resume from there.
                var probed = await ProbeAcceptedOffsetAsync(http, uploadUrl, accessToken, total, ct, log);
                if (probed.HasValue)
                {
                    if (probed.Value >= total)
                    {
                        log?.Invoke("  server already holds the whole file; treating the upload as done.");
                        return;
                    }
                    if (probed.Value > offset)
                    {
                        log?.Invoke($"  attempt {attempt} stalled ({ex.Message}); server kept {Text.Bytes(probed.Value)}, resuming from there.");
                        offset = probed.Value;
                        continue;
                    }
                }
                log?.Invoke($"  attempt {attempt} failed ({ex.Message}); retrying the remainder from {Text.Bytes(offset)}.");
                if (attempt < 5)
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }

        // A server that accepted 0 bytes across all 5 attempts points at the
        // transport/auth path, not the file: the rupload endpoint, the token, or
        // the egress proxy — the file itself never reached Meta. Say so plainly
        // (with the endpoint host, never the token) instead of letting the next
        // reader chase a codec problem. Video #2's Instagram Reel died exactly
        // this way ("server holds 0 B of 26.66 MB").
        var zeroBytesNote = offset == 0
            ? $" The server accepted 0 bytes — this points at the transport/auth path " +
              $"(rupload endpoint {UploadHost(uploadUrl)}, token, egress proxy), not the file itself."
            : "";
        throw new MetaGraphException(new GraphError(0, 0,
            $"Upload did not complete after 5 attempts (server holds {Text.Bytes(offset)} of {Text.Bytes(total)}).{zeroBytesNote}", Permanent: false));
    }

    private static string UploadHost(string uploadUrl) =>
        Uri.TryCreate(uploadUrl, UriKind.Absolute, out var uri) ? uri.Host : uploadUrl;

    // A previous run recorded this media id (media_publish succeeded) but died
    // before the sidecar was saved. A GET that returns the media means the post
    // is live — reuse it instead of publishing a duplicate. Mirrors
    // YouTubePublisher's tri-state lookup: Found = reuse it, NotFound = it was
    // deleted (publish fresh), Unknown = the check itself failed (retry later,
    // never publish blind — a second live Reel is worse than a delayed one).
    // Only a Graph "object does not exist" (error 100) or a bare HTTP 404
    // counts as NotFound; a transient 500, rate limit, bad token, or transport
    // failure is Unknown. The old bool version collapsed all failures to
    // "not found", so a transient 500 on the verification GET caused a
    // duplicate publish.
    public static async Task<MediaLookup> MediaExistsAsync(
        HttpClient http, string baseUrl, string mediaId, string accessToken, CancellationToken ct, Logger? log = null)
    {
        try
        {
            using var doc = await GetAsync(http,
                $"{baseUrl}/{Uri.EscapeDataString(mediaId)}?fields=id&access_token={Uri.EscapeDataString(accessToken)}", ct);
            return doc.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 }
                ? MediaLookup.Found
                : MediaLookup.NotFound;
        }
        catch (MetaGraphException ex) when (ex.Error.Code is 100 or 404)
        {
            return MediaLookup.NotFound;
        }
        catch (Exception ex)
        {
            // L31: a transient 500, a bad token, and a transport failure
            // used to collapse to Unknown with no log, so the caller could
            // only record "could not verify … not re-publishing blind".
            // Name the cause; the Unknown result (retry, never re-publish
            // blind) is unchanged.
            log?.Warn($"  [meta] media-exists check failed for {mediaId}: {ex.GetType().Name}: {ex.Message}; treating as Unknown, will retry not re-publish");
            return MediaLookup.Unknown;
        }
    }

    // Ask the rupload endpoint how much of the file it already holds: a POST
    // whose offset overshoots what the server has is rejected 412, and the
    // error message names the maximum accepted offset. A 1-byte body keeps
    // the probe cheap; the server validates the offset before reading it.
    private static async Task<long?> ProbeAcceptedOffsetAsync(
        HttpClient http, string uploadUrl, string accessToken, long total, CancellationToken ct,
        Action<string>? log = null)
    {
        try
        {
            using var content = new ByteArrayContent(new byte[] { 0 });
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = 1;

            using var request = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = content };
            request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {accessToken}");
            request.Headers.TryAddWithoutValidation("offset", total.ToString());
            request.Headers.TryAddWithoutValidation("file_size", total.ToString());

            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromMinutes(2));

            var resp = await http.SendAsync(request, probeCts.Token);
            var body = await resp.Content.ReadAsStringAsync(probeCts.Token);
            var m = System.Text.RegularExpressions.Regex.Match(body, @"Maximum accepted offset: (\d+)");
            if (m.Success && long.TryParse(m.Groups[1].Value, out var accepted))
                return accepted;
            if (resp.IsSuccessStatusCode)
                return total;
            return null;
        }
        catch (Exception ex)
        {
            // L31: same collapse as MediaExistsAsync — a failed probe used
            // to return null with no record of why.
            log?.Invoke($"  [meta] offset probe failed: {ex.GetType().Name}: {ex.Message}; continuing without a probe result");
            return null;
        }
    }

    // Both surfaces process asynchronously; publishing before the transcode finishes
    // fails with a misleading "media not ready" error.
    public static async Task<string> WaitForStatusAsync(
        HttpClient http, string statusUrl, Func<JsonElement, (bool Done, bool Failed, string Detail)> read,
        int timeoutSeconds, Logger log, string tag, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        var delay = TimeSpan.FromSeconds(5);
        var lastDetail = "unknown";
        var attempt = 0;

        while (DateTimeOffset.UtcNow < deadline)
        {
            attempt++;
            await Task.Delay(delay, ct);
            delay = TimeSpan.FromSeconds(Math.Min(20, delay.TotalSeconds * 1.5));

            // L35: a poll that throws on attempt 1 vs attempt 20 used to be
            // indistinguishable — the exception propagated with no line for
            // the failed poll at all. Log the attempt + last status and
            // keep polling until the deadline instead.
            JsonDocument doc;
            try
            {
                doc = await GetAsync(http, statusUrl, ct);
            }
            catch (Exception ex)
            {
                log.Warn($"  [{tag}] status poll failed (attempt {attempt}, last status {lastDetail}): {ex.GetType().Name}: {ex.Message}; retrying until {deadline:HH:mm:ss}");
                continue;
            }

            using (doc)
            {
                var (done, failed, detail) = read(doc.RootElement);
                lastDetail = detail;

                if (done) return detail;
                // Processing failures (transcode ERROR/EXPIRED) are retryable, consistent
                // with ReadAsync above, which deliberately treats an HTTP 400 carrying
                // ProcessingFailedError as retryable because Meta's self-reported
                // retriable:false is empirically wrong. The same underlying transcode
                // blip must not be retried or abandoned depending on which call
                // happens to surface it — a fresh attempt creates a fresh container,
                // which is exactly what Meta prescribes for these failures.
                if (failed) throw new MetaGraphException(new GraphError(0, 0, $"Processing failed: {detail}", Permanent: false));

                log.Info($"  [{tag}] processing… {detail}");
            }
        }

        throw new MetaGraphException(new GraphError(0, 0,
            $"Still processing after {timeoutSeconds}s (last status: {lastDetail}).", Permanent: false));
    }
}

sealed class MetaGraphException(MetaGraph.GraphError error) : Exception(error.Message)
{
    public MetaGraph.GraphError Error { get; } = error;
}

// Tri-state result of a prior-media lookup (mirrors YouTubePublisher's
// VideoLookup): Found = the recorded post is live, reuse it; NotFound = it
// was deleted, a fresh publish is safe; Unknown = the check itself failed,
// retry later and never publish blind.
public enum MediaLookup { Found, NotFound, Unknown }
