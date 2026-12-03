// L8 (failure-logging plan): a corrupt analytics-log entry must be
// reported (count + first offset + reason) through the log sink instead
// of vanishing silently, and an append failure must throw a wrapped
// IOException naming the video id and the next action.
using GiggleGarden.Shared;

namespace BroadcastContentAutomation.Tests;

public class AnalyticsLogTests
{
    private static string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tn-analyticslog-{tag}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static List<AnalyticsEntry> Load(string dir, Action<string> log)
        => AnalyticsLog.LoadAsync(dir, log).GetAwaiter().GetResult();

    private static void Append(string dir, AnalyticsEntry entry)
        => AnalyticsLog.AppendAsync(dir, entry).GetAwaiter().GetResult();

    [Fact]
    public void CorruptEntry_ReportsSkippedCountAndId()
    {
        // File with 1 corrupt + 1 good entry: the skip is reported
        // (count 1, first offset, reason) and the good entry still loads.
        var dir = TempDir("corrupt");
        try
        {
            var good = """{"VideoId":"aaa","Title":"Good one","Channel":"trendlinenow","Aspect":"landscape","PublishedAt":"2026-11-21T00:00:00+00:00","Views":0}""";
            File.WriteAllText(AnalyticsLog.PathFor(dir), good + "\n{\"VideoId\": broken}\n");
            var messages = new List<string>();
            var loaded = Load(dir, messages.Add);
            Assert.Single(loaded);
            Assert.Equal("aaa", loaded[0].VideoId);
            Assert.Single(messages);
            Assert.Contains("skipped 1 corrupt", messages[0]);
            Assert.Contains("offset", messages[0]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void AppendAsync_FailureWrapsWithVideoId()
    {
        // The append target cannot be created (the "directory" is an
        // existing file): the throw must name the video id and say the
        // publish already happened, instead of a bare IOException.
        var dir = TempDir("append-fail");
        try
        {
            var blocker = Path.Combine(dir, "blocked");
            File.WriteAllText(blocker, "not a directory");
            var entry = new AnalyticsEntry
            {
                VideoId = "aaaaaaaaaaa",
                Title = "Blocked video",
                Channel = "trendlinenow",
                Aspect = "landscape",
                PublishedAt = new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero),
            };
            var ex = Assert.Throws<IOException>(() => Append(blocker, entry));
            Assert.Contains("aaaaaaaaaaa", ex.Message);
            Assert.Contains("publish already recorded", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ------------------------------------------------------------------
    // Fix #7 pattern log: day-7 / day-14 snapshots stamped by the pull
    // ------------------------------------------------------------------

    private static VideoStats Stats(long views) => new(
        Views: views, EstimatedMinutesWatched: 0, AverageViewDurationSeconds: 0,
        AverageViewPercentage: 0, SubscribersGained: 0, SubscribersLost: 0,
        Likes: 0, Comments: 0);

    private static int UpdateStats(string dir, IReadOnlyDictionary<string, VideoStats> stats)
        => AnalyticsLog.UpdateStatsAsync(dir, stats).GetAwaiter().GetResult();

    [Fact]
    public void UpdateStats_StampsDay7AndDay14Snapshots()
    {
        // Rows at age 8d and 15d stamp day-7 / day-14 on this pull; a
        // 3-day-old row stamps neither. The stamp is the first pull at
        // that age, not an exact-day reading.
        var dir = TempDir("day7-14");
        try
        {
            var now = DateTimeOffset.UtcNow;
            Append(dir, new AnalyticsEntry { VideoId = "aaaaaaaaaaa", Title = "Eight days old", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-8), TitleFormulaType = "stakes" });
            Append(dir, new AnalyticsEntry { VideoId = "bbbbbbbbbbb", Title = "Fifteen days old", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-15), TitleFormulaType = "why-fact" });
            Append(dir, new AnalyticsEntry { VideoId = "ccccccccccc", Title = "Three days old", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-3), TitleFormulaType = "stat-led" });
            var stats = new Dictionary<string, VideoStats>
            {
                ["aaaaaaaaaaa"] = Stats(80),
                ["bbbbbbbbbbb"] = Stats(150),
                ["ccccccccccc"] = Stats(30),
            };
            Assert.Equal(3, UpdateStats(dir, stats));
            var loaded = Load(dir, _ => { });
            var eight = loaded.Single(e => e.VideoId == "aaaaaaaaaaa");
            Assert.Equal(80, eight.ViewsDay7);
            Assert.Null(eight.ViewsDay14);
            var fifteen = loaded.Single(e => e.VideoId == "bbbbbbbbbbb");
            Assert.Equal(150, fifteen.ViewsDay7);
            Assert.Equal(150, fifteen.ViewsDay14);
            var three = loaded.Single(e => e.VideoId == "ccccccccccc");
            Assert.Null(three.ViewsDay7);
            Assert.Null(three.ViewsDay14);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void UpdateStats_DoesNotOverwriteStampedSnapshots()
    {
        // A stamped day-7 snapshot is history: a later pull with more
        // views must not move it.
        var dir = TempDir("day7-sticky");
        try
        {
            var now = DateTimeOffset.UtcNow;
            Append(dir, new AnalyticsEntry { VideoId = "aaaaaaaaaaa", Title = "Old video", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-10), TitleFormulaType = "stakes" });
            UpdateStats(dir, new Dictionary<string, VideoStats> { ["aaaaaaaaaaa"] = Stats(100) });
            UpdateStats(dir, new Dictionary<string, VideoStats> { ["aaaaaaaaaaa"] = Stats(250) });
            var loaded = Load(dir, _ => { });
            Assert.Equal(100, loaded.Single().ViewsDay7);
            Assert.Equal(250, loaded.Single().Views);
            Assert.Null(loaded.Single().ViewsDay14);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RenderBrief_FormulaPatternLog_GroupsByType()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new List<AnalyticsEntry>
        {
            new() { VideoId = "aaaaaaaaaaa", Title = "Stakes video", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-15), Views = 150, ViewsDay7 = 80, ViewsDay14 = 150, TitleFormulaType = "stakes" },
            new() { VideoId = "bbbbbbbbbbb", Title = "Why video", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-8), Views = 60, ViewsDay7 = 40, TitleFormulaType = "why-fact" },
            new() { VideoId = "ccccccccccc", Title = "No formula video", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-20), Views = 10 },
        };
        var ctx = new AnalyticsLog.BriefContext(now, 220, 30, 1, 0, [], 0, 0);
        var brief = AnalyticsLog.RenderBrief(entries, ctx);
        Assert.Contains("Title formula pattern log", brief);
        Assert.Contains("**stakes**: 1 video(s), 150 views now", brief);
        Assert.Contains("**why-fact**: 1 video(s), 60 views now", brief);
        Assert.Contains("day 7: 80 views, day 14: 150 views", brief);
        Assert.Contains("day 7: 40 views, day 14: —", brief);
        Assert.DoesNotContain("No formula video", brief.Split("Title formula pattern log")[1]);
    }

    [Fact]
    public void RenderBrief_NoFormulaTypes_NoPatternSection()
    {
        var now = DateTimeOffset.UtcNow;
        var entries = new List<AnalyticsEntry>
        {
            new() { VideoId = "aaaaaaaaaaa", Title = "Old video", Channel = "trendlinenow", Aspect = "landscape", PublishedAt = now.AddDays(-15), Views = 5 },
        };
        var ctx = new AnalyticsLog.BriefContext(now, 5, 1, 0, 0, [], 0, 0);
        Assert.DoesNotContain("Title formula pattern log", AnalyticsLog.RenderBrief(entries, ctx));
    }
}
