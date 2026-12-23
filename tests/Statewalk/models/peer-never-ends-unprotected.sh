#!/bin/sh
# peer-never-ends.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# without it.
set -u
here=$(dirname "$0")
model=$here/peer-never-ends.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "peer-never-ends-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "peer-never-ends-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "peer-never-ends-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "peer-never-ends-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before: a container's hold there made the other surface busy, for good
variant container-waited-for 'deadlock|NoDeadlock' 'stay in (Nothing, Stands) and own is Ended' 'stay is Nothing and own is Ended'
# every hold there taken for one that never ends, a CI job's too: 4 cores beside 4 on a machine with 6 to give (beagle-ab2, 2026-12-13)
variant job-taken-for-a-container past-the-cores-only-alone 'own is Ended and job in (Nothing, Ended) and ahead in' 'own is Ended and not (job is Unset) and ahead in'
# the memory cut to the budget like the cores
variant memory-cut-to-the-budget memory-that-stays-held-is-never-passed '(mem is Fits or mem is TooMuch and stay is Nothing)' 'mem in (Fits, TooMuch)'
# alone on the machine, and into the room kept for an earlier waiter
variant kept-room-not-asked an-earlier-waiter-keeps-its-room 'ahead in (Nobody, Ended) and not (later' 'ahead in (Nobody, Waits, Ended) and not (later'
# room kept for a run that nothing can start: later work waits for it for good
variant room-kept-for-nothing 'deadlock|NoDeadlock' '(big in (Ended, GivenUp) or big is Waits and mem is TooMuch and stay is Stands)' 'big in (Ended, GivenUp)'
# and none kept for one that can: later work goes past it
variant no-room-kept later-work-leaves-the-runs-room '(big in (Ended, GivenUp) or big is Waits and mem is TooMuch and stay is Stands)' 'big in (Waits, Ended, GivenUp)'
exit $failed
