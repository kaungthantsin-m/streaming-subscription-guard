#!/bin/bash
# Runs gate.conf (unprivileged, on loopback test ports) in front of a stub upstream and checks who gets through.
# Needs nginx and python3. Usage: bash test_gate.sh
set -u
T=$(mktemp -d); trap 'kill $UP 2>/dev/null; nginx -c $T/g.conf -e $T/err.log -s stop 2>/dev/null; rm -rf $T' EXIT
GATE=18897; UPSTREAM=18896
python3 -c "
import http.server
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200); self.end_headers(); self.wfile.write(b'upstream')
    def log_message(self, *a): pass
http.server.ThreadingHTTPServer(('127.0.0.1', $UPSTREAM), H).serve_forever()" & UP=$!
sed -e "s#/var/log/nginx-gate#$T#g; s#/var/lib/nginx-gate#$T#g; s#/run/nginx-gate.pid#$T/pid#; s#^user www-data;##" \
    -e "s#listen 8080;#listen 127.0.0.1:$GATE;#; s#listen 127.0.0.1:8081;##; s#127.0.0.1:8096#127.0.0.1:$UPSTREAM#g" \
    "$(dirname "$0")/gate.conf" > $T/g.conf
nginx -c $T/g.conf -e $T/err.log || exit 1
sleep 0.5
fail=0
check() {   # want, description, curl args...
  local want=$1 what=$2; shift 2
  got=$(curl -s -o /dev/null -w '%{http_code}' -A "${UA:-okhttp/4.12.0}" "$@")
  if [ "$got" = "$want" ]; then echo "ok   $what ($got)"; else echo "FAIL $what: got $got, want $want"; fail=1; fi
}
B=http://127.0.0.1:$GATE
check 401 "media without a credential"            "$B/Videos/abc/stream?static=true"
check 401 "the /emby/ spelling of the same path"   "$B/emby/Videos/abc/stream"
check 200 "media with an api key"                  "$B/Videos/abc/stream?ApiKey=k"
check 200 "media with an Authorization header"     -H 'Authorization: MediaBrowser Token="k"' "$B/Videos/abc/stream"
check 200 "a download with X-Emby-Token"           -H 'X-Emby-Token: k' "$B/Items/abc/Download"
UA=curl/8.5.0 check 403 "a scripting agent on media, even with a key" "$B/Videos/abc/stream?api_key=k"
check 200 "a non-media path needs nothing"          "$B/System/Info/Public"
c=$(curl -s -D - -o /dev/null "$B/web/main.0123abcd.chunk.js" | grep -i '^cache-control' | tr -d '\r')
[ "$c" = "Cache-Control: public, max-age=31536000, immutable" ] && echo "ok   hashed web assets cached for a year" || { echo "FAIL cache header: $c"; fail=1; }
[ $fail = 0 ] && echo "gate ok"
exit $fail
