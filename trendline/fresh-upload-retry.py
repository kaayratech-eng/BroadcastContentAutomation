#!/usr/bin/env python3
"""Hourly fresh-upload retry (Rishi, 2026-12-01 21:13 EST, refined 21:15 EST).

The failure routine is the SAME for all active platforms (YouTube, Instagram,
Facebook, TikTok): when any of those fails, reset the failed publication entry
and retry a FRESH upload (new video ID) every 1 hour until it publishes.
Threads is the one exception: it stays STOPPED until R2 is set up — this
script never touches Threads. Once R2 is configured and Threads resumes, it
follows the same routine.

How it works:
- Scans sidecars in the watch dir (videos/trendlinenow/) and in done/
  subfolders (videos/trendlinenow/done/*/).
- For each sidecar, for each platform in youtube/instagram/facebook/tiktok,
  if the publication Status is "failed" or "abandoned", reset it:
  Status="Failed", Id=None, Url=None, At=None, Attempts=0, Error=None,
  LastError=<old Error>. Clearing Id makes the publisher skip the
  CheckPriorVideoAsync reuse path and do a fresh upload (new video ID).
- If the sidecar lives in done/, move the Short's files back to the watch
  dir (mp4 + sidecar + srt + supporting files, NOT the story60 cut — the
  story60 has no sidecar and would be treated as a new video).
- If any reset happened, run the uploader once. If nothing was reset, exit
  quietly (no-op). Never touches published targets, never touches Threads,
  never approves anything, never deletes anything.
"""
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

REPO = Path.home() / "workspace" / "BroadcastContentAutomation"
WATCH = REPO / "videos" / "trendlinenow"
DONE = WATCH / "done"
UPLOADER_DIR = REPO / "BroadcastContentAutomation" / "Uploader"
LOG_DIR = Path.home() / "workspace" / "tmp"

# Active platforms covered by the fresh-upload rule. Threads is EXCLUDED
# (stopped until R2). Stories are excluded too — they are derivative cuts
# whose story60 file has no sidecar; moving it would make the uploader treat
# it as a new video awaiting approval.
PLATFORMS = ["youtube", "instagram", "facebook", "tiktok"]

# Never touch video #1 (job-20261121-085638, Trump DC Memorial Arch) — it
# is protected. Its Short's TikTok entry is "abandoned" but must not be
# reset or re-uploaded.
EXCLUDE_SLUGS = ["trump-s-d-c-memorial-arch-faces-a-second-court-blo"]


def reset_entry(pub):
    """Reset a failed/abandoned publication entry for a fresh upload.
    Returns True if a reset was applied."""
    status = (pub.get("Status") or "").lower()
    if status not in ("failed", "abandoned"):
        return False
    pub["LastError"] = pub.get("Error")
    pub["Status"] = "Failed"
    pub["Id"] = None
    pub["Url"] = None
    pub["At"] = None
    pub["Attempts"] = 0
    pub["Error"] = None
    return True


def main():
    sidecars = []
    # Watch dir sidecars (top level only)
    for p in WATCH.glob("*.json"):
        sidecars.append(p)
    # done/ subfolder sidecars
    for p in DONE.glob("*/*.json"):
        sidecars.append(p)

    reset_any = False
    moved_any = False
    for sidecar_path in sidecars:
        slug = sidecar_path.name[: -len(".json")]
        if any(slug.startswith(ex) for ex in EXCLUDE_SLUGS):
            print(f"skip protected video #1: {sidecar_path.name}")
            continue
        try:
            data = json.loads(sidecar_path.read_text())
        except Exception as e:
            print(f"skip unreadable sidecar {sidecar_path}: {e}")
            continue
        pubs = data.get("Publications") or {}
        changed = False
        for platform in PLATFORMS:
            pub = pubs.get(platform)
            if not pub:
                continue
            if reset_entry(pub):
                print(f"reset {platform} on {sidecar_path.name} "
                      f"(was {pub.get('Status')})")
                changed = True
        if not changed:
            continue
        # Write the reset sidecar back (same path for now).
        sidecar_path.write_text(json.dumps(data, indent=2))
        reset_any = True
        # If the sidecar lives in done/, move the Short's files back to the
        # watch dir so the uploader can see them. Move everything matching
        # the slug EXCEPT the story60 cut.
        if DONE in sidecar_path.parents:
            src_dir = sidecar_path.parent
            for f in sorted(src_dir.iterdir()):
                if not f.name.startswith(slug):
                    continue
                if f.name.endswith("-story60.mp4"):
                    continue
                dest = WATCH / f.name
                if dest.exists():
                    print(f"  already in watch dir: {f.name}")
                    continue
                shutil.move(str(f), str(dest))
                print(f"  moved back to watch dir: {f.name}")
                moved_any = True

    if not reset_any:
        print("no failed/abandoned youtube/instagram/facebook/tiktok entries; no-op")
        return 0

    # Run the uploader once. It only attempts outstanding (Failed/Pending)
    # targets; published targets are terminal and are not re-attempted.
    # Threads is disabled in config, so it is skipped, not attempted.
    log_path = LOG_DIR / "uploader-fresh-retry-hourly.log"
    env = dict(os.environ)
    env["DOTNET_ROOT"] = str(Path.home() / ".dotnet")
    env["PATH"] = str(Path.home() / ".dotnet") + ":" + env.get("PATH", "")
    env["TMPDIR"] = str(LOG_DIR)
    with open(log_path, "ab") as logf:
        logf.write(f"\n=== fresh-upload retry run {os.popen('date -u').read().strip()} ===\n".encode())
        proc = subprocess.run(
            ["dotnet", "bin/Release/net8.0/Uploader.dll"],
            cwd=str(UPLOADER_DIR), env=env,
            stdout=logf, stderr=subprocess.STDOUT, timeout=1500)
    print(f"uploader exited {proc.returncode}; log {log_path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
