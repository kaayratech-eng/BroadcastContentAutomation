#!/usr/bin/env python3
"""Verify the uploader-secrets backup bundle (review #2 B9).

Decrypts secrets-store/uploader-secrets.json.gpg with the passphrase file
and checks it against the live config WITHOUT ever printing a secret
value: only key names and match/mismatch lines are printed (comparisons
are by SHA-256 hash).

What it checks:
  * the bundle decrypts and parses as JSON;
  * every live secret the uploader reads from Uploader/appsettings.Local.json
    (Meta Page token, TikTok client key/secret, Threads access token) is
    present in the bundle with the SAME value (hash match) — a stale bundle
    restores the wrong credentials;
  * the TikTok refresh token in the bundle matches the live
    secrets-store/tiktok-token-trendlinenow.json (losing the current
    refresh token means redoing OAuth consent).

Exit 0 = bundle decrypts and every compared value matches.
Exit 1 = decrypt/parse failure or any mismatch (details name the key,
never the value).

Usage: python3 secrets-store/verify-uploader-secrets.py
Restore procedure: see secrets-store/RESTORE.md.
"""
import hashlib
import json
import subprocess
import sys
from pathlib import Path

REPO = Path("/home/hatch/workspace/BroadcastContentAutomation")
STORE = REPO / "secrets-store"
BUNDLE = STORE / "uploader-secrets.json.gpg"
PASSPHRASE_FILE = Path("/home/hatch/workspace/.broadcast-secrets.key")
LIVE_CONFIG = REPO / "BroadcastContentAutomation" / "Uploader" / "appsettings.Local.json"
LIVE_TIKTOK_TOKEN = STORE / "tiktok-token-trendlinenow.json"


def sha(value):
    return hashlib.sha256(str(value).encode("utf-8")).hexdigest()


def main():
    problems = []

    dec = subprocess.run(
        ["gpg", "--batch", "--yes", "--pinentry-mode", "loopback",
         "--passphrase-file", str(PASSPHRASE_FILE), "--decrypt", str(BUNDLE)],
        capture_output=True, text=True)
    if dec.returncode != 0:
        print(f"FAIL: bundle does not decrypt ({BUNDLE}): {dec.stderr.strip()[:200]}")
        return 1
    try:
        bundle = json.loads(dec.stdout)
    except json.JSONDecodeError as e:
        print(f"FAIL: bundle decrypts but is not valid JSON: {e}")
        return 1
    print(f"OK: bundle decrypts ({BUNDLE}); top-level keys: {sorted(bundle.keys())}")

    live = json.loads(LIVE_CONFIG.read_text())
    # Live config layout: Channels.<channel>.<Platform>.<field>. Only the
    # secret fields the bundle is meant to back up are compared (names
    # only here): access tokens and client keys/secrets. Paths, ids and
    # privacy flags are not secrets and are not the bundle's job.
    secret_fields = {"AccessToken", "ClientSecret", "ClientKey"}
    live_values = {}
    for channel, platforms in live.get("Channels", {}).items():
        for platform, fields in (platforms or {}).items():
            if not isinstance(fields, dict):
                continue
            for field, value in fields.items():
                if field in secret_fields and value:
                    live_values[f"{channel}.{platform}.{field}"] = value
    print(f"live config secret fields found: {len(live_values)}")

    def bundle_lookup(dotted):
        # Bundle nests secrets under Channels.<channel>.<Platform>.<field>;
        # walk that, tolerating a flat top-level key as well.
        for root in (bundle.get("Channels", {}), bundle):
            node = root
            ok = True
            for part in dotted.split("."):
                if isinstance(node, dict) and part in node:
                    node = node[part]
                else:
                    ok = False
                    break
            if ok and isinstance(node, str):
                return node
        return None

    for dotted in sorted(live_values):
        b = bundle_lookup(dotted)
        if b is None:
            problems.append(f"MISSING in bundle: {dotted}")
            print(f"MISSING in bundle: {dotted}")
        elif sha(b) != sha(live_values[dotted]):
            problems.append(f"STALE in bundle (value differs from live): {dotted}")
            print(f"STALE in bundle (value differs from live): {dotted}")
        else:
            print(f"OK: {dotted} matches live")

    # TikTok refresh token: the live token file holds the current token;
    # the bundle must carry the same one (a stale refresh token is useless
    # — TikTok invalidates the previous token on every use).
    if LIVE_TIKTOK_TOKEN.exists():
        live_tok = json.loads(LIVE_TIKTOK_TOKEN.read_text())
        live_refresh = live_tok.get("refresh_token") or live_tok.get("RefreshToken")
        # The bundle carries the refresh token under
        # Channels.trendlinenow.TikTok.refresh_token — search recursively
        # to be sure (the key name is what matters, not its location).
        bundle_refresh = None

        def find_refresh(node):
            if isinstance(node, dict):
                for k, v in node.items():
                    if k.lower() in ("refresh_token", "refresh-token", "tiktok_refresh_token"):
                        return v if isinstance(v, str) else None
                    found = find_refresh(v)
                    if found is not None:
                        return found
            return None

        bundle_refresh = find_refresh(bundle)
        if live_refresh is None:
            print("NOTE: live TikTok token file has no refresh_token field to compare")
        elif bundle_refresh is None:
            problems.append("MISSING in bundle: trendlinenow TikTok refresh token")
            print("MISSING in bundle: trendlinenow TikTok refresh token")
        elif sha(bundle_refresh) != sha(live_refresh):
            problems.append("STALE in bundle: trendlinenow TikTok refresh token differs from live")
            print("STALE in bundle: trendlinenow TikTok refresh token differs from live")
        else:
            print("OK: trendlinenow TikTok refresh token matches live")

    if problems:
        print(f"\nFAIL: {len(problems)} problem(s) — see above (key names only, no values).")
        return 1
    print("\nOK: bundle is current — every compared value matches live.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
