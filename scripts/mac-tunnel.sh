#!/bin/bash
# Runs the proof-of-concept tunnel (sing-box with the Discord-only TUN) as root until the file
# "stop" appears next to this script, so it can be stopped without a second password.
#
# Run it from a staged copy OUTSIDE ~/Documents, ~/Desktop and ~/Downloads: a root process started
# from the macOS password dialog gets no access there (privacy protection), so it would silently not run.
# The staged folder holds this script, sing-box and sing-box.json (with its log path in the same folder):
#   S=/private/tmp/discordroute-poc; mkdir -p $S
#   cp engines/bin/sing-box/sing-box scripts/mac-tunnel.sh $S/
#   discordrouted config --out $S/sing-box.json
#   osascript -e 'do shell script "/private/tmp/discordroute-poc/mac-tunnel.sh > /private/tmp/discordroute-poc/launch.log 2>&1 &" with administrator privileges'
# Stop:  touch /private/tmp/discordroute-poc/stop
set -u
DIR="$(cd "$(dirname "$0")" && pwd)"
OWNER="$(stat -f %Su "$DIR")"
exec >> "$DIR/tunnel.log" 2>&1     # started without a terminal: keep a trace of what happened
echo "$(date '+%F %T') start as uid $(id -u) in $DIR"

[ "$(id -u)" = 0 ] || { echo "must run as root"; exit 1; }
rm -f "$DIR/stop"
"$DIR/sing-box" run -c "$DIR/sing-box.json" -D "$DIR" > "$DIR/sing-box.stdout" 2>&1 &
pid=$!
echo "$pid" > "$DIR/sing-box.pid"
echo "$(date '+%F %T') sing-box pid $pid"
while kill -0 "$pid" 2>/dev/null && [ ! -e "$DIR/stop" ]; do sleep 1; done
kill "$pid" 2>/dev/null
wait "$pid" 2>/dev/null
echo "$(date '+%F %T') stopped (sing-box exit $?)"
rm -f "$DIR/stop" "$DIR/sing-box.pid"
chown -R "$OWNER" "$DIR"
