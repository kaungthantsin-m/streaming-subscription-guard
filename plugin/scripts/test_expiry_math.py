#!/usr/bin/env python3
"""Self-check for the expiry day arithmetic — run it, it either passes or shouts.

Two pieces have to agree or customers get told the wrong number of days:

  * sync_expiries.py  turns expire_date into the exact UTC instant
    service ends.
  * PrerollState.DaysLeft  (C#) turns that instant back into a Yangon day count
    with Math.Ceiling((exp - utcnow).TotalDays).

They were wrong together before: the sync added a day it should not have, and
DaysLeft counted in UTC calendar days. The fix only holds if BOTH sides use the
convention checked here — expire_date is the first day WITHOUT service, matching
the accounts system's own switch-off (`days_left <= 0` -> disable).

usage: python3 test_expiry_math.py
"""
import datetime
import math
import sys
import os

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from sync_expiries import _expiry_utc  # noqa: E402

MMT = datetime.timezone(datetime.timedelta(hours=6, minutes=30))


def days_left(exp_iso, now_utc):
    """Exactly what PrerollState.DaysLeft does, in Python."""
    exp = datetime.datetime.strptime(exp_iso, "%Y-%m-%dT%H:%M:%SZ")
    return math.ceil((exp - now_utc).total_seconds() / 86400)


def system_days_left(expire_date, now_utc):
    """Exactly what the accounts system does: (expire_date - today_in_Yangon).days."""
    d = datetime.datetime.strptime(expire_date, "%d-%m-%Y").date()
    return (d - now_utc.replace(tzinfo=datetime.timezone.utc).astimezone(MMT).date()).days


def main():
    # 1. The sync sends 00:00 Yangon ON expire_date, i.e. 17:30Z the day before.
    assert _expiry_utc("16-08-2026") == "2026-08-15T17:30:00Z", _expiry_utc("16-08-2026")
    assert _expiry_utc("2026-08-16") == "2026-08-15T17:30:00Z"
    assert _expiry_utc("garbage") is None
    print("ok  sync cutoff = 00:00 Yangon on expire_date")

    # 2. The three cases from the 2026-08-08 audit.
    exp = _expiry_utc("16-08-2026")
    for when, want in (("2026-08-08T17:00:00Z", 8),    # 23:30 MMT on the 8th
                       ("2026-08-08T17:31:00Z", 7),    # 00:01 MMT on the 9th
                       ("2026-08-09T10:00:00Z", 7)):   # 16:30 MMT on the 9th
        now = datetime.datetime.strptime(when, "%Y-%m-%dT%H:%M:%SZ")
        got = days_left(exp, now)
        assert got == want, f"{when}: DaysLeft={got}, want {want}"
    print("ok  DaysLeft matches the audit cases")

    # 3. The real invariant: the plugin and the accounts system agree at EVERY hour, for a
    #    fortnight either side. This is the check that would have caught both bugs
    #    — the UTC-day skew only shows up between 00:00 and 06:30 Yangon.
    start = datetime.datetime(2026, 8, 1)
    for expire in ("16-08-2026", "01-09-2026", "09-08-2026"):
        e = _expiry_utc(expire)
        for h in range(24 * 28):
            now = start + datetime.timedelta(hours=h)
            a, b = days_left(e, now), system_days_left(expire, now)
            assert a == b, (f"{expire} at {now}Z ({now.replace(tzinfo=datetime.timezone.utc).astimezone(MMT)}"
                            f" MMT): plugin={a} accounts={b}")
    print("ok  plugin and accounts system agree at all 672 hourly samples x 3 expiries")

    # 4. The window means what the operator thinks: a customer is inside a 7-day
    #    window on exactly 7 distinct Yangon days before the cut-off, plus the
    #    zero-day tail on the way out.
    e = _expiry_utc("16-08-2026")
    seen = {days_left(e, datetime.datetime(2026, 8, 1) + datetime.timedelta(hours=h))
            for h in range(24 * 20)}
    assert {0, 1, 2, 3, 4, 5, 6, 7}.issubset(seen), sorted(seen)
    print("ok  every day 0..7 is reachable")

    print("\nall checks passed")


if __name__ == "__main__":
    main()
