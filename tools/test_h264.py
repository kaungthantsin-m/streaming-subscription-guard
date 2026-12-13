"""Old-TV H.264 fix (h264.py): queue rules, the swap, the messages, a failed or cut-off run."""
import os
import sqlite3

import pytest

import h264


@pytest.fixture
def lib(tmp_path, monkeypatch):
    root = tmp_path / "library"
    (root / "Movies").mkdir(parents=True)
    monkeypatch.setattr(h264, "LIB", str(root) + "/")
    monkeypatch.setattr(h264, "QUAR", str(root / "_quarantine") + "/")
    monkeypatch.setattr(h264, "DB_PATH", str(tmp_path / "h264.db"))
    # a file's codec is its first word; every film runs 100 minutes
    monkeypatch.setattr(h264, "probe", lambda p: (open(p).read().split()[0], 100.0))
    con = sqlite3.connect(h264.DB_PATH)
    con.execute("DROP TABLE IF EXISTS h264_jobs")
    con.commit()
    con.close()
    return root


def film(root, name, codec="hevc"):
    p = root / "Movies" / f"{name}.mkv"
    p.write_text(f"{codec} original {name}")
    return str(p)


def test_only_hevc_files_in_the_library_are_queued(lib, tmp_path):
    outside = tmp_path / "x.mkv"
    outside.write_text("hevc")
    assert "error" in h264.queue(str(outside), "1")
    assert "not HEVC" in h264.queue(film(lib, "Old", "h264"), "1")["error"]
    assert "error" in h264.queue(str(lib / "Movies" / "missing.mkv"), "1")
    r = h264.queue(film(lib, "Example Film (2025)"), "1", "agent")
    assert r["title"] == "Example Film (2025)" and r["ready_text"] and not r["already"]


def test_one_file_waits_once_and_every_customer_on_it_is_kept(lib):
    p = film(lib, "A")
    h264.queue(p, "1")
    h264.queue(p, "1")                                   # the same customer again: no second row
    assert h264.queue(p, "2")["already"] is True
    con = sqlite3.connect(h264.DB_PATH)
    assert sorted(r[0] for r in con.execute("SELECT psid FROM h264_jobs")) == ["1", "2"]


def test_limits(lib, monkeypatch):
    monkeypatch.setattr(h264, "MAX_WAITING", 3)
    h264.queue(film(lib, "A"), "1")
    h264.queue(film(lib, "B"), "1")
    assert "this customer" in h264.queue(film(lib, "C"), "1")["error"]
    h264.queue(film(lib, "C"), "2")
    assert "already waiting" in h264.queue(film(lib, "D"), "3")["error"]


def test_a_later_file_is_ready_later(lib):
    a = h264.queue(film(lib, "A"), "1")
    b = h264.queue(film(lib, "B"), "2")
    assert b["ready"] > a["ready"]


def test_run_swaps_in_the_h264_copy_keeps_the_original_and_tells_each_customer(lib):
    p = film(lib, "A")
    h264.queue(p, "1")
    h264.queue(p, "2")
    h264.queue(film(lib, "B"), "3")
    told, alerts, refreshed = [], [], []

    def encode(src, dst):
        open(dst, "w").write("h264 new")

    name = h264.run_next(encode=encode, refresh=refreshed.append, tell=lambda s, n: told.append((s, n)) or True,
                         alert=alerts.append)
    assert name == "A"
    assert open(p).read() == "h264 new"
    kept = [os.path.join(d, f) for d, _, fs in os.walk(h264.QUAR) for f in fs]
    assert len(kept) == 1 and kept[0].endswith("/Movies/A.mkv") and open(kept[0]).read() == "hevc original A"
    assert sorted(told) == [("1", "A"), ("2", "A")] and refreshed == [p]
    assert "done" in alerts[0] and "2 of 2" in alerts[0]
    con = sqlite3.connect(h264.DB_PATH)
    assert con.execute("SELECT status, told FROM h264_jobs WHERE psid = '1'").fetchone() == ("done", 1)
    assert con.execute("SELECT status FROM h264_jobs WHERE psid = '3'").fetchone() == ("queued",)


def test_a_failed_run_leaves_the_film_alone_and_messages_nobody(lib):
    p = film(lib, "A")
    h264.queue(p, "1")
    told, alerts = [], []

    def encode(src, dst):
        open(dst, "w").write("hevc half")             # wrong codec: refused, the half file removed

    assert h264.run_next(encode=encode, refresh=lambda p: None, tell=lambda *a: told.append(a), alert=alerts.append)
    assert open(p).read() == "hevc original A" and not told and "FAILED" in alerts[0]
    assert not [f for _, _, fs in os.walk(h264.QUAR) for f in fs]
    con = sqlite3.connect(h264.DB_PATH)
    assert con.execute("SELECT status FROM h264_jobs").fetchone() == ("failed",)


def test_a_run_cut_off_by_a_reboot_waits_again(lib):
    h264.queue(film(lib, "A"), "1")
    con = sqlite3.connect(h264.DB_PATH)
    con.execute("UPDATE h264_jobs SET status = 'running', started_at = '2026-12-12T00:00:00+00:00'")
    con.commit()
    done = []
    h264.run_next(encode=lambda s, d: open(d, "w").write("h264"), refresh=lambda p: None,
                  tell=lambda s, n: done.append(s) or True, alert=lambda t: None)
    assert done == ["1"]


def test_idle_does_nothing(lib):
    assert h264.run_next(encode=None, refresh=None, tell=None, alert=None) is None
