#!/bin/bash
# Apply (or revert) a build of the media server + plugin and the gate config on PRODUCTION in one step.
#   sudo ./apply.sh            apply (asks first if people are watching)
#   sudo ./apply.sh --yes      apply without asking (off-peak)
#   sudo ./apply.sh --check    preflight only, changes nothing
#   sudo ./apply.sh --revert   put everything back from the last backup
# What it installs, while the media server is stopped:
#   1. the DLLs listed in DEPLOY.list ("<md5> <built file> <installed file>" per line): md5-checked, written beside
#      the target and renamed into place (never copied over a file in use)
#   2. the gate config (nginx -t first) + a systemd drop-in that makes the library read-only to the gate
# then restarts the gate and the media server and runs health checks, including real video through the gate,
# byte-compared with the file on disk. On ANY failure it reverts everything automatically. NOTIFY_CMD is told either way.
#
# env: BUILD (folder with DEPLOY.list + gate.conf + CONFIG.md5), MEDIA_API_KEY, NOTIFY_CMD (e.g. a chat alert script),
#      SKIP_GATE=1 (DLLs only: a gate restart ends every film in flight, a media-server restart alone does not)
set -uo pipefail
BUILD=${BUILD:-./build}
LIST=${DEPLOY_LIST:-$BUILD/DEPLOY.list}
GATE_NEW=$BUILD/gate.conf; CFG_MD5=$BUILD/CONFIG.md5
GATE=/etc/nginx-gate/gate.conf
DROPIN=/etc/systemd/system/nginx-gate.service.d/readonly.conf
LIBRARY=${LIBRARY:-/srv/media/library}
GTMP=/var/lib/nginx-gate
BK=/var/backups/media-server; STATE=/var/lib/media-server/applied
J=http://127.0.0.1:8096; GW=http://127.0.0.1:8081
LOG=/var/log/media-server-apply.log
EXPECT_VERSION=${EXPECT_VERSION:-10.11.10}
SKIP_GATE=${SKIP_GATE:-0}; RELEASE=${RELEASE:-build}
[ "$(id -u)" = 0 ] || { echo "run with sudo"; exit 2; }
KEY=${MEDIA_API_KEY:?MEDIA_API_KEY is not set}
say() { echo "[$(date -u +%FT%TZ)] $*" | tee -a $LOG; }
notify() { [ -n "${NOTIFY_CMD:-}" ] && $NOTIFY_CMD "$1" || true; }
api() { curl -sf -m 20 -H "X-Emby-Token: $KEY" "$J$1"; }
die() { say "ABORT: $*"; notify "🚨 media server apply ABORTED: $*"; exit 1; }
md5() { md5sum < "$1" | cut -c1-32; }

wait_up() { for i in $(seq 1 360); do api /System/Info >/dev/null 2>&1 && { say "media server up after ${i}s"; return 0; }; sleep 1; done; return 1; }
gate_ok() { systemctl is-active -q nginx-gate && curl -s -m 5 -o /dev/null $GW/ ; }

health() {
  local v users bad uid item path code a b
  v=$(api /System/Info | python3 -I -c "import json,sys; print(json.load(sys.stdin)['Version'])") || { say "health: no /System/Info"; return 1; }
  [ "$v" = "$EXPECT_VERSION" ] || { say "health: version $v"; return 1; }
  users=$(api /Users | python3 -I -c "import json,sys; print(len(json.load(sys.stdin)))") || { say "health: /Users failed"; return 1; }
  [ "$users" -ge "${USERS_BEFORE:-1}" ] || { say "health: users $users < ${USERS_BEFORE:-?}"; return 1; }
  bad=$(api /Plugins | python3 -I -c "import json,sys; print(','.join(x['Name'] for x in json.load(sys.stdin) if x['Status']!='Active') or 'ok')")
  [ "$bad" = ok ] || { say "health: plugins not active: $bad"; return 1; }
  uid=$(api /Users | python3 -I -c "import json,sys; print([u['Id'] for u in json.load(sys.stdin) if u['Policy'].get('IsAdministrator')][0])")
  api "/Items/Latest?userId=$uid&Limit=12" >/dev/null || { say "health: Latest failed"; return 1; }
  api "/Shows/NextUp?userId=$uid&Limit=12" >/dev/null || { say "health: NextUp failed"; return 1; }
  read -r item path < <(api "/Items?userId=$uid&Recursive=true&IncludeItemTypes=Movie&Limit=1&SortBy=DateCreated&SortOrder=Descending&Fields=Path" |
                        python3 -I -c "import json,sys; i=json.load(sys.stdin)['Items'][0]; print(i['Id'], i['Path'])")
  # the first MB of the newest film, as a TV app asks for it, through the gate
  code=$(curl -s -m 30 -o /tmp/apply-b.$$ -r 0-999999 -w '%{http_code}' -A 'Dalvik/2.1.0 (Linux; U; Android 11)' \
         -H "Authorization: MediaBrowser Client=\"Android TV\", Device=\"apply-check\", DeviceId=\"apply-check\", Version=\"0.18\", Token=\"$KEY\"" \
         "$GW/Videos/$item/stream?static=true")
  a=$(md5sum < /tmp/apply-b.$$ | cut -c1-32); b=$(head -c 1000000 "$path" | md5sum | cut -c1-32); rm -f /tmp/apply-b.$$
  [ "$code" = 206 ] || { say "health: video through the gate answered $code"; return 1; }
  [ "$a" = "$b" ] || { say "health: video bytes through the gate differ from the file"; return 1; }
  say "health ok: $v, $users users, plugins active, Latest/NextUp ok, video 206 byte-identical"
}

gate_restore() {   # $1 backup dir: old gate.conf, old drop-in state
  local B=$1
  cp -p "$B/gate.conf" "$GATE.rev" && mv -f "$GATE.rev" "$GATE"
  if [ -f "$B/readonly.conf" ]; then cp -p "$B/readonly.conf" "$DROPIN"; else rm -f "$DROPIN"; fi
  systemctl daemon-reload
  systemctl restart nginx-gate; gate_ok && say "gate restored" || say "GATE RESTORE FAILED: check nginx-gate now"
}

restore() {   # $1 backup dir: everything
  local B=$1; say "restoring everything from $B"
  systemctl stop jellyfin
  while read -r md5 src dst; do b="$B/$(echo "$dst" | tr / _)"; [ -f "$b" ] && cp -p "$b" "$dst.rev" && mv -f "$dst.rev" "$dst"; done < "$B/DEPLOY.list"
  [ -f "$B/gate.conf" ] && gate_restore "$B"
  systemctl start jellyfin; wait_up && health
}

case "${1:-}" in
  --revert) last=$(ls -1d $BK/[0-9]*/ 2>/dev/null | tail -1); [ -n "$last" ] || die "no backup found"
    if restore "${last%/}"; then say "reverted"; notify "↩️ media server reverted from ${last%/}"; rm -f $STATE; exit 0; fi
    die "revert finished but health checks failed: look now";;
esac

# ---------------- preflight (changes nothing) ----------------
[ -f "$LIST" ] || die "no $LIST"
n=0; while read -r md5 src dst; do
  [ -f "$src" ] || die "missing $src"; [ -f "$dst" ] || die "target $dst missing"; [ "$(md5 "$src")" = "$md5" ] || die "md5 mismatch $src"; n=$((n+1))
done < "$LIST"
if [ "$SKIP_GATE" != 1 ]; then
  [ -f "$GATE_NEW" ] || die "missing $GATE_NEW"
  grep -q "$(md5 "$GATE_NEW")  $(basename "$GATE_NEW")" "$CFG_MD5" || die "config md5 mismatch $GATE_NEW"
  /usr/sbin/nginx -t -q -c "$GATE_NEW" 2>>$LOG || die "new gate config does not pass nginx -t"
fi
say "preflight: $n files$([ "$SKIP_GATE" = 1 ] || echo ' + gate config') verified"
api /System/Info >/dev/null || die "production media server not healthy before we start"
USERS_BEFORE=$(api /Users | python3 -I -c "import json,sys; print(len(json.load(sys.stdin)))")
playing=$(api /Sessions | python3 -I -c "import json,sys; print(sum(1 for s in json.load(sys.stdin) if s.get('NowPlayingItem')))")
say "now playing: $playing streams, $USERS_BEFORE users"
[ "${1:-}" = --check ] && { say "check only: nothing changed"; exit 0; }
if [ "${1:-}" != --yes ] && [ "$playing" -gt 0 ]; then
  read -r -p "$playing people are watching; the media server and the gate restart (~2-5 min). Continue? [y/N] " a; [ "$a" = y ] || die "cancelled"
fi

# ---------------- apply ----------------
apt-mark hold jellyfin-server jellyfin-web >/dev/null && say "apt hold set"   # a package upgrade would overwrite the build
ts=$(date -u +%Y%m%d-%H%M%S); B=$BK/$ts; mkdir -p "$B"; cp "$LIST" "$B/DEPLOY.list"
while read -r md5 src dst; do cp -p "$dst" "$B/$(echo "$dst" | tr / _)"; done < "$LIST"
if [ "$SKIP_GATE" != 1 ]; then   # no gate.conf in the backup = restore() leaves the gate alone
  cp -p "$GATE" "$B/gate.conf"; [ -f "$DROPIN" ] && cp -p "$DROPIN" "$B/readonly.conf"
fi
say "backup: $B"

systemctl stop jellyfin || die "could not stop the media server"
while read -r md5 src dst; do
  install -o "$(stat -c %U "$dst")" -g "$(stat -c %G "$dst")" -m "$(stat -c %a "$dst")" "$src" "$dst.new" && mv -f "$dst.new" "$dst" \
    || { say "install failed for $dst"; restore "$B"; die "install failed, reverted"; }
done < "$LIST"
say "installed $n files"
if [ "$SKIP_GATE" = 1 ]; then say "DLLs only: the gate left as it is"; else
  install -m 644 "$GATE_NEW" "$GATE.new" && mv -f "$GATE.new" "$GATE"
  mkdir -p "$GTMP/body" "$GTMP/proxy"
  mkdir -p "$(dirname "$DROPIN")" && printf '[Service]\nReadOnlyPaths=%s\n' "$LIBRARY" > "$DROPIN"
  systemctl daemon-reload
  if ! { systemctl restart nginx-gate && sleep 1 && gate_ok; }; then
    say "nginx-gate did not come back with the new config"; gate_restore "$B"; restore "$B"; die "gate restart failed: everything reverted"
  fi
  say "nginx-gate restarted with the new config (library read-only to the gate)"
fi

systemctl start jellyfin
if wait_up && health; then
  echo "$ts $RELEASE" > $STATE
  say "APPLIED ($ts)"
  notify "✅ media server $RELEASE applied: $n files$([ "$SKIP_GATE" = 1 ] && echo ' (gate untouched)' || echo ' + gate config'). Backup $B"
  exit 0
fi
say "health checks failed after apply: reverting everything"
if restore "$B"; then notify "⚠️ media server apply FAILED health checks and was reverted automatically. Log: $LOG"; else
  notify "🚨 media server apply failed AND the revert failed health checks: check it now. Log: $LOG"; fi
exit 1
