#!/usr/bin/env python3
"""Face-aware vertical crop for scene art.

Problem (Kylie rebuild, Dec 2 2026): the portrait derivation takes a
CENTRE vertical slice of the 1024x1024 square. When the star's face sits
near the left/right edge of the square (scene 0: Kylie's face at cx=0.84),
the centre slice cuts it off entirely — the Short opens with no face.
The start-frame check only verifies the art matches (aHash), not that a
face survives the crop, so the defect shipped.

Fix: detect the largest face in the square (YuNet via OpenCV) and centre
the 1080-wide crop window on it, clamped to the frame. No face found ->
centre crop (the old behaviour). Also makes the SQUARE itself face-aware
when deriving it from a source photo, so the face is not lost there first.

Dependencies: opencv-python-headless + the YuNet ONNX model.
  python3 -m venv face-venv && face-venv/bin/pip install opencv-python-headless
  curl -sL -o yunet.onnx https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx
Run with the venv python: face-venv/bin/python face_aware_crop.py ...

Usage:
  face_aware_crop.py portrait <square.jpg> <portrait.png>
      Re-derive a 1080x1920 portrait from a 1024x1024 square, face-centred.
  face_aware_crop.py square <source.jpg> <square.jpg>
      Derive a 1024x1024 square from a source photo, face-centred.
  face_aware_crop.py job <job_dir> [--scenes 0,1,2]
      Re-derive portrait PNGs for scenes in a job dir (default: all scenes
      that have a sceneNN-art-square.jpg). Prints per-scene face/crop info.
  face_aware_crop.py faces <image.jpg>
      Print detected faces (cx, cy, w, conf) — inspection helper.

Exit 0 on success. Never prints credentials (there are none).
"""
import sys, os, subprocess, json

MODEL = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                     "face-venv", "yunet.onnx")
# Fall back to the rebuild-time location when run from elsewhere.
if not os.path.exists(MODEL):
    MODEL = os.path.expanduser("~/workspace/tmp/face-venv/yunet.onnx")

_detector = None

def _detector_get():
    global _detector
    if _detector is None:
        import cv2
        _detector = cv2.FaceDetectorYN.create(MODEL, "", (320, 320))
    return _detector

def detect_faces(img_path):
    """Return list of faces as dicts {cx, cy, w, h, conf} in fractions of
    image width/height, largest first. Empty list when none found."""
    import cv2
    img = cv2.imread(img_path)
    if img is None:
        raise ValueError(f"cannot read image: {img_path}")
    h, w = img.shape[:2]
    det = _detector_get()
    det.setInputSize((w, h))
    _, found = det.detect(img)
    faces = []
    if found is not None:
        for d in found:
            x, y, fw, fh = float(d[0]), float(d[1]), float(d[2]), float(d[3])
            faces.append({
                "cx": (x + fw / 2) / w, "cy": (y + fh / 2) / h,
                "w": fw / w, "h": fh / h, "conf": float(d[14]),
            })
    faces.sort(key=lambda f: -f["w"])
    return faces

def _run_ffmpeg(args, what):
    cmd = ["ffmpeg", "-y", "-v", "error"] + args
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        raise RuntimeError(f"ffmpeg {what} failed: {r.stderr.strip()[:300]}")

def make_square(src_path, square_path):
    """Derive a 1024x1024 square from a source photo, centred on the
    largest detected face (centre when no face). Returns the face used."""
    import cv2
    img = cv2.imread(src_path)
    if img is None:
        raise ValueError(f"cannot read image: {src_path}")
    h, w = img.shape[:2]
    faces = detect_faces(src_path)
    size = min(w, h)
    if faces:
        f = faces[0]
        cx_px, cy_px = f["cx"] * w, f["cy"] * h
    else:
        cx_px, cy_px = w / 2, h / 2
    x = int(round(max(0, min(w - size, cx_px - size / 2))))
    y = int(round(max(0, min(h - size, cy_px - size / 2))))
    _run_ffmpeg(["-i", src_path,
                 "-vf", f"crop={size}:{size}:{x}:{y},scale=1024:1024",
                 "-frames:v", "1", square_path], "square crop")
    return faces[0] if faces else None

def derive_portrait(square_path, portrait_path):
    """Re-derive a 1080x1920 portrait from a 1024x1024 square, centred on
    the largest detected face (centre when no face). Returns (face, x)."""
    faces = detect_faces(square_path)
    # Square is 1024 wide; scaled to cover 1080x1920 it becomes 1920 wide.
    # Crop window is 1080 wide; x is its left edge in scaled coords.
    if faces:
        cx = faces[0]["cx"]
    else:
        cx = 0.5
    x = int(round(max(0, min(1920 - 1080, cx * 1920 - 540))))
    _run_ffmpeg(["-i", square_path,
                 "-vf", f"scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920:{x}:0",
                 "-frames:v", "1", portrait_path], "portrait crop")
    return (faces[0] if faces else None), x

def _scene_num(name):
    # sceneNN-art-square.jpg -> NN
    try:
        return int(name[5:7])
    except ValueError:
        return -1

def cmd_job(job_dir, scenes=None):
    import glob
    squares = sorted(glob.glob(os.path.join(job_dir, "scene??-art-square.jpg")))
    results = {}
    for sq in squares:
        n = _scene_num(os.path.basename(sq))
        if scenes is not None and n not in scenes:
            continue
        portrait = os.path.join(job_dir, f"scene{n:02d}-art.png")
        face, x = derive_portrait(sq, portrait)
        results[n] = {"face_cx": (face["cx"] if face else None),
                      "face_conf": (face["conf"] if face else None),
                      "crop_x": x}
        print(f"scene {n:02d}: face_cx={results[n]['face_cx']} "
              f"conf={results[n]['face_conf']} crop_x={x} -> {portrait}")
    return results

def main(argv):
    if not argv:
        print(__doc__.split("Usage:")[1])
        return 2
    cmd = argv[0]
    if cmd == "portrait" and len(argv) == 3:
        face, x = derive_portrait(argv[1], argv[2])
        print(f"portrait: face={face} crop_x={x} -> {argv[2]}")
        return 0
    if cmd == "square" and len(argv) == 3:
        face = make_square(argv[1], argv[2])
        print(f"square: face={face} -> {argv[2]}")
        return 0
    if cmd == "faces" and len(argv) == 2:
        print(json.dumps(detect_faces(argv[1]), indent=1))
        return 0
    if cmd == "job" and len(argv) >= 2:
        scenes = None
        if len(argv) >= 4 and argv[2] == "--scenes":
            scenes = {int(s) for s in argv[3].split(",")}
        cmd_job(argv[1], scenes)
        return 0
    print("unknown usage", file=sys.stderr)
    return 2

if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
