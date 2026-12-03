#!/usr/bin/env bash
# short-first.sh — fast vertical Short for breaking news (playbook #3, Rishi 2026-11-28).
#
# Usage:
#   trendline/short-first.sh --topic "<verified headline>"
#
# Run it AFTER the decision routine (files/short-first-decision-routine.md)
# says YES on all five questions — the headline must already be confirmed
# by 2+ independent outlets. The script re-checks the confirmation in code
# (the prep refuses when fewer than 2 outlets confirm) and never publishes,
# never approves, never uploads: the Short lands in videos/trendlinenow/
# with Approved:false, and Rishi approves it after viewing, like every video.
#
# Steps: governor budget gate (may-start --short — a Short never consumes
# the daily long-form slot) -> --prep --short-first (8 scenes, ~60s, title
# pick winner, fact + script + images gates, TTS) -> --write-props ->
# laptop vertical render only (2 chunks) -> pull -> finish vertical.
# The long-form follows the same day via the normal prep; this script does
# not make one.
#
# Run detached (it takes ~15-25 min): the script logs to its own log file
# (printed on the first line) and the caller polls that log.
#   setsid trendline/short-first.sh --topic "..." > /dev/null 2>&1 &
#
# Safety: one renderer only (refuses while the driver is mid-render);
# never kills a running step — a step that times out is left running and
# reported, so nothing is half-killed.
set -u
REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TRENDLINE="$REPO/trendline"
DOTNET_ROOT="$HOME/.dotnet"
export DOTNET_ROOT PATH="$DOTNET_ROOT:$PATH" TMPDIR="$HOME/workspace/tmp"

TOPIC=""
while [ $# -gt 0 ]; do
  case "$1" in
    --topic) [ $# -ge 2 ] || { echo "short-first: --topic needs a value" >&2; exit 2; }; TOPIC="$2"; shift 2 ;;
    *) echo "short-first: unknown arg: $1 (usage: short-first.sh --topic \"<verified headline>\")" >&2; exit 2 ;;
  esac
done
[ -n "$TOPIC" ] || { echo "short-first: --topic \"<verified headline>\" is required" >&2; exit 2; }

SLUG=$(printf '%s' "$TOPIC" | tr '[:upper:]' '[:lower:]' | tr -cs 'a-z0-9' '-' | cut -c1-40 | sed 's/-$//')
[ -n "$SLUG" ] || SLUG="breaking"
TS=$(date +%Y%m%d-%H%M%S)
LOG="$HOME/workspace/tmp/short-first-$SLUG-$TS.log"
# Stable pointer so a caller that redirected stdout away can still find
# this run's log: ~/workspace/tmp/short-first-latest.log -> $LOG
ln -sf "$LOG" "$HOME/workspace/tmp/short-first-latest.log"
echo "short-first: logging to $LOG"
exec >> "$LOG" 2>&1

T0=$(date +%s)
elapsed() { echo "$(( ($(date +%s) - T0) / 60 ))m$(( ($(date +%s) - T0) % 60 ))s"; }
log() { echo "$(date -Is) [short-first] $*"; }
fail() { log "FAIL: $* (elapsed $(elapsed))"; exit 1; }

log "Short-first run for topic: $TOPIC (log $LOG)"
log "Decision routine must already have said YES on all five questions (see files/short-first-decision-routine.md)."

# Guard: one renderer only — refuse while the driver is mid-render.
STATE="$REPO/trendline/state.json"
if [ -f "$STATE" ]; then
  RENDERING=$(python3 -c "import json; s=json.load(open('$STATE')); c=s.get('current') or {}; print(c.get('job') or '', c.get('phase') or '', c.get('driver_owned') or False)" 2>/dev/null || echo "")
  case "$RENDERING" in
    *" render_assemble "*|*" render_chunks "*) fail "driver is mid-render ($RENDERING) — one renderer only; wait for it to finish, then re-run" ;;
  esac
fi

# Step 0: governor budget gate — Short-only, so the daily long-form video
# cap is skipped; script/image/TTS legs still gate.
log "Step 0: governor may-start --short (budget gate; video cap skipped for a Short)"
if ! "$TRENDLINE/governor-check.sh" may-start --short; then
  fail "governor denied the Short-first run (budget gate) — see the reason above; nothing started"
fi

# Step 1: prep — short-form script, title pick, gates, TTS. Detached child
# of this (already detached) script; poll its pid, never kill it on timeout.
PREP_LOG="$HOME/workspace/tmp/short-first-$SLUG-$TS-prep.log"
log "Step 1: prep --short-first (log $PREP_LOG)"
(cd "$REPO/BroadcastContentAutomation" && \
  dotnet VideoGen/bin/Release/net8.0/VideoGen.dll --prep --short-first --topic "$TOPIC" --profile trendlinenow \
  > "$PREP_LOG" 2>&1) &
PREP_PID=$!
PREP_RC=0
for _ in $(seq 1 45); do
  kill -0 "$PREP_PID" 2>/dev/null || { wait "$PREP_PID"; PREP_RC=$?; break; }
  sleep 60
done
if kill -0 "$PREP_PID" 2>/dev/null; then
  fail "prep still running after 45 min (pid $PREP_PID, log $PREP_LOG) — leaving it running; check the log and re-run the later steps manually"
fi
[ "$PREP_RC" -eq 0 ] || { log "prep failed (rc $PREP_RC); tail of $PREP_LOG:"; tail -n 30 "$PREP_LOG" 2>/dev/null || echo "(no prep log — the prep never started; see the cd/dotnet error above)"; fail "prep failed — see $PREP_LOG"; }
JOB_ID=$(grep -m1 -o "work/trendlinenow/job-[0-9-]*" "$PREP_LOG" 2>/dev/null | sed 's|^work/trendlinenow/||')
[ -n "$JOB_ID" ] || fail "prep exited 0 but no job id in $PREP_LOG"
log "Step 1 done: prep finished in $(elapsed); job $JOB_ID"
[ -f "$REPO/work/trendlinenow/$JOB_ID/short-first" ] || log "WARNING: short-first marker file missing in $JOB_ID (expected — check the prep log)"

# Step 2: write-props (fast, foreground).
log "Step 2: write-props for $JOB_ID"
(cd "$REPO/BroadcastContentAutomation" && \
  dotnet VideoGen/bin/Release/net8.0/VideoGen.dll --write-props --job "$JOB_ID") \
  > "$HOME/workspace/tmp/short-first-$SLUG-$TS-props.log" 2>&1 || \
  fail "write-props failed — see $HOME/workspace/tmp/short-first-$SLUG-$TS-props.log"
log "Step 2 done in $(elapsed)"

# Step 3: laptop vertical render only (2 chunks for 8 scenes). One step
# per iteration, poll for status=done, up to ~60 min.
log "Step 3: laptop vertical render for $JOB_ID (up to ~60 min)"
RENDER_DONE=0
for _ in $(seq 1 60); do
  "$TRENDLINE/laptop-render.sh" step --job "$JOB_ID" --orientation vertical \
    >> "$LOG" 2>&1 || fail "laptop-render step failed for $JOB_ID/vertical — see $LOG"
  POLL_OUT=$("$TRENDLINE/laptop-render.sh" poll --job "$JOB_ID" --orientation vertical 2>&1) || \
    fail "laptop-render poll failed for $JOB_ID/vertical — laptop unreachable? ($POLL_OUT)"
  log "render poll: $POLL_OUT"
  case "$POLL_OUT" in
    *"status=done"*) RENDER_DONE=1; break ;;
    # Defense-in-depth (2026-11-28): the render script prints "ALL
    # vertical CHUNKS DONE" only when every chunk file is valid on the
    # laptop, so trust it even if the status script disagrees (that is
    # what happened in the dry run, when ranges.json was never written
    # and status never said done). The pull below validates the chunks
    # locally and fails loudly if they are bad, so this cannot pass a
    # broken render.
    *"ALL vertical CHUNKS DONE"*) log "poll status not done but the render script reported ALL vertical CHUNKS DONE — trusting it; the pull validates the chunks locally"; RENDER_DONE=1; break ;;
    *"status=stalled"*) log "render stalled — step will re-trigger next iteration" ;;
  esac
  sleep 60
done
[ "$RENDER_DONE" -eq 1 ] || fail "vertical render not done after ~60 min for $JOB_ID — check the laptop + $LOG"
log "Step 3 done: vertical render complete in $(elapsed)"

# Step 4: pull the chunks.
log "Step 4: pull vertical chunks for $JOB_ID"
"$TRENDLINE/laptop-render.sh" pull --job "$JOB_ID" --orientation vertical >> "$LOG" 2>&1
PULL_RC=$?
[ "$PULL_RC" -eq 0 ] || fail "pull failed (rc $PULL_RC) for $JOB_ID/vertical — see $LOG"
log "Step 4 done in $(elapsed)"

# Step 5: finish vertical (concat + loudnorm + SRT + sidecar). Same
# detached-child + pid-poll pattern as the prep; never killed on timeout.
FINISH_LOG="$HOME/workspace/tmp/short-first-$SLUG-$TS-finish.log"
log "Step 5: finish vertical (log $FINISH_LOG)"
(cd "$REPO" && python3 production/finish-chunks.py --job "work/trendlinenow/$JOB_ID" --orientation vertical \
  > "$FINISH_LOG" 2>&1) &
FINISH_PID=$!
FINISH_RC=0
for _ in $(seq 1 15); do
  kill -0 "$FINISH_PID" 2>/dev/null || { wait "$FINISH_PID"; FINISH_RC=$?; break; }
  sleep 60
done
if kill -0 "$FINISH_PID" 2>/dev/null; then
  fail "finish still running after 15 min (pid $FINISH_PID, log $FINISH_LOG) — leaving it running; check the log"
fi
[ "$FINISH_RC" -eq 0 ] || { log "finish failed (rc $FINISH_RC); tail of $FINISH_LOG:"; tail -n 30 "$FINISH_LOG" 2>/dev/null || echo "(no finish log — the finish never started; see the error above)"; fail "finish failed — see $FINISH_LOG"; }
log "Step 5 done in $(elapsed)"

# Report: the Short file + sidecar (Approved:false, ShortFirst:true).
SHORT_MP4=$(ls -t "$REPO/videos/trendlinenow/"*-short.mp4 2>/dev/null | head -1)
SHORT_SIDECAR="${SHORT_MP4%.mp4}.sidecar.json"
log "DONE in $(elapsed): Short-first Short ready (NOT approved, NOT uploaded)"
log "  Short: $SHORT_MP4"
if [ -n "$SHORT_MP4" ] && [ -f "$SHORT_MP4" ]; then
  ffprobe -v error -show_entries format=duration -show_entries stream=width,height -of default=noprint_wrappers=1 "$SHORT_MP4" 2>/dev/null | sed 's/^/  /'
fi
if [ -n "$SHORT_SIDECAR" ] && [ -f "$SHORT_SIDECAR" ]; then
  python3 -c "import json; s=json.load(open('$SHORT_SIDECAR')); print('  sidecar Title:', s.get('Title')); print('  sidecar Approved:', s.get('Approved'), '| ShortFirst:', s.get('ShortFirst'), '| Targets:', s.get('Targets'))" 2>/dev/null
fi
log "Next: Rishi views the Short, then approves it (sidecar Approved:true) — the next uploader run dispatches it (17:38 evening run for a long-form/main Short), or run the uploader manually. The long-form follows the same day via the normal prep."
