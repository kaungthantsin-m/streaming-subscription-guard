#!/usr/bin/env python3
"""Each customer's own copy of the renewal reminder and of the expiry clip, with their own Support Code in it, so
when they message the shop the code identifies their account at once.

Run hourly from cron:  python3 code_clips.py [--dry] [--max N]

Reads the accounts database (read-only: username, support_code, expire_at, plan_type) and the media server's user
list, and keeps
    $CLIPS_OUT/renew/<user id>.mp4     accounts in their last RENEW_DAYS days (not trials)
    $CLIPS_OUT/expired/<user id>.mp4   ended accounts (playback off, not disabled)
Each is the base clip (code slots drawn empty) with the code stamped on by ffmpeg drawtext at the slots in
slots.json (Latin letters and digits only: ffmpeg's drawtext misplaces Burmese vowel signs, so Burmese text lives in
the base clip). A file is written under a temporary name and renamed into place, so the media server and the plugin
only ever see whole files. A customer without a copy simply gets the shared clip. Copies no longer needed are removed.
"""
import argparse
import datetime as dt
import fcntl
import json
import os
import re
import sqlite3
import subprocess
import sys
import time
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.environ.get("CLIPS_OUT", "/srv/media/prerolls/codes")
DB = "file:" + os.environ.get("ACCOUNTS_DB", "accounts.db") + "?mode=ro"
FFMPEG = os.environ.get("FFMPEG", "ffmpeg")
FONT = os.environ.get("CLIPS_FONT", "")   # a bold TTF; empty = slots.json's font beside this file
RENEW_DAYS = 8          # the plugin shows the renewal reminder in the last 7 days (PrerollDays); +1 for the hourly run
MIN_USERS = 100         # fewer accounts from Jellyfin than this = a bad answer: change nothing
CODE = re.compile(r"^([ABCDEFGHJKMNPQRTUVWXYZ]{2})-?(\d{4})$")   # the bot's code alphabet: no I O L S
OWN = re.compile(r"^[0-9a-f]{32}\.mp4$")


def pretty(code):
    """MK4729 / mk-4729 -> MK-4729; None for anything else (never drawn)."""
    m = CODE.match((code or "").strip().upper())
    return f"{m[1]}-{m[2]}" if m else None


def pick(users, accounts, now):
    """Who needs which copy. users: Jellyfin /Users; accounts: {username lower: (code, expire_at, plan_type)}."""
    renew, expired = {}, {}
    latest = lambda u: str(accounts.get((u.get("Name") or "").lower(), (None, None, None))[1] or "")  # noqa: E731
    for u in sorted(users, key=latest, reverse=True):     # most recently ended / soonest first: made first
        pol = u.get("Policy") or {}
        if pol.get("IsAdministrator") or pol.get("IsDisabled"):
            continue
        code, end, plan = accounts.get((u.get("Name") or "").lower(), (None, None, None))
        code = pretty(code)
        if not code:
            continue
        uid = u["Id"].replace("-", "").lower()
        if not pol.get("EnableMediaPlayback"):
            expired[uid] = code                       # an ended account plays only the expiry clip
        elif plan != "T" and end:
            try:
                left = dt.datetime.fromisoformat(end) - now
            except ValueError:
                continue
            if dt.timedelta(0) < left <= dt.timedelta(days=RENEW_DAYS):
                renew[uid] = code
    return renew, expired


def alpha(fade_in, fade_out):
    """drawtext alpha over the clip's time t: 0 -> 1 linearly over fade_in, 1 -> 0 over fade_out (None: none)."""
    expr = "1"
    if fade_out:
        a, b = fade_out
        expr = f"if(lt(t,{a}),1,if(lt(t,{b}),({b}-t)/{b - a:.3f},0))"
    if fade_in:
        a, b = fade_in
        expr = f"if(lt(t,{a}),0,if(lt(t,{b}),(t-{a})/{b - a:.3f},{expr}))"
    return expr


def filters(spec, code, font):
    parts = []
    for L in spec["layers"]:
        x = f"{L['x']}+({L['w']}-tw)/2" if L["center"] else f"{L['x']}"
        parts.append(f"drawtext=fontfile={font}:text='{code}':fontsize={L['size']}:fontcolor={L['color']}"
                     f":x={x}:y={L['y']}:y_align=font:alpha='{alpha(L['in'], L['out'])}'")
    return ",".join(parts)


def render(spec, code, dest):
    tmp = f"{dest}.part-{os.getpid()}"
    cmd = ["nice", "-n", "19", "ionice", "-c3", FFMPEG, "-hide_banner", "-loglevel", "error", "-y",
           "-i", os.path.join(HERE, spec["base"]), "-vf", filters(spec, code, FONT or os.path.join(HERE, SLOTS["font"])),
           "-threads", "4", "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-pix_fmt", "yuv420p", "-c:a", "copy",
           "-movflags", "+faststart", "-f", "mp4", tmp]
    try:
        subprocess.run(cmd, check=True, timeout=900)
        os.chmod(tmp, 0o644)
        os.replace(tmp, dest)
    finally:
        if os.path.exists(tmp):
            os.remove(tmp)


def sync(kind, want, dry, budget, log):
    """Make missing / changed copies (up to budget), remove unneeded ones. Returns (made, removed, failed)."""
    d = os.path.join(OUT, kind)
    if not dry:
        os.makedirs(d, mode=0o755, exist_ok=True)
    elif not os.path.isdir(d):
        return len(want), 0, 0
    mpath = os.path.join(d, "manifest.json")
    try:
        have = json.load(open(mpath))
    except (OSError, ValueError):
        have = {}
    made = removed = failed = 0
    for f in os.listdir(d):                     # copies no longer wanted, and leftovers of a killed run
        p = os.path.join(d, f)
        uid = f[:-4]
        stale_part = ".part-" in f and time.time() - os.path.getmtime(p) > 3600
        if (OWN.match(f) and uid not in want) or stale_part:
            log(f"{kind}: remove {f}")
            if not dry:
                os.remove(p)
                have.pop(uid, None)
            removed += 1
    for uid, code in want.items():
        dest = os.path.join(d, uid + ".mp4")
        if have.get(uid) == code and os.path.exists(dest):
            continue
        if made + failed >= budget:
            break
        log(f"{kind}: make {uid}")
        if dry:
            made += 1
            continue
        try:
            render(SLOTS["kinds"][kind], code, dest)
            have[uid] = code
            made += 1
        except Exception as e:  # noqa: BLE001 - one bad render never stops the rest
            log(f"{kind}: FAILED {uid}: {e}")
            failed += 1
    if not dry:
        have = {u: c for u, c in have.items() if u in want and os.path.exists(os.path.join(d, u + ".mp4"))}
        with open(mpath + ".tmp", "w") as fh:
            json.dump(have, fh)
        os.replace(mpath + ".tmp", mpath)
    return made, removed, failed


SLOTS = json.load(open(os.path.join(HERE, "slots.json")))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dry", action="store_true", help="say what would change, change nothing")
    ap.add_argument("--max", type=int, default=150, help="most copies made per run (each takes some seconds of CPU)")
    a = ap.parse_args()
    stamp = dt.datetime.now(dt.timezone.utc).strftime("%Y-%m-%dT%H:%MZ")
    log = lambda m: print(f"[{stamp}] {m}", flush=True)  # noqa: E731

    lock = open(os.path.join(OUT, ".lock") if os.path.isdir(OUT) else "/tmp/code-clips.lock", "w")
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        log("another run is busy: skipped")
        return 0

    req = urllib.request.Request(os.environ.get("MEDIA_URL", "http://127.0.0.1:8096") + "/Users",
                                 headers={"X-Emby-Token": os.environ.get("MEDIA_API_KEY", "")})
    users = json.load(urllib.request.urlopen(req, timeout=60))
    if len(users) < MIN_USERS:
        log(f"only {len(users)} accounts from Jellyfin: changing nothing")
        return 1
    con = sqlite3.connect(DB, uri=True)
    accounts = {u.lower(): (c, e, p) for u, c, e, p in con.execute("SELECT username, support_code, expire_at, plan_type FROM users")}
    con.close()
    renew, expired = pick(users, accounts, dt.datetime.now(dt.timezone.utc))

    left = a.max
    r = sync("expired", expired, a.dry, left, log)          # ended accounts first: they are the ones locked out
    left -= r[0] + r[2]
    s = sync("renew", renew, a.dry, left, log)
    log(f"{'DRY ' if a.dry else ''}expired: {len(expired)} wanted, {r[0]} made, {r[1]} removed, {r[2]} failed; "
        f"renew: {len(renew)} wanted, {s[0]} made, {s[1]} removed, {s[2]} failed")
    if r[2] + s[2] and not a.dry:
        log(f"ALERT: {r[2] + s[2]} customer clip(s) failed to render")
    return 0


if __name__ == "__main__":
    sys.exit(main())
