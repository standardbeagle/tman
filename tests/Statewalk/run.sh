#!/bin/bash
# Model-based state tests for tman's run lifecycle: statewalk checks each model in tests/Statewalk/models,
# generates its scenarios (every transition, every pair, every refusal) and drives the tman built from
# this checkout through them, comparing what `tman list --json` / `tman queue --json` show with the model
# after every step.
#
#   tests/Statewalk/run.sh [--tlc] [model...]      (default: every model; output in .statewalk/)
#
# Needs dotnet and statewalk (a private .NET tool, see tests/Statewalk/README.md); without statewalk it
# says so and exits 4, never a pass or a fail. --tlc also model-checks each model with TLC, in a container
# (--rm, --network none, labelled with the tman run), so it needs docker.
#
# Isolation: the driver gives every scenario a fresh TMAN_HOME under a temp directory, with
# TMAN_HOST_LOAD=off and no inherited TMAN_RUN_ID; nothing here reads or writes ~/.tman.
# Exit: 0 every model passed (not-checked scenarios included), 1 a failure, 3 a driver or tool fault,
# 4 not run.
set -uo pipefail
here=$(cd "$(dirname "$0")" && pwd); repo=$(cd "$here/../.." && pwd)
tlc=0; models=()
for a in "$@"; do case "$a" in --tlc) tlc=1 ;; -h|--help) sed -n '2,16p' "$0"; exit 0 ;; *) models+=("$a") ;; esac; done
[ ${#models[@]} -gt 0 ] || models=(run also-queue hold singleton deadline)

sw=${STATEWALK:-$(command -v statewalk || true)}
[ -n "$sw" ] || { echo "not run: statewalk is not installed (see tests/Statewalk/README.md)"; exit 4; }
command -v dotnet >/dev/null || { echo "not run: dotnet is not installed"; exit 4; }
case "$(uname -s)" in Linux|Darwin) ;; *) echo "not run: the driver needs a POSIX shell and mkfifo"; exit 4 ;; esac

out=$repo/.statewalk; rm -rf "$out"; mkdir -p "$out"
echo "statewalk: building tman and the driver"
dotnet build "$repo/tman.csproj" -c Release -o "$out/tman" -v q --nologo >"$out/build-tman.log" 2>&1 \
  || { tail -20 "$out/build-tman.log"; echo "not run: tman did not build"; exit 4; }
dotnet build "$here/Tman.Statewalk.Driver" -c Release -o "$out/driver" -v q --nologo >"$out/build-driver.log" 2>&1 \
  || { tail -20 "$out/build-driver.log"; echo "not run: the driver did not build"; exit 4; }
export TMAN_BIN=$out/tman/tman
"$TMAN_BIN" --version

status=0
worse() { [ "$1" -gt "$status" ] && [ "$1" -ne 4 ] && status=$1; return 0; }
for m in "${models[@]}"; do
  model=$here/models/$m.kdl; dir=$out/$m; mkdir -p "$dir"
  [ -f "$model" ] || { echo "statewalk: no model $model"; status=2; continue; }
  "$sw" check "$model" --out "$dir/model" >"$dir/check.txt" 2>&1; rc=$?; worse $rc
  echo "== $m: check: $(grep -m1 'reachable states,' "$dir/check.txt") (exit $rc)"
  if [ $tlc = 1 ]; then
    # The container is labelled with the tman run it belongs to, so outside one this enters one.
    if [ -n "${TMAN_RUN_ID:-}" ]; then "$sw" tlc "$model" --out "$dir/model" --json >"$dir/tlc.json" 2>"$dir/tlc.txt"
    else tman run --name "statewalk-tlc-$m" --no-queue -- "$sw" tlc "$model" --out "$dir/model" --json >"$dir/tlc.json" 2>"$dir/tlc.txt"; fi
    rc=$?; worse $rc
    echo "   tlc: $(python3 -c "import json,sys; d=json.load(open('$dir/tlc.json')); print('completed' if d.get('completed') else 'NOT completed', d.get('distinctStates'), 'distinct,', d.get('statesGenerated'), 'generated,', len(d.get('findings') or []), 'findings')" 2>/dev/null || tail -3 "$dir/tlc.txt") (exit $rc)"
  fi
  "$sw" gen "$model" --out "$dir/features" >"$dir/gen.txt" 2>&1 || { worse 2; cat "$dir/gen.txt"; continue; }
  # No --refusals: refusals.feature already tries every forbidden attempt once per reachable world, and
  # probing after every step lets one refusal that disagrees end every scenario that reaches its state,
  # hiding the transitions and pairs behind it.
  "$sw" run "$model" "$dir/features" --driver "dotnet $out/driver/Tman.Statewalk.Driver.dll" --adapter cli \
    --deadline 60 --junit "$dir/junit.xml" --coverage "$dir/coverage.json" \
    >"$dir/run.txt" 2>"$dir/driver.log"; rc=$?; worse $rc
  echo "   run: $(grep -E '^[0-9]+ scenarios' "$dir/run.txt" | tail -1) (exit $rc)"
  grep -E '^(FAILED|ERROR)' "$dir/run.txt" | head -5 | sed 's/^/     /'
done
echo "statewalk: results in $out (exit $status)"
exit $status
