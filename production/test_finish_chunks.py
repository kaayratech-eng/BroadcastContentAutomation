#!/usr/bin/env python3
"""Behavioral tests for the chunk-path sidecar writers in finish-chunks.py.

Covers fix #8 (chapters: <=12, first 0:00, first-sentence labels),
fix #9 (Short title: no " #Shorts" suffix) and fix #10 (canonical
hashtags from the long-form Description) as ported into the production
chunk path, plus the chunk-path SRT last-cue rule (fix #4), and fix
sequence #2 ITEM 6: R5 (chapter-label abbreviations incl. Sen./Rep./
Gov., quote-aware sentence end, BuildChapters re-fill to the 12 cap),
R6 (canonical hashtags prefer line 2, trailing-only strip, floor guard
keeps caption text) and B24 (boundary-only chunk invalidation hash in
chunk_ranges.py), plus the six-fix batch (2026-12-01): BaseTags
re-applied at sidecar-write time, Threads caption override +
sentence/clause-boundary caption cuts with least-specific-hashtag
dropping, the start-frame check wired into check_final()/verify_final()
(missing star art fails a vertical finish), and the designed 1080x1920
vertical thumbnail (ThumbnailBuilder word-picking, font fit, 320px
mobile legibility check).

Run:  python3 test_finish_chunks.py        (from production/)
Exit code 0 = all pass. No network, no ffmpeg, no render — the tests
call the module's pure functions on video #3's real script.json and on
small synthetic inputs.

The C# suite (Tests/ChunkPathTests.cs) also runs this file and asserts
it exits 0, so these behaviours are pinned in the full regression run.
"""
import contextlib
import importlib.util
import io
import json
import os
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unittest
from types import SimpleNamespace

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

_spec = importlib.util.spec_from_file_location(
    "finish_chunks", os.path.join(HERE, "finish-chunks.py"))
assert _spec is not None and _spec.loader is not None
fc = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(fc)

VIDEO3 = "/home/hatch/workspace/BroadcastContentAutomation/work/trendlinenow/job-20261122-115430/script.json"
VIDEO3_PROPS = "/home/hatch/workspace/BroadcastContentAutomation/work/trendlinenow/job-20261122-115430/remotion-props-1920x1080.json"

EXPECTED_CANONICAL = [
    "#TrendlineNow", "#GTA6", "#RockstarGames", "#gaming",
    "#news", "#explained", "#trending", "#tech",
]


def load_video3():
    if not os.path.exists(VIDEO3):
        raise unittest.SkipTest(f"video #3 script.json not found at {VIDEO3}")
    with open(VIDEO3, encoding="utf-8") as f:
        script = json.load(f)
    with open(VIDEO3_PROPS, encoding="utf-8") as f:
        props = json.load(f)
    return script, props


def parse_chapter(chapter):
    dash = chapter.index(" - ")
    ts, label = chapter[:dash], chapter[dash + 3:]
    mins, secs = ts.split(":")
    return int(mins) * 60 + int(secs), label


class ChapterLabelTests(unittest.TestCase):
    def test_first_complete_sentence(self):
        self.assertEqual(
            fc.chapter_label("Rockstar finally released GTA 6, and it returns to Vice City! The rest follows."),
            "Rockstar finally released GTA 6, and it returns to Vice City!")

    def test_abbreviations_do_not_cut_label(self):
        self.assertEqual(
            fc.chapter_label("Mr. Smith said the U.S. plan works. The rest of the story follows."),
            "Mr. Smith said the U.S. plan works.")
        self.assertEqual(
            fc.chapter_label("Sen. Cruz warned the D.C. council today. More detail follows here."),
            "Sen. Cruz warned the D.C. council today.")

    def test_no_sentence_end_returns_whole_narration(self):
        self.assertEqual(
            fc.chapter_label("A narration with no sentence end at all"),
            "A narration with no sentence end at all")

    def test_empty_returns_untitled(self):
        self.assertEqual(fc.chapter_label(""), "Untitled")
        self.assertEqual(fc.chapter_label("   "), "Untitled")

    def test_long_first_sentence_cut_at_word_boundary_without_ellipsis(self):
        sentence = " ".join(["word"] * 50) + ". A short second sentence."
        label = fc.chapter_label(sentence)
        self.assertLessEqual(len(label), 200)
        self.assertNotIn("…", label)
        self.assertLess(len(label), len(sentence))
        self.assertEqual(" ", sentence[len(label)])

    def test_no_ellipsis_truncation(self):
        # The old chunk path truncated labels at 40 chars with "…".
        label = fc.chapter_label("After thirteen years since GTA V, Rockstar finally returned to Vice City with a brand-new map.")
        self.assertNotIn("…", label)
        self.assertTrue(label.endswith("."))

    def test_news_title_abbreviations_not_cut_short(self):
        # R5: the abbreviation set lacked the news-common titles, so
        # "Sen. Cruz warned..." was cut to just "Sen."
        self.assertEqual(
            fc.chapter_label("Sen. Cruz warned the Senate. Next sentence here."),
            "Sen. Cruz warned the Senate.")
        self.assertEqual(
            fc.chapter_label("Rep. Patel filed the bill. Next sentence here."),
            "Rep. Patel filed the bill.")
        self.assertEqual(
            fc.chapter_label("Gov. Lee signed the order. Next sentence here."),
            "Gov. Lee signed the order.")

    def test_sentence_end_after_closing_quote(self):
        # R5: a sentence end followed by a closing quote used to be
        # missed, falling back to the whole narration.
        self.assertEqual(
            fc.chapter_label('He said "It works." Next part follows here.'),
            'He said "It works."')
        self.assertEqual(
            fc.chapter_label('Something happened." And then more follows here.'),
            'Something happened."')


class BuildChaptersTests(unittest.TestCase):
    def test_video3_real_script_exactly_twelve_first_at_zero(self):
        script, props = load_video3()
        _, starts, _, fps, _ = fc.scene_starts(props)
        chapters = fc.build_chapters(script["Scenes"], starts, fps,
                                     brief_scenes=script.get("BriefScenes"))
        self.assertEqual(len(chapters), 12)
        seconds, _ = parse_chapter(chapters[0])
        self.assertEqual(seconds, 0)

    def test_video3_labels_are_complete_sentences(self):
        script, props = load_video3()
        _, starts, _, fps, _ = fc.scene_starts(props)
        chapters = fc.build_chapters(script["Scenes"], starts, fps,
                                     brief_scenes=script.get("BriefScenes"))
        for chapter in chapters:
            _, label = parse_chapter(chapter)
            self.assertNotIn("…", label)
            self.assertTrue(len(label) > 0)
            self.assertIn(label[-1], ".!?")

    def test_video3_every_gap_at_least_ten_seconds(self):
        script, props = load_video3()
        _, starts, _, fps, _ = fc.scene_starts(props)
        chapters = fc.build_chapters(script["Scenes"], starts, fps,
                                     brief_scenes=script.get("BriefScenes"))
        times = [parse_chapter(c)[0] for c in chapters]
        for a, b in zip(times, times[1:]):
            self.assertGreaterEqual(b - a, 10)

    def test_video3_first_chapter_labelled_from_brief(self):
        script, props = load_video3()
        _, starts, _, fps, _ = fc.scene_starts(props)
        chapters = fc.build_chapters(script["Scenes"], starts, fps,
                                     brief_scenes=script.get("BriefScenes"))
        _, label = parse_chapter(chapters[0])
        self.assertEqual(
            label,
            "Rockstar’s long‑awaited GTA\u202f6 landed in 2026, bringing a fresh take on Miami with a whole new criminal duo.")

    def test_no_brief_first_chapter_is_intro(self):
        scenes = [
            {"Narration": "First beat opens the story. The scene is set.", "VisualGroup": 0},
            {"Narration": "Second beat shifts the focus. A new angle emerges.", "VisualGroup": 1},
        ]
        starts = [0, 600, 1200]
        chapters = fc.build_chapters(scenes, starts, 30)
        self.assertEqual(chapters[0], "0:00 - Intro")

    def test_few_groups_keeps_all_boundaries(self):
        scenes = [
            {"Narration": "First beat opens the story. The scene is set.", "VisualGroup": 0},
            {"Narration": "Still the first beat. More context here.", "VisualGroup": 0},
            {"Narration": "Second beat shifts the focus. A new angle emerges.", "VisualGroup": 1},
            {"Narration": "Third beat brings the twist. Everything changes now.", "VisualGroup": 2},
        ]
        # 10s apart at 30fps, first scene starting at 20s (brief + intro
        # offset, as in a real render — a boundary at 0s would be dropped
        # by the 10s-gap rule against the 0:00 chapter).
        starts = [600, 900, 1200, 1500, 1800]
        brief = [{"Narration": "The teaser hooks you in. Watch what happens next."}]
        chapters = fc.build_chapters(scenes, starts, 30, brief_scenes=brief)
        self.assertEqual(len(chapters), 4)  # 0:00 + 3 boundaries

    def test_many_groups_caps_at_twelve(self):
        scenes = [
            {"Narration": f"Scene {i + 1} tells the next part of the story. More detail follows here.",
             "VisualGroup": i}
            for i in range(77)
        ]
        # 8s apart at 30fps; first scene starts after a 3.5s intro + brief.
        starts = [315 + i * 240 for i in range(77)] + [315 + 77 * 240]
        brief = [{"Narration": "The teaser hooks you in. Watch what happens next."}]
        chapters = fc.build_chapters(scenes, starts, 30, brief_scenes=brief)
        self.assertEqual(len(chapters), 12)

    def test_refills_after_gap_filter_to_full_twelve(self):
        # R5: 14 scenes x 30s, distinct groups — time-spacing picks 11 of
        # 14 boundaries, the gap filter drops the 0s one, and without a
        # re-fill the list would stop at 11 chapters with a slot wasted.
        # The re-fill must pull an unselected boundary back in (12 total).
        import chunk_ranges
        props = {
            "scenes": [{"durationInSeconds": 30} for _ in range(14)],
            "briefScenes": [], "fps": 30, "introSeconds": 0,
            "outroSeconds": 0, "isCalm": False,
        }
        _, starts, _, fps, _ = fc.scene_starts(props)
        scenes = [
            {"Narration": f"Scene {i + 1} happened here. More detail follows.",
             "VisualGroup": i + 1}
            for i in range(14)
        ]
        chapters = fc.build_chapters(scenes, starts, fps)
        self.assertEqual(len(chapters), 12)
        self.assertTrue(chapters[0].startswith("0:00 - "))
        times = [parse_chapter(c)[0] for c in chapters]
        for a, b in zip(times, times[1:]):
            self.assertGreaterEqual(b - a, 10)


class ShortTitleTests(unittest.TestCase):
    def test_video3_short_title_is_plain_title_no_suffix(self):
        script, _ = load_video3()
        short_title = fc.fit(script["Title"], 100)
        self.assertEqual(short_title, script["Title"])
        self.assertEqual(len(short_title), 61)
        self.assertNotIn("#Shorts", short_title)

    def test_long_title_fits_100_chars(self):
        title = "A very long title " + "word " * 30
        self.assertLessEqual(len(fc.fit(title, 100)), 100)
        self.assertNotIn("#Shorts", fc.fit(title, 100))

    # Fix #7 (Rishi 2026-11-28): the Short takes variant 2 when the
    # prep applied the title pick; otherwise the plain script title.
    def test_pick_short_title_uses_variant_2_when_pick_applied(self):
        script = {"Title": "Winner Title Goes On The Long Form Video",
                  "TitleVariants": ["Winner Title Goes On The Long Form Video",
                                    "Second Variant Title For The Short Cut Here",
                                    "Third Variant Title For Second Short"],
                  "TitlePickApplied": True}
        self.assertEqual(fc.pick_short_title(script),
                         "Second Variant Title For The Short Cut Here")

    def test_pick_short_title_trims_variant_2_to_sixty(self):
        script = {"Title": "Winner Title Goes On The Long Form Video",
                  "TitleVariants": ["Winner Title Goes On The Long Form Video",
                                    "Second Variant Title That Is Far Too Long For A Short Feed Title At All",
                                    "Third Variant Title For Second Short"],
                  "TitlePickApplied": True}
        title = fc.pick_short_title(script)
        self.assertLessEqual(len(title), 60)
        self.assertTrue(title.startswith("Second Variant Title"))

    def test_pick_short_title_plain_title_when_pick_not_applied(self):
        # Jobs prepped before fix #7 carry no pick flag: the Short keeps
        # the plain title even when variants exist (legacy behaviour).
        script = {"Title": "Winner Title Goes On The Long Form Video",
                  "TitleVariants": ["Winner Title Goes On The Long Form Video",
                                    "Second Variant Title For The Short Cut Here"],
                  "TitlePickApplied": False}
        self.assertEqual(fc.pick_short_title(script),
                         "Winner Title Goes On The Long Form Video")
        script_no_flag = {"Title": "Winner Title Goes On The Long Form Video",
                          "TitleVariants": ["Winner Title Goes On The Long Form Video",
                                            "Second Variant Title For The Short Cut Here"]}
        self.assertEqual(fc.pick_short_title(script_no_flag),
                         "Winner Title Goes On The Long Form Video")

    def test_pick_short_title_short_first_takes_winner(self):
        # Playbook #3 (Rishi 2026-11-28): Short-first — the Short IS the
        # product, so it takes the title-pick winner (variants[0]).
        script = {"Title": "Winner Title Goes On The Breaking Short Here",
                  "TitleVariants": ["Winner Title Goes On The Breaking Short Here",
                                    "Second Variant Title For The Short Cut Here",
                                    "Third Variant Title For Second Short"],
                  "TitlePickApplied": True,
                  "ShortFirst": True}
        self.assertEqual(fc.pick_short_title(script),
                         "Winner Title Goes On The Breaking Short Here")

    def test_pick_short_title_short_first_trims_winner_to_sixty(self):
        script = {"Title": "Winner Title That Is Far Too Long For A Short Feed Title At All Here",
                  "TitleVariants": ["Winner Title That Is Far Too Long For A Short Feed Title At All Here",
                                    "Second Variant Title For The Short Cut Here"],
                  "TitlePickApplied": True,
                  "ShortFirst": True}
        title = fc.pick_short_title(script)
        self.assertLessEqual(len(title), 60)
        self.assertTrue(title.startswith("Winner Title That Is Far Too Long"))

    def test_pick_short_title_short_first_no_pick_uses_plain_title_sixty(self):
        # Short-first without a pick: the plain title, trimmed to 60 (a
        # Short's title must fit), not the 100-char long-form trim.
        script = {"Title": "Plain Breaking Title That Is Far Too Long For A Short Feed Title At All",
                  "TitleVariants": [],
                  "TitlePickApplied": False,
                  "ShortFirst": True}
        title = fc.pick_short_title(script)
        self.assertLessEqual(len(title), 60)
        self.assertTrue(title.startswith("Plain Breaking Title"))


class CanonicalHashtagTests(unittest.TestCase):
    def test_video3_description_returns_eight_hashtags(self):
        script, _ = load_video3()
        self.assertEqual(fc.canonical_hashtags(script["Description"]), EXPECTED_CANONICAL)

    def test_reels_caption_hashtags_exactly_canonical(self):
        script, _ = load_video3()
        canonical = fc.canonical_hashtags(script["Description"])
        rebuilt = fc.with_canonical_hashtags(script["ReelsCaption"], canonical,
                                             max_hashtags=8, max_length=300)
        self.assertEqual(fc.extract_hashtags(rebuilt), EXPECTED_CANONICAL)
        self.assertLessEqual(len(rebuilt), 300)
        self.assertTrue(rebuilt.startswith("Rockstar"))

    def test_tiktok_caption_hashtags_are_first_four_canonical(self):
        script, _ = load_video3()
        canonical = fc.canonical_hashtags(script["Description"])
        rebuilt = fc.with_canonical_hashtags(script["TikTokCaption"], canonical,
                                             max_hashtags=4, max_length=150)
        self.assertEqual(fc.extract_hashtags(rebuilt), EXPECTED_CANONICAL[:4])
        self.assertLessEqual(len(rebuilt), 150)

    def test_empty_canonical_leaves_caption_as_written(self):
        caption = "Big news today, find out what happened next."
        self.assertEqual(
            fc.with_canonical_hashtags(caption, [], max_hashtags=8, max_length=300),
            caption)

    def test_strips_model_hashtags_before_appending(self):
        # R6 changed the strip to trailing-only: a model hashtag at the
        # END of the caption is replaced by the canonical set...
        canonical = ["#TrendlineNow", "#GTA6", "#gaming"]
        result = fc.with_canonical_hashtags(
            "Breaking news today, more to come. #WrongTag #OldTag", canonical,
            max_hashtags=3, max_length=300)
        self.assertNotIn("#WrongTag", result)
        self.assertNotIn("#OldTag", result)
        self.assertEqual(fc.extract_hashtags(result), canonical)

    def test_inline_hashtag_kept_not_stripped(self):
        # ...but an INLINE hashtag is part of the caption text and is
        # kept ("Watch #GTA6 gameplay now" keeps #GTA6 — the old regex
        # deleted the topic word, not just the #).
        canonical = ["#TrendlineNow", "#GTA6"]
        result = fc.with_canonical_hashtags(
            "Watch #GTA6 gameplay now #news #tech", canonical,
            max_hashtags=2, max_length=150)
        self.assertIn("#GTA6", result)
        self.assertIn("#TrendlineNow", result)
        self.assertNotIn("#news", result)
        self.assertNotIn("#tech", result)
        self.assertTrue(result.startswith("Watch #GTA6 gameplay now"))

    def test_floor_guard_keeps_caption_text(self):
        # Canonical tags longer than the caption budget used to wipe the
        # caption text entirely (hashtags only). The text must survive.
        big_tags = ["#averylongtopichashtag%d" % i for i in range(8)]
        result = fc.with_canonical_hashtags(
            "Watch the full story here.", big_tags,
            max_hashtags=8, max_length=100)
        self.assertIn("Watch the full story here.", result)

    def test_long_caption_cuts_at_sentence_boundary_not_mid_word(self):
        # Fix 5: a caption that does not fit is cut at a sentence
        # boundary (the last ".", "!", "?", ",", ";" , "—" or space at
        # or before the room), never mid-word/mid-phrase.
        caption = ("First sentence here. Second sentence runs long with "
                   "many words that keep going on and on.")
        result = fc.with_canonical_hashtags(
            caption, ["#A", "#B"], max_hashtags=2, max_length=60)
        self.assertEqual(
            result, "First sentence here. Second sentence runs long with #A #B")
        self.assertLessEqual(len(result), 60)

    def test_boundary_cut_prefers_sentence_end(self):
        # The room ends just past a period: the cut keeps the complete
        # sentence and drops the rest, instead of fit()'s word cut.
        caption = ("Selena Gomez wins big today. The court case everyone "
                   "watched finally ended with a surprise twist nobody saw coming.")
        result = fc.with_canonical_hashtags(
            caption, ["#SpotlightNow", "#SelenaGomez"],
            max_hashtags=2, max_length=58)
        self.assertEqual(
            result, "Selena Gomez wins big today. #SpotlightNow #SelenaGomez")
        self.assertLessEqual(len(result), 58)

    def test_boundary_cut_at_comma_and_em_dash(self):
        caption = "Stars shine bright, crowds cheer loud, and the night goes on."
        result = fc.with_canonical_hashtags(
            caption, ["#Tag"], max_hashtags=1, max_length=30)
        self.assertEqual(result, "Stars shine bright, #Tag")
        caption2 = "One thing happened \u2014 then everything changed fast."
        result2 = fc.with_canonical_hashtags(
            caption2, ["#Tag"], max_hashtags=1, max_length=27)
        self.assertEqual(result2, "One thing happened \u2014 #Tag")

    def test_drops_least_specific_hashtags_until_it_fits(self):
        # Fix 5: when a boundary cut would gut the caption (the only
        # boundary in the room is the first sentence), the least
        # specific (last) hashtags are dropped one at a time until the
        # text fits — rather than truncating a word.
        caption = "Done. " + "x" * 100 + " more words here to finish."
        tags = ["#TagAAAA", "#TagBBBB", "#TagCCCC", "#TagDDDD"]
        result = fc.with_canonical_hashtags(
            caption, tags, max_hashtags=4, max_length=120)
        self.assertLessEqual(len(result), 120)
        # Only the most specific (first) tag survives; the rest were
        # dropped from the end, and the kept text ends at a space
        # boundary (the 100-x run is complete, not sliced mid-word).
        self.assertEqual(fc.extract_hashtags(result), ["#TagAAAA"])
        self.assertTrue(result.startswith("Done."))
        self.assertTrue(result.endswith("x #TagAAAA"))
        self.assertEqual(len(result), 115)

    def test_prefers_line_two_over_stuffing_line(self):
        # Line 2 is the intended hashtag line; a keyword-stuffing line
        # elsewhere must not win the max-count contest.
        description = ("Title line\n#TrendlineNow #GTA6\n"
                       "Stuff #a #b #c #d #e #f #g #h #i #j")
        self.assertEqual(fc.canonical_hashtags(description),
                         ["#TrendlineNow", "#GTA6"])

    def test_extract_hashtags_dedupes_case_insensitively(self):
        self.assertEqual(
            fc.extract_hashtags("#GTA6 rocks #gta6 and #Gaming"),
            ["#GTA6", "#Gaming"])


class BaseTagsTests(unittest.TestCase):
    # Fix 1: the brand BaseTags are re-applied at sidecar-write time
    # (TrendlineNowProfile.BaseTags), so a panel hand-edit that
    # stripped them from script["Tags"] cannot ship a video without
    # them. Prepended, de-duplicated case-insensitively, normalized
    # (lowercase, trimmed); the 500-char YouTube cap still applies
    # after the prepend (trim_tags).

    def test_base_tags_are_the_profile_list(self):
        self.assertEqual(
            fc.BASE_TAGS,
            ["spotlight now", "bollywood", "hollywood", "celebrity news"])

    def test_apply_base_tags_prepends_and_dedupes(self):
        self.assertEqual(
            fc.apply_base_tags(["gta6", "news"]),
            ["spotlight now", "bollywood", "hollywood", "celebrity news",
             "gta6", "news"])
        # A script tag that already carries a brand tag (any case, any
        # padding) does not duplicate it.
        self.assertEqual(
            fc.apply_base_tags(["  Spotlight Now ", "News"]),
            ["spotlight now", "bollywood", "hollywood", "celebrity news",
             "news"])
        self.assertEqual(
            fc.apply_base_tags(["BOLLYWOOD", "bollywood"]),
            ["spotlight now", "bollywood", "hollywood", "celebrity news"])

    def test_apply_base_tags_normalizes_case_and_trims(self):
        self.assertEqual(
            fc.apply_base_tags(["  GTA6  ", ""]),
            ["spotlight now", "bollywood", "hollywood", "celebrity news",
             "gta6"])
        self.assertEqual(fc.apply_base_tags(None),
                         ["spotlight now", "bollywood", "hollywood",
                          "celebrity news"])

    def test_base_tags_survive_the_500_char_cap(self):
        # trim_tags applied after the prepend keeps the brand tags
        # first and cuts the tail, never the brand.
        tags = fc.trim_tags(fc.apply_base_tags(
            ["a" * 120, "b" * 120, "c" * 120, "d" * 120, "e" * 120]))
        self.assertEqual(tags[:4], fc.BASE_TAGS)
        self.assertLessEqual(sum(len(t) + 1 for t in tags), 501)


class ThumbnailHelperTests(unittest.TestCase):
    # Fix 6, Python side: the designed vertical thumbnail's pure
    # helpers mirror VideoGen/ThumbnailBuilder.cs (word-picking, font
    # fit, 320px mobile legibility check).

    def test_derive_overlay_words_selena_title(self):
        title = "Selena Gomez's $1.2M Case Dropped \u2014 Her Show Returns Dec 8"
        v1, v2, v3 = fc.derive_overlay_words(title)
        self.assertEqual(v1, "DEC 8")          # last two: payoff/stakes
        self.assertEqual(v2, "SELENA GOMEZ")   # first two: topic
        self.assertEqual(v3, "DROPPED")        # longest single word (ties: earliest)
        # With the star name given, its tokens are excluded.
        v1s, v2s, v3s = fc.derive_overlay_words(title, "Selena Gomez")
        self.assertEqual((v1s, v2s, v3s), ("DEC 8", "1 2M", "DROPPED"))

    def test_derive_overlay_words_fallback_and_single_word(self):
        self.assertEqual(fc.derive_overlay_words("The of and to"),
                         ("SPOTLIGHT", "SPOTLIGHT", "SPOTLIGHT"))
        self.assertEqual(fc.derive_overlay_words(""),
                         ("SPOTLIGHT", "SPOTLIGHT", "SPOTLIGHT"))
        self.assertEqual(fc.derive_overlay_words("Ronaldo"),
                         ("RONALDO", "RONALDO", "RONALDO"))

    def test_fit_thumbnail_font_size(self):
        # "CRITICS LOVE HER" (16 chars) lands at 80px, as in C#.
        self.assertEqual(fc.fit_thumbnail_font_size("CRITICS LOVE HER"), 80)
        self.assertEqual(fc.fit_thumbnail_font_size("DEC 8"), 100)  # capped
        self.assertEqual(fc.fit_thumbnail_font_size("x" * 30), 60)   # floored
        self.assertEqual(fc.fit_thumbnail_font_size(""), 100)

    def test_check_mobile_legibility(self):
        height, passed = fc.check_mobile_legibility(60)
        self.assertAlmostEqual(height, 60 * 0.73 * 320.0 / 1080, places=2)
        self.assertTrue(passed)
        # A small font fails: below 9px cap height at 320px wide.
        height30, passed30 = fc.check_mobile_legibility(30)
        self.assertLess(height30, 9.0)
        self.assertFalse(passed30)
        # The C# landscape canvas (1280px) computes the same way.
        height1280, passed1280 = fc.check_mobile_legibility(100, 1280)
        self.assertAlmostEqual(height1280, 100 * 0.73 * 0.25, places=2)
        self.assertTrue(passed1280)

    def test_build_vertical_thumbnail_missing_star_art_returns_none(self):
        tmp = tempfile.mkdtemp(prefix="thumb-noart-")
        try:
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                result = fc.build_vertical_thumbnail(
                    tmp, "Test Video", os.path.join(tmp, "test-video-en-short.mp4"))
            self.assertIsNone(result)
            self.assertIn("no star art", err.getvalue())
            self.assertFalse(os.path.exists(
                os.path.join(tmp, "test-video-en-short.thumb.jpg")))
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_build_vertical_thumbnail_real_image(self):
        # Full PIL build: star art in, 1080x1920 JPEG out, words +
        # mobile check logged. Skipped where PIL is not installed
        # (the voice venv has no PIL; system python3 has 10.2.0).
        try:
            from PIL import Image
        except ImportError:
            raise unittest.SkipTest("PIL not installed in this interpreter")
        tmp = tempfile.mkdtemp(prefix="thumb-real-")
        try:
            art = os.path.join(tmp, "scene00-art.png")
            Image.new("RGB", (1024, 1024), (200, 30, 40)).save(art)
            final = os.path.join(tmp, "test-video-en-short.mp4")
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                result = fc.build_vertical_thumbnail(
                    tmp, "Selena Gomez's $1.2M Case Dropped \u2014 Her Show Returns Dec 8",
                    final)
            self.assertEqual(result, os.path.join(tmp, "test-video-en-short.thumb.jpg"))
            self.assertTrue(os.path.exists(result))
            with Image.open(result) as thumb:
                self.assertEqual(thumb.size, (1080, 1920))
                self.assertEqual(thumb.format, "JPEG")
            log = out.getvalue()
            self.assertIn("words='DEC 8'", log)
            self.assertIn("mobile-check=PASS", log)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class BoundaryHashTests(unittest.TestCase):
    """B24: only frame-boundary properties feed the chunk-invalidation hash."""

    def _props(self):
        return {
            "fps": 30,
            "introSeconds": 3.5,
            "outroSeconds": 5.0,
            "isCalm": False,
            "briefScenes": [{"durationInSeconds": 6.0}, {"durationInSeconds": 5.0}],
            "scenes": [
                {"durationInSeconds": 12.0, "narration": "First scene here."},
                {"durationInSeconds": 9.5, "narration": "Second scene here."},
            ],
            "musicPath": "/music/track-a.mp3",
            "title": "Some Title",
        }

    def test_same_boundaries_reformatted_same_hash(self):
        import chunk_ranges
        a = self._props()
        b = dict(a)
        b["scenes"] = [dict(s, extraKey="ignored") for s in a["scenes"]]
        b["musicPath"] = "/music/track-b.mp3"  # non-boundary change
        b["title"] = "A Different Title"
        self.assertEqual(chunk_ranges.boundary_hash(a),
                         chunk_ranges.boundary_hash(b))

    def test_duration_change_changes_hash(self):
        import chunk_ranges
        a = self._props()
        b = dict(a)
        b["scenes"] = [dict(a["scenes"][0], durationInSeconds=13.0),
                       a["scenes"][1]]
        self.assertNotEqual(chunk_ranges.boundary_hash(a),
                            chunk_ranges.boundary_hash(b))

    def test_fps_intro_outro_and_scene_count_change_hash(self):
        import chunk_ranges
        a = self._props()
        for key, value in [("fps", 25), ("introSeconds", 0),
                           ("outroSeconds", 0), ("isCalm", True)]:
            b = dict(a)
            b[key] = value
            self.assertNotEqual(chunk_ranges.boundary_hash(a),
                                chunk_ranges.boundary_hash(b),
                                f"{key} change must change the hash")
        b = dict(a)
        b["scenes"] = a["scenes"] + [{"durationInSeconds": 4.0}]
        self.assertNotEqual(chunk_ranges.boundary_hash(a),
                            chunk_ranges.boundary_hash(b))

    def test_cli_boundary_hash(self):
        import subprocess
        import tempfile
        props = self._props()
        with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False) as f:
            json.dump(props, f)
            path = f.name
        try:
            out = subprocess.run(
                [sys.executable, os.path.join(HERE, "chunk_ranges.py"),
                 "--boundary-hash", path],
                capture_output=True, text=True, check=True)
            self.assertEqual(out.stdout.strip(),
                             __import__("chunk_ranges").boundary_hash(props))
        finally:
            os.unlink(path)


class QualityGateTests(unittest.TestCase):
    """Quality gate finish-time checks (Rishi 2026-11-23): CC BY credit,
    loudness ±1, silence parsing. Pure functions only — no ffmpeg."""

    def test_ccby_credit_for_ccby(self):
        credit = fc.ccby_credit_for("uplifting-tech-01.mp3")
        self.assertIn("Rising Light", credit)
        self.assertIn("CC BY 4.0", credit)

    def test_ccby_credit_for_cc0_is_none(self):
        self.assertIsNone(fc.ccby_credit_for("tense-newsroom-01.mp3"))

    def test_ccby_credit_for_unknown_is_none(self):
        self.assertIsNone(fc.ccby_credit_for("random-track.mp3"))
        self.assertIsNone(fc.ccby_credit_for(None))
        self.assertIsNone(fc.ccby_credit_for(""))

    def test_ensure_ccby_credit_appends_when_missing(self):
        desc, changed = fc.ensure_ccby_credit("A news video.", "uplifting-tech-01.mp3")
        self.assertTrue(changed)
        self.assertIn("Rising Light", desc)
        self.assertTrue(desc.startswith("A news video."))

    def test_ensure_ccby_credit_idempotent(self):
        desc, _ = fc.ensure_ccby_credit("A news video.", "uplifting-tech-01.mp3")
        desc2, changed2 = fc.ensure_ccby_credit(desc, "uplifting-tech-01.mp3")
        self.assertFalse(changed2)
        self.assertEqual(desc, desc2)

    def test_ensure_ccby_credit_cc0_noop(self):
        desc, changed = fc.ensure_ccby_credit("A news video.", "tense-newsroom-01.mp3")
        self.assertFalse(changed)
        self.assertEqual("A news video.", desc)

    def test_loudness_ok(self):
        self.assertTrue(fc.loudness_ok(-14.0))
        self.assertTrue(fc.loudness_ok(-13.2))
        self.assertTrue(fc.loudness_ok(-15.0))
        self.assertFalse(fc.loudness_ok(-12.9))
        self.assertFalse(fc.loudness_ok(-15.1))
        self.assertFalse(fc.loudness_ok(None))
        self.assertFalse(fc.loudness_ok("not a number"))

    def test_parse_silence(self):
        sample = (
            "[silencedetect @ 0x123] silence_start: 0\n"
            "[silencedetect @ 0x123] silence_end: 2.34 | silence_duration: 2.34\n"
            "[silencedetect @ 0x123] silence_start: 30.5\n"
            "[silencedetect @ 0x123] silence_end: 31.0 | silence_duration: 0.5\n"
        )
        self.assertEqual(fc.parse_silence(sample), [(0.0, 2.34), (30.5, 0.5)])
        self.assertEqual(fc.parse_silence(""), [])
        self.assertEqual(fc.parse_silence(None), [])

    def test_leading_silence_error(self):
        self.assertEqual(fc.leading_silence_error([(0.0, 2.5)]), (0.0, 2.5))
        self.assertIsNone(fc.leading_silence_error([(0.0, 1.0)]))
        self.assertIsNone(fc.leading_silence_error([(30.5, 6.0)]))
        self.assertIsNone(fc.leading_silence_error([]))

    def test_verify_final_unparseable_loudness_fails(self):
        """L2: an unparseable loudnorm JSON block fails verification
        (return 1) and names the job/orientation + reason, instead of
        shipping with unverified loudness."""
        real_run, real_gate = fc.run, fc.gate_check

        def fake_run(cmd, check=True):
            if "loudnorm" in " ".join(cmd):
                # loudnorm ran but emitted no JSON block at all.
                return SimpleNamespace(
                    returncode=0, stdout="",
                    stderr="[Parsed_loudnorm @ 0x1] input_i: -14.0\n"
                           "[Parsed_loudnorm @ 0x1] loudnorm failed: no stats\n")
            return SimpleNamespace(returncode=0, stdout="", stderr="")

        fc.run = fake_run
        fc.gate_check = lambda *a, **k: True
        try:
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                rc = fc.verify_final("fake-final.mp4", 1920, 1080, 900,
                                     job="job-20261126-test",
                                     orientation="landscape")
            self.assertEqual(rc, 1)
            self.assertIn("loudness JSON unparseable", err.getvalue())
            self.assertIn("job-20261126-test", err.getvalue())
            self.assertIn("landscape", err.getvalue())
        finally:
            fc.run, fc.gate_check = real_run, real_gate


# L9: driver for test_finish_logs_interruption. Runs finish-chunks.py
# main() in a child process with the heavy steps stubbed; only the
# loudnorm call really stalls (30s sleep), so the parent can SIGTERM
# it mid-loudnorm and check the interruption is logged.
_INTERRUPT_DRIVER = '''
import importlib.util
import sys
import time
from types import SimpleNamespace

_spec = importlib.util.spec_from_file_location(
    "finish_chunks", "__PROD__/finish-chunks.py")
fc = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(fc)

fc.compute_ranges = lambda *a, **k: (900, [])
fc.scene_starts = lambda *a, **k: ([], [], 0, 0, 900)
fc.check_chunks = lambda *a, **k: 0
fc.probe_duration = lambda p: 10.0
fc.probe_video_format = lambda p: {"pix_fmt": "yuv420p", "color_range": "tv"}


def fake_run(cmd, check=True):
    if "loudnorm" in " ".join(str(c) for c in cmd):
        print("loudnorm-stub-sleeping", flush=True)
        time.sleep(30)
    return SimpleNamespace(returncode=0, stdout="", stderr="")


fc.run = fake_run
sys.argv = ["finish-chunks.py", "--job", "__JOB__", "--orientation", "landscape"]
sys.exit(fc.main())
'''


class InterruptionTests(unittest.TestCase):
    def test_finish_logs_interruption(self):
        # L9: SIGTERM mid-loudnorm must be logged with job, orientation, step.
        tmp = tempfile.mkdtemp(prefix="finish-interrupt-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(os.path.join(job, "chunks-landscape"))
            with open(os.path.join(job, "script.json"), "w") as f:
                json.dump({"Title": "Test Video", "Profile": "trendlinenow",
                           "Language": "en"}, f)
            with open(os.path.join(job, "remotion-props-1920x1080.json"), "w") as f:
                json.dump({"scenes": [], "fps": 30}, f)
            driver = os.path.join(tmp, "driver.py")
            src = _INTERRUPT_DRIVER.replace("__PROD__", HERE).replace("__JOB__", job)
            with open(driver, "w") as f:
                f.write(src)
            proc = subprocess.Popen(
                [sys.executable, driver],
                stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                text=True, bufsize=1)
            seen = []
            saw_marker = False
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline:
                line = proc.stdout.readline()
                if not line:
                    break
                seen.append(line)
                if "loudnorm-stub-sleeping" in line:
                    saw_marker = True
                    break
            self.assertTrue(saw_marker, "child never reached the loudnorm stall")
            proc.send_signal(signal.SIGTERM)
            out, err = proc.communicate(timeout=15)
            combined = "".join(seen) + out + err
            self.assertNotEqual(proc.returncode, 0)
            self.assertIn("interrupted", combined)
            self.assertIn("job-20261126-test", combined)
            self.assertIn("landscape", combined)
            self.assertIn("3-loudnorm", combined)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class TestFinishThumbnailLogsPlainCrop(unittest.TestCase):
    # L80 — a landscape finish builds a plain 1280x720 crop, never the
    # fix-#3 variants. The log must say so (and must not claim variants
    # were built). Runs main() in-process with the heavy steps stubbed;
    # VIDEOS_DIR is patched to the temp dir so nothing lands in the real
    # watch dir.
    def test_finish_thumbnail_logs_plain_crop(self):
        tmp = tempfile.mkdtemp(prefix="finish-thumb-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(os.path.join(job, "chunks-landscape"))
            art = os.path.join(job, "scene01-art-landscape.png")
            with open(art, "wb") as f:
                f.write(b"\x89PNG\r\n\x1a\n")
            with open(os.path.join(job, "script.json"), "w") as f:
                json.dump({
                    "Title": "Test Video", "Profile": "trendlinenow",
                    "Language": "en", "Description": "Test description.",
                    "Tags": ["test"],
                    "Scenes": [
                        {"Narration": "Scene zero.", "captionText": "Scene zero.",
                         "LandscapeImagePath": art},
                        {"Narration": "Scene one.", "captionText": "Scene one.",
                         "LandscapeImagePath": art},
                    ],
                }, f)
            with open(os.path.join(job, "remotion-props-1920x1080.json"), "w") as f:
                json.dump({"scenes": [{"durationInSeconds": 10,
                                       "captionText": "Scene zero."}],
                           "fps": 30}, f)

            real_run, real_compute, real_starts, real_check = (
                fc.run, fc.compute_ranges, fc.scene_starts, fc.check_chunks)
            real_probe_dur, real_probe_fmt, real_verify, real_videos = (
                fc.probe_duration, fc.probe_video_format,
                fc.verify_final, fc.VIDEOS_DIR)
            try:
                fc.compute_ranges = lambda *a, **k: (900, [])
                fc.scene_starts = lambda *a, **k: ([], [0, 900], 0, 0, 900)
                fc.check_chunks = lambda *a, **k: 0
                fc.probe_duration = lambda p: 10.0
                fc.probe_video_format = lambda p: {"pix_fmt": "yuv420p",
                                                   "color_range": "tv"}
                fc.verify_final = lambda *a, **k: 0
                fc.VIDEOS_DIR = tmp

                def fake_run(cmd, check=True):
                    if "loudnorm" in " ".join(str(c) for c in cmd):
                        # The loudnorm temp is shutil.move'd to the final.
                        open(cmd[-1], "wb").close()
                    return SimpleNamespace(returncode=0, stdout="", stderr="")

                fc.run = fake_run
                out = io.StringIO()
                old_argv = sys.argv
                try:
                    sys.argv = ["finish-chunks.py", "--job", job,
                                "--orientation", "landscape"]
                    with contextlib.redirect_stdout(out):
                        rc = fc.main()
                finally:
                    sys.argv = old_argv
                log = out.getvalue()
                self.assertEqual(rc, 0)
                self.assertIn("plain 1280x720 crop", log)
                # "variant" appears only in the disclaimer line itself —
                # no other line may claim variants were built.
                rest = "\n".join(
                    line for line in log.splitlines()
                    if "does not build fix-#3 variants" not in line)
                self.assertNotIn("variant", rest.lower())
            finally:
                (fc.run, fc.compute_ranges, fc.scene_starts,
                 fc.check_chunks) = (real_run, real_compute, real_starts,
                                     real_check)
                (fc.probe_duration, fc.probe_video_format,
                 fc.verify_final, fc.VIDEOS_DIR) = (
                    real_probe_dur, real_probe_fmt, real_verify, real_videos)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class TestStoryCutFailureGoesToStderr(unittest.TestCase):
    # L81 — a failed story cut must be visible on stderr with the job id
    # (it used to go to stdout with no job id, so the driver could not
    # tell a missing cut happened without grepping). The cut is still
    # bonus-only: the finish exits 0 and the Short itself is unaffected.
    def test_story_cut_failure_goes_to_stderr_with_job(self):
        tmp = tempfile.mkdtemp(prefix="finish-storycut-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(os.path.join(job, "chunks-vertical"))
            with open(os.path.join(job, "script.json"), "w") as f:
                json.dump({
                    "Title": "Test Video", "Profile": "trendlinenow",
                    "Language": "en", "Description": "Test description.",
                    "Tags": ["test"], "ReelsCaption": "Test reel.",
                    "TikTokCaption": "Test tok.",
                    "Scenes": [
                        {"Narration": "Scene zero.", "captionText": "Scene zero."},
                    ],
                }, f)
            with open(os.path.join(job, "remotion-props-1080x1920.json"), "w") as f:
                json.dump({"scenes": [{"durationInSeconds": 81,
                                       "captionText": "Scene zero."}],
                           "fps": 30}, f)

            real_run, real_compute, real_starts, real_check = (
                fc.run, fc.compute_ranges, fc.scene_starts, fc.check_chunks)
            real_probe_dur, real_probe_fmt, real_verify, real_videos = (
                fc.probe_duration, fc.probe_video_format,
                fc.verify_final, fc.VIDEOS_DIR)
            try:
                # 81s Short: the story cut is attempted.
                fc.compute_ranges = lambda *a, **k: (2430, [])
                fc.scene_starts = lambda *a, **k: ([], [0, 2430], 0, 0, 2430)
                fc.check_chunks = lambda *a, **k: 0
                fc.probe_duration = lambda p: 10.0
                fc.probe_video_format = lambda p: {"pix_fmt": "yuv420p",
                                                   "color_range": "tv"}
                fc.verify_final = lambda *a, **k: 0
                fc.VIDEOS_DIR = tmp

                def fake_run(cmd, check=True):
                    joined = " ".join(str(c) for c in cmd)
                    if "loudnorm" in joined:
                        open(cmd[-1], "wb").close()
                    if "-story60.mp4" in joined and "ffmpeg" in joined:
                        return SimpleNamespace(returncode=1, stdout="",
                                              stderr="ffmpeg boom")
                    return SimpleNamespace(returncode=0, stdout="", stderr="")

                fc.run = fake_run
                out, err = io.StringIO(), io.StringIO()
                old_argv = sys.argv
                try:
                    sys.argv = ["finish-chunks.py", "--job", job,
                                "--orientation", "vertical"]
                    with contextlib.redirect_stdout(out), \
                            contextlib.redirect_stderr(err):
                        rc = fc.main()
                finally:
                    sys.argv = old_argv
                self.assertEqual(rc, 0)
                stderr = err.getvalue()
                self.assertIn("job-20261126-test", stderr)
                self.assertIn("story cut", stderr)
                self.assertIn("exit 1", stderr)
                self.assertNotIn("story cut ffmpeg failed", out.getvalue())
            finally:
                (fc.run, fc.compute_ranges, fc.scene_starts,
                 fc.check_chunks) = (real_run, real_compute, real_starts,
                                     real_check)
                (fc.probe_duration, fc.probe_video_format,
                 fc.verify_final, fc.VIDEOS_DIR) = (
                    real_probe_dur, real_probe_fmt, real_verify, real_videos)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class TestMainEarlyInputFailures(unittest.TestCase):
    # L58 — a corrupt script.json must fail as one clean FINISH FAILED
    # line (job + orientation + reason, return code 1), not a bare
    # traceback as the only record.
    def test_main_bad_script_json_logs_finish_failed(self):
        tmp = tempfile.mkdtemp(prefix="finish-badscript-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(job)
            # Props must exist (missing props is the guarded return-2
            # path); the script is corrupt JSON.
            with open(os.path.join(job, "remotion-props-1920x1080.json"), "w") as f:
                f.write("{}")
            with open(os.path.join(job, "script.json"), "w") as f:
                f.write("{not valid json")
            argv = ["finish-chunks.py", "--job", job, "--orientation", "landscape"]
            err = io.StringIO()
            old_argv = sys.argv
            try:
                sys.argv = argv
                with contextlib.redirect_stderr(err):
                    rc = fc.main()
            finally:
                sys.argv = old_argv
            stderr = err.getvalue()
            self.assertEqual(rc, 1)
            self.assertIn("FINISH FAILED", stderr)
            self.assertIn(job, stderr)
            self.assertIn("landscape", stderr)
            self.assertNotIn("Traceback", stderr)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class StartFrameHelperTests(unittest.TestCase):
    # Pure helpers behind the Short start-frame check: the 8x8 average
    # hash and the frame-0-vs-star-art comparison.

    def test_ahash_bits_identical_and_different(self):
        # Pure bit math: a uniform image hashes to 0 (nothing above the
        # mean); flipping half the pixels above the mean sets those bits.
        self.assertEqual(fc._ahash_bits([100] * 64), 0)
        px = [0] * 32 + [255] * 32
        bits = fc._ahash_bits(px)
        self.assertEqual(bin(bits).count("1"), 32)
        # Hamming distance between the two hashes is the whole 32 bits.
        self.assertEqual(bin(bits ^ fc._ahash_bits([100] * 64)).count("1"), 32)

    def test_check_short_start_frame_missing_inputs(self):
        # Missing video / missing star art fail fast with a named reason
        # and never touch ffmpeg.
        ok, detail = fc.check_short_start_frame("/nonexistent/video.mp4", "/nonexistent/art.png")
        self.assertFalse(ok)
        self.assertIn("video missing", detail)
        tmp = tempfile.mkdtemp(prefix="startframe-missing-")
        try:
            video = os.path.join(tmp, "v.mp4")
            with open(video, "wb") as f:
                f.write(b"mp4")
            ok, detail = fc.check_short_start_frame(video, "/nonexistent/art.png")
            self.assertFalse(ok)
            self.assertIn("star art missing", detail)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)



class StartFrameFaceTests(unittest.TestCase):
    # Face-visibility check (Kylie 2026-12-02): the Short's frame 0 must
    # show a detectable face FULLY inside the frame — the aHash only
    # proves frame 0 IS the star art, and the vertical center-crop can
    # cut the face off at an edge. Fixtures are frames extracted from
    # the rejected Kylie cut (~/workspace/tmp/kylie-review-frames/).
    # Each call takes ~3s (three Haar cascade passes at 1080x1920).
    FRAMES = "/home/hatch/workspace/tmp/kylie-review-frames"

    def _face(self, name):
        path = os.path.join(self.FRAMES, name)
        if not os.path.exists(path):
            raise unittest.SkipTest(f"fixture {path} not found")
        return fc.check_frame0_face(path)

    def test_short_t0_face_cut_off_fails(self):
        # THE Kylie defect: frame 0 is the real Kylie+Kendall photo but
        # the face is cut off at the right edge — the Short opened on a
        # faceless crop. Must FAIL, and the detail must say "cut off"
        # (not just "no face") so the test proves the detector ran.
        ok, detail = self._face("short-t0.jpg")
        self.assertFalse(ok)
        self.assertIn("cut off", detail)

    def test_short_t5_same_scene_fails(self):
        ok, detail = self._face("short-t5.jpg")
        self.assertFalse(ok)
        self.assertIn("cut off", detail)

    def test_short_t15_faces_visible_passes(self):
        ok, detail = self._face("short-t15.jpg")
        self.assertTrue(ok)
        self.assertIn("fully-visible", detail)

    def test_short_t30_profile_face_passes(self):
        # A profile face counts — the profile cascade must catch it.
        ok, detail = self._face("short-t30.jpg")
        self.assertTrue(ok)
        self.assertIn("fully-visible", detail)

    def test_short_t60_edge_face_fails(self):
        # Only a tiny face at the very edge — fail-closed.
        ok, detail = self._face("short-t60.jpg")
        self.assertFalse(ok)
        self.assertIn("cut off", detail)

    def test_long_t0_faces_visible_passes(self):
        # The long-form's frame 0 keeps both faces fully in frame.
        ok, detail = self._face("long-t0.jpg")
        self.assertTrue(ok)
        self.assertIn("fully-visible", detail)

    def test_missing_frame_fails_closed(self):
        ok, detail = fc.check_frame0_face("/nonexistent/frame.jpg")
        self.assertFalse(ok)
        self.assertIn("missing", detail)


class NamedPersonArtTests(unittest.TestCase):
    # Named-person art-source gate (Kylie 2026-12-02): a scene whose
    # narration names a specific person must show a VERIFIED photo of
    # that person (Wikimedia Commons / manual). FLUX / Pexels / OVH art
    # for a named-person scene is wrong-person art and errors.

    KYLIE_JOB = "/home/hatch/workspace/BroadcastContentAutomation/work/trendlinenow/job-20261202-001629"

    def _script(self, title, tags, scenes):
        return {"Title": title, "Tags": tags, "Scenes": scenes}

    def _scene(self, narration, art_source, kind="art"):
        return {"Narration": narration, "ArtSource": art_source, "SceneKind": kind}

    def test_flux_art_on_kylie_scene_fails(self):
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Kylie opened up on camera about the nickname.", "cloudflare-flux")])
        findings = fc.check_named_person_art(script)
        self.assertEqual(len(findings), 1)
        self.assertEqual(findings[0]["scene"], 0)
        self.assertEqual(findings[0]["person"], "kylie jenner")
        self.assertIn("cloudflare-flux", findings[0]["message"])

    def test_pexels_art_on_kylie_scene_fails(self):
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Kylie and Chalamet have been dating since 2023.", "pexels-stock")])
        findings = fc.check_named_person_art(script)
        self.assertEqual(len(findings), 1)
        self.assertEqual(findings[0]["person"], "kylie jenner")

    def test_commons_art_on_kylie_scene_passes(self):
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("On live television, Timothée Chalamet admitted he bailed.", "wikimedia-commons")])
        self.assertEqual(fc.check_named_person_art(script), [])

    def test_manual_art_on_kylie_scene_passes(self):
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Kylie opened up on camera about the nickname.", "manual")])
        self.assertEqual(fc.check_named_person_art(script), [])

    def test_no_person_scene_with_flux_passes(self):
        # Pronouns only — no person is named, so FLUX art is allowed.
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("He said he was trying to make everyone happy.", "cloudflare-flux")])
        self.assertEqual(fc.check_named_person_art(script), [])

    def test_visual_scene_exempt(self):
        # A chart/table scene depicts no person even when its narration
        # names one.
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Kylie has 381 million followers.", "remotion-visual", kind="visual")])
        self.assertEqual(fc.check_named_person_art(script), [])

    def test_missing_art_source_fails_closed(self):
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Kylie opened up on camera about the nickname.", None)])
        findings = fc.check_named_person_art(script)
        self.assertEqual(len(findings), 1)
        self.assertIn("missing", findings[0]["message"])

    def test_chalamet_last_name_matches(self):
        # A title person's last name matches when it is not a common word.
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Chalamet confirmed it on live television.", "pexels-stock")])
        findings = fc.check_named_person_art(script)
        self.assertEqual(len(findings), 1)
        self.assertEqual(findings[0]["person"], "timothee chalamet")

    def test_swift_last_name_not_matched_as_common_word(self):
        # "swift" as an ordinary adjective must NOT flag a Taylor Swift
        # scene — the surname is a common word.
        script = self._script(
            "Taylor Swift Announces a New Album",
            ["taylor swift"],
            [self._scene("A swift response followed the announcement.", "pexels-stock")])
        self.assertEqual(fc.check_named_person_art(script), [])

    def test_ranked_star_first_name_matches(self):
        # Kendall Jenner is a ranked star — her first name alone matches.
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Kendall is in a relationship with Elordi.", "pexels-stock")])
        findings = fc.check_named_person_art(script)
        self.assertEqual(len(findings), 1)
        self.assertEqual(findings[0]["person"], "kendall jenner")

    def test_ranked_star_last_name_never_matches(self):
        # Chris Brown is a ranked star, but his last name alone must
        # never match — "Brown" is a common word. Only his full name
        # or first name ("Chris") counts.
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("She wore a brown dress to the event.", "pexels-stock")])
        self.assertEqual(fc.check_named_person_art(script), [])

    def test_ranked_star_full_name_matches(self):
        script = self._script(
            "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving",
            ["kylie jenner", "timothee chalamet"],
            [self._scene("Chris Brown attended the party last night.", "pexels-stock")])
        findings = fc.check_named_person_art(script)
        self.assertEqual(len(findings), 1)
        self.assertEqual(findings[0]["person"], "chris brown")

    def test_missing_script_json_skips_gate(self):
        ok, findings = fc.check_named_person_art_file("/nonexistent/job-dir")
        self.assertTrue(ok)
        self.assertEqual(findings, [])

    def test_kylie_real_script_flags_wrong_person_art(self):
        # The real Kylie job, FROZEN at its defective state: the live
        # script.json was rewritten by the Kylie rebuild (Dec 2 23:24
        # EST) with verified art, so it no longer exhibits the defects
        # — this fixture (~/workspace/tmp/kylie-script-defective.json,
        # a copy of the job's script.json.pre-expert-repair) is the
        # pre-rebuild script. The gate must catch its wrong-person
        # scenes — FLUX scenes 2/14/18 and Pexels scenes 42/55 — and
        # must NOT flag the verified Commons scene 0, the no-name FLUX
        # scene 4, or the FLUX scene 24 (which names nobody, "two
        # juggernauts").
        path = "/home/hatch/workspace/tmp/kylie-script-defective.json"
        if not os.path.exists(path):
            raise unittest.SkipTest(f"Kylie defective-script fixture not found at {path}")
        with open(path, encoding="utf-8") as f:
            script = json.load(f)
        findings = fc.check_named_person_art(script, job_id="job-20261202-001629")
        flagged = {f["scene"] for f in findings}
        for scene in (2, 14, 18, 42, 55):
            self.assertIn(scene, flagged, f"scene {scene} must be flagged")
        for scene in (0, 4, 24):
            self.assertNotIn(scene, flagged, f"scene {scene} must NOT be flagged")
        self.assertEqual(len(findings), 5)


class ImageRelevanceTests(unittest.TestCase):
    # Image-relevance gate (Rishi 2026-12-02): every scene's image must
    # be relevant to its narration and at least meet the storyline.
    # Thresholds (calibrated live on the Kylie frames, see
    # finish-chunks.py): score < 40 -> Error, 40-59 -> Warning,
    # >= 60 -> pass. The fake-judge tests prove the gating; the live
    # test proves the Gemini judge's verdicts on the real Kylie frames.
    FRAMES = "/home/hatch/workspace/tmp/kylie-review-frames"
    TITLE = "Kylie Jenner — Timothée Chalamet Bailed on His Sister for Thanksgiving"

    def _make_job(self, tmp, scenes):
        # scenes: list of dicts {narration, art (bytes|None), kind}.
        # Writes sceneNN-art.png files + script.json; returns (job, script).
        job = os.path.join(tmp, "job")
        os.makedirs(job, exist_ok=True)
        script = {"Title": self.TITLE, "Tags": ["kylie jenner"], "Scenes": []}
        for i, sc in enumerate(scenes):
            s = {"Narration": sc["narration"],
                 "ArtSource": sc.get("art_source", "pexels-stock"),
                 "SceneKind": sc.get("kind", "art")}
            if sc.get("art") is not None:
                name = f"scene{i:02d}-art.png"
                with open(os.path.join(job, name), "wb") as f:
                    f.write(sc["art"])
                s["ImagePath"] = name
            script["Scenes"].append(s)
        with open(os.path.join(job, "script.json"), "w", encoding="utf-8") as f:
            json.dump(script, f)
        return job, script

    def _fake_judge(self, score, reason="test verdict"):
        calls = []

        def judge(image_path, narration, story):
            calls.append((image_path, narration, story))
            return {"score": score, "relevant": score >= 60, "reason": reason}

        judge.calls = calls
        return judge

    def test_score_below_40_is_error(self):
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "Traffic was five and a half hours.", "art": b"phone"},
            ])
            findings = fc.check_image_relevance(
                script, job, judge=self._fake_judge(10, "a phone, not traffic"))
            self.assertEqual(len(findings), 1)
            self.assertEqual(findings[0]["scene"], 0)
            self.assertEqual(findings[0]["score"], 10)
            self.assertEqual(findings[0]["severity"], "error")
            self.assertIn("does not illustrate", findings[0]["message"])

    def test_score_40_to_59_is_warning_not_error(self):
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "He spent the holiday with his girlfriend.", "art": b"woman"},
            ])
            findings = fc.check_image_relevance(
                script, job, judge=self._fake_judge(45, "loosely related"))
            self.assertEqual(len(findings), 1)
            self.assertEqual(findings[0]["severity"], "warning")
            # A warning must not fail the finish.
            ok, _ = fc.check_image_relevance_file(
                job, judge=self._fake_judge(45, "loosely related"))
            self.assertTrue(ok)

    def test_score_60_plus_passes(self):
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "Kylie Jenner spent Thanksgiving with Chalamet.", "art": b"kylie"},
            ])
            self.assertEqual(fc.check_image_relevance(
                script, job, judge=self._fake_judge(75, "shows Kylie")), [])

    def test_visual_scene_skipped(self):
        # A Remotion chart/table has no image to judge — the judge must
        # not be called for it.
        judge = self._fake_judge(10, "must not be called")
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "Kylie has 381 million followers.", "art": None, "kind": "visual"},
            ])
            self.assertEqual(fc.check_image_relevance(script, job, judge=judge), [])
            self.assertEqual(judge.calls, [])

    def test_missing_art_skipped(self):
        # No art file to judge — the image-exists check owns that
        # failure, not the relevance gate.
        judge = self._fake_judge(10, "must not be called")
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "Traffic was five and a half hours.", "art": None},
            ])
            self.assertEqual(fc.check_image_relevance(script, job, judge=judge), [])
            self.assertEqual(judge.calls, [])

    def test_judge_unavailable_warns_and_continues(self):
        # The judge API is down: fail OPEN with a warning, never block
        # the video on an infrastructure failure.
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "Traffic was five and a half hours.", "art": b"phone"},
            ])
            findings = fc.check_image_relevance(script, job, judge=lambda *a: None)
            self.assertEqual(len(findings), 1)
            self.assertEqual(findings[0]["severity"], "warning")
            self.assertIsNone(findings[0]["score"])
            ok, _ = fc.check_image_relevance_file(job, judge=lambda *a: None)
            self.assertTrue(ok)

    def test_cache_reuses_verdict(self):
        # A second run with the same image + narration must not call
        # the judge again — the cache is what keeps the finish backstop
        # (and re-runs) from burning 57 more API calls.
        judge = self._fake_judge(10, "a phone, not traffic")
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "Traffic was five and a half hours.", "art": b"phone"},
            ])
            fc.check_image_relevance(script, job, judge=judge)
            self.assertEqual(len(judge.calls), 1)
            findings = fc.check_image_relevance(script, job, judge=judge)
            self.assertEqual(len(judge.calls), 1)
            self.assertEqual(len(findings), 1)
            self.assertEqual(findings[0]["severity"], "error")
            self.assertTrue(os.path.exists(os.path.join(job, "relevance-cache.json")))

    def test_cache_invalidated_when_image_changes(self):
        # Swapping the art file must re-judge the scene — a stale
        # verdict for a new image would be worse than no verdict.
        judge = self._fake_judge(10, "a phone, not traffic")
        with tempfile.TemporaryDirectory() as tmp:
            job, script = self._make_job(tmp, [
                {"narration": "Traffic was five and a half hours.", "art": b"phone"},
            ])
            fc.check_image_relevance(script, job, judge=judge)
            with open(os.path.join(job, "scene00-art.png"), "wb") as f:
                f.write(b"traffic-jam-photo")
            fc.check_image_relevance(script, job, judge=judge)
            self.assertEqual(len(judge.calls), 2)

    def test_file_wrapper_error_fails_ok(self):
        with tempfile.TemporaryDirectory() as tmp:
            job, _ = self._make_job(tmp, [
                {"narration": "Traffic was five and a half hours.", "art": b"phone"},
            ])
            ok, findings = fc.check_image_relevance_file(
                job, judge=self._fake_judge(10, "a phone, not traffic"))
            self.assertFalse(ok)
            self.assertEqual(len(findings), 1)

    def test_live_judge_catches_kylie_frames(self):
        # THE calibration proof: the real Gemini judge on the real Kylie
        # frames. Scene 1 (generic-couple illustration) must ERROR and
        # scene 0 (Kylie+Kendall photo) must PASS. Skips (does not fail)
        # when the judge API is unavailable — quota/overload is an
        # infrastructure state, not a code failure. Takes ~20s (two
        # judge calls with 6s pacing).
        t0 = os.path.join(self.FRAMES, "long-t0.jpg")
        t15 = os.path.join(self.FRAMES, "short-t15.jpg")
        if not (os.path.exists(t0) and os.path.exists(t15)):
            raise unittest.SkipTest("Kylie frame fixtures not found")
        with tempfile.TemporaryDirectory() as tmp:
            job = os.path.join(tmp, "job")
            os.makedirs(job)
            shutil.copy(t0, os.path.join(job, "scene00-art.png"))
            shutil.copy(t15, os.path.join(job, "scene01-art.png"))
            script = {"Title": self.TITLE, "Tags": ["kylie jenner"], "Scenes": [
                {"Narration": "On live television, Timothée Chalamet just admitted he bailed on Thanksgiving with his own sister. He spent the holiday with his girlfriend, Kylie Jenner, instead.",
                 "ArtSource": "wikimedia-commons", "SceneKind": "art", "ImagePath": "scene00-art.png"},
                {"Narration": "He was supposed to spend the day with his sister Pauline in Santa Barbara, but the drive was five and a half hours. His sister understood, so he stayed in Palm Springs, then told Jimmy Kimmel why.",
                 "ArtSource": "manual", "SceneKind": "art", "ImagePath": "scene01-art.png"},
            ]}
            with open(os.path.join(job, "script.json"), "w", encoding="utf-8") as f:
                json.dump(script, f)
            findings = fc.check_image_relevance(script, job)
            if any(f.get("score") is None for f in findings):
                raise unittest.SkipTest("Gemini judge unavailable (API down/quota) — cannot verify live verdicts")
            by_scene = {f["scene"]: f for f in findings}
            self.assertIn(1, by_scene, "the generic-couple illustration must be flagged")
            self.assertEqual(by_scene[1]["severity"], "error")
            self.assertLess(by_scene[1]["score"], 40)
            self.assertNotIn(0, by_scene, "the Kylie+Kendall photo must pass")


class CheckFinalStartFrameTests(unittest.TestCase):
    # Fix: check_final() calls check_short_start_frame() for vertical
    # finals and FAILS (return 1) when the star art is missing — it
    # never skips. Landscape finals are unaffected.

    def _write_final_set(self, tmp):
        final = os.path.join(tmp, "test-video-en-short.mp4")
        with open(final, "wb") as f:
            f.write(b"mp4")
        with open(os.path.splitext(final)[0] + ".json", "w") as f:
            json.dump({"Title": "Test"}, f)
        with open(os.path.splitext(final)[0] + ".srt", "w") as f:
            f.write("1\n00:00:00,000 --> 00:00:01,000\nHello\n")
        return final

    def test_vertical_missing_star_art_fails(self):
        tmp = tempfile.mkdtemp(prefix="checkfinal-noart-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(job)
            final = self._write_final_set(tmp)
            real_gate = fc.gate_check
            fc.gate_check = lambda *a, **k: True
            try:
                err = io.StringIO()
                with contextlib.redirect_stderr(err):
                    rc = fc.check_final(final, 1080, 1920, 900, job=job)
                self.assertEqual(rc, 1)
                self.assertIn("no star art", err.getvalue())
            finally:
                fc.gate_check = real_gate
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_vertical_no_job_dir_fails(self):
        tmp = tempfile.mkdtemp(prefix="checkfinal-nojob-")
        try:
            final = self._write_final_set(tmp)
            real_gate = fc.gate_check
            fc.gate_check = lambda *a, **k: True
            try:
                err = io.StringIO()
                with contextlib.redirect_stderr(err):
                    rc = fc.check_final(final, 1080, 1920, 900)
                self.assertEqual(rc, 1)
                self.assertIn("no job dir", err.getvalue())
            finally:
                fc.gate_check = real_gate
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_vertical_start_frame_pass_returns_zero(self):
        tmp = tempfile.mkdtemp(prefix="checkfinal-pass-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(job)
            art = os.path.join(job, "scene00-art.png")
            with open(art, "wb") as f:
                f.write(b"\x89PNG\r\n\x1a\n")
            final = self._write_final_set(tmp)
            calls = []
            real_gate, real_check = fc.gate_check, fc.check_short_start_frame
            fc.gate_check = lambda *a, **k: True

            def fake_check(video, star, job_id=None):
                calls.append((video, star, job_id))
                return (True, "start-frame check: aHash distance 1/64 (threshold <= 12)")

            fc.check_short_start_frame = fake_check
            try:
                rc = fc.check_final(final, 1080, 1920, 900, job=job)
            finally:
                fc.gate_check, fc.check_short_start_frame = real_gate, real_check
            self.assertEqual(rc, 0)
            self.assertEqual(calls, [(final, art, job)])
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_vertical_start_frame_fail_returns_one(self):
        tmp = tempfile.mkdtemp(prefix="checkfinal-fail-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(job)
            with open(os.path.join(job, "scene00-art.png"), "wb") as f:
                f.write(b"\x89PNG\r\n\x1a\n")
            final = self._write_final_set(tmp)
            real_gate, real_check = fc.gate_check, fc.check_short_start_frame
            fc.gate_check = lambda *a, **k: True
            fc.check_short_start_frame = lambda *a, **k: (
                False, "start-frame check: frame 0 is NOT the star photo")
            try:
                err = io.StringIO()
                with contextlib.redirect_stderr(err):
                    rc = fc.check_final(final, 1080, 1920, 900, job=job)
                self.assertEqual(rc, 1)
                self.assertIn("start-frame check failed", err.getvalue())
            finally:
                fc.gate_check, fc.check_short_start_frame = real_gate, real_check
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_landscape_ignores_start_frame(self):
        # The long-form's first frame is the hook, not a cover: no job
        # dir and no star art still pass.
        tmp = tempfile.mkdtemp(prefix="checkfinal-land-")
        try:
            final = self._write_final_set(tmp)
            real_gate = fc.gate_check
            fc.gate_check = lambda *a, **k: True
            try:
                rc = fc.check_final(final, 1920, 1080, 900)
            finally:
                fc.gate_check = real_gate
            self.assertEqual(rc, 0)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class VerifyFinalStartFrameTests(unittest.TestCase):
    # Fix: verify_final() FAILS a vertical finish when the star art is
    # missing (it used to warn and pass), and still fails when the
    # start-frame check itself fails. Landscape is unaffected.

    def _fake_run_ok(self):
        def fake_run(cmd, check=True):
            joined = " ".join(str(c) for c in cmd)
            if "loudnorm" in joined:
                return SimpleNamespace(
                    returncode=0, stdout="",
                    stderr="[Parsed_loudnorm @ 0x1] x\n{\n"
                           '"input_i": "-14.0",\n"output_i": "-14.0"\n}\n')
            return SimpleNamespace(returncode=0, stdout="", stderr="")
        return fake_run

    def test_vertical_missing_star_art_fails(self):
        tmp = tempfile.mkdtemp(prefix="verify-noart-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(job)
            real_run, real_gate = fc.run, fc.gate_check
            fc.run = self._fake_run_ok()
            fc.gate_check = lambda *a, **k: True
            try:
                err = io.StringIO()
                with contextlib.redirect_stdout(io.StringIO()), \
                        contextlib.redirect_stderr(err):
                    rc = fc.verify_final("fake-final.mp4", 1080, 1920, 900,
                                         job=job, orientation="vertical")
                self.assertEqual(rc, 1)
                self.assertIn("no star art", err.getvalue())
            finally:
                fc.run, fc.gate_check = real_run, real_gate
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_vertical_failed_start_frame_check_still_fails(self):
        tmp = tempfile.mkdtemp(prefix="verify-badframe-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(job)
            with open(os.path.join(job, "scene00-art.png"), "wb") as f:
                f.write(b"\x89PNG\r\n\x1a\n")
            real_run, real_gate, real_check = (
                fc.run, fc.gate_check, fc.check_short_start_frame)
            fc.run = self._fake_run_ok()
            fc.gate_check = lambda *a, **k: True
            fc.check_short_start_frame = lambda *a, **k: (
                False, "start-frame check: frame 0 is NOT the star photo")
            try:
                err = io.StringIO()
                with contextlib.redirect_stdout(io.StringIO()), \
                        contextlib.redirect_stderr(err):
                    rc = fc.verify_final("fake-final.mp4", 1080, 1920, 900,
                                         job=job, orientation="vertical")
                self.assertEqual(rc, 1)
                self.assertIn("start-frame check failed", err.getvalue())
            finally:
                (fc.run, fc.gate_check,
                 fc.check_short_start_frame) = (real_run, real_gate, real_check)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_landscape_missing_star_art_passes(self):
        tmp = tempfile.mkdtemp(prefix="verify-land-")
        try:
            job = os.path.join(tmp, "job-20261126-test")
            os.makedirs(job)
            real_run, real_gate = fc.run, fc.gate_check
            fc.run = self._fake_run_ok()
            fc.gate_check = lambda *a, **k: True
            try:
                with contextlib.redirect_stdout(io.StringIO()):
                    rc = fc.verify_final("fake-final.mp4", 1920, 1080, 900,
                                         job=job, orientation="landscape")
                self.assertEqual(rc, 0)
            finally:
                fc.run, fc.gate_check = real_run, real_gate
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


class TestVerticalFinishMainShort(unittest.TestCase):
    # One Short only (Rishi 2026-11-29): the vertical finish produces
    # the main Short (+ story60 cut) and no 2nd Short. These tests run
    # main() in-process with the heavy steps stubbed, like the L80/L81
    # tests; VIDEOS_DIR is patched to the temp dir. They pin the main
    # Short's sidecar title under the fix-#7 pick rule and the
    # short-first winner rule.
    #
    # Fixture: 79.5s vertical Short, 11 scenes, starts at 0/210/.../2100
    # frames (7s scenes) + total 2385.
    STARTS_79S = [0, 210, 420, 630, 840, 1050, 1260, 1470, 1680, 1890, 2100, 2385]

    def _write_job(self, tmp, title_variants=None, title_pick_applied=False,
                   short_first=False, description="Test description.",
                   tags=None, reels_caption="Test reel.",
                   tiktok_caption="Test tok."):
        job = os.path.join(tmp, "job-20261126-test")
        os.makedirs(os.path.join(job, "chunks-vertical"))
        script_json = {
                "Title": "Test Video", "Profile": "trendlinenow",
                "Language": "en", "Description": description,
                "Tags": ["test"] if tags is None else tags,
                "ReelsCaption": reels_caption,
                "TikTokCaption": tiktok_caption,
                "TitleVariants": title_variants if title_variants is not None else [],
                "TitlePickApplied": title_pick_applied,
                "TitleFormulaType": "stakes" if title_pick_applied else "",
                "Scenes": [
                    {"Narration": f"Scene {i} opens the next beat. More detail follows here.",
                     "captionText": f"Scene {i}."}
                    for i in range(56)
                ],
            }
        if short_first:
            script_json["ShortFirst"] = True
        with open(os.path.join(job, "script.json"), "w") as f:
            json.dump(script_json, f)
        with open(os.path.join(job, "remotion-props-1080x1920.json"), "w") as f:
            json.dump({"scenes": [{"durationInSeconds": 7,
                                   "captionText": f"Scene {i}."}
                                  for i in range(11)],
                       "fps": 30, "outroSeconds": 10.878,
                       "backgroundMusicPath": "tense-newsroom-02.mp3",
                       "backgroundMusicVolume": 0.116}, f)
        return job

    def _stub(self, total_frames=2385, starts=None):
        real_run, real_compute, real_starts, real_check = (
            fc.run, fc.compute_ranges, fc.scene_starts, fc.check_chunks)
        real_probe_dur, real_probe_fmt, real_verify, real_videos = (
            fc.probe_duration, fc.probe_video_format,
            fc.verify_final, fc.VIDEOS_DIR)
        fc.compute_ranges = lambda *a, **k: (total_frames, [])
        if starts is None:
            # Dispatch on the props' scene count: the vertical props
            # (11 scenes) get the vertical starts, the landscape props
            # (56 scenes) get the landscape starts.
            def _starts(props):
                return ([], list(self.STARTS_79S), 0, 30, total_frames)
            fc.scene_starts = _starts
        else:
            fc.scene_starts = lambda *a, **k: ([], list(starts), 0, 30, total_frames)
        fc.check_chunks = lambda *a, **k: 0
        fc.probe_duration = lambda p: 10.0
        fc.probe_video_format = lambda p: {"pix_fmt": "yuv420p",
                                           "color_range": "tv"}
        fc.verify_final = lambda *a, **k: 0
        return (real_run, real_compute, real_starts, real_check,
                real_probe_dur, real_probe_fmt, real_verify, real_videos)

    def _unstub(self, saved):
        (real_run, real_compute, real_starts, real_check,
         real_probe_dur, real_probe_fmt, real_verify, real_videos) = saved
        (fc.run, fc.compute_ranges, fc.scene_starts,
         fc.check_chunks) = (real_run, real_compute, real_starts, real_check)
        (fc.probe_duration, fc.probe_video_format,
         fc.verify_final, fc.VIDEOS_DIR) = (
            real_probe_dur, real_probe_fmt, real_verify, real_videos)

    def _fake_run(self, short_duration="79.5"):
        def fake_run(cmd, check=True):
            joined = " ".join(str(c) for c in cmd)
            if "ffprobe" in joined:
                if "-story60.mp4" in joined:
                    return SimpleNamespace(returncode=0, stdout="59.5",
                                          stderr="")
                if joined.endswith("test-video-en-short.mp4"):
                    return SimpleNamespace(returncode=0,
                                          stdout=short_duration,
                                          stderr="")
                return SimpleNamespace(returncode=0, stdout="10.0",
                                      stderr="")
            elif "ffmpeg" in joined:
                if "loudnorm" in joined:
                    open(cmd[-1], "wb").close()
                elif cmd[-1].endswith(".mp4"):
                    # Every other ffmpeg step (story60 cut) writes its
                    # output as the last argument.
                    open(cmd[-1], "wb").close()
            return SimpleNamespace(returncode=0, stdout="", stderr="")
        return fake_run

    def _run_main(self, job, fc_run, total_frames=2385, starts=None):
        saved = self._stub(total_frames, starts)
        tmp = os.path.dirname(job)
        fc.VIDEOS_DIR = tmp
        fc.run = fc_run
        out, err = io.StringIO(), io.StringIO()
        old_argv = sys.argv
        try:
            sys.argv = ["finish-chunks.py", "--job", job,
                        "--orientation", "vertical"]
            with contextlib.redirect_stdout(out), \
                    contextlib.redirect_stderr(err):
                rc = fc.main()
        finally:
            sys.argv = old_argv
            self._unstub(saved)
        return rc, out.getvalue(), err.getvalue()

    def _short_sidecar(self, tmp):
        with open(os.path.join(tmp, "trendlinenow",
                               "test-video-en-short.json")) as f:
            return json.load(f)

    def test_title_pick_applied_short_takes_variant_2(self):
        # Fix #7 (Rishi 2026-11-28): with the pick applied, the main
        # Short's sidecar takes variant 2 (trimmed to <=60) with the
        # formula assignment recorded. One Short only (Rishi
        # 2026-11-29): there is no variant-3 slot any more.
        tmp = tempfile.mkdtemp(prefix="finish-title-pick-")
        try:
            job = self._write_job(
                tmp,
                title_variants=["Winner Title Goes On The Long Form Video",
                                "Second Variant Title For The Short Cut Here"],
                title_pick_applied=True)
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertEqual(short_sidecar["Title"],
                             "Second Variant Title For The Short Cut Here")
            self.assertEqual(short_sidecar["TitleFormulaType"], "stakes")
            self.assertEqual(short_sidecar["LongFormTitleVariantIndex"], 0)
            self.assertEqual(short_sidecar["ShortTitleVariantIndex"], 1)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_title_pick_not_applied_short_keeps_plain_title(self):
        # Jobs prepped before fix #7: the Short keeps the plain script
        # title and carries no formula assignment.
        tmp = tempfile.mkdtemp(prefix="finish-title-legacy-")
        try:
            job = self._write_job(
                tmp,
                title_variants=["First variant", "Second variant",
                                "Payoff Title Here"])
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertEqual(short_sidecar["Title"], "Test Video")
            self.assertIsNone(short_sidecar.get("TitleFormulaType"))
            self.assertIsNone(short_sidecar.get("ShortTitleVariantIndex"))
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_short_first_short_takes_winner_and_no_second_short(self):
        # Playbook #3 (Rishi 2026-11-28): the Short takes the winner
        # (variant 0) and the sidecar records ShortFirst with no
        # long-form index. One Short only (Rishi 2026-11-29): no 2nd
        # Short is ever cut, so no -short2 file exists.
        tmp = tempfile.mkdtemp(prefix="finish-short-first-")
        try:
            job = self._write_job(
                tmp,
                title_variants=["Winner Title Goes On The Breaking Short",
                                "Second Variant Title For The Short Cut Here"],
                title_pick_applied=True, short_first=True)
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertEqual(short_sidecar["Title"],
                             "Winner Title Goes On The Breaking Short")
            self.assertTrue(short_sidecar.get("ShortFirst"))
            self.assertIsNone(short_sidecar.get("LongFormTitleVariantIndex"))
            self.assertEqual(short_sidecar["ShortTitleVariantIndex"], 0)
            self.assertFalse(os.path.exists(os.path.join(
                tmp, "trendlinenow", "test-video-en-short2.json")))
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_short_sidecar_carries_base_tags_first(self):
        # Fix 1: the Short sidecar's Tags always start with the brand
        # BaseTags, even when script["Tags"] lacks them entirely.
        tmp = tempfile.mkdtemp(prefix="finish-base-tags-")
        try:
            job = self._write_job(tmp, tags=["gta6", "news"])
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertEqual(
                short_sidecar["Tags"],
                ["spotlight now", "bollywood", "hollywood", "celebrity news",
                 "gta6", "news", "shorts"])
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_short_sidecar_base_tags_not_duplicated(self):
        # A script whose Tags already carry a brand tag (any case) does
        # not get it twice.
        tmp = tempfile.mkdtemp(prefix="finish-base-tags-dedupe-")
        try:
            job = self._write_job(tmp, tags=["Spotlight Now", "News"])
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertEqual(
                short_sidecar["Tags"],
                ["spotlight now", "bollywood", "hollywood", "celebrity news",
                 "news", "shorts"])
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_short_sidecar_has_threads_override(self):
        # Fix 3: the Short sidecar carries a "threads" caption
        # override — the TikTok caption rebuilt with the first 4
        # canonical hashtags, capped at 500 chars.
        tmp = tempfile.mkdtemp(prefix="finish-threads-")
        try:
            description = ("Test description.\n"
                           "#SpotlightNow #SelenaGomez #news #cases #court\n"
                           "More text.")
            job = self._write_job(
                tmp, description=description,
                tiktok_caption="Selena's case was dropped today.")
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            canonical = ["#SpotlightNow", "#SelenaGomez", "#news", "#cases"]
            expected = fc.with_canonical_hashtags(
                "Selena's case was dropped today.", canonical,
                max_hashtags=4, max_length=500)
            self.assertEqual(
                short_sidecar["CaptionOverrides"]["threads"], expected)
            self.assertLessEqual(
                len(short_sidecar["CaptionOverrides"]["threads"]), 500)
            self.assertEqual(
                fc.extract_hashtags(short_sidecar["CaptionOverrides"]["threads"]),
                canonical)
            # The other overrides are untouched.
            self.assertIn("instagram", short_sidecar["CaptionOverrides"])
            self.assertIn("tiktok", short_sidecar["CaptionOverrides"])
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_threads_override_falls_back_to_reels_caption(self):
        # Fix 3: when the TikTok caption is missing/empty, the Threads
        # override is built from the Reels caption instead.
        tmp = tempfile.mkdtemp(prefix="finish-threads-fallback-")
        try:
            description = ("Test description.\n#SpotlightNow #news\nMore text.")
            job = self._write_job(
                tmp, description=description,
                reels_caption="Reels caption here.", tiktok_caption="")
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertEqual(
                short_sidecar["CaptionOverrides"]["threads"],
                "Reels caption here. #SpotlightNow #news")
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_short_sidecar_records_designed_thumbnail_path(self):
        # Fix 6: the vertical sidecar's ThumbnailPath points at the
        # designed "<slug>-en-short.thumb.jpg" the finish builds. The
        # builder itself is stubbed here (its PIL behaviour is covered
        # by ThumbnailHelperTests); this pins the wiring.
        tmp = tempfile.mkdtemp(prefix="finish-thumb-path-")
        try:
            job = self._write_job(tmp)
            fake_thumb = os.path.join(
                tmp, "trendlinenow", "test-video-en-short.thumb.jpg")
            real_builder = fc.build_vertical_thumbnail
            fc.build_vertical_thumbnail = lambda *a, **k: fake_thumb
            try:
                rc, log, stderr = self._run_main(job, self._fake_run())
            finally:
                fc.build_vertical_thumbnail = real_builder
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertEqual(short_sidecar["ThumbnailPath"], fake_thumb)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_short_sidecar_no_thumbnail_path_when_star_art_missing(self):
        # Fix 6: with no star art the designed thumb is skipped with a
        # loud warning, ThumbnailPath stays null (omitted), and the
        # finish still succeeds — a missing thumbnail never blocks a video.
        tmp = tempfile.mkdtemp(prefix="finish-thumb-missing-")
        try:
            job = self._write_job(tmp)
            self.assertFalse(os.path.exists(os.path.join(job, "scene00-art.png")))
            rc, log, stderr = self._run_main(job, self._fake_run())
            self.assertEqual(rc, 0)
            short_sidecar = self._short_sidecar(tmp)
            self.assertNotIn("ThumbnailPath", short_sidecar)
            self.assertFalse(os.path.exists(os.path.join(
                tmp, "trendlinenow", "test-video-en-short.thumb.jpg")))
            self.assertIn("designed vertical thumbnail skipped", stderr)
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

if __name__ == "__main__":
    unittest.main(verbosity=2)
