#!/usr/bin/env bash
# Measures what queued `tman run`s cost the host while they wait behind a hold: their RSS, threads, and the
# CPU they and the processes they start spent, with a run store of $N finished records and a churn of queue
# events, for each base commit's whole tree and for this tree. Each base is built from `git archive <base>`,
# so the comparison covers every file a change touched, not one file swapped in place, and nothing outside
# the temp dir is touched. Linux only (/proc).
# Usage: scripts/measure-queued-rss.sh <base-sha> [<base-sha> ...]
#   N (4000) records, W (6) waiters, WAIT (75) seconds of waiting, CHURN (2) seconds between queue events.
#   STORE_TGZ: a tarball of a real store's runs/ (e.g. build3's) instead of N synthetic records.
#   The first base is the one whose tman writes the store: finished records in runs/, as a tman from
#   before the archive leaves them. Every other tree is measured on that store after a dozen commands
#   (`tman list`), which is what the archive's sweeps have moved by then.
set -u
[ $# -ge 1 ] || { echo "usage: $0 <base-sha> [<base-sha> ...]" >&2; exit 2; }
N=${N:-4000} W=${W:-6} WAIT=${WAIT:-75} CHURN=${CHURN:-2}
here=$(cd "$(dirname "$0")/.." && pwd)
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
# a tman this script starts must be a top-level run, not a child of whatever tman runs the script: under
# fleet-run this script is itself a tman run, and a nested run skips the queue
unset TMAN_RUN_ID TMAN_LABELS CLAUDE_CODE_SESSION_ID DOTNET_PROCESSOR_COUNT
hz=$(getconf CLK_TCK)

build() { # <src dir> <out dir>
  ( cd "$1" && dotnet publish tman.csproj -c Release -r linux-x64 -o "$2" -p:DebugType=none -nologo -v q ) \
    >"$out/build.log" 2>&1 || { tail -30 "$out/build.log"; exit 1; }
}
i=0
for b in "$@"; do
  mkdir -p "$out/src$i"
  git -C "$here" archive "$b" | tar -x -C "$out/src$i" || { echo "cannot read $b"; exit 1; }
  build "$out/src$i" "$out/base$i"
  i=$((i + 1))
done
build "$here" "$out/new"

# cpu <pid> -> "utime+stime cutime+cstime" in seconds: the process's own, and its reaped children's
cpu() { awk -v hz="$hz" '{ sub(/^.*\) /, ""); printf "%.2f %.2f", ($12+$13)/hz, ($14+$15)/hz }' "/proc/$1/stat"; }

measure() { # <tman binary dir> <label> [migrated]
  local bin=$1/tman home; home=$(mktemp -d -p "$out")
  # a runner's own load must not decide who waits: every waiter must wait on the hold, and the seed run start
  export TMAN_HOME=$home TMAN_HOST_LOAD=off
  printf 'queue "default" {\n    cores 1\n    mem "1g"\n}\n' > "$home/tman.kdl"
  # the seed, as the first base writes it: a finished record in runs/
  "$out/base0/tman" run --no-queue -- true >/dev/null 2>&1
  local seed; seed=$(ls "$home/runs"/*.json | head -1)
  local id; id=$(basename "$seed" .json)
  if [ -n "${STORE_TGZ:-}" ]; then
    # only the copy's finished records are kept, so nothing here can reap or kill a process whose pid the
    # copy names (it may be live on this host)
    tar xzf "$STORE_TGZ" -C "$home" runs
    python3 - "$home/runs" <<'PY'
import glob, json, os, sys
for f in glob.glob(os.path.join(sys.argv[1], "*.json")):
    try: state = json.load(open(f)).get("State")
    except Exception: state = None
    if state in (None, 0, 8): os.remove(f)
for f in glob.glob(os.path.join(sys.argv[1], "*.kill")) + glob.glob(os.path.join(sys.argv[1], "*.lock")): os.remove(f)
PY
  else
    for i in $(seq 1 "$N"); do n=$(printf '%s%06d' "${id:0:10}" "$i"); sed "s/$id/$n/g" "$seed" > "$home/runs/$n.json"; done
  fi
  # the store as it stands some commands after an upgrade: every sweep of an archiving tman moves a batch
  if [ "${3:-}" = migrated ]; then for i in $(seq 1 12); do "$bin" list >/dev/null 2>&1; done; fi
  # the hold books the queue's whole budget, so every waiter waits for the length of the measurement
  "$bin" hold --queue default --cores 1 --mem 1g >/dev/null 2>&1 & local hold=$!
  sleep 2
  local pids=()
  rm -f "$out"/w*.err
  # each its own name: unnamed runs of one command share a bucket of max-parallel 2, and the rest would
  # wait for a bucket slot instead of in the queue — the first run of this script measured exactly that
  for i in $(seq 1 "$W"); do "$bin" run --name "lq-w$i" --queue default --cores 1 --mem 512m -- true >/dev/null 2>"$out/w$i.err" & pids+=($!); done
  sleep 2
  local start; start=$(for p in "${pids[@]}"; do cpu "$p"; echo; done)
  # churn: a hold of running work is admitted at once and released, two queue events every CHURN seconds,
  # as a busy runner's line sees admissions and releases while its waiters cannot move
  ( for i in $(seq 1 $((WAIT / CHURN))); do
      sleep 30 & s=$!
      hid=$("$bin" hold --queue default --running --cores 0.1 --mem 1m --pid "$s" --wait 2>/dev/null)
      [ -n "$hid" ] && "$bin" release "$hid" >/dev/null 2>&1
      kill "$s" 2>/dev/null; sleep "$CHURN"
    done ) & local churn=$!
  sleep "$WAIT"
  local rss=0 thr=0 own=0 kids=0 c=0 j=0 max=0
  local before; mapfile -t before <<<"$start"
  for p in "${pids[@]}"; do
    local r t; r=$(awk '/^VmRSS/{print $2}' "/proc/$p/status" 2>/dev/null); t=$(awk '/^Threads/{print $2}' "/proc/$p/status" 2>/dev/null)
    if [ -n "$r" ]; then
      read -r o k <<<"$(cpu "$p")"; read -r o0 k0 <<<"${before[$j]}"
      rss=$((rss + r)); thr=$((thr + t)); c=$((c + 1)); [ "$r" -gt "$max" ] && max=$r
      own=$(awk -v a="$own" -v b="$o" -v z="$o0" 'BEGIN{print a + b - z}')
      kids=$(awk -v a="$kids" -v b="$k" -v z="$k0" 'BEGIN{print a + b - z}')
    fi
    j=$((j + 1))
  done
  [ "$c" -gt 0 ] || echo "$2: no waiter was still queued; the measurement is void" >&2
  local inq; inq=$(grep -l "queued for 'default'" "$out"/w*.err 2>/dev/null | wc -l)
  [ "$inq" -eq "$W" ] || echo "$2: only $inq of $W waiters said they were queued for 'default'; the measurement is void" >&2
  local done_n=0; [ -d "$home/runs/done" ] && done_n=$(ls "$home/runs/done"/*.json 2>/dev/null | wc -l)
  echo "$2: $c waiting runs, live dir $(ls "$home/runs"/*.json | wc -l) records, archive $done_n;" \
       "mean RSS $((rss / (c > 0 ? c : 1) / 1024)) MB, max $((max / 1024)) MB, mean threads $((thr / (c > 0 ? c : 1)));" \
       "CPU over ${WAIT}s, all waiters: own ${own}s, passes they started ${kids}s"
  kill $churn "${pids[@]}" $hold 2>/dev/null; wait 2>/dev/null
  grep -h '^tman:' "$out"/w1.err | sort | uniq -c | sed 's/^/    w1 said: /' | head -8
}
measure "$out/base0" "before ($1)"
i=1
for b in "${@:2}"; do measure "$out/base$i" "$b, store migrated" migrated; i=$((i + 1)); done
measure "$out/new" "this tree ($(git -C "$here" rev-parse --short HEAD)+tree), first start on the old store"
measure "$out/new" "this tree ($(git -C "$here" rev-parse --short HEAD)+tree), store migrated" migrated
