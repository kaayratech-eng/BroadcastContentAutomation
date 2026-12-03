// Fix #1 + Fix #3 tests (2026-12-01).
//
// Fix #1: the profile's BaseTags are re-applied at sidecar-write time
// (TagsWithBaseTags) so the expert panel's hand-edits to script.json
// cannot strip the brand tags from the published tags; --check-quality
// resolves the job's stored topic (ResolveJobTopic) instead of passing
// topic: null; the Short sidecar carries a Threads caption override.
// Fix #3: WithCanonicalHashtags cuts caption text at a sentence/clause
// boundary and drops hashtags from the end (least specific last) rather
// than truncating a word.
//
// Program.cs local functions are reached via ReflectionHelper (same
// pattern as HashtagTests / TagTests); the RunAssembleAsync wiring that
// needs a full job + render is pinned by source, like the existing
// RunAssemble_ThumbnailFallbackFailureLogsJob test.
namespace BroadcastContentAutomation.Tests;

public class SidecarTagsTests
{
    private static List<string> TagsWithBaseTags(object profile, IEnumerable<string> scriptTags) =>
        ReflectionHelper.Invoke<List<string>>(ReflectionHelper.VideoGen, "TagsWithBaseTags", profile, scriptTags);

    private static string? ResolveJobTopic(string workDir, VideoScript script) =>
        ReflectionHelper.Invoke<string?>(ReflectionHelper.VideoGen, "ResolveJobTopic", workDir, script);

    private static string WithCanonicalHashtags(string caption, IReadOnlyList<string> canonical, int maxHashtags, int maxLength) =>
        ReflectionHelper.Invoke<string>(ReflectionHelper.VideoGen, "WithCanonicalHashtags", caption, canonical, maxHashtags, maxLength);

    private static string? CutCaptionAtBoundary(string text, int room) =>
        ReflectionHelper.Invoke<string?>(ReflectionHelper.VideoGen, "CutCaptionAtBoundary", text, room);

    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-sidecar-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // --- TagsWithBaseTags ---

    [Fact]
    public void TagsWithBaseTags_StrippedScriptTags_BaseTagsRestoredFirst()
    {
        // The panel hand-edited script.json and stripped every brand tag;
        // the sidecar tags must still open with the profile's BaseTags.
        var tags = TagsWithBaseTags(ReflectionHelper.TrendlineNowProfile(),
            ["selena gomez", "wondermind", "lawsuit"]);
        Assert.Equal(["spotlight now", "bollywood", "hollywood", "celebrity news",
            "selena gomez", "wondermind", "lawsuit"], tags);
    }

    [Fact]
    public void TagsWithBaseTags_DuplicateBrandTag_KeptOnce()
    {
        // "Spotlight Now" in the script tags must not duplicate the base tag.
        var tags = TagsWithBaseTags(ReflectionHelper.TrendlineNowProfile(),
            ["Spotlight Now", "selena gomez"]);
        Assert.Single(tags, "spotlight now");
        Assert.Equal("spotlight now", tags[0]);
    }

    [Fact]
    public void TagsWithBaseTags_NormalizesCaseWhitespace()
    {
        // Lowercase, trimmed, collapsed spaces — no CamelCase splitting
        // (a tag is already a search phrase, unlike NormalizeTag's input).
        var tags = TagsWithBaseTags(ReflectionHelper.TrendlineNowProfile(),
            ["  SELENA   Gomez ", "RockstarGames"]);
        Assert.Contains("selena gomez", tags);
        Assert.Contains("rockstargames", tags);
        Assert.DoesNotContain("RockstarGames", tags);
    }

    [Fact]
    public void TagsWithBaseTags_EmptyScriptTags_ReturnsBaseTagsOnly()
    {
        var tags = TagsWithBaseTags(ReflectionHelper.TrendlineNowProfile(), []);
        Assert.Equal(["spotlight now", "bollywood", "hollywood", "celebrity news"], tags);
    }

    // --- ResolveJobTopic ---

    [Fact]
    public void ResolveJobTopic_ShortFirstMarker_Wins()
    {
        var dir = TempDir("shortfirst");
        File.WriteAllText(Path.Combine(dir, "short-first"),
            "topic: Breaking: Star Announces Surprise Album\ncreated: 2026-12-01T00:00:00Z\n");
        File.WriteAllText(Path.Combine(dir, "picked-topic-background.txt"),
            "Background facts (Wikipedia) for the picked story \"Other Headline\":\ntext");
        var topic = ResolveJobTopic(dir, new VideoScript { Title = "Fallback Title" });
        Assert.Equal("Breaking: Star Announces Surprise Album", topic);
    }

    [Fact]
    public void ResolveJobTopic_PickedTopicBackground_ParsesQuotedHeadline()
    {
        var dir = TempDir("picked");
        File.WriteAllText(Path.Combine(dir, "picked-topic-background.txt"),
            "Background facts (Wikipedia) for the picked story \"Why The Rock's Ring Gesture in Houston Means More Than a Celebration\":\nThe People's Elbow is a wrestling move.");
        var topic = ResolveJobTopic(dir, new VideoScript { Title = "Fallback Title" });
        Assert.Equal("Why The Rock's Ring Gesture in Houston Means More Than a Celebration", topic);
    }

    [Fact]
    public void ResolveJobTopic_PickedTopicBackground_TrendItemLine_ParsesQuotedHeadline()
    {
        var dir = TempDir("trenditem");
        File.WriteAllText(Path.Combine(dir, "picked-topic-background.txt"),
            "Picked story (trend item): \"Selena Gomez Prevails as Wondermind Investor Lawsuit Is Dismissed\" (TheWrap, 2026-11-17 10:00 UTC) - https://example.com/x");
        var topic = ResolveJobTopic(dir, new VideoScript { Title = "Fallback Title" });
        Assert.Equal("Selena Gomez Prevails as Wondermind Investor Lawsuit Is Dismissed", topic);
    }

    [Fact]
    public void ResolveJobTopic_PrepLog_ParsesPickedStoryLine()
    {
        var dir = TempDir("preplog");
        File.WriteAllText(Path.Combine(dir, "prep.log"),
            "Workspace: /tmp/job\n" +
            "  [job] [trends] No verified Wikipedia background for the picked story \"Selena Gomez's $1.2M Wondermind fraud lawsuit dismissed — investors drop the case with prejudice\" — the script will be checked against the trend headlines only.\n");
        var topic = ResolveJobTopic(dir, new VideoScript { Title = "Fallback Title" });
        Assert.Equal("Selena Gomez's $1.2M Wondermind fraud lawsuit dismissed — investors drop the case with prejudice", topic);
    }

    [Fact]
    public void ResolveJobTopic_NoRecord_FallsBackToTitle()
    {
        var dir = TempDir("fallback");
        var topic = ResolveJobTopic(dir, new VideoScript { Title = "Selena Gomez's $1.2M Case Dropped — Her Show Returns Dec 8" });
        Assert.Equal("Selena Gomez's $1.2M Case Dropped — Her Show Returns Dec 8", topic);
    }

    [Fact]
    public void ResolveJobTopic_NoRecordNoTitle_ReturnsNull()
    {
        var dir = TempDir("none");
        var topic = ResolveJobTopic(dir, new VideoScript { Title = "" });
        Assert.Null(topic);
    }

    // --- WithCanonicalHashtags boundary cut (Fix #3) ---

    [Fact]
    public void CutCaptionAtBoundary_CommaBoundary_KeepsPunctuation()
    {
        Assert.Equal("Hello world,", CutCaptionAtBoundary("Hello world, this is a test.", 12));
    }

    [Fact]
    public void CutCaptionAtBoundary_SpaceBoundary_CutsAtWord()
    {
        Assert.Equal("Hello world", CutCaptionAtBoundary("Hello world this is a test.", 13));
    }

    [Fact]
    public void CutCaptionAtBoundary_EmDashBoundary_KeepsDash()
    {
        Assert.Equal("one—", CutCaptionAtBoundary("one—two three", 6));
    }

    [Fact]
    public void CutCaptionAtBoundary_NoBoundary_ReturnsNull()
    {
        Assert.Null(CutCaptionAtBoundary("abcdefghij", 5));
    }

    [Fact]
    public void WithCanonicalHashtags_LongCaption_CutsAtWordBoundaryNotMidWord()
    {
        // Room forces a cut; the old Text.Fit cut "celebrated" mid-word.
        const string caption = "The verdict shocked everyone today and the fans celebrated all night long with music and dancing in the streets";
        var canonical = new List<string> { "#SpotlightNow", "#SelenaGomez", "#News" };
        var rebuilt = WithCanonicalHashtags(caption, canonical, maxHashtags: 3, maxLength: 100);
        Assert.True(rebuilt.Length <= 100, $"rebuilt caption is {rebuilt.Length} chars");
        Assert.EndsWith("#SpotlightNow #SelenaGomez #News", rebuilt);
        var textPart = rebuilt[..rebuilt.IndexOf(" #SpotlightNow", StringComparison.Ordinal)];
        Assert.True(caption.StartsWith(textPart, StringComparison.Ordinal), "text part must be a prefix of the caption");
        Assert.True(textPart.Length == caption.Length ||
            caption[textPart.Length] is ' ' or '.' or '!' or '?' or ',' or ';' or '—',
            $"cut landed mid-word: text part ends '{textPart[^10..]}', next char in caption is '{caption[textPart.Length]}'");
    }

    [Fact]
    public void WithCanonicalHashtags_UnbrokenWord_DropsHashtagsFromEndInsteadOfTruncatingWord()
    {
        // One 60-char unbroken word, no boundary anywhere: hashtags drop
        // from the end (least specific last) until the word fits whole.
        var word = new string('x', 60);
        var canonical = new List<string> { "#SpotlightNow", "#SelenaGomez", "#News" };
        var rebuilt = WithCanonicalHashtags(word, canonical, maxHashtags: 3, maxLength: 80);
        Assert.True(rebuilt.Length <= 80, $"rebuilt caption is {rebuilt.Length} chars");
        Assert.StartsWith(word, rebuilt);
        Assert.Contains("#SpotlightNow", rebuilt);
        Assert.DoesNotContain("#SelenaGomez", rebuilt);
        Assert.DoesNotContain("#News", rebuilt);
    }

    [Fact]
    public void WithCanonicalHashtags_ThreadsParameters_Fits500WithFourHashtags()
    {
        // The Threads caption override parameters (maxHashtags 4,
        // maxLength 500): the caption keeps its text and all four tags.
        const string caption = "Selena Gomez's $1.2M case was dropped — investors walked away, and her show returns Dec 8. Full story on YouTube.";
        var canonical = new List<string> { "#SpotlightNow", "#SelenaGomez", "#Hollywood", "#CelebrityNews" };
        var rebuilt = WithCanonicalHashtags(caption, canonical, maxHashtags: 4, maxLength: 500);
        Assert.StartsWith("Selena Gomez's $1.2M case was dropped", rebuilt);
        Assert.EndsWith("#SpotlightNow #SelenaGomez #Hollywood #CelebrityNews", rebuilt);
        Assert.True(rebuilt.Length <= 500, $"rebuilt caption is {rebuilt.Length} chars");
    }

    // --- RunAssembleAsync wiring (source-pinned; needs a full job + render) ---

    private static string AssembleBody()
    {
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "BroadcastContentAutomation", "VideoGen", "Program.cs"));
        var assemble = program.IndexOf("async Task<int> RunAssembleAsync()", StringComparison.Ordinal);
        Assert.True(assemble >= 0, "RunAssembleAsync not found in Program.cs");
        return program[assemble..];
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "production", "finish-chunks.py")))
            dir = dir.Parent;
        return dir?.FullName
            ?? throw new DirectoryNotFoundException("Could not locate repo root (production/finish-chunks.py).");
    }

    [Fact]
    public void RunAssemble_Sidecars_ReapplyBaseTags()
    {
        var body = AssembleBody();
        // Both sidecars build tags through TagsWithBaseTags (Fix #1) —
        // the panel's hand-edit must not strip the brand tags.
        Assert.Equal(2, CountOccurrences(body, "TagsWithBaseTags(profile, script.Tags)"));
    }

    [Fact]
    public void RunAssemble_ShortSidecar_HasThreadsCaptionOverride()
    {
        var body = AssembleBody();
        Assert.Contains("[Platforms.Threads] = shortThreadsCaption", body);
        Assert.Contains("maxHashtags: 4, maxLength: 500", body);
    }

    [Fact]
    public void RunAssemble_ShortSidecar_RecordsVerticalThumbnailPath()
    {
        var body = AssembleBody();
        Assert.Contains("ThumbnailPath = verticalThumbPath", body);
        Assert.Contains("BuildVerticalVariantAsync(", body);
        Assert.Contains("Path.ChangeExtension(vertical, \".thumb.jpg\")", body);
    }

    [Fact]
    public void RunAssemble_CallsStartFrameCheckAfterVerticalRender()
    {
        var body = AssembleBody();
        var rendered = body.IndexOf("Console.WriteLine($\"Rendered: {vertical}\");", StringComparison.Ordinal);
        Assert.True(rendered >= 0, "vertical render line not found");
        var check = body.IndexOf("VerifyVerticalStartFrameAsync(cfg, vertical, workDir)", StringComparison.Ordinal);
        Assert.True(check > rendered, "start-frame check must run after the vertical render");
        var sidecar = body.IndexOf("await new Sidecar", StringComparison.Ordinal);
        Assert.True(check < sidecar, "start-frame check must run before the Short sidecar is written");
    }

    [Fact]
    public void RunAssemble_NoCanonicalHashtags_FailsOnTrendlineNow()
    {
        var body = AssembleBody();
        Assert.Contains("NO CANONICAL HASHTAGS", body);
        Assert.Contains("profile.Id == \"trendlinenow\"", body);
        Assert.Contains("Fix script.json Description line 2", body);
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
