// Fix #7 (Rishi 2026-11-28): title formula + pick rule
// (Shared/TitleFormula.cs). The formula: [star] + [event/stat] +
// [stakes or "Why" gap], 50-70 chars, hook in the first 50, statement
// by default, "Why + fact" first alternate, stat-led second. The pick
// rule scores each variant, highest wins, tie-break by shortest:
// winner -> long-form, variant 2 -> Short (trimmed <=60).
// One Short only (Rishi 2026-11-29): no variant 3 slot any more.
using System.Text.Json;
using GiggleGarden.Shared;

namespace BroadcastContentAutomation.Tests;

public class TitleFormulaTests
{
    static readonly string[] TaylorNames = ["Taylor Swift"];

    // ------------------------------------------------------------------
    // Classify — angle of a title
    // ------------------------------------------------------------------

    [Fact]
    public void Classify_WhyLead_IsWhyFact()
    {
        Assert.Equal(TitleFormula.WhyFact, TitleFormula.Classify("Why Taylor Swift Walked Away From the Spotlight"));
    }

    [Fact]
    public void Classify_WhyWithStat_IsStillWhyFact()
    {
        // "Why + fact" is the angle even when the fact carries a stat.
        Assert.Equal(TitleFormula.WhyFact, TitleFormula.Classify("Why Ronaldo Walked Away From Portugal After 234 Caps"));
    }

    [Fact]
    public void Classify_Digit_IsStatLed()
    {
        Assert.Equal(TitleFormula.StatLed, TitleFormula.Classify("Ronaldo Retires From Portugal: 234 Games, 146 Goals"));
    }

    [Fact]
    public void Classify_PlainStatement_IsStakes()
    {
        Assert.Equal(TitleFormula.Stakes, TitleFormula.Classify("Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked"));
    }

    // ------------------------------------------------------------------
    // StartsWithStar — name-first, with possessive + alias + boundary
    // ------------------------------------------------------------------

    [Fact]
    public void StartsWithStar_FullNameAndPossessive_Count()
    {
        Assert.True(TitleFormula.StartsWithStar("Taylor Swift's New Era Begins Tonight", TaylorNames));
        Assert.True(TitleFormula.StartsWithStar("Taylor Swift Just Did What No Singer Has Done", TaylorNames));
    }

    [Fact]
    public void StartsWithStar_FirstNameOrSurnameAlone_Count()
    {
        Assert.True(TitleFormula.StartsWithStar("Taylor's Vanity Fair Exposé Explained", TaylorNames));
        Assert.True(TitleFormula.StartsWithStar("Swift Breaks Her Silence on the Exposé", TaylorNames));
    }

    [Fact]
    public void StartsWithStar_Alias_Counts()
    {
        Assert.True(TitleFormula.StartsWithStar("The Rock Returns to Survivor Series Tonight", ["Dwayne Johnson", "The Rock"]));
    }

    [Fact]
    public void StartsWithStar_PartialName_DoesNotCount()
    {
        // "Drake" must not match "Drakes" or "Drakeford" (word boundary).
        Assert.False(TitleFormula.StartsWithStar("Drakes Passage: The Ship That Vanished", ["Drake"]));
        Assert.False(TitleFormula.StartsWithStar("Focker-in-Law Got 32% — But Critics Say Ariana Grande Steals It", ["Ariana Grande"]));
    }

    // ------------------------------------------------------------------
    // BannedChars + vague phrases
    // ------------------------------------------------------------------

    [Fact]
    public void BannedChars_EmojiHashtagExclamation_Found()
    {
        Assert.Contains("!", TitleFormula.BannedChars("Taylor Swift Did It!"));
        Assert.Contains("#", TitleFormula.BannedChars("Taylor Swift #Swifties React"));
        Assert.Contains("emoji", TitleFormula.BannedChars("Taylor Swift 🔥 Breaks the Internet"));
        Assert.Empty(TitleFormula.BannedChars("Taylor Swift's Vanity Fair Exposé Explained"));
    }

    [Fact]
    public void ContainsVaguePhrase_NamesNoChange()
    {
        Assert.True(TitleFormula.ContainsVaguePhrase("Taylor Swift's Big Change Shocks Fans"));
        Assert.False(TitleFormula.ContainsVaguePhrase("Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked"));
    }

    // ------------------------------------------------------------------
    // Score — the pick-rule weights (report §4)
    // ------------------------------------------------------------------

    [Fact]
    public void Score_NameFirstPlusStatPlusBand_BeatsPlainStatement()
    {
        var withStat = TitleFormula.Score("Taylor Swift's Exposé: 100 Interviews, One Mastermind", TaylorNames);
        var plain = TitleFormula.Score("Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked", TaylorNames);
        Assert.True(withStat > plain, $"stat-led {withStat} should beat plain {plain}");
    }

    [Fact]
    public void Score_VagueAndBanned_Penalised()
    {
        var clean = TitleFormula.Score("Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked", TaylorNames);
        var vague = TitleFormula.Score("Taylor Swift's Big Change Shocks Fans Everywhere Now", TaylorNames);
        var banned = TitleFormula.Score("Taylor Swift's Vanity Fair Exposé Explained!", TaylorNames);
        Assert.True(vague < clean, "vague hype must cost points");
        Assert.True(banned < clean, "banned '!' must cost points");
    }

    // ------------------------------------------------------------------
    // Score — the "Why + fact" partial credit (Rishi 2026-11-29, +25):
    // a title that does not start with the star, but whose name first
    // appears within the first 30 characters (index < 30), earns +25
    // instead of the +30 name-first credit — never both.
    // ------------------------------------------------------------------

    [Fact]
    public void Score_NameEarlyWithinThirty_GetsPartialCredit()
    {
        // "Why" (10) + name at index 4 (25) + in band (15) = 50.
        var title = "Why Taylor Swift's Vanity Fair Exposé Changes Everything";
        Assert.Equal(4, TitleFormula.StarNameIndex(title, TaylorNames));
        Assert.Equal(50, TitleFormula.Score(title, TaylorNames));
    }

    [Fact]
    public void Score_NameAtTwentyNine_GetsPartialCredit()
    {
        // Name first appears at index 29 — just inside the threshold.
        var title = "Why the Campus Video Shocked Taylor Swift";
        Assert.Equal(29, TitleFormula.StarNameIndex(title, TaylorNames));
        Assert.Equal(35, TitleFormula.Score(title, TaylorNames)); // Why 10 + partial 25
    }

    [Fact]
    public void Score_NameAtThirtyOrLater_GetsNoPartialCredit()
    {
        // Name first appears at index 30 — the threshold is index < 30.
        var atThirty = "Why the Critics Turned on Her Taylor Swift";
        Assert.Equal(30, TitleFormula.StarNameIndex(atThirty, TaylorNames));
        Assert.Equal(10, TitleFormula.Score(atThirty, TaylorNames)); // Why only
        // Name at index 33 (first name alone) — also no credit.
        var later = "Critics Gave Her Movie 32% — But Ariana Stole the Show";
        Assert.Equal(33, TitleFormula.StarNameIndex(later, ["Ariana Grande"]));
        Assert.Equal(35, TitleFormula.Score(later, ["Ariana Grande"])); // digit 20 + band 15
    }

    [Fact]
    public void Score_NameFirst_GetsFullThirtyNotPartial()
    {
        // Name-first (30) + digit (20) + band (15) = 65 — if the partial
        // (+25) were also added it would be 90.
        var title = "Taylor Swift's Exposé: 100 Interviews, One Mastermind";
        Assert.Equal(0, TitleFormula.StarNameIndex(title, TaylorNames));
        Assert.Equal(65, TitleFormula.Score(title, TaylorNames));
    }

    [Fact]
    public void Score_WhyFactWithDigit_BeatsStatLedNameFirst()
    {
        // Director's math: "Why + fact" with the name early AND a stat
        // digit scores 70 (Why 10 + band 15 + digit 20 + partial 25)
        // and beats a stat-led name-first title at 65 (30 + 20 + 15).
        var whyFact = TitleFormula.Score("Why Taylor Swift's Exposé Exploded: 100 Interviews Reveal All", TaylorNames);
        var statLed = TitleFormula.Score("Taylor Swift's Exposé: 100 Interviews, One Mastermind", TaylorNames);
        Assert.Equal(70, whyFact);
        Assert.Equal(65, statLed);
        Assert.True(whyFact > statLed, $"Why+fact {whyFact} should beat stat-led {statLed}");
        // And the pick agrees: the Why title wins the long-form.
        var pick = TitleFormula.Pick(
            ["Taylor Swift's Exposé: 100 Interviews, One Mastermind",
             "Why Taylor Swift's Exposé Exploded: 100 Interviews Reveal All"],
            TaylorNames);
        Assert.Equal("Why Taylor Swift's Exposé Exploded: 100 Interviews Reveal All", pick.Winner);
        Assert.Equal(TitleFormula.WhyFact, pick.WinnerType);
    }

    [Fact]
    public void Score_WhyFactWithoutDigit_LosesToStatLedNameFirst()
    {
        // "Why" with the name early but NO digit scores 50 (Why 10 +
        // band 15 + partial 25) and still loses to the stat-led title
        // at 65.
        var whyFact = TitleFormula.Score("Why Taylor Swift's Vanity Fair Exposé Changes Everything", TaylorNames);
        var statLed = TitleFormula.Score("Taylor Swift's Exposé: 100 Interviews, One Mastermind", TaylorNames);
        Assert.Equal(50, whyFact);
        Assert.Equal(65, statLed);
        Assert.True(whyFact < statLed, $"Why+fact {whyFact} should lose to stat-led {statLed}");
    }

    [Fact]
    public void Score_NameAsSubstringOfAnotherWord_GetsNoCredit()
    {
        // "Drake" inside "Drakes" and "Drakeford" is not the star —
        // no word boundary, no credit (and no name-first either).
        var drakes = "Why the Drakes Passage Ship Vanished at Sea";
        Assert.Equal(-1, TitleFormula.StarNameIndex(drakes, ["Drake"]));
        Assert.Equal(10, TitleFormula.Score(drakes, ["Drake"])); // Why only
        var drakeford = "Why the Drakeford Estate Sold for Millions";
        Assert.Equal(-1, TitleFormula.StarNameIndex(drakeford, ["Drake"]));
        Assert.Equal(10, TitleFormula.Score(drakeford, ["Drake"])); // Why only
        // But a possessive mid-title DOES count: "Drake's" at index 4.
        var possessive = "Why Drake's Rice Video Shocked a University";
        Assert.Equal(4, TitleFormula.StarNameIndex(possessive, ["Drake"]));
        Assert.Equal(35, TitleFormula.Score(possessive, ["Drake"])); // Why 10 + partial 25
    }

    // ------------------------------------------------------------------
    // Pick — winner / Short assignment
    // ------------------------------------------------------------------

    [Fact]
    public void Pick_WinnerShort_AssignedByScore()
    {
        var candidates = new[]
        {
            "Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked",
            "Why Taylor Swift's Vanity Fair Exposé Changes Everything",
            "Taylor Swift's Exposé: 100 Interviews, One Mastermind",
        };
        var pick = TitleFormula.Pick(candidates, TaylorNames);
        // Stat-led wins (name-first 30 + digit 20 + band 15 = 65).
        Assert.Equal("Taylor Swift's Exposé: 100 Interviews, One Mastermind", pick.Winner);
        Assert.Equal(TitleFormula.StatLed, pick.WinnerType);
        // Runner-up is now the Why title (Why 10 + name-early 25 + band
        // 15 = 50) — the "Why + fact" refinement (Rishi 2026-11-29, +25)
        // lets a "Why" title that names the star within the first 30
        // chars compete for the Short slot; the stakes statement
        // (name-first 30 + band 15 = 45) comes third — no slot any more
        // (one Short only, Rishi 2026-11-29).
        Assert.Equal("Why Taylor Swift's Vanity Fair Exposé Changes Everything", pick.ShortTitle);
        Assert.True(pick.ShortTitle.Length <= 60);
    }

    [Fact]
    public void Pick_TieBreak_ShortestWins()
    {
        // Two titles score identically (both name-first, in band, no
        // digit, no Why): the shorter one wins.
        var candidates = new[]
        {
            "Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked",
            "Taylor Swift's Exposé Unmasked Tonight in Full Detail",
        };
        var pick = TitleFormula.Pick(candidates, TaylorNames);
        Assert.Equal("Taylor Swift's Exposé Unmasked Tonight in Full Detail", pick.Winner);
    }

    [Fact]
    public void Pick_ShortTitle_TrimsToSixtyAtWordBoundary()
    {
        var longVariant = "Why Taylor Swift's Vanity Fair Exposé Changes Everything We Thought We Knew About Her";
        var pick = TitleFormula.Pick(["Taylor Swift's Exposé: 100 Interviews, One Mastermind", longVariant], TaylorNames);
        Assert.True(pick.ShortTitle.Length <= 60, $"Short title is {pick.ShortTitle.Length} chars: {pick.ShortTitle}");
        Assert.DoesNotContain("Knew", pick.ShortTitle);
    }

    [Fact]
    public void Pick_SingleCandidate_ShortReusesWinner()
    {
        var pick = TitleFormula.Pick(["Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked"], TaylorNames);
        Assert.Equal("Taylor Swift's Vanity Fair Exposé: The Mastermind Unmasked", pick.Winner);
        Assert.Equal(pick.Winner, pick.ShortTitle);
    }

    [Fact]
    public void Pick_DeduplicatesCaseInsensitively()
    {
        var pick = TitleFormula.Pick(
            ["Taylor Swift's Exposé Explained", "taylor swift's exposé explained", "Why Taylor Swift's Exposé Changes Everything"],
            TaylorNames);
        Assert.Equal(2, pick.Scored.Count);
    }

    [Fact]
    public void TrimForShort_ShortTitle_Unchanged()
    {
        Assert.Equal("Why Taylor Swift's Exposé Changes Everything", TitleFormula.TrimForShort("Why Taylor Swift's Exposé Changes Everything"));
    }

    // ------------------------------------------------------------------
    // Dry run on a real past job's stored variants (read-only):
    // Ariana job-20261128-050525. The pick must rank the stored
    // variants + the title and show where each lands. This is the
    // proof the rule runs on real pipeline output, not just fixtures.
    // ------------------------------------------------------------------

    [Fact]
    public void Pick_DryRun_ArianaStoredVariants()
    {
        var scriptPath = "/home/hatch/workspace/BroadcastContentAutomation/work/trendlinenow/job-20261128-050525/script.json";
        using var doc = JsonDocument.Parse(File.ReadAllText(scriptPath));
        var root = doc.RootElement;
        var title = root.GetProperty("Title").GetString()!;
        var variants = root.GetProperty("TitleVariants").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(2, variants.Count);

        var candidates = new List<string> { title };
        candidates.AddRange(variants);
        var pick = TitleFormula.Pick(candidates, ["Ariana Grande"]);

        // Variant 2 wins: name-first (30) + story stat 32% (20) + in
        // the 50-70 band (15) = 65, the highest score on the board.
        Assert.Equal("Ariana Grande's Movie Scored 32% — Audiences Disagreed", pick.Winner);
        Assert.Equal(TitleFormula.StatLed, pick.WinnerType);
        // Runner-up is variant 1 (57 chars, 35 points) over the title
        // (66 chars, also 35 points) on the shortest tie-break.
        Assert.Equal("Critics Gave Her Movie 32% — But Ariana Stole the Show", pick.ShortTitle);
        Assert.True(pick.ShortTitle.Length <= 60);
    }
}
