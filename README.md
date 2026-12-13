# Streaming subscription guard: Jellyfin plugin + ops tools (cleaned demo)

The code I wrote around a Jellyfin media server that runs a paid streaming subscription in Myanmar: a server plugin
that enforces each account's paid term inside the player, the tools that keep old TVs and ended accounts working, an
nginx gate in front of the server, and a deploy script that checks itself and rolls back on its own.

> This is a cleaned extract of production code, made for a portfolio. The brand, hostnames, paths, customer names,
> prices and figures are removed, and the plugin is renamed. Left out on purpose: my patches to Jellyfin itself
> (some close security holes that upstream may not have fixed yet), the Android app (a fork of a GPL project), the
> design files of the video clips, and one check of the production gate that should stay private.

```mermaid
flowchart LR
  DB[(accounts DB)] -->|every 5 min| SYNC[sync_expiries.py]
  SYNC -->|POST /SubscriptionGuard/Sync| PLUG[Subscription Guard plugin]
  PLUG -->|renewal pre-roll in the last days| TV[customer's player]
  PLUG -->|free trial: 1 h metered, 1 screen| TV
  PLUG -->|expired: block message / disable| TV
  CLIPS[code_clips.py: own clip per customer\nwith their Support Code] --> PLUG
  H264[h264.py: HEVC 10-bit → H.264\nfor old TVs] --> LIB[(library)]
  TV -->|every media request| GATE[nginx gate:\nno credential = 401]
  GATE --> JF[Jellyfin]
  DEPLOY[apply.sh: md5 → backup → install →\nhealth checks → auto-revert] --> JF & GATE
```

## What is here

| Part | Where | What |
|---|---|---|
| Server plugin (C#, .NET 9) | `plugin/` | A Jellyfin 10.11 plugin: per-user expiry map pushed by an admin API (refuses a sync that matches nobody); a renewal-reminder pre-roll in the last days, played as an intro or pushed, with a shared cooldown so the two paths never double up; per-customer clips chosen only from the requester's own id; free trials metered by seconds actually watched, one screen, one device per trial (by DeviceId), never charged for the advert or the clips; block messages or a disable for clients that cannot show messages; a settings page |
| Trial and pre-roll checks | `plugin/tests/TrialCheck` | Runs the built plugin's rules against stand-ins for Jellyfin's services |
| Expiry sync + date maths | `plugin/scripts/` | Pushes every account's exact cut-off instant (00:00 Myanmar time on the first unpaid day); a self-check proves the plugin's "days left" and the accounts system agree at every hour of a 4-week span |
| Support Code clips | `tools/code_clips.py` | Hourly: each customer near their end, or past it, gets their own 20 s clip with their Support Code stamped in by ffmpeg at measured slots with fades; atomic renames; a short or broken user list changes nothing; one bad render never stops the rest |
| H.264 for old TVs | `tools/h264.py` | A queue that remakes an HEVC file in H.264 under the same name (watch positions kept), checks codec and length before the swap, keeps the original in quarantine, survives a reboot mid-encode, estimates the ready time, tells each waiting customer |
| Auth gate | `gate/gate.conf` | A separate nginx in front of Jellyfin: media paths need a credential, scripting agents are refused on media, live-TV playlists get their key carried onto each segment, hashed web assets get long cache headers (fixes TV app time-outs on weak lines) |
| Deploy with auto-revert | `deploy/apply.sh` | md5-checked file list, nginx -t, backup, install by rename, restart, health checks (version, users, plugins, API, and the first MB of a real film through the gate compared byte for byte with the file), automatic revert and a notification on any failure |

## Build and test

```bash
# plugin: needs the .NET 9 SDK and the DLLs of an installed Jellyfin 10.11
cd plugin && dotnet build -c Release -p:JellyfinDir=/usr/lib/jellyfin/bin
cd tests/TrialCheck && dotnet run -c Release          # "trial check ok"
python3 plugin/scripts/test_expiry_math.py              # date maths
cd tools && python3 -m pytest -q test_h264.py           # 8 tests, no ffmpeg needed
python3 tools/test_code_clips.py                        # renders real clips from stand-in bases (needs ffmpeg)
bash gate/test_gate.sh                                  # runs the gate in front of a stub (needs nginx)
bash -n deploy/apply.sh
```
