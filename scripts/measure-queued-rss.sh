#!/usr/bin/env bash
# Measures the RSS of queued `tman run`s waiting behind a hold, with a run store of $N finished
# records, for the base commit's whole tree and for this tree. Usage: measure-queued-rss.sh <base-sha>
# The base is built from `git archive <base>`, so the comparison covers every file the change touched
# (the store layer and its callers), not one file swapped in place.
set -u
base=$1 N=${N:-4000} W=${W:-6} WAIT=${WAIT:-75}
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
build() { (cd "$1" && dotnet publish tman.csproj -c Release -r linux-x64 -o "$2" -p:DebugType=none -nologo -v q) >"$out/build.log" 2>&1 || { tail -20 "$out/build.log"; exit 1; }; }
mkdir -p "$out/base-src"; git archive "$base" | tar -x -C "$out/base-src"
build "$PWD" "$out/new"
build "$out/base-src" "$out/old"
measure() {
  local bin=$1/tman home; home=$(mktemp -d); export TMAN_HOME=$home TMAN_HOST_LOAD=off   # outside load must not hold the seed run
  unset TMAN_RUN_ID   # under fleet-run this script is itself a tman run; a nested run skips the queue
  printf 'queue "default" {\n    cores 1\n    mem "1g"\n}\n' > "$home/tman.kdl"
  # the seed, as the base tman writes it: a finished record in runs/ (the new tman would archive it)
  "$out/old/tman" run -- true >/dev/null 2>&1
  local seed; seed=$(ls "$home/runs"/*.json | head -1)
  local id; id=$(basename "$seed" .json)
  if [ -n "${STORE_TGZ:-}" ]; then
    # a copy of a real store's runs/ (STORE_TGZ, e.g. build3's): only its finished records are kept, so
    # nothing here can reap or kill a process whose pid the copy names (it may be live on this host)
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
    # N finished records as an older tman leaves them, in the live directory: the new tman migrates them
    for i in $(seq 1 "$N"); do n=$(printf '%s%06d' "${id:0:10}" "$i"); sed "s/$id/$n/g" "$seed" > "$home/runs/$n.json"; done
  fi
  # warm: the store as it stands some commands after an upgrade (MIGRATED=1): every sweep moves a batch
  if [ "${3:-}" = migrated ]; then for i in $(seq 1 12); do "$bin" list >/dev/null 2>&1; done; fi
  "$bin" hold --queue default --cores 1 --mem 1g >/dev/null 2>&1 & local hold=$!
  sleep 2
  local pids=()
  for i in $(seq 1 "$W"); do "$bin" run --queue default --cores 1 --mem 512m -- true >/dev/null 2>&1 & pids+=($!); done
  # churn: a record written every 2s wakes every waiter, as a busy runner's line does
  ( for i in $(seq 1 $((WAIT/2))); do timeout 20 "$bin" run -- true >/dev/null 2>&1; sleep 2; done ) & local churn=$!
  sleep "$WAIT"
  local tot=0 c=0 max=0
  for p in "${pids[@]}"; do r=$(awk '/VmRSS/{print $2}' /proc/$p/status 2>/dev/null); [ -n "$r" ] && { tot=$((tot+r)); c=$((c+1)); [ "$r" -gt "$max" ] && max=$r; }; done
  [ "$c" -gt 0 ] || { echo "$2: no waiter was still queued; the measurement is void" >&2; }
  local done_n=0; [ -d "$home/runs/done" ] && done_n=$(ls "$home/runs/done"/*.json 2>/dev/null | wc -l)
  echo "$2: $c waiting runs, live dir $(ls "$home/runs"/*.json | wc -l) records, archive $done_n, mean RSS $((tot/(c>0?c:1)/1024)) MB, max $((max/1024)) MB"
  kill $churn "${pids[@]}" $hold 2>/dev/null; wait 2>/dev/null; rm -rf "$home"
}
measure "$out/old" "before ($base)"
measure "$out/new" "after, first start on the old store (migration under way)"
measure "$out/new" "after, store migrated" migrated
