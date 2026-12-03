// Short rules (fix #2, Rishi 2026-11-26, Shorts→long-form bridge).
//
// The Short is a prefix trim of the long-form script: the first N scenes
// that fit the vertical cap, plus the "Watch the full video" outro
// (see the vertical scene trim in Program.cs, RunWritePropsAsync and
// RunAssembleAsync). The payoff lives in Act 3, so the trim never includes
// it — but nothing in the trim guarantees the Short ENDS on an open loop.
// The last scene admitted by the budget is arbitrary: the Messi Short ended
// on "...these adjustments are part of a broader, mandatory review of the
// entire competition calendar." — a flat summary sentence, not a tease.
//
// The rule that actually governs the Short's content is the script guidance
// (TrendlineNowProfile LongFormContentRules: "THE SHORT IS THE OPENING" —
// the opening must end on an open loop and never state the outcome). This
// file is the mechanical backstop: it judges whether a trimmed Short ends
// on an open loop, so the trim sites can warn at --write-props / --assemble
// time instead of silently shipping a flat ending.
//
// It is deliberately a HEURISTIC and a WARNING, never a block: scenes carry
// no act/cliffhanger marker, so the check reads the last scene's final
// sentence — a question, an exclamation, or a forward-looking tease
// ("next", "coming", "will", "what happens", "at stake", ...). A verdict
// sentence ("...proving his dominance is far from over.") or a flat
// summary fails it. False negatives are possible (a forward-looking ending
// phrased without any of the markers), which is why this warns instead of
// failing the job: the reviewer decides, the rule in the profile guidance
// is what makes the next prep better.
//
// One Short only (Rishi 2026-11-29): the 2nd Short (payoff cut, its own
// title/thumbnail, 06:00-Toronto-next-morning hold) was removed —
// SecondShortOverlapsMainShort, PickSecondShortTitle,
// SecondShortHoldUntil and SecondShortHoldUntilFromFinish are gone with
// it, along with Shared/MorningHold.cs.

internal static class ShortRules
{
    // Forward-looking words/phrases in the last sentence of the Short's
    // final scene. Matched as case-insensitive substrings; kept generic on
    // purpose — story-specific words (a weekday, a team name) would make
    // the check pass for the wrong reason on the next story.
    private static readonly string[] OpenLoopMarkers =
    [
        "next", "coming", "ahead", "will", "yet to", "to come", "find out",
        "what happens", "nobody knows", "no one knows",
        "can he", "can she", "can they", "could he", "could she",
        "prepar", "await", "at stake", "on the line", "countdown", "loom",
    ];

    // True when the Short's last scene ends on an open loop: its final
    // sentence is a question, an exclamation, or a forward-looking tease.
    // An empty selection has nothing to judge (true); an empty last
    // narration cannot be an open loop (false).
    internal static bool ShortEndsOnOpenLoop(IReadOnlyList<Scene> shortScenes)
    {
        if (shortScenes.Count == 0)
            return true;

        var narration = (shortScenes[^1].Narration ?? "").Trim();
        if (narration.Length == 0)
            return false;
        if (narration.EndsWith('?') || narration.EndsWith('!'))
            return true;

        var last = LastSentence(narration).ToLowerInvariant();
        return OpenLoopMarkers.Any(m => last.Contains(m, StringComparison.Ordinal));
    }

    // The text after the last sentence boundary (". ", "? ", "! "), or the
    // whole narration when it is a single sentence. Narration here is plain
    // declarative sentences, so abbreviation edge cases ("Dr. Smith") do not
    // matter: a wrong split only ever judges the tail, never the head.
    private static string LastSentence(string narration)
    {
        var text = narration.Trim();
        var idx = Math.Max(
            Math.Max(text.LastIndexOf(". ", StringComparison.Ordinal),
                     text.LastIndexOf("? ", StringComparison.Ordinal)),
            text.LastIndexOf("! ", StringComparison.Ordinal));
        return idx < 0 ? text : text[(idx + 2)..].Trim();
    }
}
