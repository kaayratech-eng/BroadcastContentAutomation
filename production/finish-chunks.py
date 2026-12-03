#!/usr/bin/env python3
"""Finish one orientation of a job from rendered chunks.

Generalizes work/finish-landscape-inanna.py and
work/gigglegarden/finish-giggle-test2.py: replicates exactly what VideoGen's
--assemble does after the Remotion render for that orientation (see
Program.cs RunAssembleAsync), because the render was done in frame-exact
chunks via production/render-chunks.sh instead of one --assemble invocation:
  1. Verify every chunk (ffprobe duration vs the range from
     production/chunk_ranges.py — same module render-chunks.sh uses).
  2. Concatenate the chunks (ffmpeg concat demuxer, stream copy).
  3. Delivery gate + loudness (same as NormalizeLoudnessAsync): video must
     be limited-range yuv420p (re-encode with
     scale=in_range=pc:out_range=tv,format=yuv420p if not); audio loudnorm
     to -14 LUFS (TP -1.5, LRA 11), AAC 128k, -ar 48000 (loudnorm resamples
     to 96 kHz if -ar is omitted — the Medusa bug).
  4. Write the SRT. Cues come from the PROPS scenes (captionText +
     durationInSeconds), not script.json: for a trimmed long-form teaser
     the props hold the 8 rendered scenes while script.json holds all 81,
     and the old giggle finish script's script.json SRT would write cues
     past the end of the video.
  5. Landscape only: build the 1280x720 thumbnail, preferring
     script.Scenes[0].LandscapeImagePath (same as --assemble), then
     scene00-art.png / scene00-art-landscape.png, then a frame extracted
     from the finished landscape. Vertical only: build the designed
     1080x1920 thumbnail from the star art (scene00-art.png) with 1-3
     hook words from the title; a missing thumbnail never blocks the
     finish, but a missing star art fails the vertical start-frame
     check (see 7).
  6. Write the sidecar JSON (Approved False) exactly as --assemble does:
     vertical title is the plain script title (Text.Fit to 100, no
     " #Shorts" suffix — YouTube auto-detects Shorts from the vertical
     format), description is the ReelsCaption rebuilt with the
     canonical hashtags from the long-form Description, plus the
     #Shorts marker; caption overrides for IG/FB/TikTok/Threads use the
     canonical captions; Tags always carry the brand BaseTags first
     (TrendlineNowProfile.BaseTags); landscape title as-is, description + chapters
     (long-form only, <=12, first 0:00, first-sentence labels) +
     CommentPrompt, thumbnail path. Targets/MadeForKids come from
     production/config.json.
  7. Verify the final file (ffprobe dims/duration/pix_fmt/sample rate,
     loudness measurement).

Usage:
  finish-chunks.py --job <jobdir> --orientation vertical|landscape [--dry-run] [--check-only]
--dry-run prints what it would do and writes nothing. --check-only verifies
the chunks and (if present) the final file, and writes nothing; exit 0
means the orientation is finished and valid. --check-final-only verifies
only the final file + sidecar + SRT (no chunks needed — the case where
--assemble itself rendered and finished the orientation). --check-chunks-only
verifies only the chunks (the case where the final is missing but the chunks
are ready to be finished). Exits non-zero if the checked thing is missing
or invalid.
"""
import argparse
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unicodedata

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
from chunk_ranges import compute_ranges, scene_starts  # noqa: E402


def sha256_file(path):
    import hashlib
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def parse_srt(path):
    """Parse an SRT file, returning a list of (start_s, end_s, text).
    Raises ValueError if any cue block is malformed (bad index, bad
    timestamp line, or empty text). Used by check_final so a truncated
    SRT written by a killed finish cannot pass as valid."""
    import re
    with open(path, encoding="utf-8") as f:
        text = f.read()
    blocks = [b.strip() for b in re.split(r"\n\s*\n", text.strip()) if b.strip()]
    cues = []
    ts_re = re.compile(r"^(\d+):(\d+):(\d+),(\d+) --> (\d+):(\d+):(\d+),(\d+)$")
    for b in blocks:
        lines = b.splitlines()
        if len(lines) < 3:
            raise ValueError(f"malformed cue block: {b[:80]!r}")
        try:
            int(lines[0].strip())
        except ValueError:
            raise ValueError(f"cue index is not an integer: {lines[0]!r}")
        m = ts_re.match(lines[1].strip())
        if not m:
            raise ValueError(f"bad timestamp line: {lines[1]!r}")
        def to_s(h, mi, s, ms):
            return int(h) * 3600 + int(mi) * 60 + int(s) + int(ms) / 1000.0
        start = to_s(*m.groups()[:4])
        end = to_s(*m.groups()[4:])
        if end <= start:
            raise ValueError(f"cue ends before it starts: {lines[1]!r}")
        cues.append((start, end, "\n".join(lines[2:])))
    return cues

CONFIG = json.load(open(os.path.join(HERE, "config.json")))
POST_NARRATION_HOLD = CONFIG["queue_policy"]["post_narration_hold_seconds"]
VIDEOS_DIR = CONFIG["videos_dir"]


def run(cmd, check=True):
    r = subprocess.run(cmd, capture_output=True, text=True)
    if check and r.returncode != 0:
        print("FAILED:", " ".join(cmd), file=sys.stderr)
        print(r.stdout[-2000:], file=sys.stderr)
        print(r.stderr[-2000:], file=sys.stderr)
        sys.exit(1)
    return r


def probe_duration(path):
    r = run(["ffprobe", "-v", "error", "-show_entries", "format=duration",
             "-of", "csv=p=0", path])
    return float(r.stdout.strip())


def probe_video_format(path):
    """Return a dict {pix_fmt, color_range, width, height, codec_name}.
    Uses -of json: the csv writer emits stream fields in ffprobe's
    internal order (not the requested order), so positional parsing
    mislabels them."""
    r = run(["ffprobe", "-v", "error", "-select_streams", "v:0",
             "-show_entries", "stream=pix_fmt,color_range,width,height,codec_name",
             "-of", "json", path])
    streams = json.loads(r.stdout).get("streams", [])
    return streams[0] if streams else {}


def probe_audio_rate(path):
    """Return a dict {sample_rate, channels, codec_name} for stream a:0."""
    r = run(["ffprobe", "-v", "error", "-select_streams", "a:0",
             "-show_entries", "stream=sample_rate,channels,codec_name",
             "-of", "json", path])
    streams = json.loads(r.stdout).get("streams", [])
    return streams[0] if streams else {}


def fmt_srt(total_seconds):
    total_ms = int(total_seconds * 1000)
    h, rem = divmod(total_ms, 3600000)
    m, rem = divmod(rem, 60000)
    s, ms = divmod(rem, 1000)
    return f"{h:02d}:{m:02d}:{s:02d},{ms:03d}"


def slug(value, max_length=50):
    """Text.Slug (Shared/Text.cs): ASCII alphanumerics, runs of anything else
    collapse to one '-', trimmed, truncated to 50 chars."""
    if not value or not value.strip():
        return "video"
    out = []
    last_dash = False
    for ch in value.strip().lower():
        if ("a" <= ch <= "z") or ("0" <= ch <= "9"):
            out.append(ch)
            last_dash = False
        elif not last_dash and out:
            out.append("-")
            last_dash = True
    s = "".join(out).strip("-")
    if len(s) > max_length:
        s = s[:max_length].rstrip("-")
    return s or "video"


def utf16_len(s):
    return len(s.encode("utf-16-le")) // 2


def fit(value, max_length, ellipsis="…"):
    """Text.Fit (Shared/Text.cs): truncate to maxLength UTF-16 code units
    without splitting a surrogate pair or (preferably) a word."""
    if not value or utf16_len(value) <= max_length:
        return value or ""
    if max_length <= len(ellipsis):
        return value[:max_length]
    cut = max_length - len(ellipsis)
    # Don't split a surrogate pair (astral char = 2 UTF-16 units).
    while cut > 0 and utf16_len(value[:cut]) > cut:
        cut -= 1
    # Prefer a word boundary in the back two-thirds.
    last_space = value.rfind(" ", 0, max(0, cut - 1))
    if last_space > cut * 2 // 3:
        cut = last_space
    return value[:cut].rstrip() + ellipsis


def trim_tags(tags):
    kept, total, seen = [], 0, set()
    for tag in tags:
        low = tag.lower()
        if low in seen:
            continue
        seen.add(low)
        cost = len(tag) + 1
        if kept and total + cost > 500:
            break
        kept.append(tag)
        total += cost
    return kept


# Brand BaseTags — the same list as TrendlineNowProfile.BaseTags
# (VideoGen/TrendlineNowProfile.cs). Re-applied at sidecar-write time
# (not trusted from script["Tags"]): a panel hand-edit that stripped
# them used to ship a video without them (the last 4 shipped videos
# lack them). The finish context carries no profile BaseTags, so the
# list is hardcoded here with its source named — do not invent
# different tags.
BASE_TAGS = ["spotlight now", "bollywood", "hollywood", "celebrity news"]


def apply_base_tags(tags):
    """Prepend the brand BaseTags to a tag list, de-duplicated
    case-insensitively and normalized (lowercase, trimmed)."""
    seen, out = set(), []
    for tag in list(BASE_TAGS) + list(tags or []):
        t = (tag or "").strip().lower()
        if not t or t in seen:
            continue
        seen.add(t)
        out.append(t)
    return out


# Chapter rules (fix #8 port, mirroring VideoGen/Program.cs
# BuildChapters / ChapterLabel): at most 12 chapters, the first at
# 0:00, labels are the first complete sentence of the narration.
ABBREVIATIONS = {
    "mr", "mrs", "ms", "dr", "st", "jr", "sr", "vs", "etc", "e.g", "i.e",
    "u.s", "u.k", "d.c", "a.m", "p.m",
    # News-common titles (review #2 R5): "Sen. Cruz warned..." must not
    # be cut to just "Sen."
    "sen", "rep", "gov", "gen", "prof", "col",
}
MAX_CHAPTERS = 12
CHAPTER_MIN_GAP_SECONDS = 10.0
CHAPTER_LABEL_MAX_LENGTH = 200


def truncate_at_word(text, max_length):
    """Cut at a word boundary at <= max_length, never mid-word and never
    with an ellipsis — a safety net for a pathological first sentence."""
    if len(text) <= max_length:
        return text
    cut = text.rfind(" ", 0, max_length)
    return (text[:cut] if cut > 0 else text[:max_length]).rstrip()


def chapter_label(narration):
    """The first complete sentence of a scene's narration. A sentence
    ends at . ! or ? followed by a space and an uppercase letter (or
    the end of the string, optionally past a closing quote) — the word
    before the punctuation must not be an abbreviation, so "U.S." and
    "Mr." do not cut the label short."""
    text = (narration or "").strip()
    if not text:
        return "Untitled"
    for i, c in enumerate(text):
        if c not in ".!?":
            continue
        is_end = i == len(text) - 1
        # A closing quote right after the punctuation still ends the
        # sentence ("...works." then the end, or "...works." "Next...").
        k = i + 1
        if k < len(text) and text[k] in "\"'”’":
            k += 1
            if k == len(text):
                is_end = True
        next_is_space_upper = (
            k + 1 < len(text) and text[k] == " " and text[k + 1].isupper()
        )
        if not is_end and not next_is_space_upper:
            continue
        # Word immediately before this punctuation.
        word_start = text.rfind(" ", 0, i) + 1
        word = text[word_start:i]
        if len(word) == 1 and word.isupper():
            continue  # single-letter abbrev ("U.S.")
        if word.lower() in ABBREVIATIONS:
            continue
        return truncate_at_word(text[:k].strip(), CHAPTER_LABEL_MAX_LENGTH)
    return truncate_at_word(text, CHAPTER_LABEL_MAX_LENGTH)


def build_chapters(scenes, starts, fps, brief_scenes=None):
    """Chapter list from script scenes, mirroring VideoGen/Program.cs
    BuildChapters (fix #8). The first chapter is at 0:00 — it covers
    the brief teaser (+ intro sting when there is no brief — the sting is
    skipped whenever a brief plays) and is labelled from the brief's
    opening line, or "Intro" when there is no brief (YouTube ignores a
    chapter list whose first timestamp is not 0:00). Then one chapter
    per VisualGroup boundary, capped at MAX_CHAPTERS total: when there
    are more boundaries than the remaining slots, evenly-spaced ones
    are kept in TIME (divide the span from the first to the last
    boundary into equal slots and take the boundary nearest each slot),
    so the chapters still span the whole video. Every chapter must be
    at least 10s after the previous one, or YouTube ignores the whole
    list. Chapter times come from the same per-scene frame starts
    chunk_ranges.py uses (starts[i]/fps), so they match the rendered
    video. `brief_scenes` are the script's BriefScenes (dicts with
    "Narration"); `starts` is the per-scene start-frame list from
    chunk_ranges.scene_starts (same order as `scenes`, with
    starts[len(scenes)] == total_frames)."""
    chapters = []
    brief = brief_scenes or []
    intro_label = chapter_label(brief[0]["Narration"]) if brief else "Intro"
    chapters.append(f"0:00 - {intro_label}")

    # Visual-group boundaries in the main scenes.
    boundaries = []
    last_group = None
    for i, sc in enumerate(scenes):
        if sc.get("VisualGroup") != last_group:
            cursor = starts[i] / fps if i < len(starts) else 0.0
            boundaries.append((cursor, sc["Narration"]))
            last_group = sc.get("VisualGroup")

    # Cap the total at MAX_CHAPTERS. When there are more boundaries than
    # the remaining slots, keep ones time-spaced (evenly spaced in TIME,
    # not by index): time spacing keeps chapters comfortably apart
    # instead of bunching two group changes that happen to fall a few
    # seconds apart.
    remaining = MAX_CHAPTERS - len(chapters)
    if len(boundaries) <= remaining:
        selected = boundaries
    else:
        selected = []
        first_time = boundaries[0][0]
        last_time = boundaries[-1][0]
        span = last_time - first_time
        used = set()
        for k in range(remaining):
            target = first_time + span * k / (remaining - 1) if remaining > 1 else first_time
            best, best_dist = -1, float("inf")
            for j, (t, _) in enumerate(boundaries):
                if j in used:
                    continue
                dist = abs(t - target)
                if dist < best_dist:
                    best_dist, best = dist, j
            if best >= 0:
                used.add(best)
                selected.append(boundaries[best])
        selected.sort(key=lambda b: b[0])

    # YouTube requires every chapter to be at least 10 seconds long.
    # Drop a boundary that lands less than 10s after the previously
    # kept chapter (the 0:00 chapter is at 0.0). The time-based
    # selection above makes this a no-op in practice; it is a safety
    # net for a pathological script whose groups all bunch together.
    kept = []
    last_kept = 0.0
    for start_seconds, narration in selected:
        if start_seconds - last_kept < CHAPTER_MIN_GAP_SECONDS:
            continue
        kept.append((start_seconds, narration))
        last_kept = start_seconds
    # Re-fill (R5): the filter above can drop the final boundary — or the
    # first selected one — and leave the list short with no last-beat
    # chapter. The re-fill pool is every boundary that is not already kept
    # (a filter-dropped boundary can never qualify — it sits <10s from a
    # kept chapter by construction — but a boundary time-spacing did NOT
    # select can): walk them in time order and add back any that sits
    # >= 10s from the 0:00 chapter and from every chapter already kept,
    # until the cap is reached.
    refill_candidates = sorted(
        [b for b in boundaries if b not in kept], key=lambda b: b[0])
    for start_seconds, narration in refill_candidates:
        if len(chapters) + len(kept) >= MAX_CHAPTERS:
            break
        if start_seconds < CHAPTER_MIN_GAP_SECONDS:
            continue
        if all(abs(k[0] - start_seconds) >= CHAPTER_MIN_GAP_SECONDS for k in kept):
            kept.append((start_seconds, narration))
    for start_seconds, narration in sorted(kept, key=lambda b: b[0]):
        chapters.append(
            f"{int(start_seconds // 60)}:{int(start_seconds % 60):02d} - {chapter_label(narration)}")
    return chapters


def extract_hashtags(text):
    """All #word tokens in a string, deduped case-insensitively keeping
    first occurrence — mirrors Program.cs ExtractHashtags
    (#[letter/digit/underscore]+)."""
    seen, tags = set(), []
    for m in re.findall(r"#[\w]+", text or ""):
        if m.lower() not in seen:
            seen.add(m.lower())
            tags.append(m)
    return tags


def canonical_hashtags(description):
    """The long-form Description's hashtag line is the single source of
    truth for a video's hashtags: the description's line 2 (channel first
    then topic). Prefer line 2 outright (R6) — a keyword-stuffing line
    elsewhere used to win the max-count contest and beat the intended
    line. Fall back to the max-count line only when line 2 carries no
    hashtags. Mirrors Program.cs CanonicalHashtags."""
    lines = (description or "").split("\n")
    if len(lines) > 1:
        line2 = extract_hashtags(lines[1])
        if line2:
            return line2
    best = []
    for line in lines:
        tags = extract_hashtags(line)
        if len(tags) > len(best):
            best = tags
    return best


def _cut_at_boundary(text, room):
    """Cut text to <= room characters at the last sentence/clause
    boundary at or before room — the last ".", "!", "?", ",", ";",
    "—" or space — so a caption is never truncated mid-word or
    mid-phrase. The boundary punctuation is kept ("...today." stays a
    complete sentence); a space boundary cuts before the space.
    Returns "" when no boundary exists within room."""
    if len(text) <= room:
        return text
    best = -1
    for i, ch in enumerate(text[:room]):
        if ch in ".!?,;\u2014 ":
            best = i
    if best < 0:
        return ""
    if text[best] == " ":
        return text[:best].rstrip()
    return text[:best + 1].rstrip()


def with_canonical_hashtags(caption, canonical, max_hashtags, max_length):
    """Rebuild a caption with the canonical hashtags: strip only the
    TRAILING hashtags the model put in, append up to max_hashtags
    canonical ones (the first ones are the most specific — channel, then
    topic), and fit the whole thing to max_length. The text is fit first
    and the hashtags appended last, so the hashtags are never the part
    that gets cut. When there are no canonical hashtags, the caption is
    left exactly as the model wrote it. Inline hashtags are part of the
    caption text and are kept ("Watch #GTA6 gameplay now" keeps #GTA6) —
    the old regex stripped every hashtag anywhere in the caption (R6).
    When the text does not fit in the room the tags leave, it is cut at
    a sentence/clause boundary (see _cut_at_boundary), never mid-word;
    when even a boundary cut would keep less than half the room — i.e.
    the cut would gut the caption — the least-specific (last) hashtag
    is dropped instead and the fit retried, until the text fits or the
    tags run out. Mirrors Program.cs WithCanonicalHashtags."""
    if not canonical:
        return fit(caption or "", max_length)
    text = re.sub(r"(\s+#[\w]+)+\s*$", "", caption or "")
    text = re.sub(r"\s{2,}", " ", text).strip()
    tags = list(canonical[:max_hashtags])
    if not tags:
        return fit(text, max_length)
    tag_str = " ".join(tags)
    room = max_length - len(tag_str) - 1
    # Floor guard (R6): if the canonical tags leave too little room for
    # any caption text, keep the text and drop the tags. The old code
    # clamped room to 0 and returned hashtags only, wiping the caption.
    min_caption_text_room = 20
    if room < min_caption_text_room:
        return fit(text, max_length)
    while tags:
        tag_str = " ".join(tags)
        room = max_length - len(tag_str) - 1
        if len(text) <= room:
            return f"{text} {tag_str}".strip()
        cut = _cut_at_boundary(text, room)
        # Use the boundary cut when it keeps a useful amount of the
        # caption (at least half the room); otherwise free room by
        # dropping the least-specific (last) hashtag and retry.
        if cut and len(cut) * 2 >= room:
            return f"{cut} {tag_str}".strip()
        tags = tags[:-1]
    # No tags left and the caption alone still exceeds max_length: cut
    # it at a boundary, falling back to a word-boundary fit when no
    # boundary survives.
    cut = _cut_at_boundary(text, max_length)
    if cut and len(cut) * 2 >= max_length:
        return cut
    return fit(text, max_length)


# One Short only (Rishi 2026-11-29): only the MAIN Short is produced
# (the opening hook cut). The 2nd Short — a payoff cut assembled from
# the job's own assets, with its own title/thumbnail and a 06:00
# Toronto next-morning publish hold — was removed: no second Short
# is assembled, titled, thumbnailed, or written to a sidecar.


def _ass_time(t):
    h = int(t // 3600)
    m = int((t % 3600) // 60)
    s = t % 60
    return f"{h}:{m:02d}:{s:05.2f}"


def _ahash_bits(px):
    """Pure half of the 8x8 average hash: 64 grayscale pixel values ->
    a 64-bit int with a 1 wherever the pixel is above the mean. Kept
    separate so the bit math is unit-testable without ffmpeg."""
    avg = sum(px) / len(px)
    bits = 0
    for i, p in enumerate(px):
        if p > avg:
            bits |= 1 << i
    return bits


def _ahash_8x8(path):
    """8x8 average hash of an image file, via ffmpeg (no PIL dependency:
    the finish step must not grow a new one). Returns a 64-bit int, or
    None when ffmpeg cannot read the file. Used by the start-frame check:
    the Short's frame 0 must be the star art, and the QualityGate's
    near-duplicate threshold (aHash distance <= 12) separates a match
    (0-2, measured live on the Taylor/Ariana main Shorts) from a
    different image (31-37, the 2nd Shorts' FLUX/Pexels openings)."""
    try:
        r = subprocess.run(["ffmpeg", "-v", "error", "-i", path, "-vf",
                            "scale=8:8,format=gray", "-f", "rawvideo", "-"],
                           capture_output=True, timeout=30)
    except Exception:
        return None
    if r.returncode != 0 or len(r.stdout) < 64:
        return None
    return _ahash_bits(list(r.stdout[:64]))


# Face-visibility check (Kylie 2026-12-02): the start-frame aHash only
# proves frame 0 IS the star art — the vertical center-crop can still
# cut the face off at an edge (the Kylie Short's frame 0 is the real
# Kylie+Kendall photo, but the face is off-frame right, so the Short
# opens on a faceless crop). The FINAL vertical frame 0 must therefore
# also show a detectable face FULLY inside the frame.
#
# Detector: OpenCV Haar cascades (opencv-python-headless, pip — free),
# frontal + profile, both directions. A face counts as visible only
# when its bounding box stays FACE_EDGE_MARGIN inside every edge.
#
# LIMITS (documented, by design): Haar cascades miss some faces —
# extreme profiles, heavy shadow, very dark skin against a dark
# background, illustrations, tiny faces. The check FAILS CLOSED on
# that: a star photo whose face the detector cannot see is rejected,
# and the operator swaps in a clear frontal star photo. That is the
# intended behaviour (a cover the detector cannot find a face in is
# not a safe cover), but it means the check can false-negative on a
# genuinely good frame — if that ever happens, the fix is a better
# detector (e.g. a DNN face model), not loosening the margin. The
# Durable OpenCV (2026-12-02): a system pip install of
# opencv-python-headless gets WIPED on service/VM restarts (wiped twice
# on Dec 2), which broke this check until someone reinstalled it. The
# durable copy lives in a persistent venv under ~/workspace, which
# survives restarts: ~/workspace/venvs/quality
# (opencv-python-headless 4.9.0.80, numpy pinned to 1.26.4 — the 4.9.0
# wheel is built against NumPy 1.x and will not import under NumPy 2).
# The fallback is in-code, not a shebang change, because
# finish-chunks.py is invoked three ways — direct exec (driver.sh,
# laptop-render.sh — shebang), `python3 production/finish-chunks.py`
# (short-first.sh), and as an imported module (test_finish_chunks.py)
# — and only the in-code fallback covers all three.
QUALITY_VENV = os.path.expanduser("~/workspace/venvs/quality")


def _quality_venv_sitepackages():
    """site-packages dirs of the durable quality venv (globbed, so the
    Python minor version is not hard-coded)."""
    import glob
    return glob.glob(os.path.join(QUALITY_VENV, "lib", "python*", "site-packages"))


def _import_cv2():
    """Import cv2, falling back to the durable venv's site-packages when
    the running interpreter has no opencv. Raises ImportError when
    neither location has it (the caller fails closed)."""
    try:
        import cv2
        return cv2
    except ImportError:
        pass
    for site in _quality_venv_sitepackages():
        if os.path.isdir(site) and site not in sys.path:
            sys.path.insert(0, site)
    import cv2  # raises ImportError if the venv has no opencv either
    return cv2


FACE_EDGE_MARGIN = 0.05


def check_frame0_face(frame_path, job_id=None):
    """Is a face present AND fully visible in this frame?
    Returns (ok, detail). Pure except for the cv2 import and the file
    read — the cascades ship with opencv-python-headless.
    Fail-closed: a missing frame, a missing cv2, an unloaded cascade,
    or no fully-visible face all return ok=False (the finish must not
    ship a Short whose cover face it cannot verify). The detail carries
    no job ident — the caller (check_short_start_frame) prefixes the
    job; the failure-logging rule is satisfied by that enclosing line."""
    if not os.path.exists(frame_path):
        return False, f"face check: frame missing ({frame_path})"
    try:
        cv2 = _import_cv2()
    except ImportError:
        return False, ("face check: opencv (cv2) is not installed — neither the "
                       "running interpreter nor the durable venv "
                       f"({QUALITY_VENV}) has opencv-python-headless; "
                       "reinstall it into the venv and re-run; the check FAILS "
                       "closed rather than passing a frame it cannot verify")
    try:
        base = cv2.data.haarcascades
        front = cv2.CascadeClassifier(os.path.join(base, "haarcascade_frontalface_default.xml"))
        prof = cv2.CascadeClassifier(os.path.join(base, "haarcascade_profileface.xml"))
        if front.empty() or prof.empty():
            return False, f"face check: Haar cascade failed to load from {base}"
        img = cv2.imread(frame_path)
        if img is None:
            return False, f"face check: could not read frame ({frame_path})"
        gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
        h_px, w_px = gray.shape
        faces = []
        faces += list(front.detectMultiScale(gray, scaleFactor=1.1, minNeighbors=5, minSize=(30, 30)))
        faces += list(prof.detectMultiScale(gray, scaleFactor=1.1, minNeighbors=5, minSize=(30, 30)))
        flipped = cv2.flip(gray, 1)
        for (x, y, w, h) in prof.detectMultiScale(flipped, scaleFactor=1.1, minNeighbors=5, minSize=(30, 30)):
            faces.append((w_px - x - w, y, w, h))
    except Exception as ex:
        return False, f"face check: detector error ({type(ex).__name__}: {ex})"
    visible = []
    cut_off = []
    for (x, y, w, h) in faces:
        box = (int(x), int(y), int(w), int(h))
        if (x >= FACE_EDGE_MARGIN * w_px and y >= FACE_EDGE_MARGIN * h_px
                and x + w <= (1 - FACE_EDGE_MARGIN) * w_px
                and y + h <= (1 - FACE_EDGE_MARGIN) * h_px):
            visible.append(box)
        else:
            cut_off.append(box)
    if visible:
        return True, (f"face check: {len(visible)} fully-visible face(s) "
                      f"({'; '.join(f'{x},{y} {w}x{h}' for x, y, w, h in visible)})")
    if cut_off:
        return False, (f"face check: {len(cut_off)} face(s) detected but ALL cut off at an edge "
                       f"({'; '.join(f'{x},{y} {w}x{h}' for x, y, w, h in cut_off)}) — "
                       "the star's face must be fully inside the frame")
    return False, "face check: no face detected in frame 0 — the Short must open on a clear, fully-visible star face"


# Named-person art-source gate (Kylie 2026-12-02): several Kylie scenes
# show the WRONG people — FLUX illustrations of generic people and
# Pexels stock photos of random strangers — for scenes whose narration
# names a specific star (Kylie, Timothee Chalamet, Kendall). Nothing
# checked that: the art pool records where each scene's art came from
# (scene.ArtSource) but no gate ever compared it to who the scene is
# about. The gate: for every scene whose narration names a specific
# person, the ArtSource must be a VERIFIED photo of that person — the
# Wikimedia Commons leg (real, freely-licensed photo) or "manual" (a
# human placed and verified it). Anything else (FLUX / illustration,
# Pexels stock, OVH filler, unknown, missing) is an ERROR. Fail-closed:
# an unknown or missing ArtSource on a named-person scene errors, it
# never passes silently.
#
# Which scenes "name a person": the narration is matched against
# (a) title persons — 2-word Tags whose normalised form appears in the
# normalised Title (full / first / last name), and (b) the ranked
# stars from StarRanking.cs (full / first / alias match — NO last-name
# matching, so "Brown" or "Swift" never false-positive on a common
# word). "remotion-visual" scenes (charts/tables) are exempt — they
# depict no person.
#
# KNOWN LIMITS: a scene that names only an unranked, non-title person
# (e.g. Kylie's scene 1 names "Pauline", Timothee's sister, by first
# name only; scene 9 names "Michael Rubin", who is neither ranked nor
# a title person) is NOT caught, and neither is a scene that refers to a
# person by pronoun only ("He said..."). The gate is a floor, not a
# proof of identity — a Commons photo of the WRONG star would still
# need the human eye (the Commons leg's subject check). The C# mirror
# (QualityGate.CheckImagesBatch step 6) enforces the same rule at
# prep time; this Python copy is the finish-time backstop for jobs
# prepped before the C# gate existed.
VERIFIED_PHOTO_ART_SOURCES = frozenset({"wikimedia-commons", "manual"})

# Surnames that are also ordinary English words ("a swift response",
# "a brown coat"). A title person's LAST name is only matched when it
# is NOT in this set — otherwise a Taylor Swift video would flag
# every scene that says "swift". Full name and first name still match.
COMMON_WORD_SURNAMES = frozenset({
    "swift", "brown", "white", "black", "green", "king", "stone",
    "long", "young", "ford", "cook", "reed", "fox", "wolf", "hart",
    "cross", "day", "march", "may", "june", "april", "winter",
    "summer", "snow", "rain", "rose", "gray", "grey", "hope", "grace",
    "faith", "joy", "love", "light", "star", "moon", "sun", "sky",
    "storm", "hall", "hill", "wood", "moore", "mills", "brooks",
    "watts", "lane", "shaw", "wells", "ward", "vale", "wren", "york",
    "steel", "sharp", "strong", "wise", "noble", "frank", "grant",
    "ball", "bell", "carr", "cox", "gill", "holt", "jay", "lowe",
    "mann", "nash", "neal", "owen", "pace", "rhodes", "rowe", "ryder",
    "shore", "spencer", "starr", "thorne", "vaughn", "walsh",
    "wilder", "zane", "banks", "woods", "fields", "frost", "chase",
    "hunt", "west", "north", "south", "east", "cole", "reid", "dean",
    "wade", "kane", "page", "rice",
})


def _normalise_name_text(text):
    """Lowercase, strip diacritics, punctuation -> space, collapse
    whitespace. So "Timothée Chalamet" matches "timothee chalamet"
    and "Kylie Jenner" matches "kylie jenner"."""
    if not text:
        return ""
    text = unicodedata.normalize("NFKD", text)
    text = "".join(ch for ch in text if not unicodedata.combining(ch))
    text = text.lower()
    text = re.sub(r"[^a-z0-9]+", " ", text)
    return re.sub(r"\s+", " ", text).strip()


def _default_star_ranking_path():
    """StarRanking.cs, resolved from this file's location (repo root
    is the parent of production/). Single source of truth for the
    ranked-star list — the same list the C# gate reads at runtime."""
    return os.path.normpath(os.path.join(
        HERE, "..", "BroadcastContentAutomation", "VideoGen", "StarRanking.cs"))


_RANKED_STARS_CACHE = {}


def _load_ranked_star_names(star_ranking_path=None):
    """Parse StarRanking.cs into [(full, first, [aliases])] normalised
    name tuples. Cached per path. Returns [] when the file cannot be
    read (the gate then still judges title persons)."""
    path = os.path.normpath(star_ranking_path or _default_star_ranking_path())
    if path in _RANKED_STARS_CACHE:
        return _RANKED_STARS_CACHE[path]
    stars = []
    try:
        with open(path, encoding="utf-8") as f:
            src = f.read()
    except Exception:
        _RANKED_STARS_CACHE[path] = stars
        return stars
    for m in re.finditer(
            r'new\s*\(\s*"([^"]+)"\s*,\s*[\d.]+\s*,\s*"[^"]*"\s*(?:,\s*\[([^\]]*)\]\s*)?\)', src):
        full = _normalise_name_text(m.group(1))
        if not full:
            continue
        aliases = [_normalise_name_text(a)
                   for a in re.findall(r'"([^"]+)"', m.group(2) or "")
                   if a.strip()]
        first = full.split(" ")[0]
        stars.append((full, first, aliases))
    _RANKED_STARS_CACHE[path] = stars
    return stars


def _title_persons(script):
    """2-word Tags whose normalised form appears in the normalised
    Title. Returns [(full, first, last)] normalised tuples."""
    title = _normalise_name_text(script.get("Title") or "")
    persons = []
    for tag in script.get("Tags") or []:
        norm = _normalise_name_text(tag)
        parts = norm.split(" ")
        if len(parts) != 2 or not norm:
            continue
        if norm in title:
            persons.append((norm, parts[0], parts[1]))
    return persons


def _persons_named_in(narration, title_persons, ranked_stars):
    """Which persons does this narration name? Returns a list of the
    normalised full names, in match order (title persons first, then
    ranked stars). Matching is on word boundaries in the normalised
    text: full name, first name, and (title persons only, and only
    when the surname is not a common word) last name; ranked stars
    also match on any listed alias. No last-name matching for ranked
    stars — "Brown"/"Swift" must never false-positive."""
    text = _normalise_name_text(narration or "")
    if not text:
        return []
    padded = f" {text} "
    named = []
    for (full, first, last) in title_persons:
        if (f" {full} " in padded or f" {first} " in padded
                or (last not in COMMON_WORD_SURNAMES and f" {last} " in padded)):
            named.append(full)
    for (full, first, aliases) in ranked_stars:
        if f" {full} " in padded or f" {first} " in padded:
            named.append(full)
            continue
        for alias in aliases:
            if alias and f" {alias} " in padded:
                named.append(full)
                break
    return named


def check_named_person_art(script, job_id=None, star_ranking_path=None):
    """Named-person art-source gate. For each scene whose narration
    names a specific person, the ArtSource must be a verified photo of
    that person ("wikimedia-commons" or "manual"). Returns a list of
    finding dicts {"scene", "person", "art_source", "message"} — one
    per violating scene, in scene order. Empty list = gate passes.
    "remotion-visual" scenes (SceneKind "visual") are exempt — they
    depict no person. Pure: reads only the script dict (and
    StarRanking.cs for the ranked-star list)."""
    ident = f"job {job_id}: " if job_id else ""
    title_persons = _title_persons(script)
    ranked_stars = _load_ranked_star_names(star_ranking_path)
    findings = []
    for i, scene in enumerate(script.get("Scenes") or []):
        if (scene.get("SceneKind") or "") == "visual":
            continue
        named = _persons_named_in(scene.get("Narration") or "",
                                  title_persons, ranked_stars)
        if not named:
            continue
        source = scene.get("ArtSource") or ""
        if source in VERIFIED_PHOTO_ART_SOURCES:
            continue
        person = named[0]
        if source:
            why = (f"art came from {source}, not a verified photo of {person}")
        else:
            why = (f"art source is missing/unknown — cannot verify it is a photo of {person}")
        findings.append({
            "scene": i,
            "person": person,
            "art_source": source,
            "message": (f"{ident}scene {i} names {person} but {why}; "
                        f"replace with a verified photo of {person} "
                        "(Wikimedia Commons / manual) before rendering"),
        })
    return findings


def check_named_person_art_file(job_dir, job_id=None):
    """Load <job_dir>/script.json and run the named-person art-source
    gate. Returns (ok, findings). When script.json is missing or
    unparseable the gate is SKIPPED with a warning (ok=True) — the
    gate needs the script, and a missing script is caught by main()'s
    load, not here; the finish must not fail twice for the same
    missing file."""
    script_path = os.path.join(job_dir, "script.json")
    if not os.path.exists(script_path):
        print(f"  warn: named-person art gate skipped — no script.json at {script_path}")
        return True, []
    try:
        with open(script_path, encoding="utf-8") as f:
            script = json.load(f)
    except Exception as ex:
        print(f"  warn: named-person art gate skipped — script.json unparseable: {ex}")
        return True, []
    findings = check_named_person_art(script, job_id=job_id or job_dir)
    return (not findings), findings


# ---------------------------------------------------------------------------
# Image-relevance gate (Rishi 2026-12-02)
# ---------------------------------------------------------------------------
# Every scene's image must be relevant to its narration and at least
# meet the video's storyline. The only relevance check before this was
# stock-subject-mismatch (QualityGate.cs step 5): a fixed list of ~20
# sports, Pexels context scenes only, Warning only, and it never looked
# at the image itself. It could not catch the Kylie defects — a FLUX
# illustration of a generic couple, a stock photo of random strangers,
# a phone close-up for a scene about sitting in traffic.
#
# Approach (evaluated 2026-12-02):
# - Local CLIP (ONNX, ViT-B/32 quantized) was SPIKED and REJECTED: on
#   the Kylie frames the irrelevant images scored HIGHER than the good
#   ones (similarity 0.226-0.258 for the bad frames vs 0.199-0.231 for
#   the good ones). CLIP measures generic concept overlap ("a couple",
#   "dinner"), not whether the image shows the specific people or
#   situation — and it does not know who Kylie Jenner is. No threshold
#   separates them. (Spike: ~/workspace/tmp/clip-spike/clip_spike.py.)
# - Cloudflare Workers AI vision was REJECTED: LLaVA-1.5-7B was
#   deprecated 2026-11-20 (HTTP 410 after that date); the replacement
#   (Moondream) is token-priced, and the 10,000-neuron/day budget is
#   already oversubscribed by FLUX.
# - Gemini vision (gemini-3.1-flash-lite) was CHOSEN: a VLM judge that
#   reasons about the specific content ("this shows an older couple,
#   not Timothee driving to Santa Barbara"). gemini-3.6-flash was
#   REJECTED: 20 requests/day free quota + frequent 503 overload.
#   The judge retries transient 429/503 with backoff inside
#   gemini_image.py, and the caller paces calls 6s apart.
#
# Calibration (live Gemini calls, 2026-12-02, frames in
# ~/workspace/tmp/kylie-review-frames/, narrations from
# job-20261202-001629/script.json). PASS = relevant, FLAG = irrelevant:
#   short-t0.jpg  (scene 0, Kylie+Kendall photo)      PASS score 75
#   short-t5.jpg  (scene 0, same photo, vertical)     PASS score 75
#   long-t0.jpg   (scene 0, Kylie+Kendall, 16:9)      PASS score 65
#   short-t15.jpg (scene 1, generic-couple illustr.)  FLAG score 10
#   short-t30.jpg (scene 2, random strangers)         FLAG score 10
#   short-t45.jpg (scene 4, phone close-up)           FLAG score 10
#   short-t60.jpg (scene 5, woman who is NOT Kylie)   FLAG score 10
#   long-t15.jpg  (scene 1, same illustration)        FLAG score 10
#   long-t30.jpg  (scene 2, same strangers)           FLAG score 10
#   long-t60.jpg  (scene 5, same illustration)        FLAG score 10
# 10/10 correct. Good images score 65-75, bad ones all score 10, so
# the thresholds sit in a wide empty band:
#   score < 40        -> Error   (clear mismatch; blocks the finish)
#   40 <= score < 60  -> Warning (borderline; logged, does not block)
#   score >= 60       -> pass
#
# Cost: ~3-5s per judge call + 6s pacing, ~9-11s per uncached scene,
# ~9 min for a fresh 57-scene video (one-time). Verdicts are cached in
# <jobDir>/relevance-cache.json keyed by image + narration + story
# hashes, so the finish backstop and re-runs only re-judge changed
# scenes. ~57 Gemini requests per video, ~11% of the 500/day free
# tier (shared with the script leg's handful of calls). When the judge
# API is unavailable after retries, the check WARNs (fail-open) and
# continues — a video must not stall on an infrastructure failure;
# the finding is logged so the operator knows relevance was not
# verified for that scene.
GEMINI_HELPER = "/home/hatch/workspace/custom-connectors/custom.gemini/bin/gemini_image.py"
RELEVANCE_JUDGE_MODEL = "gemini-3.1-flash-lite"
RELEVANCE_ERROR_BELOW = 40
RELEVANCE_WARN_BELOW = 60
RELEVANCE_JUDGE_PACE_SECONDS = 6
RELEVANCE_CACHE_FILENAME = "relevance-cache.json"


def _judge_image_relevance(image_path, narration, story, model=RELEVANCE_JUDGE_MODEL):
    """Call the Gemini judge helper once. Returns the verdict dict
    {"score", "relevant", "reason"} or None when the judge is
    unavailable (non-zero exit, timeout, unparseable output). The
    helper retries transient 429/503 internally with backoff."""
    try:
        r = subprocess.run(
            ["python3", GEMINI_HELPER, "judge",
             "--image", image_path, "--scene", narration, "--story", story,
             "--model", model],
            capture_output=True, text=True, timeout=300)
    except Exception as ex:
        print(f"  warn: relevance judge failed to run for {os.path.basename(image_path)}: {ex}")
        return None
    if r.returncode != 0:
        print(f"  warn: relevance judge unavailable for {os.path.basename(image_path)} "
              f"(exit {r.returncode}): {(r.stderr or '').strip()[:200]}")
        return None
    try:
        verdict = json.loads(r.stdout)
        score = int(verdict["score"])
        return {"score": score, "relevant": bool(verdict["relevant"]),
                "reason": str(verdict.get("reason", ""))[:200]}
    except (ValueError, KeyError, TypeError):
        print(f"  warn: relevance judge returned unparseable output for "
              f"{os.path.basename(image_path)}: {r.stdout[:200]}")
        return None


def _relevance_cache_path(job_dir):
    return os.path.join(job_dir, RELEVANCE_CACHE_FILENAME)


def _load_relevance_cache(job_dir, cache_path=None):
    """Load the relevance verdict cache. Returns {} when the file is
    missing or corrupt — a corrupt cache is re-judged, never trusted."""
    path = cache_path or _relevance_cache_path(job_dir)
    if not os.path.exists(path):
        return {}
    try:
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        if not isinstance(data, dict) or data.get("version") != 1:
            return {}
        entries = data.get("entries")
        return entries if isinstance(entries, dict) else {}
    except Exception as ex:
        print(f"  warn: relevance cache unreadable at {path} ({ex}) — re-judging all scenes")
        return {}


def _save_relevance_cache(job_dir, cache, cache_path=None, model=RELEVANCE_JUDGE_MODEL):
    path = cache_path or _relevance_cache_path(job_dir)
    try:
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"version": 1, "model": model, "entries": cache},
                      f, indent=1, sort_keys=True)
    except Exception as ex:
        print(f"  warn: could not save relevance cache at {path}: {ex}")


def _relevance_text_sha(narration, story):
    """Hash of the judged text (narration + story title). The cache
    entry is valid only when the image AND this text are unchanged.
    Mirrors QualityGate.CheckImageRelevance (C#): the hash input is
    narration + "\\n" + story, UTF-8, lowercase hex."""
    import hashlib
    return hashlib.sha256((narration + "\n" + story).encode("utf-8")).hexdigest()


def _clip_midframe_py(clip_path):
    """One still from the middle of a stock clip (ffmpeg). Returns
    (temp_png_path, None) — the caller deletes the temp file — or
    (None, reason). Mirrors QualityGate.ExtractClipMidFrame."""
    try:
        probe = subprocess.run(
            ["ffprobe", "-v", "error", "-show_entries", "format=duration",
             "-of", "csv=p=0", clip_path],
            capture_output=True, text=True, timeout=30)
        duration = float(probe.stdout.strip())
        if duration <= 0:
            return None, "could not probe duration"
    except Exception as ex:
        return None, f"could not probe duration ({ex})"
    tmp = tempfile.mktemp(prefix="rel-midframe-", suffix=".png")
    r = subprocess.run(
        ["ffmpeg", "-v", "error", "-y", "-ss", str(duration / 2),
         "-i", clip_path, "-frames:v", "1", tmp],
        capture_output=True, text=True, timeout=60)
    if r.returncode != 0 or not os.path.exists(tmp):
        return None, "ffmpeg could not extract a mid-frame"
    return tmp, None


def _resolve_scene_visual(scene, job_dir):
    """Resolve the image file to judge for one scene. Returns
    (path, temp_path_or_None, skip_reason_or_None). temp_path is a
    mid-frame temp file the caller must delete; it is None for art
    files. skip_reason is set when the scene has no image to judge
    (visual scenes, missing art) — the caller skips it silently; the
    image-exists check is the one that flags missing art."""
    kind = scene.get("SceneKind") or ""
    if kind == "visual":
        return None, None, "visual"
    if kind == "context":
        clip = scene.get("ClipPath") or ""
        if clip:
            full = clip if os.path.isabs(clip) else os.path.join(job_dir, clip)
            if not os.path.exists(full):
                return None, None, "clip missing"
            mid, why = _clip_midframe_py(full)
            if mid:
                return mid, mid, None
            return None, None, f"clip mid-frame unavailable ({why})"
        img = scene.get("ImagePath") or ""
        if img:
            full = img if os.path.isabs(img) else os.path.join(job_dir, img)
            if os.path.exists(full):
                return full, None, None
            return None, None, "image missing"
        return None, None, "no clip or image"
    art = scene.get("LandscapeImagePath") or scene.get("ImagePath") or ""
    if not art:
        return None, None, "no art path"
    full = art if os.path.isabs(art) else os.path.join(job_dir, art)
    if not os.path.exists(full):
        return None, None, "art missing"
    return full, None, None


def check_image_relevance(script, job_dir, job_id=None, judge=None, cache_path=None):
    """Image-relevance gate. Judges every scene's image against its
    narration + the video's storyline (title). Returns a list of
    finding dicts {"scene", "score", "severity", "message"} — one per
    scene that fails or warns, in scene order. Empty list = all pass.
    score < 40 -> "error"; 40-59 -> "warning"; >= 60 -> pass.
    `judge` is an injectable (image_path, narration, story) ->
    verdict-dict-or-None, for tests; the default calls the Gemini
    judge helper. Verdicts are cached (see the module note) so re-runs
    only re-judge changed scenes. When the judge is unavailable for a
    scene, the finding is a "warning" (fail-open) — the video must not
    stall on an infrastructure failure. Pure except for the judge
    subprocess calls and the cache file."""
    ident = f"job {job_id}: " if job_id else ""
    story = script.get("Title") or ""
    cache = _load_relevance_cache(job_dir, cache_path)
    dirty = False
    findings = []
    judged = 0
    for i, scene in enumerate(script.get("Scenes") or []):
        narration = scene.get("Narration") or ""
        visual, temp_path, skip = _resolve_scene_visual(scene, job_dir)
        try:
            if skip:
                continue
            image_sha = sha256_file(visual)
            text_sha = _relevance_text_sha(narration, story)
            entry = cache.get(str(i))
            verdict = None
            if (isinstance(entry, dict)
                    and entry.get("imageSha") == image_sha
                    and entry.get("textSha") == text_sha
                    and isinstance(entry.get("score"), int)):
                verdict = {"score": entry["score"],
                           "relevant": bool(entry.get("relevant")),
                           "reason": str(entry.get("reason", ""))}
            else:
                # Pace live API calls only — an injected (fake) judge
                # needs no pacing, and sleeping 6s per scene would stall
                # a 57-scene batch by ~6 min per check_image_relevance call.
                if judged and judge is None:
                    time.sleep(RELEVANCE_JUDGE_PACE_SECONDS)
                call = judge or _judge_image_relevance
                verdict = call(visual, narration, story)
                judged += 1
                if verdict is not None:
                    cache[str(i)] = {
                        "imageSha": image_sha, "textSha": text_sha,
                        "score": int(verdict["score"]),
                        "relevant": bool(verdict["relevant"]),
                        "reason": str(verdict.get("reason", ""))[:200],
                        "model": RELEVANCE_JUDGE_MODEL,
                    }
                    dirty = True
            if verdict is None:
                findings.append({
                    "scene": i, "score": None, "severity": "warning",
                    "message": (f"{ident}scene {i} relevance could not be judged "
                                f"(judge unavailable) — the image was not verified "
                                f"against the scene; check it by eye before upload"),
                })
                continue
            score = int(verdict["score"])
            if score >= RELEVANCE_WARN_BELOW:
                continue
            severity = "error" if score < RELEVANCE_ERROR_BELOW else "warning"
            verb = "does not illustrate" if severity == "error" else "only loosely matches"
            findings.append({
                "scene": i, "score": score, "severity": severity,
                "message": (f"{ident}scene {i} image {verb} the scene "
                            f"(relevance score {score}/100): "
                            f"{verdict.get('reason', '')} — replace it with an image "
                            f"that shows what the narration describes, or that at "
                            f"least meets the storyline"),
            })
        finally:
            if temp_path:
                try:
                    os.remove(temp_path)
                except OSError:
                    pass
    if dirty:
        _save_relevance_cache(job_dir, cache, cache_path)
    return findings


def check_image_relevance_file(job_dir, job_id=None, judge=None, cache_path=None):
    """Load <job_dir>/script.json and run the image-relevance gate.
    Returns (ok, findings): ok is False only when an ERROR-severity
    finding exists (a clear mismatch); warnings (borderline, or judge
    unavailable) do not fail the finish. When script.json is missing
    or unparseable the gate is SKIPPED with a warning (ok=True) — the
    gate needs the script, and a missing script is caught by main()'s
    load, not here."""
    script_path = os.path.join(job_dir, "script.json")
    if not os.path.exists(script_path):
        print(f"  warn: image-relevance gate skipped — no script.json at {script_path}")
        return True, []
    try:
        with open(script_path, encoding="utf-8") as f:
            script = json.load(f)
    except Exception as ex:
        print(f"  warn: image-relevance gate skipped — script.json unparseable: {ex}")
        return True, []
    findings = check_image_relevance(script, job_dir, job_id=job_id or job_dir,
                                     judge=judge, cache_path=cache_path)
    ok = not any(f.get("severity") == "error" for f in findings)
    return ok, findings


def check_short_start_frame(video_path, star_art_path, job_id=None):
    """Start-frame rule (Rishi 2026-11-28): a Short's frame 0 must be the
    clean star photo (no overlay text, no badge, no pill) — every
    platform's cover defaults to the video's first frame, so frame 0 IS
    the cover everywhere. Extracts frame 0 and compares its 8x8 average
    hash to the job's star art (scene00-art.png, the title-card photo).
    Returns (ok, detail): ok is False when frame 0 is not the star art
    (aHash distance > 12), or when either image cannot be read. The
    detail line names the distance and the frame-0 JPEG size (a small
    file is a softness hint — Ariana's soft frame 0 was 59 KB vs
    Taylor's sharp 111 KB at the same 1080x1920). Pure: no files left
    behind except the temp frame grab, which is removed."""
    ident = f"[{job_id}] " if job_id else ""
    if not os.path.exists(video_path):
        return (False, f"{ident}start-frame check: video missing ({video_path})")
    if not os.path.exists(star_art_path):
        return (False, f"{ident}start-frame check: star art missing ({star_art_path})")
    tmpdir = tempfile.mkdtemp(prefix="startframe-")
    try:
        frame0 = os.path.join(tmpdir, "frame0.jpg")
        r = run(["ffmpeg", "-v", "error", "-y", "-i", video_path,
                 "-frames:v", "1", frame0], check=False)
        if r.returncode != 0 or not os.path.exists(frame0):
            return (False, f"{ident}start-frame check: could not extract frame 0 from {os.path.basename(video_path)}")
        h_frame = _ahash_8x8(frame0)
        h_star = _ahash_8x8(star_art_path)
        if h_frame is None or h_star is None:
            return (False, f"{ident}start-frame check: could not hash frame 0 or the star art")
        dist = bin(h_frame ^ h_star).count("1")
        size = os.path.getsize(frame0)
        detail = (f"{ident}start-frame check: {os.path.basename(video_path)} frame 0 vs star art "
                  f"aHash distance {dist}/64 (threshold <= 12), frame-0 JPEG {size} bytes")
        if dist > 12:
            return (False, detail + " — frame 0 is NOT the star photo")
        if size < 80_000:
            detail += " — frame 0 is small for 1080x1920; check the star photo is sharp (a soft source upscales soft)"
        # Face-visibility check (Kylie 2026-12-02): the aHash above only
        # proves frame 0 IS the star art — the vertical center-crop can
        # still cut the face off at an edge (Kylie's frame 0 passed the
        # aHash and showed no face). The face must be present AND fully
        # inside the frame; a cut-off or undetectable face FAILS the
        # finish (the Short's cover is its first frame everywhere).
        face_ok, face_detail = check_frame0_face(frame0, job_id=job_id)
        detail += f"; {face_detail}"
        if not face_ok:
            return (False, detail + " — the star's face must be fully visible in the Short's frame 0")
        return (True, detail)
    finally:
        shutil.rmtree(tmpdir, ignore_errors=True)


def pick_short_title(script):
    """The main Short's own title (fix #7, Rishi 2026-11-28): variant 2
    (TitleVariants[1], already trimmed to <=60 by the pick rule) when
    the prep applied the title pick (TitlePickApplied); otherwise the
    plain script title (legacy behaviour — jobs prepped before the fix
    keep the plain title, and the pick rule applies to new preps from
    Taylor onward). Short-first (playbook #3): the Short IS the product,
    so it takes the winner itself (TitleVariants[0] = script.Title),
    trimmed to <=60. Mirrors VideoGen/Program.cs RunAssembleAsync, which
    writes the same Short sidecar for local --assemble renders."""
    variants = script.get("TitleVariants") or []
    if script.get("ShortFirst"):
        if script.get("TitlePickApplied") and variants and (variants[0] or "").strip():
            return fit(variants[0], 60)
        return fit(script["Title"], 60)
    if script.get("TitlePickApplied") and len(variants) > 1 and (variants[1] or "").strip():
        return fit(variants[1], 60)
    return fit(script["Title"], 100)


# Designed vertical thumbnail (Fix 6, Python side) — mirrors
# VideoGen/ThumbnailBuilder.cs (fix #3, 1280x720 landscape variants),
# adapted to the 1080x1920 vertical Short: the base is the job's star
# art (scene00-art.png, the sharp source — never a video frame), the
# overlay is 1-3 hook words from the title, and the mobile legibility
# check is the same geometric check (cap height at 320px wide). The
# C# builder's star-name exclusion needs StarRanking.TryMatchStar,
# which has no Python equivalent in the finish path, so
# derive_overlay_words takes an optional star_name (None here: the
# finish passes none, and the v1 payoff words rarely contain it).
THUMBNAIL_STOPWORDS = {
    "A", "AN", "THE", "OF", "TO", "IN", "ON", "FOR", "AND", "OR",
    "HIS", "HER", "ITS", "WITH", "AFTER", "BEFORE", "IS", "ARE",
    "WAS", "WERE", "BE", "BY", "AT", "FROM", "AS", "IT", "S",
    "THAT", "COULD", "WOULD", "WILL", "CAN", "HE", "SHE", "THEY",
    "THIS", "WHAT", "WHY", "HOW", "WHEN", "UP", "DOWN", "OUT",
    "OFF", "NEW", "HERE", "MEANS",
}
THUMBNAIL_FONT_PATH = "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"


def _thumbnail_tokenize(text):
    """Title tokens, uppercased: runs of letters/digits; single
    letters are initials/possessive fragments and are dropped, digits
    ("GTA 6") stay. Mirrors ThumbnailBuilder.Tokenize."""
    tokens, buf = [], []
    for ch in (text or ""):
        if ch.isalnum():
            buf.append(ch.upper())
        elif buf:
            tokens.append("".join(buf))
            buf = []
    if buf:
        tokens.append("".join(buf))
    return [t for t in tokens if len(t) > 1 or t[0].isdigit()]


def derive_overlay_words(title, star_name=None):
    """1-3 overlay words per variant, derived from the title with a
    mechanical rule (no model call): significant words = title tokens
    minus stopwords, minus the star's name, minus single letters.
    v1 = last two (the payoff/stakes, usually after the dash),
    v2 = first two (the topic), v3 = longest single word (ties: the
    earliest). Mirrors ThumbnailBuilder.DeriveOverlayWords."""
    star_tokens = set(_thumbnail_tokenize(star_name)) if star_name else set()
    words = [t for t in _thumbnail_tokenize(title)
             if t not in THUMBNAIL_STOPWORDS and t not in star_tokens]
    if not words:
        return ("SPOTLIGHT", "SPOTLIGHT", "SPOTLIGHT")
    if len(words) == 1:
        return (words[0], words[0], words[0])
    v1 = " ".join(words[-2:])
    v2 = " ".join(words[:2])
    v3 = max(words, key=len)
    return (v1, v2, v3)


def fit_thumbnail_font_size(words, max_width_px=900):
    """Bold-cap font size that fits the words in a max_width_px band.
    DejaVu Sans Bold caps average ~0.70em advance. Clamped to
    [60, 100]. Mirrors ThumbnailBuilder.FitFontSize."""
    if not (words or "").strip():
        return 100
    fitted = int(max_width_px / (0.70 * len(words)))
    return max(60, min(100, fitted))


def check_mobile_legibility(font_size_px, canvas_width_px=1080):
    """320px mobile legibility check (a geometric check, not OCR).
    The overlay is drawn at canvas_width_px wide and the phone renders
    it at 320px, so the cap height shrinks by 320/canvas_width_px;
    DejaVu caps are ~0.73em. PASS needs >= 9px cap height at 320px
    wide and a font size >= 60. Mirrors
    ThumbnailBuilder.CheckMobileLegibility (whose canvas is 1280px
    wide for landscape; the vertical canvas is 1080px). Returns
    (text_height_at_320px, pass)."""
    height = font_size_px * 0.73 * 320.0 / canvas_width_px
    return (height, height >= 9.0 and font_size_px >= 60)


def build_vertical_thumbnail(job_dir, title, final_path, star_name=None):
    """Build the designed 1080x1920 thumbnail for a vertical final:
    the job's star art (scene00-art.png) cover-cropped to 1080x1920
    (top-biased, where the face is) with the v1 payoff words burned
    in as a white bold overlay on a dark band in the lower third.
    Writes "<slug>-en-short.thumb.jpg" next to the Short mp4 (same
    stem as the Short file) and returns its path, or None when it
    cannot be built. A missing thumbnail must never block a video:
    missing star art, a missing PIL/font, or any build error logs a
    loud warning and returns None. PIL is imported lazily so the
    finish still runs where PIL is not installed."""
    star_art = os.path.join(job_dir, "scene00-art.png")
    out_path = os.path.splitext(final_path)[0] + ".thumb.jpg"
    if not os.path.exists(star_art):
        print(f"  WARNING: designed vertical thumbnail skipped — no star art at {star_art}",
              file=sys.stderr)
        return None
    try:
        from PIL import Image, ImageDraw, ImageFont, ImageOps
    except ImportError:
        print("  WARNING: designed vertical thumbnail skipped — PIL is not installed",
              file=sys.stderr)
        return None
    if not os.path.exists(THUMBNAIL_FONT_PATH):
        print(f"  WARNING: designed vertical thumbnail skipped — no bold font at {THUMBNAIL_FONT_PATH}",
              file=sys.stderr)
        return None
    try:
        words, _, _ = derive_overlay_words(title, star_name)
        font_size = fit_thumbnail_font_size(words)
        # Measure-and-shrink safety net (never below 48px) so the words
        # never overflow the frame, whatever the 0.70em estimate says.
        font = ImageFont.truetype(THUMBNAIL_FONT_PATH, font_size)
        while font_size > 48 and font.getlength(words) > 980:
            font_size -= 4
            font = ImageFont.truetype(THUMBNAIL_FONT_PATH, font_size)
        # Wrap to lines only if the words still do not fit on one line.
        lines = [words]
        if font.getlength(words) > 980:
            lines, line = [], ""
            for word in words.split(" "):
                trial = f"{line} {word}".strip()
                if line and font.getlength(trial) > 980:
                    lines.append(line)
                    line = word
                else:
                    line = trial
            if line:
                lines.append(line)
        img = Image.open(star_art).convert("RGB")
        img = ImageOps.fit(img, (1080, 1920), method=Image.LANCZOS,
                           centering=(0.5, 0.25))
        overlay = Image.new("RGBA", img.size, (0, 0, 0, 0))
        draw = ImageDraw.Draw(overlay)
        line_height = int(font_size * 1.25)
        block_h = line_height * len(lines)
        # Lower third: the block's bottom edge sits at y=1700, clear of
        # the bottom UI strip on Shorts/Reels.
        block_top = 1700 - block_h
        draw.rectangle([0, block_top - 24, 1080, 1700 + 24], fill=(0, 0, 0, 150))
        img = Image.alpha_composite(img.convert("RGBA"), overlay).convert("RGB")
        draw = ImageDraw.Draw(img)
        stroke = max(2, font_size // 15)
        for i, line in enumerate(lines):
            line_w = font.getlength(line)
            draw.text(((1080 - line_w) / 2, block_top + i * line_height),
                      line, font=font, fill=(255, 255, 255),
                      stroke_width=stroke, stroke_fill=(0, 0, 0))
        img.save(out_path, "JPEG", quality=90)
        text_height, mobile_pass = check_mobile_legibility(font_size)
        print(f"  Thumbnail: {os.path.basename(out_path)} words='{words}' "
              f"font={font_size} 320px text height={text_height:.1f}px "
              f"mobile-check={'PASS' if mobile_pass else 'WARN'}.")
        if not mobile_pass:
            print(f"  WARNING: vertical thumbnail mobile legibility check failed "
                  f"(text height {text_height:.1f}px at 320px wide) — thumbnail still written",
                  file=sys.stderr)
        return out_path
    except Exception as ex:
        print(f"  WARNING: designed vertical thumbnail failed ({ex}) — continuing without one",
              file=sys.stderr)
        return None



def atomic_write(path, text, encoding="utf-8"):
    """Write via temp file + os.replace so a kill mid-write never leaves a
    truncated file at the real path (a partial sidecar/SRT/concat-list used
    to pass the existence-only checks)."""
    tmp = path + ".tmp"
    with open(tmp, "w", encoding=encoding) as f:
        f.write(text)
    os.replace(tmp, path)


def dump_sidecar(path, sidecar):
    sidecar = {k: v for k, v in sidecar.items() if v is not None}
    text = json.dumps(sidecar, indent=2, ensure_ascii=True)
    # Match System.Text.Json's default escaping (& and ' as \u0026 / \u0027).
    text = text.replace("&", "\\u0026").replace("'", "\\u0027")
    atomic_write(path, text)


# L9 — interruption tracking. A VM reboot mid-finish used to leave no
# record of how far the finish got (concat done? loudnorm done? SRT /
# sidecar written?). _FINISH_CTX is the current step; the signal handler
# logs it and aborts via KeyboardInterrupt, which also kills the ffmpeg
# child mid-call and runs the loudnorm-temp finally cleanup.
_FINISH_CTX = {"job": None, "orientation": None, "step": "starting"}


def _finish_signal_handler(signum, frame):
    job = _FINISH_CTX.get("job") or "?"
    ori = _FINISH_CTX.get("orientation") or "?"
    step = _FINISH_CTX.get("step") or "?"
    name = ("SIGTERM" if signum == signal.SIGTERM else
            "SIGINT" if signum == signal.SIGINT else f"signal {signum}")
    print(f"finish interrupted at {step} (job {job} {ori}) — received {name}; partial outputs are untrusted, next run re-validates",
          file=sys.stderr, flush=True)
    raise KeyboardInterrupt


def _install_finish_signal_handlers():
    try:
        signal.signal(signal.SIGTERM, _finish_signal_handler)
        signal.signal(signal.SIGINT, _finish_signal_handler)
    except ValueError:
        # Not the main thread (e.g. imported by a test harness) — signal
        # handlers can only be installed there; the finish still runs.
        print("  WARNING: could not install finish signal handlers (not main thread)", file=sys.stderr)


def cleanup_orphaned_finish_temps(final, chunks_dir, prefix):
    """Remove temp files left by a finish killed mid-run (L9) and log
    them, so the next run notes the orphans instead of silently
    overwriting them. Loudnorm temps are per-pid: only a temp whose pid
    is dead is removed (a live pid means another finish is running).
    The joined file is recreated by concat on every run, so a stale one
    is safe to remove."""
    basename = os.path.basename(final)
    try:
        names = os.listdir(tempfile.gettempdir())
    except OSError:
        names = []
    for name in names:
        if not (name.startswith(basename + ".loud-") and name.endswith(".mp4")):
            continue
        path = os.path.join(tempfile.gettempdir(), name)
        pid = name[len(basename + ".loud-"):-len(".mp4")]
        try:
            os.kill(int(pid), 0)
            continue  # pid alive: another finish is using it
        except (ValueError, ProcessLookupError, PermissionError):
            pass
        print(f"  finish: removing orphaned loudnorm temp from interrupted run: {path}")
        try:
            os.remove(path)
        except OSError as ex:
            print(f"  WARNING: could not remove orphaned temp {path}: {ex}")
    joined = os.path.join(chunks_dir, f"{prefix}-joined.mp4")
    if os.path.exists(joined):
        print(f"  finish: removing orphaned joined file from interrupted run: {joined}")
        try:
            os.remove(joined)
        except OSError as ex:
            print(f"  WARNING: could not remove orphaned joined file {joined}: {ex}")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--job", required=True)
    ap.add_argument("--orientation", required=True, choices=["vertical", "landscape"])
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--check-only", action="store_true")
    ap.add_argument("--check-final-only", action="store_true")
    ap.add_argument("--check-chunks-only", action="store_true")
    args = ap.parse_args()

    job = os.path.abspath(args.job)
    orientation = args.orientation
    # L9: track the current step so a kill mid-finish is logged with the
    # step reached, not just a silent death.
    _FINISH_CTX["job"] = os.path.basename(job)
    _FINISH_CTX["orientation"] = orientation
    _FINISH_CTX["step"] = "1-verify-chunks"
    _install_finish_signal_handlers()
    print(f"finish started: job {_FINISH_CTX['job']} orientation {orientation} step 1-verify-chunks")
    w, h = (1080, 1920) if orientation == "vertical" else (1920, 1080)
    prefix = orientation
    props_path = os.path.join(job, f"remotion-props-{w}x{h}.json")
    if not os.path.exists(props_path):
        print(f"PROPS MISSING: {props_path}", file=sys.stderr)
        return 2
    # L58: a bad script.json / props, an unknown profile or a missing
    # title used to exit 1 via an uncaught traceback, with no
    # FINISH FAILED line naming the job — wrap the load/config block so
    # the failure is one clean log line (job + orientation + reason).
    try:
        with open(os.path.join(job, "script.json")) as f:
            script = json.load(f)
        with open(props_path) as f:
            props = json.load(f)
        profile_id = script.get("Profile") or "gigglegarden"
        prof = CONFIG["profiles"][profile_id]
        lang = script.get("Language", "en")
        out_dir = os.path.join(VIDEOS_DIR, profile_id)
        slug_base = slug(script["Title"])
    except Exception as ex:
        print(f"FINISH FAILED: job {job} orientation {orientation}: {type(ex).__name__}: {ex}", file=sys.stderr)
        return 1
    final = os.path.join(out_dir, f"{slug_base}-{lang}" + ("-short.mp4" if orientation == "vertical" else ".mp4"))
    chunks_dir = os.path.join(job, f"chunks-{prefix}")
    # Landscape chunks are shorter (2026-11-23): scenes_per_chunk_landscape
    # overrides the default for landscape only; vertical keeps 5 so its
    # finished chunks stay valid. render-chunks.sh applies the same rule.
    spc = CONFIG["render"].get("scenes_per_chunk_landscape", CONFIG["render"]["scenes_per_chunk"]) if orientation == "landscape" else CONFIG["render"]["scenes_per_chunk"]
    total_frames, ranges = compute_ranges(props_path, spc)
    prop_scenes = props["scenes"]
    fps = props.get("fps", 30)
    # Single source of truth for per-scene start frames (brief + intro
    # included) — shared by the SRT writer and build_chapters below, and
    # identical to what chunk_ranges.py used for the chunk ranges.
    brief_starts, starts, _, _, tf = scene_starts(props)

    print(f"job: {job}")
    print(f"orientation: {orientation} -> {final}")
    print(f"profile: {profile_id} (MadeForKids={prof['made_for_kids']}) total_frames={total_frames} chunks={len(ranges)}")

    # --check-final-only: is the orientation already finished by --assemble
    # (final + sidecar + SRT valid)? No chunks needed.
    if args.check_final_only:
        return check_final(final, w, h, total_frames, fps, job=job)
    # --check-chunks-only: are all chunks present and valid (ready to finish)?
    if args.check_chunks_only:
        return check_chunks(chunks_dir, prefix, ranges, props_path, fps)

    # 1. Verify chunks.
    rc = check_chunks(chunks_dir, prefix, ranges, props_path, fps)
    if rc != 0:
        return rc
    print(f"All chunks valid; expected total {total_frames / fps:.1f}s")

    if args.check_only:
        if not os.path.exists(final):
            print(f"final file not present yet: {final}")
            return 1
        return check_final(final, w, h, total_frames, fps, job=job)
    if args.dry_run:
        n_brief = len(props.get("briefScenes") or [])
        print("DRY RUN: would concatenate, loudnorm, write SRT/thumbnail/sidecar, verify.")
        print(f"  final: {final}")
        print(f"  SRT cues: {n_brief + len(prop_scenes)} ({n_brief} brief + {len(prop_scenes)} scenes)")
        if orientation == "landscape":
            print(f"  thumbnail: 1280x720 from first story scene (index>=1) landscape art")
        print(f"  sidecar: {os.path.splitext(final)[0] + '.json'} (Approved=false)")
        return 0

    os.makedirs(out_dir, exist_ok=True)

    # L9: note + remove temps left by a finish killed mid-run.
    cleanup_orphaned_finish_temps(final, chunks_dir, prefix)

    # 2. Concatenate.
    _FINISH_CTX["step"] = "2-concat"
    print("Concatenating chunks...")
    joined = os.path.join(chunks_dir, f"{prefix}-joined.mp4")
    concat_path = os.path.join(chunks_dir, "concat.txt")
    concat_text = "".join(
        f"file '{os.path.join(chunks_dir, prefix + '-' + name + '.mp4')}'\n"
        for name, _, _ in ranges)
    atomic_write(concat_path, concat_text)
    run(["ffmpeg", "-y", "-f", "concat", "-safe", "0", "-i", concat_path,
         "-c", "copy", joined])
    print(f"  joined: {probe_duration(joined):.2f}s")

    # 3. Delivery gate + loudness (NormalizeLoudnessAsync).
    _FINISH_CTX["step"] = "3-loudnorm"
    print("Delivery gate + loudness-normalize to -14 LUFS...")
    vfmt = probe_video_format(joined)
    pix_fmt = vfmt.get("pix_fmt", "")
    color_range = vfmt.get("color_range", "")
    print(f"  joined video: pix_fmt={pix_fmt} color_range={color_range}")
    if pix_fmt == "yuv420p" and color_range == "tv":
        video_args = ["-c:v", "copy"]
    else:
        # Re-encode to limited-range yuv420p. The explicit colorspace /
        # primaries / trc flags force x264 to write the VUI block (which
        # carries the full_range flag); without them a source with no color
        # metadata (e.g. a test pattern) re-encodes to color_range=unknown
        # and fails the delivery gate even though the pixels are limited.
        video_args = ["-vf", "scale=in_range=pc:out_range=tv,format=yuv420p",
                      "-c:v", "libx264", "-preset", "medium", "-crf", "20",
                      "-color_range", "tv", "-colorspace", "bt709",
                      "-color_primaries", "bt709", "-color_trc", "bt709"]
        print("  -> re-encoding video to limited-range yuv420p")
    # B29: the loudnorm temp used to sit next to the final in the watch dir
    # (final + ".loud.mp4") — a kill mid-loudnorm left a partial that a
    # later uploader scan (age > 90s) treated as a no-sidecar video. Write
    # it to the system temp dir instead (TMPDIR, ~/workspace/tmp under the
    # driver) and remove it if the run fails, so nothing partial ever
    # appears in the watch dir.
    tmp = os.path.join(tempfile.gettempdir(),
                       f"{os.path.basename(final)}.loud-{os.getpid()}.mp4")
    try:
        run(["ffmpeg", "-y", "-i", joined, "-af",
             "loudnorm=I=-14:TP=-1.5:LRA=11:linear=true"] + video_args +
            ["-c:a", "aac", "-b:a", "128k", "-ar", "48000", tmp])
        # shutil.move, not os.replace: the loudnorm temp lives in
        # tempfile.gettempdir(), which is /tmp (a tmpfs) when TMPDIR is
        # unset — a different device from the watch dir, so os.replace
        # raises Errno 18 and the finally block deletes the finished
        # encode (seen 2026-11-24 on COP31 landscape). shutil.move
        # falls back to copy+delete across devices.
        shutil.move(tmp, final)
    finally:
        if os.path.exists(tmp):
            os.remove(tmp)
    print(f"  final: {final}")

    # 3b. Instagram Story cut (Rishi 2026-11-26): Stories are capped at
    # 60s and the Shorts this pipeline makes are 78-81s, so the Uploader
    # used to skip the instagram_story target outright. Cut the FIRST
    # 60s (the hook lives at the start) into a sibling
    # "<slug>-en-short-story60.mp4" for the Uploader to upload instead.
    # Re-encoded (not stream-copied) with the finish's own encode
    # settings, so the cut is exactly 59.5s — a nominal 60.00s cut can
    # probe at 60.0x and trip the 60s gate. Bonus only: the cut must
    # never fail the Short itself, so every step here is check=False and
    # a bad cut is discarded — a missing cut just means the Story target
    # is skipped as before. A stale cut from an earlier, longer finish
    # is removed when the Short now fits in 60s.
    _FINISH_CTX["step"] = "3b-story60"
    story60 = os.path.splitext(final)[0] + "-story60.mp4"
    if orientation == "vertical":
        if total_frames / fps > 60:
            cut = run(["ffmpeg", "-y", "-i", final, "-t", "59.5",
                       "-c:v", "libx264", "-preset", "medium", "-crf", "20",
                       "-color_range", "tv", "-colorspace", "bt709",
                       "-color_primaries", "bt709", "-color_trc", "bt709",
                       "-c:a", "aac", "-b:a", "128k", "-ar", "48000", story60],
                      check=False)
            if cut.returncode != 0:
                # L81: this warning used to go to stdout with no job id,
                # so the driver could not tell a missing cut happened
                # without grepping the log. Stderr + job id + exit code.
                print(f"  WARNING [{_FINISH_CTX['job']}]: story cut ffmpeg failed (exit {cut.returncode}) — continuing without one; the Story target will be skipped as before.", file=sys.stderr)
            else:
                probe = run(["ffprobe", "-v", "error", "-show_entries", "format=duration",
                             "-of", "csv=p=0", story60], check=False)
                try:
                    cut_dur = float(probe.stdout.strip()) if probe.returncode == 0 else None
                except ValueError:
                    cut_dur = None
                if cut_dur is not None and cut_dur <= 60:
                    print(f"  story cut: {story60} ({cut_dur:.2f}s)")
                else:
                    # L81: same as the ffmpeg-failure warning above —
                    # stderr + job id, so a discarded cut is machine-visible.
                    print(f"  WARNING [{_FINISH_CTX['job']}]: story cut probed at {cut_dur}s — discarding; the Story target will be skipped as before.", file=sys.stderr)
                    if os.path.exists(story60):
                        os.remove(story60)
        elif os.path.exists(story60):
            # Short now fits in 60s: a cut from an earlier longer finish
            # would be stale — remove it so the Uploader never ships it.
            print(f"  removing stale story cut (Short now fits in 60s): {story60}")
            os.remove(story60)

    # 4. SRT from the props scenes (the rendered scene list). Cue boundaries
    _FINISH_CTX["step"] = "4-srt"
    # are the scenes' ACTUAL start frames in the composition — the shared
    # frame starts from chunk_ranges.scene_starts (brief + intro included),
    # so the SRT agrees with the chunk ranges and the rendered video.
    # Each transition's duration is shared time, so a scene starts
    # transitionFrames early. Brief scenes get cues too (they are captioned
    # in the render); the last brief cue ends where the segment after the
    # brief begins (intro start, or scene 0 if there is no intro).
    print("Writing SRT...")
    outro = float(props.get("outroSeconds", 0))
    outro_start = total_frames - round(outro * fps)
    brief = props.get("briefScenes") or []
    n_brief = len(brief)
    brief_frames = sum(round(b["durationInSeconds"] * fps) for b in brief)
    post_brief_start = brief_frames - n_brief * tf
    lines = []
    for j, b in enumerate(brief):
        start = brief_starts[j] / fps
        end = (brief_starts[j + 1] if j + 1 < n_brief else post_brief_start) / fps
        lines.append(f"{len(lines) + 1}\n{fmt_srt(start)} --> {fmt_srt(end)}\n{b['captionText']}\n")
    for i, sc in enumerate(prop_scenes):
        start = starts[i] / fps
        # `starts` has n+1 entries with starts[n] == total_frames, so
        # testing against len(starts) made the `else outro_start` branch
        # unreachable and the last cue ran to the video total, spanning
        # the outro (video #3's cue 42 ended at 330.4s = total). Test
        # against the scene count instead, mirroring the brief loop
        # above: the last cue ends where the outro begins. When there is
        # no outro, outro_start == total_frames, so this is a no-op.
        end = (starts[i + 1] if i + 1 < len(prop_scenes) else outro_start) / fps
        lines.append(f"{len(lines) + 1}\n{fmt_srt(start)} --> {fmt_srt(end)}\n{sc['captionText']}\n")
    srt_path = os.path.splitext(final)[0] + ".srt"
    atomic_write(srt_path, "\n".join(lines), encoding="utf-8")
    print(f"  {srt_path} ({len(lines)} cues: {n_brief} brief + {len(prop_scenes)} scenes)")

    # 5. Thumbnail (landscape only) + sidecar.
    _FINISH_CTX["step"] = "5-thumbnail-sidecar"
    thumb = None
    if orientation == "landscape":
        print("Building thumbnail...")
        # L80: the finish path builds a plain 1280x720 crop, never the
        # fix-#3 variants (real-photo source + overlay words + mobile
        # check) that --assemble builds. Say so, so the finish log
        # cannot be read as "variants built".
        print("  thumbnail: plain 1280x720 crop (finish path does not build fix-#3 variants)")
        thumb = os.path.splitext(final)[0] + ".thumb.jpg"
        # Thumbnail source (Rishi 2026-11-21): a MAJOR story picture, not the
        # scene-0 title card (video #1's title-card thumbnail was wrong).
        # First story scene (index >= 1) with landscape art wins; scene 0 is
        # the fallback, then a render frame. Candidates are filtered by
        # existence — the old code broke on the first scene>=1 that merely
        # HAD a LandscapeImagePath, even if the file did not exist, so later
        # story scenes with valid art were never considered.
        thumb_candidates = []
        for sc in (script.get("Scenes") or [])[1:]:
            p = sc.get("LandscapeImagePath")
            if p:
                thumb_candidates.append(p)
        sc0 = script["Scenes"][0] if script.get("Scenes") else {}
        thumb_candidates += [sc0.get("LandscapeImagePath"),
                             os.path.join(job, "scene00-art.png"),
                             os.path.join(job, "scene00-art-landscape.png")]
        art = None
        for cand in thumb_candidates:
            if cand and os.path.exists(cand):
                art = cand
                break
        if art:
            print(f"  source: {art}")
            run(["ffmpeg", "-y", "-i", art, "-vf",
                 "scale=1280:720:force_original_aspect_ratio=increase,crop=1280:720",
                 "-frames:v", "1", "-q:v", "2", thumb])
        else:
            # No art anywhere: grab a frame from inside scene 0. Scene 0
            # starts at starts[0] (brief + intro offset, 17.5s on video #3)
            # — the old grab_at (<=3s) landed inside the brief/intro, not
            # in scene 0 at all.
            scene0_start_s = starts[0] / fps if starts else 0.0
            scene0_dur_s = prop_scenes[0]["durationInSeconds"] if prop_scenes else 0.0
            grab_at = scene0_start_s + 0.6 * scene0_dur_s
            print(f"  no scene-0 art; extracting frame at {grab_at:.2f}s from the render")
            frame = os.path.join(job, "thumbnail-frame.jpg")
            run(["ffmpeg", "-y", "-ss", str(grab_at), "-i", final,
                 "-frames:v", "1", "-q:v", "2", frame])
            run(["ffmpeg", "-y", "-i", frame, "-vf",
                 "scale=1280:720:force_original_aspect_ratio=increase,crop=1280:720",
                 "-frames:v", "1", "-q:v", "2", thumb])
        print(f"  {thumb}")

    elif orientation == "vertical":
        # Designed vertical thumbnail (Fix 6, Python side): star art +
        # 1-3 hook words, 1080x1920, written next to the Short mp4 as
        # "<slug>-en-short.thumb.jpg" and recorded in the sidecar's
        # ThumbnailPath. A missing thumbnail never blocks the finish
        # (build_vertical_thumbnail logs a loud warning and returns None).
        print("Building designed vertical thumbnail...")
        thumb = build_vertical_thumbnail(job, script["Title"], final)
        if thumb:
            print(f"  {thumb}")

    print("Writing sidecar...")
    # MusicTrack drives the uploader's CC BY credit (Program.cs:1650). The
    # --assemble path saves it into script.json, but the chunk path never
    # does — so fall back to the props' backgroundMusicPath, which is the
    # track actually rendered into the video. DurationSeconds is the final
    # video length (total frames / fps); the IG Story gate uses it instead
    # of ffprobing the file on every run. dump_sidecar strips None, so an
    # unknown track is omitted, not written as null.
    music_track = script.get("MusicTrack") or os.path.basename(props.get("backgroundMusicPath") or "") or None
    duration_seconds = total_frames / fps
    scenes = script["Scenes"]
    if orientation == "vertical":
        # Short title (fix #9 port): the plain script title, no
        # " #Shorts" suffix — YouTube auto-detects Shorts from the
        # vertical format. The description keeps its #Shorts hashtag
        # (the YouTube marker). Canonical hashtags (fix #10 port): the
        # Short's captions reuse the long-form Description's hashtag
        # line, so a video and its own Short never drift apart. Reels
        # keeps up to 8 tags / 300 chars, TikTok up to 4 tags / 150.
        canonical = canonical_hashtags(script["Description"])
        short_reels = with_canonical_hashtags(script["ReelsCaption"], canonical,
                                              max_hashtags=8, max_length=300)
        short_tiktok = with_canonical_hashtags(script["TikTokCaption"], canonical,
                                               max_hashtags=4, max_length=150)
        # Threads caption override (Fix 3): Threads caps at 500 chars
        # and takes up to 4 canonical tags. The TikTok caption is the
        # base (same short-form voice); when it is missing, the Reels
        # caption is used instead.
        short_threads = with_canonical_hashtags(
            script.get("TikTokCaption") or script.get("ReelsCaption"), canonical,
            max_hashtags=4, max_length=500)
        # Quality gate: a CC BY bed must be credited in the shipped
        # description (the uploader appends the same line idempotently
        # at upload time; the sidecar carries it already). The vertical
        # Description keeps its #Shorts hashtag (the YouTube marker).
        sidecar = {
            # Fix #7 (Rishi 2026-11-28): the Short takes variant 2 when
            # the prep applied the title pick; otherwise the plain title.
            # Short-first (playbook #3): the Short IS the product — it takes
            # the winner (variant 0), no long-form exists yet, and the
            # sidecar records ShortFirst so the uploader/bridge know.
            "Title": pick_short_title(script),
            "Description": ensure_ccby_credit(short_reels + "\n\n#Shorts", music_track)[0],
            "Tags": trim_tags(apply_base_tags(list(script["Tags"][:12]) + ["shorts"])),
            "Approved": False,
            "Language": lang,
            "Aspect": "vertical",
            "MadeForKids": prof["made_for_kids"],
            "Channel": profile_id,
            "Targets": prof["vertical_targets"],
            "TitleVariants": script.get("TitleVariants"),
            "TitleFormulaType": script.get("TitleFormulaType") or None,
            "LongFormTitleVariantIndex": None if script.get("ShortFirst") else (0 if script.get("TitlePickApplied") else None),
            "ShortTitleVariantIndex": 0 if script.get("ShortFirst") and script.get("TitlePickApplied") else (1 if script.get("TitlePickApplied") and len(script.get("TitleVariants") or []) > 1 else None),
            "ShortFirst": True if script.get("ShortFirst") else None,
            "HookText": scenes[0]["Narration"] if scenes else None,
            "CommentPrompt": script.get("CommentPrompt") or None,
            "HookScore": script.get("HookScore"),
            "SeoScore": script.get("SeoScoreValue"),
            "LoudnessLUFS": -14,
            "MusicTrack": music_track,
            "DurationSeconds": duration_seconds,
            "Publications": {},
            "CaptionOverrides": {
                "instagram": short_reels,
                "facebook": short_reels,
                "tiktok": short_tiktok,
                "threads": short_threads,
            },
            "ThumbnailPath": thumb,
        }
    else:
        description = script["Description"]
        chapters = build_chapters(scenes, starts, fps, brief_scenes=script.get("BriefScenes")) if script.get("IsLongForm") else None
        if chapters:
            description += "\n\nChapters:\n" + "\n".join(chapters)
        if script.get("CommentPrompt"):
            description += "\n\n" + script["CommentPrompt"]
        # Quality gate: CC BY credit (see the vertical branch above).
        description, _ = ensure_ccby_credit(description, music_track)
        sidecar = {
            "Title": script["Title"],
            "Description": description,
            "Tags": trim_tags(apply_base_tags(script["Tags"])),
            "Approved": False,
            "Language": lang,
            "Aspect": "landscape",
            "MadeForKids": prof["made_for_kids"],
            "Channel": profile_id,
            "Targets": prof["landscape_targets"],
            "TitleVariants": script.get("TitleVariants"),
            "TitleFormulaType": script.get("TitleFormulaType") or None,
            "LongFormTitleVariantIndex": 0 if script.get("TitlePickApplied") else None,
            "ShortTitleVariantIndex": 1 if script.get("TitlePickApplied") and len(script.get("TitleVariants") or []) > 1 else None,
            "HookText": scenes[0]["Narration"] if scenes else None,
            "CommentPrompt": script.get("CommentPrompt") or None,
            "Chapters": chapters,
            "ThumbnailPath": thumb,
            "HookScore": script.get("HookScore"),
            "SeoScore": script.get("SeoScoreValue"),
            "LoudnessLUFS": -14,
            "MusicTrack": music_track,
            "DurationSeconds": duration_seconds,
            "Publications": {},
            "CaptionOverrides": {},
        }
    sidecar_path = os.path.splitext(final)[0] + ".json"
    dump_sidecar(sidecar_path, sidecar)
    print(f"  {sidecar_path}")

    # 6. Verify.
    _FINISH_CTX["step"] = "6-verify"
    return verify_final(final, w, h, total_frames, fps, job=job, orientation=orientation)


def probe_streams(path):
    """Return (n_video, n_audio, nb_frames, duration) for a chunk/final.
    nb_frames is None when ffprobe cannot report it (e.g. "N/A")."""
    r = run(["ffprobe", "-v", "error",
             "-show_entries", "stream=codec_type,nb_frames",
             "-show_entries", "format=duration",
             "-of", "json", path])
    data = json.loads(r.stdout)
    streams = data.get("streams", [])
    n_video = sum(1 for s in streams if s.get("codec_type") == "video")
    n_audio = sum(1 for s in streams if s.get("codec_type") == "audio")
    nb_frames = None
    for s in streams:
        if s.get("codec_type") == "video":
            raw = s.get("nb_frames")
            if raw not in (None, "N/A"):
                try:
                    nb_frames = int(raw)
                except (TypeError, ValueError):
                    nb_frames = None
            break
    dur = float(data.get("format", {}).get("duration", 0))
    return n_video, n_audio, nb_frames, dur


def check_chunks(chunks_dir, prefix, ranges, props_path=None, fps=30):
    """Verify every chunk: present, has both a video and an audio stream,
    frame count matches the range (when ffprobe reports it), and duration
    within 0.15s (~4 frames) of expected. Duration-only ±0.6s used to let
    audio-less, frozen, or up-to-17-frames-short chunks pass.
    If props_path is given and a props.sha256 file exists in the chunks
    dir, the stored hash must match the current props — otherwise the
    chunks were rendered against stale props and must be re-rendered."""
    if props_path is not None:
        hash_path = os.path.join(chunks_dir, "props.sha256")
        if os.path.exists(hash_path):
            with open(hash_path, encoding="utf-8") as f:
                stored = f.read().strip()
            current = sha256_file(props_path)
            if stored != current:
                print(f"STALE chunks: props.sha256 {stored[:12]}... != current props "
                      f"{current[:12]}... — props changed since these chunks were "
                      f"rendered; delete {chunks_dir} and re-render", file=sys.stderr)
                return 1
    print(f"Verifying {len(ranges)} chunks...")
    for name, start, end in ranges:
        path = os.path.join(chunks_dir, f"{prefix}-{name}.mp4")
        if not os.path.exists(path):
            print(f"MISSING chunk {name}: {path}", file=sys.stderr)
            return 1
        expected_frames = end - start + 1
        expected = expected_frames / fps
        n_video, n_audio, nb_frames, dur = probe_streams(path)
        if n_video < 1:
            print(f"INVALID chunk {name}: no video stream", file=sys.stderr)
            return 1
        if n_audio < 1:
            print(f"INVALID chunk {name}: no audio stream", file=sys.stderr)
            return 1
        if nb_frames is not None and abs(nb_frames - expected_frames) > 1:
            print(f"INVALID chunk {name}: {nb_frames} frames, expected {expected_frames}",
                  file=sys.stderr)
            return 1
        if abs(dur - expected) >= 0.15:
            print(f"INVALID chunk {name}: duration {dur:.2f}s, expected {expected:.2f}s",
                  file=sys.stderr)
            return 1
        print(f"  {name}: {dur:.2f}s {nb_frames if nb_frames is not None else '?'} frames "
              f"OK (expected {expected:.2f}s, {expected_frames}f)")
    return 0


def gate_check(final, w, h, total_frames, fps=30):
    """The delivery gate: dims, limited-range yuv420p, 48kHz audio,
    duration within tolerance. Returns True if the final file passes.
    (No loudness measurement here — that is slow and belongs in the full
    verify after a finish.)"""
    fmt = probe_video_format(final)
    pix_fmt = fmt.get("pix_fmt", "")
    color_range = fmt.get("color_range", "")
    width = fmt.get("width", 0)
    height = fmt.get("height", 0)
    rate = probe_audio_rate(final)
    sample_rate = str(rate.get("sample_rate", ""))
    dur = probe_duration(final)
    expected = total_frames / fps
    print(f"  {width}x{height} pix_fmt={pix_fmt} color_range={color_range} "
          f"audio_rate={sample_rate} duration={dur:.2f}s (expected {expected:.2f}s)")
    ok = True
    if int(width) != w or int(height) != h:
        print(f"  FAIL: dimensions {width}x{height} != {w}x{h}", file=sys.stderr)
        ok = False
    if pix_fmt != "yuv420p" or color_range != "tv":
        print("  FAIL: delivery gate — video not limited-range yuv420p", file=sys.stderr)
        ok = False
    if sample_rate != "48000":
        print(f"  FAIL: delivery gate — audio sample rate {sample_rate} != 48000", file=sys.stderr)
        ok = False
    if abs(dur - expected) > CONFIG["render"]["verify_duration_tolerance_seconds"]:
        print(f"  FAIL: duration {dur:.2f}s differs from expected {expected:.2f}s by more than "
              f"{CONFIG['render']['verify_duration_tolerance_seconds']}s", file=sys.stderr)
        ok = False
    return ok


def check_final(final, w, h, total_frames, fps=30, job=None):
    """Is this orientation already finished (final + sidecar + SRT valid)?
    Used by the driver to decide whether --assemble already delivered it.
    The sidecar must parse as JSON and the SRT must parse (cue structure),
    not merely exist — a truncated write by a killed finish used to pass
    the existence-only check. For a vertical final the Short's frame 0
    must also be the star art (the start-frame check): the job dir is
    threaded through from main(), which is the only caller, and the star
    art is <job>/scene00-art.png. A missing star art FAILS a vertical
    final — it is never skipped, so a Short cannot pass as finished
    with an unverified cover."""
    if not os.path.exists(final):
        print(f"final file not present: {final}")
        return 1
    print("Checking final file...")
    if not gate_check(final, w, h, total_frames, fps):
        return 1
    sidecar_path = os.path.splitext(final)[0] + ".json"
    if not os.path.exists(sidecar_path):
        print(f"  FAIL: missing {sidecar_path}", file=sys.stderr)
        return 1
    try:
        with open(sidecar_path, encoding="utf-8") as f:
            json.load(f)
    except Exception as e:
        print(f"  FAIL: sidecar {sidecar_path} is not valid JSON: {e}", file=sys.stderr)
        return 1
    srt_path = os.path.splitext(final)[0] + ".srt"
    if not os.path.exists(srt_path):
        print(f"  FAIL: missing {srt_path}", file=sys.stderr)
        return 1
    try:
        cues = parse_srt(srt_path)
        if not cues:
            print(f"  FAIL: SRT {srt_path} has no cues", file=sys.stderr)
            return 1
    except Exception as e:
        print(f"  FAIL: SRT {srt_path} does not parse: {e}", file=sys.stderr)
        return 1
    print(f"  final + sidecar (valid JSON) + SRT ({len(cues)} cues) all present and valid")
    if w == 1080 and h == 1920:
        if not job:
            print("  FAIL: start-frame check cannot run — no job dir given", file=sys.stderr)
            return 1
        star_art = os.path.join(job, "scene00-art.png")
        if not os.path.exists(star_art):
            print(f"  FAIL: start-frame check cannot run — no star art at {star_art}", file=sys.stderr)
            return 1
        ok0, detail0 = check_short_start_frame(final, star_art, job_id=job)
        print(f"  {detail0}")
        if not ok0:
            print(f"  FAIL: main Short start-frame check failed — {detail0}", file=sys.stderr)
            return 1
    # Named-person art-source gate (Kylie 2026-12-02) — see verify_final
    # for the full note. Runs for both orientations (the art is the same
    # in both cuts); the C# prep gate is the early enforcement, this is
    # the finish-time backstop for jobs prepped before it existed.
    if job:
        gate_ok, gate_findings = check_named_person_art_file(job, job_id=job)
        for fnd in gate_findings:
            print(f"  FAIL: named-person art: {fnd['message']}", file=sys.stderr)
        if not gate_ok:
            print(f"  FAIL: named-person art gate: {len(gate_findings)} scene(s) show unverified art for a named person — replace with a verified photo of that person (Wikimedia Commons / manual) and re-render (finish aborted).", file=sys.stderr)
            return 1
    # Image-relevance gate (Rishi 2026-12-02) — see verify_final for the
    # full note. Runs for both orientations (the art is the same in both
    # cuts); the C# prep gate is the early enforcement, this is the
    # finish-time backstop for jobs prepped before it existed. Only an
    # ERROR (score < 40, a clear mismatch) fails the finish; a WARNING
    # (borderline 40-59, or judge unavailable) is logged and passes.
    if job:
        rel_ok, rel_findings = check_image_relevance_file(job, job_id=job)
        for fnd in rel_findings:
            if fnd.get("severity") == "error":
                print(f"  FAIL: image relevance: {fnd['message']}", file=sys.stderr)
            else:
                print(f"  warning: image relevance: {fnd['message']}")
        if not rel_ok:
            n_err = sum(1 for f in rel_findings if f.get("severity") == "error")
            print(f"  FAIL: image-relevance gate: {n_err} scene(s) show an image that does not illustrate the scene — replace the art and re-render (finish aborted).", file=sys.stderr)
            return 1
    return 0


# Quality gate (Rishi 2026-11-23): the finish-time music checks.
# CC BY credit lines, verbatim from Uploader.MusicCredits (Program.cs) —
# the same strings QualityGate.ApprovedTracks carries in C#. A CC BY bed
# must be credited in the shipped description; the uploader appends the
# line idempotently at upload time, and the finish path appends it to
# the sidecar description first so the sidecar is already correct.
CCBY_CREDITS = {
    "uplifting-tech-01.mp3":
        'Music: "Rising Light (Uplifting Orchestral)" by AurosonMusic — https://freemusicarchive.org/music/aurosonmusic/single/rising-light-uplifting-orchestral/ — CC BY 4.0',
    "calm-neutral-01.mp3":
        'Music: "Old chantry" by Serat — https://freemusicarchive.org/music/serat/piano-textures/old-chantry-1/ — CC BY 4.0',
    "cinematic-epic-01.mp3":
        'Music: "A Hero for our Time" by Geoff Harvey (Purple Planet Music) — https://freemusicarchive.org/music/geoff-harvey-purple-planet-music/epic-missions/a-hero-for-our-timemp3/ — CC BY 4.0',
}


def ccby_credit_for(track):
    """The CC BY credit line for a track filename, or None when the
    track is CC0 / unknown (no credit owed)."""
    if not track:
        return None
    return CCBY_CREDITS.get(os.path.basename(track))


def ensure_ccby_credit(description, track):
    """Append the CC BY credit line to a description when the track
    requires one and the description does not already carry it.
    Returns (description, changed). Idempotent: a description that
    already contains the line is returned unchanged."""
    credit = ccby_credit_for(track)
    if credit is None:
        return description, False
    if credit in (description or ""):
        return description, False
    return (description or "") + "\n\n" + credit, True


def loudness_ok(output_i, target=-14.0, tolerance=1.0):
    """The finished mix must land within target ± tolerance LUFS
    (the channel standard is -14 ±1)."""
    try:
        return abs(float(output_i) - target) <= tolerance
    except (TypeError, ValueError):
        return False


def parse_silence(stderr):
    """Parse ffmpeg silencedetect output into [(start, duration)]
    pairs (same pairing as QualityGate.ParseSilence in C#). Pure:
    no ffmpeg."""
    starts = re.findall(r"silence_start:\s*(-?[\d.]+)", stderr or "")
    durations = re.findall(r"silence_duration:\s*([\d.]+)", stderr or "")
    gaps = []
    for s, d in zip(starts, durations):
        try:
            gaps.append((float(s), float(d)))
        except ValueError:
            continue
    return gaps


def leading_silence_error(gaps, min_seconds=2.0):
    """The leading-silence failure: a silent gap starting at ~0 that
    lasts >= min_seconds. Returns the gap or None. (A video that opens
    dead loses the viewer before the hook lands.)"""
    for start, dur in gaps:
        if start <= 0.1 and dur >= min_seconds:
            return (start, dur)
    return None


def verify_final(final, w, h, total_frames, fps=30, job=None, orientation=None):
    """Full verification after a finish: delivery gate + loudness +
    silence. A measured loudness more than 1 LUFS from -14 is a
    FAILURE (tightened from ±2: the channel standard is -14 ±1, and a
    mix 2 LUFS off sounds noticeably wrong next to the other videos).
    A silent opening >= 2s is a FAILURE; a silent gap >= 5s anywhere
    is a warning. Audio presence is covered by gate_check (48 kHz
    audio stream required) plus the loudnorm measurement."""
    print("Verifying final file...")
    ok = gate_check(final, w, h, total_frames, fps)
    print("Measuring loudness...")
    r = run(["ffmpeg", "-i", final, "-af",
             "loudnorm=I=-14:TP=-1.5:LRA=11:linear=true:print_format=json",
             "-f", "null", "-"], check=False)
    tail = r.stderr.strip().splitlines()
    print("\n".join(tail[-12:]))
    try:
        lines = r.stderr.strip().splitlines()
        start = next(i for i, ln in enumerate(lines) if ln.strip().startswith("{"))
        end = next(i for i, ln in enumerate(lines) if ln.strip() == "}")
        loud = json.loads("\n".join(lines[start:end + 1]))
        out_i = float(loud.get("output_i", -14))
        if not loudness_ok(out_i):
            print(f"  FAIL: measured loudness {out_i} LUFS is far from -14 (±1)", file=sys.stderr)
            ok = False
    except Exception as ex:
        ident = f"{job} {orientation}" if job else final
        print(f"  FAIL: verify_final: loudness JSON unparseable for {ident}: {ex} — failing verification", file=sys.stderr)
        ok = False
    print("Checking for silence...")
    s = run(["ffmpeg", "-i", final, "-af",
             "silencedetect=noise=-50dB:d=0.5", "-f", "null", "-"], check=False)
    gaps = parse_silence(s.stderr)
    lead = leading_silence_error(gaps)
    if lead is not None:
        print(f"  FAIL: file opens with {lead[1]:.1f}s of silence — the video starts dead", file=sys.stderr)
        ok = False
    for start, dur in gaps:
        if dur >= 5 and not (start <= 0.1 and dur >= 2):
            print(f"  warning: {dur:.1f}s silent gap at {start:.1f}s — dead air mid-video")
    # Start-frame rule (Rishi 2026-11-28): a Short's frame 0 must be the
    # clean star photo — every platform's cover defaults to the video's
    # first frame. The Remotion title-card animation already guarantees
    # it (all overlays fade in from opacity 0 at frame 0, first word at
    # frame 6) — verify it here, and FAIL the finish if it broke, so a
    # Short never ships with the wrong cover. Vertical only; the
    # landscape long-form's first frame is the hook, not a cover.
    if orientation == "vertical" and job:
        star_art = os.path.join(job, "scene00-art.png")
        if os.path.exists(star_art):
            ok0, detail0 = check_short_start_frame(final, star_art, job_id=job)
            print(f"  {detail0}")
            if not ok0:
                print(f"  FAIL: main Short start-frame check failed — {detail0}", file=sys.stderr)
                ok = False
        else:
            # A missing star art FAILS a vertical finish: the start
            # frame is the Short's cover everywhere, and a finish that
            # cannot verify it must not ship. (It used to warn and pass.)
            print(f"  FAIL: start-frame check cannot run — no star art at {star_art}", file=sys.stderr)
            ok = False
    # Named-person art-source gate (Kylie 2026-12-02): a scene whose
    # narration names a specific person must show a VERIFIED photo of
    # that person (Wikimedia Commons or hand-placed manual art). FLUX /
    # Pexels / OVH art for a named-person scene is wrong-person art and
    # FAILS the finish — the Kylie cut shipped exactly that and passed
    # every earlier gate. Runs for both orientations (the art is the
    # same in both cuts). The C# prep gate (QualityGate.CheckImagesBatch
    # step 6) is the early enforcement; this is the finish-time backstop
    # for jobs prepped before it existed.
    if job:
        gate_ok, gate_findings = check_named_person_art_file(job, job_id=job)
        for fnd in gate_findings:
            print(f"  FAIL: named-person art: {fnd['message']}", file=sys.stderr)
        if not gate_ok:
            print(f"  FAIL: named-person art gate: {len(gate_findings)} scene(s) show unverified art for a named person — replace with a verified photo of that person (Wikimedia Commons / manual) and re-render (finish aborted).", file=sys.stderr)
            ok = False
    # Image-relevance gate (Rishi 2026-12-02): every scene's image must
    # be relevant to its narration and at least meet the storyline.
    # The judge is Gemini vision (see check_image_relevance for the
    # approach, calibration, and thresholds). Runs for both orientations
    # (the art is the same in both cuts). The C# prep gate
    # (QualityGate.CheckImagesBatch step 7) is the early enforcement;
    # this is the finish-time backstop for jobs prepped before it
    # existed. Only an ERROR (score < 40, a clear mismatch) fails the
    # finish; a WARNING (borderline 40-59, or judge unavailable) is
    # logged and passes.
    if job:
        rel_ok, rel_findings = check_image_relevance_file(job, job_id=job)
        for fnd in rel_findings:
            if fnd.get("severity") == "error":
                print(f"  FAIL: image relevance: {fnd['message']}", file=sys.stderr)
            else:
                print(f"  warning: image relevance: {fnd['message']}")
        if not rel_ok:
            n_err = sum(1 for f in rel_findings if f.get("severity") == "error")
            print(f"  FAIL: image-relevance gate: {n_err} scene(s) show an image that does not illustrate the scene — replace the art and re-render (finish aborted).", file=sys.stderr)
            ok = False
    if not ok:
        return 1
    print("DONE")
    return 0


if __name__ == "__main__":
    sys.exit(main())
