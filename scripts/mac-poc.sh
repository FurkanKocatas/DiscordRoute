#!/bin/bash
# macOS proof of concept (milestone 2; tests M-02, M-03 and the engine half of M-07).
# Runs sing-box with a TUN that carries only Discord's address ranges and measures:
#   1. while off, Discord's TLS is reset (the line really blocks);
#   2. while on, Discord requests succeed through the utun (TLS record split);
#   3. control: the same handshake bound to the physical interface is still reset;
#   4. routes differ only by Discord prefixes on the utun; other destinations keep their interface;
#   5. DNS configuration is unchanged;
#   6. SIGKILL to sing-box removes the utun and its routes, and Discord is blocked again.
#
# Usage (from the repository root):
#   discordrouted config --out runtime/mac-poc/sing-box.json
#   sudo scripts/mac-poc.sh
# Results: runtime/mac-poc/result.txt (plus before/during/after snapshots in the same folder).
set -u

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DIR="$ROOT/runtime/mac-poc"
SB="$ROOT/engines/bin/sing-box/sing-box"
CFG="$DIR/sing-box.json"
PROBE="$ROOT/scripts/mac-tls-probe.py"

if [ "$(id -u)" != 0 ]; then echo "Run with sudo: sudo scripts/mac-poc.sh"; exit 1; fi
if [ ! -x "$SB" ] || [ ! -f "$CFG" ]; then echo "Missing $SB or $CFG (fetch engines and run 'discordrouted config' first)"; exit 1; fi

main() {
  local pass=0 fail=0 sbpid="" newif=""
  check() { # name, ok (0 = pass), detail
    if [ "$2" = 0 ]; then echo "PASS  $1: $3"; pass=$((pass + 1)); else echo "FAIL  $1: $3"; fail=$((fail + 1)); fi
  }
  cleanup() {
    if [ -n "$sbpid" ] && kill -0 "$sbpid" 2>/dev/null; then kill -9 "$sbpid"; fi
  }
  trap cleanup EXIT
  # Routing table without cloned host/ARP entries (flag W), which come and go on their own.
  routes() { netstat -rn -f inet | awk 'NR > 3 && $3 !~ /W/ { print $1, $2, $3, $4 }' | sort; }
  iface_of() { route -n get "$1" 2>/dev/null | awk '/interface:/ { print $2 }'; }
  code() { curl -s -o /dev/null -w '%{http_code}' --max-time 15 "$@" 2>/dev/null; }
  dnsconf() { scutil --dns | grep -E 'nameserver|domain|search|resolver #' ; }
  probe() { /usr/bin/python3 -I "$PROBE" "$@"; }

  echo "DiscordRoute macOS proof of concept, $(date '+%Y-%m-%d %H:%M'), $(sw_vers -productName) $(sw_vers -productVersion) $(uname -m), $("$SB" version | head -1)"
  local phys dip
  phys="$(iface_of default)"
  dip="$(dig +short A discord.com | grep -E '^[0-9.]+$' | head -1)"
  echo "physical interface: $phys; discord.com resolves to $dip (system resolver)"
  echo

  echo "== before"
  ifconfig -l | tr ' ' '\n' | sort > "$DIR/ifs-before.txt"
  routes > "$DIR/routes-before.txt"
  dnsconf > "$DIR/dns-before.txt"
  local r
  r="$(code https://discord.com/api/v9/gateway)"
  check "line blocks Discord while off" "$([ "$r" = 000 ] && echo 0 || echo 1)" "discord.com HTTP $r (000 = reset)"

  echo "== start sing-box"
  "$SB" run -c "$CFG" -D "$DIR" > "$DIR/sing-box.stdout" 2>&1 &
  sbpid=$!
  for _ in $(seq 1 40); do
    newif="$(ifconfig -l | tr ' ' '\n' | sort | comm -13 "$DIR/ifs-before.txt" - | grep '^utun' | head -1)"
    [ -n "$newif" ] && break
    sleep 0.25
  done
  check "utun created" "$([ -n "$newif" ] && echo 0 || echo 1)" "sing-box pid $sbpid, interface ${newif:-none}"
  if [ -z "$newif" ]; then cat "$DIR/sing-box.stdout"; return 1; fi
  sleep 1

  echo "== while on"
  routes > "$DIR/routes-during.txt"
  dnsconf > "$DIR/dns-during.txt"
  local added removed offutun
  added="$(comm -13 "$DIR/routes-before.txt" "$DIR/routes-during.txt")"
  removed="$(comm -23 "$DIR/routes-before.txt" "$DIR/routes-during.txt")"
  offutun="$(echo "$added" | awk -v i="$newif" 'NF && $4 != i')"
  echo "routes added:"; echo "$added" | sed 's/^/    /'
  check "only routes on $newif were added" "$([ -z "$offutun" ] && echo 0 || echo 1)" "$(echo "$added" | grep -c . | tr -d ' ') added, others: ${offutun:-none}"
  check "no route removed" "$([ -z "$removed" ] && echo 0 || echo 1)" "${removed:-none}"
  check "Discord address goes to the utun" "$([ "$(iface_of "$dip")" = "$newif" ] && echo 0 || echo 1)" "$dip -> $(iface_of "$dip")"
  for other in 8.8.8.8 1.1.1.1 93.184.215.14 162.159.192.1; do
    check "non-Discord $other keeps its interface" "$([ "$(iface_of $other)" = "$phys" ] && echo 0 || echo 1)" "$other -> $(iface_of $other)"
  done
  check "DNS configuration unchanged" "$(diff -q "$DIR/dns-before.txt" "$DIR/dns-during.txt" > /dev/null && echo 0 || echo 1)" "scutil --dns resolvers, nameservers, domains"

  for u in https://discord.com/api/v9/gateway https://gateway.discord.gg/ https://cdn.discordapp.com/ https://updates.discord.com/; do
    r="$(code "$u")"
    check "through the utun: $u" "$([ "$r" != 000 ] && echo 0 || echo 1)" "HTTP $r (any status = TLS completed)"
  done
  r="$(code https://example.com)"
  check "other site still works" "$([ "$r" = 200 ] && echo 0 || echo 1)" "example.com HTTP $r"
  r="$(probe discord.com "$dip")"
  check "routed TLS handshake (M-02)" "$([[ "$r" == ok* ]] && echo 0 || echo 1)" "$r"
  r="$(probe discord.com "$dip" "$phys")"
  check "control: same handshake bound to $phys is reset (M-03)" "$([[ "$r" == reset* ]] && echo 0 || echo 1)" "$r"
  echo "info: curl --interface $phys to discord.com: HTTP $(code --interface "$phys" https://discord.com/api/v9/gateway)"
  local seen
  seen="$(grep -c 'inbound/tun' "$DIR/sing-box.log" 2>/dev/null || true)"
  check "sing-box saw the connections on the TUN" "$([ "${seen:-0}" -gt 0 ] && echo 0 || echo 1)" "${seen:-0} tun log lines"
  ps -o pid=,%cpu=,rss= -p "$sbpid" | awk '{ printf "info: sing-box cpu %s%%, memory %.0f MB\n", $2, $3 / 1024 }'

  echo "== SIGKILL sing-box"
  kill -9 "$sbpid"
  local gone=1
  for _ in $(seq 1 20); do
    if ! ifconfig -l | tr ' ' '\n' | grep -qx "$newif"; then gone=0; break; fi
    sleep 0.25
  done
  sleep 0.5
  check "utun removed with the process (M-07)" "$gone" "$newif"
  routes > "$DIR/routes-after.txt"
  check "routing table back to the state before" "$(diff -q "$DIR/routes-before.txt" "$DIR/routes-after.txt" > /dev/null && echo 0 || echo 1)" "$(diff "$DIR/routes-before.txt" "$DIR/routes-after.txt" | grep -c '^[<>]' | tr -d ' ') differing lines"
  check "Discord address back on $phys" "$([ "$(iface_of "$dip")" = "$phys" ] && echo 0 || echo 1)" "$dip -> $(iface_of "$dip")"
  check "no sing-box left" "$(pgrep -x sing-box > /dev/null && echo 1 || echo 0)" "$(pgrep -x sing-box || echo none)"
  r="$(code https://discord.com/api/v9/gateway)"
  check "Discord blocked again after the kill" "$([ "$r" = 000 ] && echo 0 || echo 1)" "discord.com HTTP $r"

  echo
  echo "RESULT: $pass passed, $fail failed"
  [ "$fail" = 0 ]
}

main 2>&1 | tee "$DIR/result.txt"
status="${PIPESTATUS[0]}"
# Hand the results back to the user who ran sudo (root created them).
if [ -n "${SUDO_USER:-}" ]; then chown -R "$SUDO_USER" "$DIR"; fi
exit "$status"
