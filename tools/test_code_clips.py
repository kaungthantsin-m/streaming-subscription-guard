#!/usr/bin/env python3
"""Checks for code_clips.py: python3 test_code_clips.py (renders samples into a temp folder, never into OUT).
The real base clips are design files kept out of the repo; this makes plain 20 s stand-ins with ffmpeg."""
import datetime as dt
import json
import os
import subprocess
import sys
import shutil
import tempfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import code_clips as C  # noqa: E402

# codes: only the bot's own alphabet, always shown as XX-0000
assert C.pretty("wx4729") == "WX-4729" and C.pretty(" WX-4729 ") == "WX-4729"
for bad in (None, "", "IO1234", "MK472", "WX-47290", "MK 4729'", "M'-4729", "SL-1234"):
    assert C.pretty(bad) is None, bad

# who gets which copy
now = dt.datetime(2026, 12, 10, 12, 0, tzinfo=dt.timezone.utc)
iso = lambda days: (now + dt.timedelta(days=days)).isoformat()  # noqa: E731
U = lambda i, name, play=True, disabled=False, admin=False: {  # noqa: E731
    "Id": f"{i:032x}", "Name": name, "Policy": {"EnableMediaPlayback": play, "IsDisabled": disabled, "IsAdministrator": admin}}
users = [U(1, "Ended"), U(2, "Soon"), U(3, "Later"), U(4, "Trial"), U(5, "Banned", disabled=True),
         U(6, "Admin", admin=True), U(7, "NoCode"), U(8, "Past"), U(9, "Unknown")]
users[0]["Policy"]["EnableMediaPlayback"] = False
portal = {"ended": ("AB1234", iso(-3), "S1"), "soon": ("cd5678", iso(3), "D1"), "later": ("EF2345", iso(20), "S1"),
          "trial": ("GH3456", iso(3), "T"), "banned": ("JK4567", iso(3), "S1"), "admin": ("MN5678", iso(3), "S1"),
          "nocode": (None, iso(3), "S1"), "past": ("PQ6789", iso(-1), "S1")}
renew, expired = C.pick(users, portal, now)
assert expired == {f"{1:032x}": "AB-1234"}, expired
users2 = [U(i, f"e{i}", play=False) for i in (1, 2, 3)]
order = C.pick(users2, {"e1": ("AB1111", iso(-30), "S1"), "e2": ("AB2222", iso(-1), "S1"), "e3": ("AB3333", None, "S1")}, now)[1]
assert list(order.values()) == ["AB-2222", "AB-1111", "AB-3333"], order   # most recently ended first
assert renew == {f"{2:032x}": "CD-5678"}, renew       # not 20 days out, not a trial, not banned/admin/no code/past

# fades: a linear ramp in, hold, ramp out
assert C.alpha(None, None) == "1"
assert C.alpha((6.0, 6.6), (9.4, 10.0)) == "if(lt(t,6.0),0,if(lt(t,6.6),(t-6.0)/0.600,if(lt(t,9.4),1,if(lt(t,10.0),(10.0-t)/0.600,0))))"
assert "WX-4729" in C.filters(C.SLOTS["kinds"]["renew"], "WX-4729", "/f.ttf")

# one real render of each kind, into a temp folder, from stand-in base clips
with tempfile.TemporaryDirectory() as d:
    for kind in ("renew", "expired"):
        subprocess.run([C.FFMPEG, "-v", "error", "-f", "lavfi", "-i", "color=c=0x1e293b:s=1920x1080:d=20:r=30",
                        "-f", "lavfi", "-i", "sine=f=440:d=20", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac",
                        "-shortest", os.path.join(d, C.SLOTS["kinds"][kind]["base"])], check=True)
    C.HERE = d
    for kind in ("renew", "expired"):
        dest = os.path.join(d, "out-" + kind + ".mp4")
        C.render(C.SLOTS["kinds"][kind], "WW-8888", dest)
        info = json.loads(subprocess.run(["ffprobe", "-v", "error", "-show_entries", "format=duration:stream=codec_type",
                                          "-of", "json", dest], capture_output=True, text=True, check=True).stdout)
        assert abs(float(info["format"]["duration"]) - 20) < 0.1, info
        assert sorted(s["codec_type"] for s in info["streams"]) == ["audio", "video"], info
        assert not [f for f in os.listdir(d) if ".part-" in f]
print("code_clips ok")
