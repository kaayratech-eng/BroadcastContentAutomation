// Fix 5 (Rishi 2026-12-01, "Fix all six"): Threads BuildPostText
// reserves hashtag room BEFORE fitting the caption, so the trailing
// hashtags survive instead of being the first truncation casualty.
using GiggleGarden.Shared;

namespace BroadcastContentAutomation.Tests;

public class ThreadsPostTextTests
{
    private static string RunBuildPostText(Sidecar sidecar, string? longFormId)
    {
        var text = ReflectionHelper.Invoke<string>(ReflectionHelper.Uploader, "BuildPostText", sidecar, longFormId);
        return text;
    }

    private const string LinkSuffix = "Full story here → https://youtu.be/long456";

    [Fact]
    public void BuildPostText_PreservesTrailingHashtagsWithLink()
    {
        // A long body + trailing hashtags, with the link line: the old
        // code truncated from the end and lost the hashtags. The body is
        // fitted to budget − hashtag length, the hashtags ride last.
        var sidecar = new Sidecar
        {
            Description = new string('x', 600) + " #SpotlightNow #Hollywood #CelebrityNews",
            Channel = "trendlinenow",
            Aspect = "vertical",
        };
        var text = RunBuildPostText(sidecar, "long456");
        Assert.True(text.Length <= 500, $"post text is {text.Length} chars, over the 500 cap");
        Assert.EndsWith(LinkSuffix, text);
        Assert.Contains("#SpotlightNow #Hollywood #CelebrityNews", text);
        Assert.Contains("…", text); // the body was truncated
    }

    [Fact]
    public void BuildPostText_PreservesOverrideHashtags()
    {
        // A CaptionOverrides["threads"] override (maxHashtags 4–5,
        // maxLength 500, written at sidecar-write time) keeps its
        // trailing hashtags through the fit.
        var sidecar = new Sidecar
        {
            Description = "Fallback description that must not be used.",
            Channel = "trendlinenow",
            Aspect = "vertical",
            CaptionOverrides =
            {
                ["threads"] = new string('y', 600) + " #SpotlightNow #SelenaGomez #OnlyMurders #Hulu",
            },
        };
        var text = RunBuildPostText(sidecar, "long456");
        Assert.True(text.Length <= 500, $"post text is {text.Length} chars, over the 500 cap");
        Assert.EndsWith(LinkSuffix, text);
        Assert.Contains("#SpotlightNow #SelenaGomez #OnlyMurders #Hulu", text);
        Assert.DoesNotContain("Fallback description", text);
    }

    [Fact]
    public void BuildPostText_NoHashtags_BehavesAsBefore()
    {
        // No trailing hashtags: the fit is exactly the old behaviour —
        // truncated with an ellipsis, link intact.
        var sidecar = new Sidecar
        {
            Description = new string('x', 600),
            Channel = "trendlinenow",
            Aspect = "vertical",
        };
        var text = RunBuildPostText(sidecar, "long456");
        Assert.True(text.Length <= 500, $"post text is {text.Length} chars, over the 500 cap");
        Assert.EndsWith(LinkSuffix, text);
        Assert.Contains("…", text);
        Assert.DoesNotContain("#", text);
    }

    [Fact]
    public void BuildPostText_NoLongForm_PreservesHashtagsWithin500()
    {
        // Short-first (no long-form id yet): caption only, hashtags
        // still reserved before the fit.
        var sidecar = new Sidecar
        {
            Description = new string('z', 600) + " #SpotlightNow #Breaking",
            Channel = "trendlinenow",
            Aspect = "vertical",
        };
        var text = RunBuildPostText(sidecar, null);
        Assert.True(text.Length <= 500, $"post text is {text.Length} chars, over the 500 cap");
        Assert.EndsWith("#SpotlightNow #Breaking", text);
        Assert.DoesNotContain("youtu.be", text);
    }

    [Fact]
    public void BuildPostText_ShortCaption_Unchanged()
    {
        // A caption that fits needs no fitting at all — hashtags and
        // body come through verbatim.
        var sidecar = new Sidecar
        {
            Description = "A short, catchy caption about the star. #SpotlightNow #Hollywood",
            Channel = "trendlinenow",
            Aspect = "vertical",
        };
        var text = RunBuildPostText(sidecar, "long456");
        Assert.Equal("A short, catchy caption about the star. #SpotlightNow #Hollywood\n\n" + LinkSuffix, text);
    }

    [Fact]
    public void SplitTrailingHashtags_OnlyTrailingRunCounts()
    {
        // A #tag mid-caption stays part of the body; only the trailing
        // run is split off. A bare '#' is not a hashtag.
        var (body, hashtags) = ReflectionHelper.Invoke<(string, string)>(
            ReflectionHelper.Uploader, "SplitTrailingHashtags",
            "Check #this out #SpotlightNow #Hollywood");
        Assert.Equal("Check #this out", body);
        Assert.Equal("#SpotlightNow #Hollywood", hashtags);

        var (body2, hashtags2) = ReflectionHelper.Invoke<(string, string)>(
            ReflectionHelper.Uploader, "SplitTrailingHashtags", "No hashtags here #");
        Assert.Equal("No hashtags here #", body2);
        Assert.Equal("", hashtags2);
    }
}
