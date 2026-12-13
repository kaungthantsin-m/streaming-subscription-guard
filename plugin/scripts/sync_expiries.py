#!/usr/bin/env python3
"""Push per-user subscription expiries from the accounts database into the Subscription Guard Jellyfin
plugin. Runs from cron every few minutes; idempotent: it replaces the plugin's full expiry map each run.

Expiry semantics: `users.expire_date` is a DATE (DD-MM-YYYY) and the account is cut off at 00:00 Asia/Yangon
(UTC+6:30) ON that date: expire_date is the first day WITHOUT service, not the last day with it. The UTC cutoff
sent to the plugin is therefore expire_date @ 00:00 Yangon = (expire_date - 1) @ 17:30:00 UTC.

This used to add a day, on the assumption that expire_date was inclusive. It is not, and the plugin's warning
renders {days} from this value, so every record was 24 h late and customers were told "2 days left" on the day
they lost access. test_expiry_math.py keeps both sides honest.

env: ACCOUNTS_DB (SQLite with users(username, expire_date)), MEDIA_URL, MEDIA_API_KEY (a Jellyfin admin API key)
"""
import sqlite3
import datetime
import json
import os
import urllib.request

ACCOUNTS_DB = os.environ.get("ACCOUNTS_DB", "accounts.db")
JF_BASE = os.environ.get("MEDIA_URL", "http://127.0.0.1:8096")
YANGON_OFFSET = datetime.timedelta(hours=6, minutes=30)


def _token():
    tok = os.environ.get("MEDIA_API_KEY", "").strip()
    if not tok:
        raise SystemExit("MEDIA_API_KEY is not set")
    return tok


def _expiry_utc(s):
    """DD-MM-YYYY (or YYYY-MM-DD) -> ISO UTC cutoff (Yangon midnight opening expire_date)."""
    s = (s or "").strip()
    d = None
    for fmt in ("%d-%m-%Y", "%Y-%m-%d"):
        try:
            d = datetime.datetime.strptime(s, fmt).date()
            break
        except ValueError:
            continue
    if d is None:
        return None
    # service ends at 00:00 Yangon ON expire_date
    cutoff_yangon = datetime.datetime.combine(d, datetime.time())
    cutoff_utc = cutoff_yangon - YANGON_OFFSET
    return cutoff_utc.strftime("%Y-%m-%dT%H:%M:%SZ")


def main():
    tok = _token()
    db = sqlite3.connect(ACCOUNTS_DB)
    items = []
    skipped = 0
    for username, expire_date in db.execute(
        "SELECT username, expire_date FROM users WHERE username IS NOT NULL AND expire_date IS NOT NULL"
    ):
        exp = _expiry_utc(expire_date)
        if not exp:
            skipped += 1
            continue
        items.append({"username": username, "expiresUtc": exp})
    db.close()

    body = json.dumps(items).encode()
    req = urllib.request.Request(
        f"{JF_BASE}/SubscriptionGuard/Sync",
        data=body,
        headers={"Content-Type": "application/json", "X-Emby-Token": tok},
        method="POST",
    )
    with urllib.request.urlopen(req, timeout=60) as r:
        res = json.loads(r.read())
    print(
        f"{datetime.datetime.now(datetime.timezone.utc).isoformat()}  sent={len(items)} "
        f"matched={res.get('Matched')} unknown={res.get('Unknown')} skipped_baddate={skipped}"
    )


if __name__ == "__main__":
    main()
