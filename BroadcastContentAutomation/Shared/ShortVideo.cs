namespace GiggleGarden.Shared;

// One Short only (Rishi 2026-11-29): each video has a single Short —
// the main Short, the first ~11 scenes, hook first. The 2nd Short
// ("-short2", a payoff cut held to 06:00 Toronto the morning after the
// main Short went live) was removed, along with its hold (Shared/
// MorningHold.cs) and its uploader special-casing.
//
// One definition of the naming, shared by the finish step (Python mirrors
// it by string), the uploader scan/dispatch, the sibling lookup, and the
// quota guard — a Short is a video of its own (it has a sidecar), never a
// derivative like the story60 cut.
public static class ShortVideo
{
    public const string Suffix = "-short";

    public static bool IsShort(string videoPath) =>
        Path.GetExtension(videoPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileNameWithoutExtension(videoPath).EndsWith(Suffix, StringComparison.OrdinalIgnoreCase);

    // The long-form slug for a Short file ("<slug>-en-short" -> "<slug>-en"),
    // or null when the file is not a Short. The long-form's description
    // links the Short — the "Full story here" link lives on the Short.
    public static string? LongFormSlug(string fileNameWithoutExtension)
    {
        if (fileNameWithoutExtension.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
            return fileNameWithoutExtension[..^Suffix.Length];
        return null;
    }
}
