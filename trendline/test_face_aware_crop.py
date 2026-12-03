#!/usr/bin/env python3
"""Test for face_aware_crop.py — proves the face-aware vertical crop keeps
the face in frame where the old centre crop loses it.

Fixture: the Kylie rebuild scene-0 square art (Kylie+Kendall interview
photo). It has two faces: Kylie cx=0.84 (right edge) and Kendall cx=0.10
(left edge). The old centre crop (1080-wide window at x=420 of 1920) cuts
both faces out of the portrait — the Short opened with no face. The
face-aware crop centres the window on the largest face (Kylie) so the
portrait contains her face.

Run: ~/workspace/tmp/face-venv/bin/python -m unittest test_face_aware_crop -v
Requires the face-venv (opencv-python-headless + yunet.onnx) and ffmpeg.
"""
import os, sys, subprocess, tempfile, unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import face_aware_crop as fac

JOB = os.path.expanduser(
    "~/workspace/BroadcastContentAutomation/work/trendlinenow/job-20261202-001629")
SQUARE = os.path.join(JOB, "scene00-art-square.jpg")


def _centre_crop_portrait(square_path, portrait_path):
    """The OLD behaviour: centre 1080-wide window (x=420 of 1920)."""
    subprocess.run(
        ["ffmpeg", "-y", "-v", "error", "-i", square_path,
         "-vf", "scale=1080:1920:force_original_aspect_ratio=increase,"
                "crop=1080:1920:420:0",
         "-frames:v", "1", portrait_path],
        check=True)


class FaceAwareCropTest(unittest.TestCase):
    def test_scene0_old_centre_crop_loses_the_face(self):
        """Regression test: the pre-fix crop has NO detectable face."""
        with tempfile.TemporaryDirectory() as d:
            out = os.path.join(d, "old.png")
            _centre_crop_portrait(SQUARE, out)
            faces = fac.detect_faces(out)
            in_frame = [f for f in faces if 0.15 < f["cx"] < 0.85]
            self.assertEqual(in_frame, [],
                             f"old centre crop should lose the face, got {faces}")

    def test_scene0_face_aware_crop_keeps_the_face(self):
        """The fix: face-aware crop keeps a face centred in the portrait."""
        with tempfile.TemporaryDirectory() as d:
            out = os.path.join(d, "new.png")
            face, x = fac.derive_portrait(SQUARE, out)
            self.assertIsNotNone(face, "a face should be detected in scene-0 square")
            faces = fac.detect_faces(out)
            self.assertTrue(faces, "face-aware portrait should contain a face")
            cx = faces[0]["cx"]
            self.assertTrue(0.25 < cx < 0.75,
                            f"face should be roughly centred, got cx={cx:.2f}")
            # The crop window should be offset from centre (x=420) toward
            # the face at cx=0.84.
            self.assertNotEqual(x, 420, "crop should shift off centre for scene 0")

    def test_no_face_falls_back_to_centre_crop(self):
        """A faceless image (e.g. a landscape) still gets a centre crop."""
        with tempfile.TemporaryDirectory() as d:
            src = os.path.join(d, "plain.jpg")
            # Solid-colour square, no face.
            subprocess.run(
                ["ffmpeg", "-y", "-v", "error", "-f", "lavfi",
                 "-i", "color=c=0x204060:s=1024x1024", "-frames:v", "1", src],
                check=True)
            out = os.path.join(d, "plain.png")
            face, x = fac.derive_portrait(src, out)
            self.assertIsNone(face)
            self.assertEqual(x, 420, "no face -> centre crop x=420")

    def test_make_square_keeps_face(self):
        """make_square centres the square on the face, not the image.

        Fixture: timothee-1.jpg, a 6000x3450 landscape whose one detected
        face sits off-centre (cx=0.42). The square must re-centre it.
        (A square input is degenerate: the window is the whole image, so
        no shift is possible — that case is covered by the portrait test.)
        """
        src = os.path.expanduser(
            "~/workspace/tmp/kylie-rebuild/commons/timothee-1.jpg")
        with tempfile.TemporaryDirectory() as d:
            out = os.path.join(d, "sq.jpg")
            face = fac.make_square(src, out)
            self.assertIsNotNone(face)
            faces = fac.detect_faces(out)
            self.assertTrue(faces)
            self.assertTrue(0.25 < faces[0]["cx"] < 0.75,
                            f"square should centre the face, got {faces[0]['cx']:.2f}")


if __name__ == "__main__":
    unittest.main()
