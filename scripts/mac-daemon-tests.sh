#!/bin/bash
# Tests of the installed macOS daemon (milestone 4): M-07 crash recovery, M-04 Discord-only DNS fix,
# WireGuard profile import (no reading of other files as root) and, with --uninstall, M-08 clean removal. Needs routing to be on (menu bar app, power button).
#
# Run as root from a copy OUTSIDE ~/Documents (a root shell from the password dialog cannot read it):
#   cp scripts/mac-daemon-tests.sh /private/tmp/ && osascript -e 'do shell script
#     "/private/tmp/mac-daemon-tests.sh [--uninstall] > /private/tmp/discordroute-tests.txt 2>&1"
#     with administrator privileges'
# or: sudo scripts/mac-daemon-tests.sh [--uninstall]
set -u
LABEL=io.github.furkankocatas.discordroute
BASE="/Library/Application Support/DiscordRoute"
C="$BASE/bin/discordrouted"
UNINSTALL=0; [ "${1:-}" = --uninstall ] && UNINSTALL=1
pass=0; fail=0

check() { if [ "$2" = 0 ]; then echo "PASS  $1: $3"; pass=$((pass + 1)); else echo "FAIL  $1: $3"; fail=$((fail + 1)); fi; }
ok() { [ "$1" = 0 ] && echo 0 || echo 1; }
state() { "$C" ctl status 2>/dev/null | awk -F': ' '/"State"/ { gsub(/[ ,]/, "", $2); print $2; exit }'; }
code() { curl -s -o /dev/null -w '%{http_code}' --max-time 8 https://discord.com/api/v9/gateway 2>/dev/null; }
daemon_pid() { launchctl print "system/$LABEL" 2>/dev/null | awk '/^\tpid = / { print $3 }'; }
routes() { netstat -rn -f inet | awk 'NR > 3 && $3 !~ /W/ { print $1, $2, $3, $4 }' | sort; }
dnsconf() { scutil --dns | grep -E 'nameserver|domain|search|port' | sort; }
now_ms() { python3 -c 'import time; print(int(time.time() * 1000))'; }
# Waits until routing is on and discord.com answers; prints the seconds it took.
wait_on() {
  local t0; t0=$(now_ms)
  for _ in $(seq 1 120); do
    if [ "$(state)" = 2 ] && [ "$(code)" != 000 ]; then echo "$(( ($(now_ms) - t0) ))"; return 0; fi
    sleep 0.25
  done
  echo "timeout"; return 1
}

[ "$(id -u)" = 0 ] || { echo "run as root"; exit 1; }
echo "DiscordRoute daemon tests, $(date '+%Y-%m-%d %H:%M'), macOS $(sw_vers -productVersion) $(uname -m), daemon $("$C" version)"

echo "== baseline"
check "routing on" "$(ok "$([ "$(state)" = 2 ] && echo 0)")" "state $(state), discord.com HTTP $(code)"
UTUN=$(route -n get 162.159.128.233 | awk '/interface:/ { print $2 }')
routes > /private/tmp/dr-routes-on.txt
dnsconf > /private/tmp/dr-dns-on.txt

echo "== M-07a: SIGKILL sing-box"
old=$(pgrep -x sing-box); kill -9 $old
ms=$(wait_on); r=$?
check "sing-box restarted by the daemon" "$r" "old pid $old, new pid $(pgrep -x sing-box), routing back after ${ms} ms"

echo "== M-07b: SIGKILL the daemon"
dpid=$(daemon_pid); spid=$(pgrep -x sing-box)
kill -9 "$dpid"; sleep 0.3
check "sing-box died with the daemon (launchd kills the job's process group)" "$(ok "$(pgrep -x sing-box > /dev/null || echo 0)")" "sing-box pid $spid gone"
check "no Discord routes left while the daemon is down" "$(ok "$(netstat -rn -f inet | grep -q "$UTUN" || echo 0)")" "$UTUN routes: $(netstat -rn -f inet | grep -c "$UTUN")"
ms=$(wait_on); r=$?
check "launchd restarted the daemon and routing came back" "$r" "daemon pid $dpid -> $(daemon_pid), back after ${ms} ms (target 10000)"
[ "$r" = 0 ] && [ "$ms" -le 10000 ] && check "back within 10 s (M-07)" 0 "${ms} ms" || check "back within 10 s (M-07)" 1 "${ms} ms"

echo "== M-04: DNS fix forced on"
"$C" ctl set DnsFix=on > /dev/null
sleep 1
ms=$(wait_on)
sleep 1
check "resolver files written" "$(ok "$(head -1 /etc/resolver/discord.com 2>/dev/null | grep -q DiscordRoute && echo 0)")" "$(ls /etc/resolver 2>/dev/null | wc -l | tr -d ' ') files"
check "scutil --dns sends discord.com to sing-box" "$(ok "$(scutil --dns | grep -A3 'domain   : discord.com' | grep -q 127.0.0.1 && echo 0)")" "$(scutil --dns | grep -A4 'domain   : discord.com$' | grep -E 'nameserver|port' | tr -s ' ' | tr '\n' ' ')"
count() { local n; n=$(grep -c "$1" "$BASE/runtime/sing-box.log" 2>/dev/null); echo "${n:-0}"; }   # grep -c prints 0 and fails on no match
before=$(count dns-in)
dscacheutil -flushcache; killall -HUP mDNSResponder; sleep 0.5
ans=$(dscacheutil -q host -a name gateway.discord.gg | awk '/ip_address/ { print $2 }' | head -3 | tr '\n' ' ')
sleep 1
after=$(count dns-in)
check "system resolver answered a Discord name through sing-box" "$(ok "$([ "$after" -gt "$before" ] && [ -n "$ans" ] && echo 0)")" "gateway.discord.gg -> $ans; sing-box DNS log lines $before -> $after"
other=$(dscacheutil -q host -a name example.com | awk '/ip_address/ { print $2 }' | head -1)
after2=$(count example.com)
check "other names keep the normal resolver" "$(ok "$([ -n "$other" ] && [ "$after2" = 0 ] && echo 0)")" "example.com -> $other, seen by sing-box: $after2"
"$C" ctl set DnsFix=auto > /dev/null
sleep 1; wait_on > /dev/null; sleep 1
check "resolver files removed when the fix is off" "$(ok "$(ls /etc/resolver/discord.com > /dev/null 2>&1 || echo 0)")" "/etc/resolver: $(ls /etc/resolver 2>/dev/null | wc -l | tr -d ' ') files$( [ -d /etc/resolver ] || echo ', folder removed')"
dnsconf > /private/tmp/dr-dns-after-fix.txt
check "DNS configuration back to before" "$(ok "$(diff -q /private/tmp/dr-dns-on.txt /private/tmp/dr-dns-after-fix.txt > /dev/null && echo 0)")" "scutil --dns"

echo "== WireGuard profile import (the socket must not read other files as root)"
W=/private/tmp/discordroute-wg-test
rm -f "$W"-*.conf
ln -s /etc/master.passwd "$W-symlink.conf"
ln /etc/hosts "$W-hardlink.conf" 2>/dev/null || cp /etc/hosts "$W-hardlink.conf"
mkfifo "$W-fifo.conf"
for kind in symlink hardlink fifo; do
  out=$("$C" ctl set WireGuardConfPath="$W-$kind.conf" 2>&1)
  check "refused: $kind" "$(ok "$(echo "$out" | grep -q '"Ok": false' && ! echo "$out" | grep -qiE 'root:|localhost' && echo 0)")" "$(echo "$out" | awk -F'"' '/"Error"/ { print $4 }')"
done
printf '[Interface]\nPrivateKey = yAnz5TF+lXXJte14tji3zlMNq+hd2rYUIgJBgB3fBmk=\nAddress = 172.16.0.2/32\n[Peer]\nPublicKey = bmXOC+F1FxEMF9dyiK2H5/1SUtzH0JuVo51h2wPfgyo=\nEndpoint = 162.159.192.1:2408\n' > "$W-valid.conf"
out=$("$C" ctl set WireGuardConfPath="$W-valid.conf" 2>&1)
check "accepted: the caller's own regular file" "$(ok "$(echo "$out" | grep -q '"Ok": true' && [ ! -e "$W-valid.conf" ] && echo 0)")" "$(echo "$out" | awk -F'"' '/"WireGuardConfPath"/ { print $4 }')"
"$C" ctl set WireGuardConfPath= > /dev/null
rm -f "$W"-*.conf
sleep 1; wait_on > /dev/null

if [ "$UNINSTALL" = 1 ]; then
  echo "== M-08: uninstall"
  "$C" uninstall
  sleep 1
  check "launchd job gone" "$(ok "$(launchctl print "system/$LABEL" > /dev/null 2>&1 || echo 0)")" "$LABEL"
  check "files gone" "$(ok "$([ ! -e "$BASE" ] && [ ! -e /Library/Logs/DiscordRoute ] && [ ! -e "/Library/LaunchDaemons/$LABEL.plist" ] && [ ! -e /var/run/discordroute.sock ] && echo 0)")" "Application Support, Logs, LaunchDaemons plist, socket"
  check "no sing-box, no resolver files" "$(ok "$( ! pgrep -x sing-box > /dev/null && ! grep -lqs DiscordRoute /etc/resolver/* && echo 0)")" "$(pgrep -x sing-box || echo 'no process')"
  routes > /private/tmp/dr-routes-after.txt
  grep -v " $UTUN\$" /private/tmp/dr-routes-on.txt > /private/tmp/dr-routes-expected.txt
  check "routing table = while on minus the Discord routes" "$(ok "$(diff -q /private/tmp/dr-routes-expected.txt /private/tmp/dr-routes-after.txt > /dev/null && echo 0)")" "$(diff /private/tmp/dr-routes-expected.txt /private/tmp/dr-routes-after.txt | grep -c '^[<>]') differing lines"
  dnsconf > /private/tmp/dr-dns-after.txt
  check "DNS configuration unchanged" "$(ok "$(diff -q /private/tmp/dr-dns-on.txt /private/tmp/dr-dns-after.txt > /dev/null && echo 0)")" "scutil --dns"
  check "Discord blocked again" "$(ok "$([ "$(code)" = 000 ] && echo 0)")" "discord.com HTTP $(code)"
fi

echo
echo "RESULT: $pass passed, $fail failed"
