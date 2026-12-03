#!/usr/bin/env python3
"""Threads backfill — one item per hour (approved by Rishi 2026-12-02 01:03 EST).

Posts the old abandoned/missing Threads posts, ONE PER INVOCATION, in the
order in the queue file (most-recent-first: Selena, Rock, Ariana main,
Trump FBI, GTA 6 v2, Ukraine, COP31, Ronaldo, Messi, Drake main, Drake 2nd).

Per item (same mechanism as the Taylor Swift R2 test, 2026-12-01 22:11 EST):
- Reset ONLY the threads publication entry: Status Failed, Id/Url/At cleared,
  Attempts 0, old Error preserved in LastError. If threads is MISSING, add a
  fresh threads entry (Status Failed) and add "threads" to Targets.
- Move the Short's files (mp4 + sidecar + srt + tiktok-caption.txt, exact
  filenames from the queue — NEVER the story60 cut, NEVER a -orig.mp4)
  from done/<dir>/ back to the watch dir.
- Wait until the mp4 is 95s old (uploader skips files <90s old).
- Run the uploader once. It only attempts outstanding (Failed) targets;
  published targets are terminal and are not re-attempted.
- Verify threads published in the sidecar (Status published + Id + Url).
  Only then remove the item from the queue.

Safety:
- Silent no-op (exit 0) when the queue is empty.
- If the uploader's single-instance lock is held (exit code 2), end quietly
  WITHOUT removing the item, so it retries next hour. The reset + move
  already done are idempotent and harmless on the next run.
- If threads is not verified published after the run, the item STAYS in the
  queue for the next hour (the uploader burns up to 3 attempts per run, then
  marks it abandoned again; the next run resets it again).
- NEVER touches video #1 (job-20261121-085638, Trump DC Memorial Arch).
- NEVER touches any platform other than Threads. NEVER approves anything.
- NEVER deletes anything.
"""
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

REPO = Path.home() / "workspace" / "BroadcastContentAutomation"
WATCH = REPO / "videos" / "trendlinenow"
DONE = WATCH / "done"
UPLOADER_DIR = REPO / "BroadcastContentAutomation" / "Uploader"
LOG_DIR = Path.home() / "workspace" / "tmp"
QUEUE_PATH = (Path.home() / "workspace" / "goals" /
              "daily-trending-news-video-channel" / "hidden_files" /
              "threads-backfill-queue.json")

# Never touch video #1 (job-20261121-085638, Trump DC Memorial Arch).
EXCLUDE_SLUGS = ["trump-s-d-c-memorial-arch-faces-a-second-court-blo"]

MIN_FILE_AGE_SECONDS = 95  # uploader skips files <90s old; 95s for margin


def log(msg):
    print(f"[threads-backfill {time.strftime('%Y-%m-%d %H:%M:%S %Z')}] {msg}",
          flush=True)


def load_queue():
    return json.loads(QUEUE_PATH.read_text())


def save_queue(data):
    QUEUE_PATH.write_text(json.dumps(data, indent=2))


def find_sidecar(slug, done_dir):
    """Sidecar may be in the watch dir (moved on a previous bounced run)
    or still in done/<dir>/. Returns the path or None."""
    for cand in (WATCH / f"{slug}.json", DONE / done_dir / f"{slug}.json"):
        if cand.exists():
            return cand
    return None


def reset_threads_entry(data):
    """Reset ONLY the threads publication entry. Returns True if changed."""
    pubs = data.setdefault("Publications", {})
    pub = pubs.get("threads")
    if pub is None:
        pubs["threads"] = {"Status": "Failed", "Id": None, "Url": None,
                           "At": None, "Attempts": 0, "Error": None,
                           "LastError": None}
        if "threads" not in (data.get("Targets") or []):
            data.setdefault("Targets", []).append("threads")
        return True
    status = (pub.get("Status") or "").lower()
    if status in ("failed", "abandoned"):
        if pub.get("Error"):
            pub["LastError"] = pub.get("Error")
        pub["Status"] = "Failed"
        pub["Id"] = None
        pub["Url"] = None
        pub["At"] = None
        pub["Attempts"] = 0
        pub["Error"] = None
        return True
    return False


def move_files(item):
    """Move the item's exact files from done/<dir>/ to the watch dir.
    Skips files already in the watch dir. Returns the mp4 path in the
    watch dir (or None if the mp4 is missing entirely)."""
    src_dir = DONE / item["done_dir"]
    mp4_path = None
    for name in item["files"]:
        src = src_dir / name
        dest = WATCH / name
        if name.endswith(".mp4"):
            mp4_path = dest
        if dest.exists():
            log(f"  already in watch dir: {name}")
            continue
        if not src.exists():
            log(f"  WARNING: expected file missing: {src}")
            continue
        shutil.move(str(src), str(dest))
        log(f"  moved back to watch dir: {name}")
    return mp4_path


def wait_for_file_age(mp4_path):
    """Wait until the moved mp4 is MIN_FILE_AGE_SECONDS old."""
    if mp4_path is None or not mp4_path.exists():
        log("  WARNING: mp4 not in watch dir, skipping age wait")
        return
    while True:
        age = time.time() - mp4_path.stat().st_mtime
        if age >= MIN_FILE_AGE_SECONDS:
            log(f"  mp4 age {age:.0f}s, old enough")
            return
        wait = min(MIN_FILE_AGE_SECONDS - age, 30)
        log(f"  mp4 only {age:.0f}s old, waiting {wait:.0f}s")
        time.sleep(wait)


def run_uploader(slug):
    """Run the uploader once, capturing output to a per-run log.
    Returns (exit_code, log_path)."""
    stamp = time.strftime("%Y%m%d-%H%M%S")
    log_path = LOG_DIR / f"uploader-threads-backfill-{slug[:40]}-{stamp}.log"
    env = dict(os.environ)
    env["DOTNET_ROOT"] = str(Path.home() / ".dotnet")
    env["PATH"] = str(Path.home() / ".dotnet") + ":" + env.get("PATH", "")
    env["TMPDIR"] = str(LOG_DIR)
    with open(log_path, "ab") as logf:
        logf.write(f"\n=== threads-backfill run {time.strftime('%Y-%m-%d %H:%M:%S %Z')} slug={slug} ===\n".encode())
        proc = subprocess.run(
            ["dotnet", "bin/Release/net8.0/Uploader.dll"],
            cwd=str(UPLOADER_DIR), env=env,
            stdout=logf, stderr=subprocess.STDOUT, timeout=1500)
    return proc.returncode, log_path


def verify_threads_published(slug, done_dir, log_path):
    """Read the sidecar (watch dir or done/) and check threads published.
    Also confirm the R2 upload+delete lines in the uploader log."""
    sidecar = find_sidecar(slug, done_dir)
    if sidecar is None:
        log("  VERIFY FAIL: sidecar not found after uploader run")
        return None
    try:
        data = json.loads(sidecar.read_text())
    except Exception as e:
        log(f"  VERIFY FAIL: sidecar unreadable: {e}")
        return None
    pub = (data.get("Publications") or {}).get("threads") or {}
    status = (pub.get("Status") or "").lower()
    url = pub.get("Url")
    pid = pub.get("Id")
    log(f"  sidecar now at {sidecar}; threads status={status} id={pid} url={url}")
    if status != "published" or not url or not pid:
        log(f"  VERIFY FAIL: threads not published (status={status}, "
            f"error={pub.get('Error')}, attempts={pub.get('Attempts')})")
        return None
    r2_ok = False
    try:
        text = log_path.read_text(errors="replace")
        r2_ok = ("[r2] uploaded" in text and slug in text
                 and "deleted" in text and "after the Threads post went live" in text)
    except Exception:
        pass
    log(f"  R2 upload+delete confirmed in log: {r2_ok}")
    return {"id": pid, "url": url, "r2_confirmed": r2_ok,
            "sidecar": str(sidecar)}


def process_one():
    data = load_queue()
    items = data.get("items") or []
    if not items:
        log("queue empty; no-op")
        return 0
    item = items[0]
    slug = item["slug"]
    name = item.get("name", slug)
    log(f"processing item 1/{len(items)}: {name} ({slug})")

    if any(slug.startswith(ex) for ex in EXCLUDE_SLUGS):
        log(f"REFUSAL: {slug} is protected video #1; not processing, "
            "leaving it in the queue for a human to remove")
        return 0

    sidecar = find_sidecar(slug, item["done_dir"])
    if sidecar is None:
        log(f"ERROR: sidecar not found in watch dir or done/{item['done_dir']}/; "
            "leaving item in queue")
        return 0
    try:
        sidecar_data = json.loads(sidecar.read_text())
    except Exception as e:
        log(f"ERROR: sidecar unreadable {sidecar}: {e}; leaving item in queue")
        return 0

    # Already published (e.g. a previous run succeeded but the queue pop
    # was interrupted)? Remove it and stop — one item per invocation.
    pub = (sidecar_data.get("Publications") or {}).get("threads") or {}
    if (pub.get("Status") or "").lower() == "published" and pub.get("Url"):
        log(f"threads already published ({pub.get('Url')}); removing from queue")
        data["items"] = items[1:]
        data.setdefault("done", []).append(
            {"name": name, "slug": slug, "url": pub.get("Url"),
             "id": pub.get("Id"), "at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
             "note": "already published when run started"})
        save_queue(data)
        return 0

    if reset_threads_entry(sidecar_data):
        sidecar.write_text(json.dumps(sidecar_data, indent=2))
        log("reset threads entry (Status Failed, Attempts 0, old Error kept in LastError)")
    else:
        log(f"threads entry status is '{pub.get('Status')}' — not failed/abandoned; "
            "leaving item in queue for a human to check")
        return 0

    mp4_path = move_files(item)
    wait_for_file_age(mp4_path)

    exit_code, log_path = run_uploader(slug)
    log(f"uploader exited {exit_code}; log {log_path}")
    if exit_code == 2:
        # Single-instance lock bounce: end quietly, keep the item for next hour.
        log("uploader lock held (exit 2); item stays in queue for next hour")
        return 0
    # Any other exit code: verify anyway. The uploader's exit code reflects
    # the whole watch dir, not this item — e.g. it exits 1 when a sidecar-less
    # file sits in the watch dir, even when this item's Threads post published.
    # The sidecar is the authority, not the exit code.

    result = verify_threads_published(slug, item["done_dir"], log_path)
    if result is None:
        log("threads NOT verified published; item stays in queue for next hour")
        return 0

    data["items"] = items[1:]
    data.setdefault("done", []).append(
        {"name": name, "slug": slug, "url": result["url"], "id": result["id"],
         "at": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
         "r2_confirmed": result["r2_confirmed"]})
    save_queue(data)
    log(f"PUBLISHED: {result['url']} — removed from queue "
        f"({len(data['items'])} remaining)")
    return 0


def main():
    return process_one()


if __name__ == "__main__":
    sys.exit(main())
