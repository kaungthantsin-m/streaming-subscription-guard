"""Old TVs that break up HEVC 10-bit pictures (a 2015 TV showed a film in blocks, in every app, since every app uses
the TV's own decoder chip). The file is made again in H.264 and put back under the same name, so the media server
keeps the item and everyone's place in it; the original goes to a quarantine folder (never deleted). Each customer
waiting on a file is told when it is done. One encode at a time: run_next() from cron every minute under flock.

env: MEDIA_LIBRARY (library root), H264_DB (job queue, SQLite), MEDIA_URL + MEDIA_API_KEY (to refresh one file)
"""
import datetime as dt
import json
import os
import sqlite3
import subprocess
import time
import urllib.request

LIB = os.path.join(os.environ.get("MEDIA_LIBRARY", "/srv/media/library"), "")
QUAR = LIB + "_quarantine/"
DB_PATH = os.environ.get("H264_DB", "h264.db")
MMT = dt.timezone(dt.timedelta(hours=6, minutes=30))     # customers are told Myanmar time
RATE = 0.45          # encode minutes per film minute (0.37 measured on 12 threads at nice 19; kept above it)
SPARE = 5            # minutes for the check, the swap and the media server
MAX_WAITING = 6      # files queued or running at once
MAX_PER_CUSTOMER = 2
FORMATS = {".mkv": ["-map", "0", "-f", "matroska"],                       # attachments (subtitle fonts) kept
           ".mp4": ["-map", "0:v:0", "-map", "0:a?", "-map", "0:s?", "-movflags", "+faststart", "-f", "mp4"],
           ".m4v": ["-map", "0:v:0", "-map", "0:a?", "-map", "0:s?", "-movflags", "+faststart", "-f", "mp4"]}


def now_mmt():
    return dt.datetime.now(MMT)


def _db():
    con = sqlite3.connect(DB_PATH, timeout=10)
    con.row_factory = sqlite3.Row
    con.execute("""CREATE TABLE IF NOT EXISTS h264_jobs (
        id INTEGER PRIMARY KEY AUTOINCREMENT, path TEXT NOT NULL, psid TEXT, who TEXT,
        status TEXT NOT NULL DEFAULT 'queued',          -- queued | running | done | failed
        minutes REAL, created_at TEXT NOT NULL, started_at TEXT, done_at TEXT, error TEXT, told INTEGER)""")
    return con


def _now():
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds")


def title(path):
    return os.path.splitext(os.path.basename(path))[0]


def probe(path):
    """(codec, minutes) of the first video stream; ValueError when ffprobe cannot read it."""
    out = subprocess.run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
                          "stream=codec_name:format=duration", "-of", "json", path],
                         capture_output=True, text=True, timeout=120)
    j = json.loads(out.stdout or "{}")
    try:
        return (j.get("streams") or [{}])[0].get("codec_name"), float(j["format"]["duration"]) / 60
    except (KeyError, TypeError, ValueError):
        raise ValueError("ffprobe could not read it") from None


def when_text(at):
    """'8:15 PM' today (Myanmar time), else '13-12-2026 8:15 PM'."""
    clock = at.strftime("%I:%M %p").lstrip("0")
    return clock if at.date() == now_mmt().date() else f"{at:%d-%m-%Y} {clock}"


def ready_at(con, path):
    """When the file at path should be done (Myanmar time), counting the files before it."""
    groups = con.execute("SELECT path, MIN(id) first, MAX(status = 'running') run, MIN(started_at) started, "
                         "MAX(minutes) minutes FROM h264_jobs WHERE status IN ('queued', 'running') "
                         "GROUP BY path").fetchall()
    mine = next(g["first"] for g in groups if g["path"] == path)
    left = 0
    for g in groups:
        if g["first"] > mine and not g["run"]:
            continue
        need = (g["minutes"] or 0) * RATE + SPARE
        if g["run"] and g["started"]:
            need -= (time.time() - dt.datetime.fromisoformat(g["started"]).timestamp()) / 60
        left += max(need, SPARE)
    return now_mmt() + dt.timedelta(minutes=-(-left // 5) * 5)


def queue(path, psid="", who=""):
    """Queue path to be made H.264; psid = the customer told when it is done ('' = nobody).
    {'title', 'ready_text', 'already'} or {'error'}."""
    real = os.path.realpath(path or "")
    if (not real.startswith(LIB) or real.startswith(QUAR) or not os.path.isfile(real)
            or os.path.splitext(real)[1].lower() not in FORMATS):
        return {"error": "not an .mkv / .mp4 video file in the library"}
    try:
        codec, minutes = probe(real)
    except (ValueError, subprocess.SubprocessError, OSError) as e:
        return {"error": f"the file cannot be read: {e}"}
    if codec != "hevc":
        return {"error": f"the file is {codec}, not HEVC: an H.264 copy would not change how it plays"}
    con = _db()
    try:
        with con:
            same = con.execute("SELECT psid FROM h264_jobs WHERE path = ? AND status IN ('queued', 'running')",
                               (real,)).fetchall()
            if not same:
                n = con.execute("SELECT COUNT(DISTINCT path) FROM h264_jobs "
                                "WHERE status IN ('queued', 'running')").fetchone()[0]
                if n >= MAX_WAITING:
                    return {"error": f"{n} files are already waiting to be made H.264: try again later"}
                if psid and con.execute("SELECT COUNT(DISTINCT path) FROM h264_jobs WHERE psid = ? AND status "
                                        "IN ('queued', 'running')", (psid,)).fetchone()[0] >= MAX_PER_CUSTOMER:
                    return {"error": f"{MAX_PER_CUSTOMER} files for this customer are already waiting: "
                                     "one at a time after those"}
            if not any((r["psid"] or "") == (psid or "") for r in same):
                con.execute("INSERT INTO h264_jobs (path, psid, who, minutes, created_at) VALUES (?, ?, ?, ?, ?)",
                            (real, psid or None, who, minutes, _now()))
            at = ready_at(con, real)
    finally:
        con.close()
    return {"title": title(real), "path": real, "ready": at.isoformat(), "ready_text": when_text(at),
            "already": bool(same)}


def jobs(psid=None, limit=10):
    """The newest jobs (one customer's, or everyone's), each with its ready time while it waits."""
    con = _db()
    try:
        rows = [dict(r) for r in con.execute(
            "SELECT * FROM h264_jobs" + (" WHERE psid = ?" if psid else "") + " ORDER BY id DESC LIMIT ?",
            (psid, limit) if psid else (limit,))]
        for r in rows:
            r["title"] = title(r["path"])
            at = ready_at(con, r["path"]) if r["status"] in ("queued", "running") else None
            r["ready"], r["ready_text"] = (at.isoformat(), when_text(at)) if at else ("", "")
    finally:
        con.close()
    return rows


def _encode(src, dst):
    subprocess.run(["nice", "-n", "19", "ffmpeg", "-nostdin", "-v", "error", "-y", "-i", src, "-c", "copy",
                    "-c:v", "libx264", "-preset", "medium", "-crf", "20", "-tune", "film", "-profile:v", "high",
                    "-level:v", "4.1", "-pix_fmt", "yuv420p", "-threads", "12",
                    *FORMATS[os.path.splitext(src)[1].lower()], dst],
                   check=True, capture_output=True, timeout=6 * 3600)


def _refresh(path):
    """The media server reads this one file again (its new codec); never a library scan."""
    req = urllib.request.Request(os.environ.get("MEDIA_URL", "http://127.0.0.1:8096") + "/Library/Media/Updated",
                                 data=json.dumps({"Updates": [{"Path": path, "UpdateType": "Modified"}]}).encode(),
                                 headers={"Content-Type": "application/json", "X-Emby-Token": os.environ.get("MEDIA_API_KEY", "")})
    urllib.request.urlopen(req, timeout=10)


def _tell(sid, name):
    """The customer's 'it is ready' message. Production sends it through the chat bot; True when it was taken."""
    print(f"tell {sid}: {name} is ready")
    return True


def _alert(text):
    print(text)


def run_next(encode=_encode, refresh=_refresh, tell=_tell, alert=_alert):
    """Make the oldest waiting file H.264, put it in place, tell its customers. The cron's flock means one run at a
    time, so a job still 'running' here was cut off (a reboot): it waits again. The title, or None when idle."""
    con = _db()
    try:
        with con:
            con.execute("UPDATE h264_jobs SET status = 'queued', started_at = NULL WHERE status = 'running'")
            g = con.execute("SELECT path, MAX(minutes) minutes FROM h264_jobs WHERE status = 'queued' "
                            "GROUP BY path ORDER BY MIN(id) LIMIT 1").fetchone()
            if not g:
                return None
            path, minutes = g["path"], g["minutes"] or 0
            con.execute("UPDATE h264_jobs SET status = 'running', started_at = ? WHERE path = ? AND status = 'queued'",
                        (_now(), path))
    finally:
        con.close()
    name = title(path)
    keep = os.path.join(QUAR, dt.date.today().strftime("%Y%m%d"), os.path.relpath(path, LIB))
    tmp = os.path.join(os.path.dirname(keep), "." + os.path.basename(keep) + ".h264.part")
    error = ""
    try:
        if os.path.exists(keep):
            raise RuntimeError(f"{keep} already exists")
        os.makedirs(os.path.dirname(keep), exist_ok=True)
        st = os.stat(path)
        encode(path, tmp)
        codec, got = probe(tmp)
        if codec != "h264" or abs(got - minutes) > 0.05:
            raise RuntimeError(f"the new file is {codec}, {got:.1f} min (the film is {minutes:.1f} min)")
        os.chown(tmp, st.st_uid, st.st_gid)
        os.chmod(tmp, st.st_mode & 0o7777)
        os.replace(path, keep)
        try:
            os.replace(tmp, path)
        except OSError:
            os.replace(keep, path)
            raise
    except Exception as e:
        error = (getattr(e, "stderr", b"") or b"")[-300:].decode(errors="replace").strip() or str(e) or type(e).__name__
    finally:
        if os.path.exists(tmp):
            os.remove(tmp)
    con = _db()
    try:
        with con:
            con.execute("UPDATE h264_jobs SET status = ?, done_at = ?, error = ? WHERE path = ? AND status = 'running'",
                        ("failed" if error else "done", _now(), error[:500] or None, path))
            waiting = [r["psid"] for r in con.execute("SELECT DISTINCT psid FROM h264_jobs WHERE path = ? AND "
                                                      "status = 'done' AND told IS NULL AND psid IS NOT NULL", (path,))]
    finally:
        con.close()
    if error:
        alert(f"🎞️ H.264 copy FAILED: {name}\n{error[:300]}\nThe original is untouched; nobody was messaged.")
        return name
    try:
        refresh(path)
    except Exception:
        pass                                    # Jellyfin still plays the new file; its codec line updates later
    told = 0
    for psid in waiting:
        ok = tell(psid, name)
        told += ok
        con = _db()
        try:
            with con:
                con.execute("UPDATE h264_jobs SET told = ? WHERE path = ? AND psid = ? AND status = 'done'",
                            (int(ok), path, psid))
        finally:
            con.close()
    alert(f"🎞️ H.264 copy done: {name}. Customers told: {told} of {len(waiting)}. Original kept: {keep}")
    return name
