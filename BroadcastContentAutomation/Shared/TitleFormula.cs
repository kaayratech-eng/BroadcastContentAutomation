namespace GiggleGarden.Shared;

// Fix #7 (Rishi 2026-11-28, title formula + pick rule, research:
// goals/daily-trending-news-video-channel/files/title-ab-testing-research-2026-11-27.md).
// Pure, side-effect-free title logic shared by the generator (VideoGen),
// the gate (QualityGate) and the tests. Nothing here touches the network,
// the filesystem or any API — the pick rule runs at prep time from the
// three variants the model already generated.
//
// Formula: [Star name] + [specific event/stat] + [stakes or "Why" gap],
// 50-70 chars total, hook in the first 50, statement by default,
// "Why + fact" as the first alternate, stat-led as the second. A specific
// number only when it is a story stat (234 caps, 146 goals, 32%) — never
// a listicle count. No emoji, no hashtag, no exclamation mark in the
// title. No vague "big change" / "shocking" without naming the change.
// The three variants must differ by ANGLE, not by one word:
//   (a) stakes statement, (b) "Why + fact", (c) stat-led.
// The pick rule scores each variant by the formula (name-first, specific
// hook, one distinct angle, <=60 chars preferred for the Short version,
// promise delivered in the video), highest wins, tie-break by shortest:
// winner -> long-form title, variant 2 -> Short title (trimmed to <=60),
// variant 3 -> 2nd Short title (or the rescue swap if the long-form is
// dead after 7 days).
// "Why + fact" refinement (Rishi 2026-11-29, +25, director's call): a
// title that does not start with the star, but whose name first appears
// within the first 30 characters, earns +25 instead of the +30
// name-first credit — the two are mutually exclusive, never both.
public static class TitleFormula
{
    // Formula types, as stored on the sidecar (TitleFormulaType) and the
    // analytics log — lowercase kebab, stable strings for the pattern log.
    public const string Stakes = "stakes";
    public const string WhyFact = "why-fact";
    public const string StatLed = "stat-led";
    public const string Other = "other";

    // Vague hype that names no change — the formula bans it unless the
    // title also names what changed (the check below is the ban: any of
    // these phrases present costs points and warns in the gate).
    public static readonly string[] VaguePhrases =
        ["big change", "shocking", "insane", "crazy", "you won't believe",
         "you wont believe", "mind-blowing", "mindblowing", "unbelievable"];

    // Classify a title by its angle. "Why + fact" wins over stat-led when
    // a title is both ("Why Ronaldo Walked Away After 234 Caps" is a Why
    // title that happens to carry a stat — the Why is the angle).
    public static string Classify(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return Other;
        var t = title.Trim();
        if (t.StartsWith("Why ", StringComparison.OrdinalIgnoreCase) ||
            t.StartsWith("Why:", StringComparison.OrdinalIgnoreCase))
            return WhyFact;
        if (t.Any(char.IsDigit)) return StatLed;
        return Stakes;
    }

    // True when the title starts with the star (full name, first name,
    // surname, or any alias), allowing a possessive 's — "Messi's ...",
    // "Taylor Swift's ...", "The Rock's ...". starNames is the matched
    // star's name + aliases (StarRanking); empty means no ranked star
    // was matched and the check does not apply.
    public static bool StartsWithStar(string? title, IReadOnlyList<string>? starNames)
    {
        if (string.IsNullOrWhiteSpace(title) || starNames is null || starNames.Count == 0) return false;
        var t = title.Trim();
        foreach (var name in starNames)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var n = name.Trim();
            if (StartsWithName(t, n)) return true;
            // First name and surname alone also count ("Messi's ...",
            // "Ronaldo Retires ...", "Taylor Swift's ..." via full name).
            var parts = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1)
            {
                if (StartsWithName(t, parts[0])) return true;
                if (StartsWithName(t, parts[^1])) return true;
            }
        }
        return false;
    }

    private static bool StartsWithName(string title, string name)
    {
        if (title.StartsWith(name, StringComparison.OrdinalIgnoreCase))
        {
            var rest = title[name.Length..];
            // The name must end at a word boundary (or a possessive 's):
            // "Drake" must not match "Drakes" or "Drakeford".
            if (rest.Length == 0) return true;
            if (rest.StartsWith("'s", StringComparison.OrdinalIgnoreCase)) return true;
            if (!char.IsLetterOrDigit(rest[0])) return true;
        }
        return false;
    }

    // First index at which any form of the star's name appears in the
    // title (full name, first name, surname, or any alias), with word
    // boundaries and allowing a possessive 's — the same matching rules
    // as StartsWithStar, anywhere in the title instead of only at the
    // start. -1 when the name never appears. "Why + fact" refinement
    // (Rishi 2026-11-29, +25, director's call): a name that first lands
    // within the first 30 characters (index < 30) is still visible in
    // the first line on a phone, so it earns the partial credit.
    public static int StarNameIndex(string? title, IReadOnlyList<string>? starNames)
    {
        if (string.IsNullOrWhiteSpace(title) || starNames is null || starNames.Count == 0) return -1;
        var t = title.Trim();
        var best = -1;
        foreach (var name in starNames)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var n = name.Trim();
            foreach (var form in NameForms(n))
            {
                var idx = IndexOfName(t, form);
                if (idx >= 0 && (best < 0 || idx < best)) best = idx;
            }
        }
        return best;
    }

    private static IEnumerable<string> NameForms(string name)
    {
        yield return name;
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            yield return parts[0];
            yield return parts[^1];
        }
    }

    // First index of `name` in `title` at a word boundary (or -1).
    // The character before must be the start of the title or a
    // non-letter/digit; the character after must be the end, a
    // possessive 's, or a non-letter/digit — so "Drake" matches
    // "Drake's" but not "Drakes" or "Drakeford".
    private static int IndexOfName(string title, string name)
    {
        var start = 0;
        while (true)
        {
            var idx = title.IndexOf(name, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return -1;
            if (idx > 0 && char.IsLetterOrDigit(title[idx - 1]))
            {
                start = idx + 1;
                continue;
            }
            var rest = title[(idx + name.Length)..];
            if (rest.Length == 0) return idx;
            if (rest.StartsWith("'s", StringComparison.OrdinalIgnoreCase)) return idx;
            if (!char.IsLetterOrDigit(rest[0])) return idx;
            start = idx + 1;
        }
    }

    // Banned in every title: emoji, '#' (hashtag), '!'. Returns the
    // offending characters found (empty = clean). Emojis are detected by
    // code-point range; '#' and '!' are literal.
    public static List<string> BannedChars(string? title)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(title)) return found;
        if (title.Contains('#')) found.Add("#");
        if (title.Contains('!')) found.Add("!");
        foreach (var rune in title.EnumerateRunes())
        {
            var v = rune.Value;
            var isEmoji = (v >= 0x1F300 && v <= 0x1FAFF) ||
                          (v >= 0x2600 && v <= 0x27BF) ||
                          (v >= 0x2B00 && v <= 0x2BFF) ||
                          (v >= 0x2190 && v <= 0x21FF) ||
                          v == 0xFE0F || v == 0x200D;
            if (isEmoji && !found.Contains("emoji")) found.Add("emoji");
        }
        return found;
    }

    public static bool ContainsVaguePhrase(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        var low = title.ToLowerInvariant();
        return VaguePhrases.Any(p => low.Contains(p, StringComparison.Ordinal));
    }

    // Pick-rule score (report §4): name-first +30, specific stat (digit)
    // +20, in the 50-70 formula band +15, "Why" lead +10, vague hype -15,
    // banned chars -20 each (they are also a gate error). Length itself is
    // not scored beyond the band — a 51-char title and a 69-char title
    // score the same; the tie-break (shortest) prefers the tighter one.
    // "Why + fact" refinement (Rishi 2026-11-29, +25, director's call):
    // a title that does NOT start with the star, but whose name first
    // appears within the first 30 characters (index < 30), earns +25
    // instead of the +30 name-first credit — the two are mutually
    // exclusive, never both. A "Why + fact" title with the name early
    // AND a stat digit scores 70 (10 + 15 + 20 + 25) and beats a
    // stat-led name-first title at 65 (30 + 20 + 15); without a digit
    // it scores 50 and still loses to 65.
    public static int Score(string? title, IReadOnlyList<string>? starNames)
    {
        if (string.IsNullOrWhiteSpace(title)) return 0;
        var t = title.Trim();
        var score = 0;
        if (StartsWithStar(t, starNames)) score += 30;
        else if (StarNameIndex(t, starNames) is >= 0 and < 30) score += 25;
        if (t.Any(char.IsDigit)) score += 20;
        if (t.Length is >= 50 and <= 70) score += 15;
        if (t.StartsWith("Why ", StringComparison.OrdinalIgnoreCase)) score += 10;
        if (ContainsVaguePhrase(t)) score -= 15;
        score -= 20 * BannedChars(t).Count;
        return score;
    }

    // Trim a Short title to <=60 chars at a word boundary (Text.Fit —
    // same helper the finish step uses, so C# and Python agree).
    public static string TrimForShort(string title) => Text.Fit(title.Trim(), 60);

    public sealed record TitlePick(
        string Winner,
        string ShortTitle,
        string WinnerType,
        int WinnerIndex,
        int ShortIndex,
        IReadOnlyList<(string Title, int Score, string Type)> Scored);

    // Score every candidate, highest wins, tie-break by shortest (then
    // by original order — the sort is stable). The winner is the
    // long-form title; the runner-up is the Short title (trimmed to
    // <=60). One Short only (Rishi 2026-11-29): there is no third
    // slot any more — the 2nd Short title used to take it.
    // Candidates are deduped case-insensitively first: two identical
    // variants must not occupy two slots.
    public static TitlePick Pick(IReadOnlyList<string> candidates, IReadOnlyList<string>? starNames)
    {
        var distinct = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (distinct.Count == 0)
            throw new ArgumentException("TitleFormula.Pick needs at least one non-empty candidate title.");

        var scored = distinct
            .Select((t, i) => (Title: t, Score: Score(t, starNames), Type: Classify(t), Index: i))
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Title.Length)
            .ThenBy(s => s.Index)
            .ToList();

        var winner = scored[0];
        var shortTitle = scored.Count > 1 ? TrimForShort(scored[1].Title) : TrimForShort(winner.Title);
        return new TitlePick(
            winner.Title,
            shortTitle,
            winner.Type,
            winner.Index,
            scored.Count > 1 ? scored[1].Index : winner.Index,
            scored.Select(s => (s.Title, s.Score, s.Type)).ToList());
    }
}
