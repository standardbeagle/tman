#!/bin/sh
# The core limit of a run in a hold, on a real machine with a systemd user manager: hold-cores-real.sh <tman binary>. In a tman home of its own a
# hold books 1 core (limit: 2) and a run in it burns 4 for 95 seconds. The machine's figure is written here, not measured, so nothing has to be
# overloaded: free, then short, then free again. Prints the cores the run used in each stretch and fails when they are not as they must be.
set -u
tman=$1; TMAN_HOME=$(mktemp -d); export TMAN_HOME
unset TMAN_RUN_ID TMAN_LABELS TMAN_MEM_SCOPE TMAN_CPU_LIMIT
printf 'queue "default" { cores 4; mem "2g" }\nscheduler { hold-cores "%s" }\n' "${2:-on}" > "$TMAN_HOME/tman.kdl"
say() { # <threads per cpu>
  printf '{"atUtc":"%s","reading":{"reclaimedPerSec":0,"queuePerCpu":%s}}' "$(date -u +%FT%T.%NZ)" "$1" > "$TMAN_HOME/p.tmp" && mv "$TMAN_HOME/p.tmp" "$TMAN_HOME/pressure.json"; }
hold=$("$tman" hold --cores 1 --mem 64m --pid $$ --running --wait | tail -n 1)
[ -n "$hold" ] || { echo "no hold"; exit 1; }
TMAN_RUN_ID=$hold "$tman" run -- sh -c 'for i in 1 2 3 4; do timeout 95 sh -c "while :; do :; done" & done; wait' > "$TMAN_HOME/out" 2>&1 &
run=$!
used() { # the CPU seconds the run's scope has used so far; its pid is in the run's own record
  pid=$(python3 -c 'import glob, json, sys
for f in glob.glob(sys.argv[1] + "/runs/*.json"):
    d = {k.lower(): v for k, v in json.load(open(f)).items()}
    if d.get("parentid") and d.get("pid"): print(d["pid"])' "$TMAN_HOME" | head -n 1)
  d=/sys/fs/cgroup$(cut -d: -f3 "/proc/$pid/cgroup" 2>/dev/null)
  case $d in */tman-*.scope) awk '/^usage_usec/{print $2/1e6}' "$d/cpu.stat" ;; esac; }
stretch() { # <name> <threads per cpu> <seconds> <least> <most>
  i=0; while [ $i -lt 14 ]; do say "$2"; sleep 0.5; i=$((i + 1)); done   # the run looks every 5 s
  a=$(used); i=0; while [ $i -lt $(($3 * 2)) ]; do say "$2"; sleep 0.5; i=$((i + 1)); done; b=$(used)
  awk -v n="$1" -v a="${a:-x}" -v b="${b:-x}" -v s="$3" -v l="$4" -v m="$5" 'BEGIN { if (a == "x" || b == "x") { print n ": no scope found"; exit 1 }
    c = (b - a) / s; ok = c >= l && c <= m; printf "%s: %.2f cores %s\n", n, c, ok ? "ok" : "NOT within " l " to " m; exit !ok }' || bad=1; }
bad=0
stretch "cores free" 0.5 8 2.5 4.6
stretch "cores short" 2 8 1.2 2.3
stretch "low queue within the first minute" 0.5 8 1.2 2.3
i=0; while [ $i -lt 60 ]; do say 0.5; sleep 0.5; i=$((i + 1)); done
stretch "free again" 0.5 5 2.5 4.6
wait $run; echo "exit $?"; grep "^tman:" "$TMAN_HOME/out"
"$tman" release "$hold" > /dev/null; exit $bad
