#!/bin/sh
# max-cpu-hold.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/max-cpu-hold.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# the protected model reaches every action: a protection that holds only because a state is unreachable proves nothing
if out=$(statewalk check "$model" --out "$tmp/out-protected" 2>&1) && printf '%s' "$out" | grep -qF "no reachable state enables"; then
  echo "max-cpu-hold-unprotected: the protected model has an unreachable action:" >&2; printf '%s\n' "$out" >&2; failed=1
fi
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "max-cpu-hold-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out = sys.argv[1:]
open(out, "w").write(open(m).read().replace(o, n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "max-cpu-hold-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "max-cpu-hold-unprotected: $name: fails on $invariant, as it must"
  else
    echo "max-cpu-hold-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# 0.28.2: a limit no quota could hold was culled on, as kill is
variant unheld-culls a-limit-is-never-culled 'requires "tree is Above and hold is Sampled"' 'requires "tree is Above and hold in (Sampled, Unheld)"'
# 0.28.2: the nested run exits 126 and tells its outer run nothing
variant no-hint a-cull-is-named-to-the-outer-run 'requires "hint is Written"
        move from="Culling" to="Culled"' 'move from="Culling" to="Culled"'
# 0.28.3 before review: the outer run took any limit word in its hint file, however stale
variant stale-hint-taken a-later-failure-keeps-its-own-outcome 'requires "hint is Written and step is Nested and (run is Done or run is Culled)"' 'requires "hint is Written and (run is Done or run is Culled)"'
# 0.28.3 before review: only a run ended by its own limit told its outer run; one ended by a word it took passed nothing up
variant no-pass-on a-cull-is-named-at-the-top 'requires "not (outer is Waits) and (outer is ByExit or uphint is Written)"' 'requires "not (outer is Waits)"'
exit $failed
