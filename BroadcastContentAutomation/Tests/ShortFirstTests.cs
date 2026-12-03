// Short-first (playbook #3, Rishi 2026-11-28): fast vertical Short for
// breaking news — short-form script, title-pick winner as the Short's
// title, "full story coming today" end card, never a long-form, never a
// daily-cap slot. Tests the confirmation count (DistinctOutlets), the
// ShortFirst script flag, and the Program.cs wiring (same source-scan
// pattern as ForcedTopicFixTests for the top-level code).
namespace BroadcastContentAutomation.Tests;

public class ShortFirstTests
{
    private const string ProgramPath =
        "/home/hatch/workspace/BroadcastContentAutomation/BroadcastContentAutomation/VideoGen/Program.cs";

    [Fact]
    public void DistinctOutlets_DedupesCaseInsensitiveAndIgnoresBlanks()
    {
        var articles = new[]
        {
            new ArticleClient.Article("BBC News", "https://bbc.example/1", "T1", "text"),
            new ArticleClient.Article("bbc news", "https://bbc.example/2", "T2", "text"),
            new ArticleClient.Article("The Guardian", "https://guardian.example/1", "T3", "text"),
            new ArticleClient.Article("", "https://wire.example/1", "T4", "text"),
            new ArticleClient.Article("  ", "https://wire.example/2", "T5", "text"),
        };
        var outlets = ArticleClient.DistinctOutlets(articles);
        Assert.Equal(2, outlets.Count);
        Assert.Contains("BBC News", outlets);
        Assert.Contains("The Guardian", outlets);
    }

    [Fact]
    public void DistinctOutlets_EmptyList_IsZero()
    {
        Assert.Empty(ArticleClient.DistinctOutlets([]));
    }

    [Fact]
    public void DistinctOutlets_SingleOutletTwice_IsOne()
    {
        // Two articles from the same outlet do NOT confirm a story —
        // the gate needs 2+ independent outlets.
        var articles = new[]
        {
            new ArticleClient.Article("BBC News", "https://bbc.example/1", "T1", "text"),
            new ArticleClient.Article("BBC News", "https://bbc.example/2", "T2", "text"),
        };
        Assert.Single(ArticleClient.DistinctOutlets(articles));
    }

    [Fact]
    public void VideoScript_ShortFirst_DefaultsFalse()
    {
        Assert.False(new VideoScript().ShortFirst);
    }

    [Fact]
    public void Program_WiresShortFirstFlagGateMarkerAndOutro()
    {
        var text = File.ReadAllText(ProgramPath);
        // Flag parsing + validation.
        Assert.Contains("case \"--short-first\": shortFirst = true; break;", text);
        Assert.Contains("--short-first and --long conflict", text);
        Assert.Contains("--short-first needs --topic", text);
        Assert.Contains("--short-first is only supported for news profiles", text);
        // Marker file so the driver/governor can tell the job is a Short.
        Assert.Contains("Path.Combine(workDir, \"short-first\")", text);
        // The 2+ outlet confirmation gate on the forced-topic fetch.
        Assert.Contains("ArticleClient.DistinctOutlets(forcedArticles)", text);
        Assert.Contains("Short-first needs 2+ independent outlets", text);
        // The flag reaches FinishPrepAsync and the script.
        Assert.Contains("FinishPrepAsync(workDir, script, pooled, addToPool, trendContext, trendReport?.News, DateTime.Today, degradedSources, shortFirst)", text);
        Assert.Contains("script.ShortFirst = shortFirst;", text);
        // The "full story coming today" vertical end card (both props and
        // assemble paths) — never "Watch the full video on YouTube", which
        // would send viewers to a long-form that does not exist yet.
        Assert.Contains("FULL STORY COMING TODAY", text);
        Assert.Contains("The full story is coming later today", text);
        // The Short sidecar takes the winner title and records ShortFirst.
        Assert.Contains("Title = script.ShortFirst", text);
        Assert.Contains("ShortFirst = script.ShortFirst ? true : null,", text);
        Assert.Contains("LongFormTitleVariantIndex = script.ShortFirst ? null", text);
        Assert.Contains("ShortTitleVariantIndex = script.ShortFirst ? 0", text);
    }
}
