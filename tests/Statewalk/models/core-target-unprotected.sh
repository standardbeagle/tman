#!/bin/sh
# core-target.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# without it.
set -u
here=$(dirname "$0")
model=$here/core-target.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "core-target-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "core-target-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "core-target-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "core-target-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# a run that holds a counted slot, or that others wait for, stands still
variant waited-for nobody-waits-for-a-run-that-stands-still 'load is Over and waitedFor is Nobody' 'load is Over'
# it takes a slot while it stands still
variant takes-a-slot-still nobody-waits-for-a-run-that-stands-still 'background in (Runs, Light, WasStill)"' 'background in (Runs, Light, Still, WasStill)"'
# the gate of before: nothing at all starts while the machine is overloaded, however long that lasts
variant shut-for-short 'deadlock|NoDeadlock' 'load is Over" // never shut' 'load is Over and target is Raised" // never shut'
# no lowest target: load that is not tman's keeps a large run out for good
variant no-lowest-target 'deadlock|NoDeadlock' 'requires "background is Ended"' 'requires "background is Ended and load in (Calm, Full)"'
# a run that stands still goes on only once the machine is calm
variant still-for-good 'deadlock|NoDeadlock' 'move from="Still" to="WasStill"' 'requires "load is Calm and watcher is Watching"; move from="Still" to="WasStill"'
# with too few runs to judge by, the target stays where it was: over the cores nobody could say that it is too much
variant raised-unjudged 'deadlock|NoDeadlock' 'requires "watcher in (Dead, Older) or verdict is NoneForLong"' 'requires "watcher in (Dead, Older)"'
# the oldest run makes the rules: it keeps the watch, and everybody obeys the gate it shut
variant older-rules 'deadlock|NoDeadlock' 'load in (Calm, Full) and target in (AtCores, Raised)' 'gate is Open and load in (Calm, Full) and target in (AtCores, Raised)' \
  'requires "background is Ended"' 'requires "background is Ended and gate is Open"' 'move from="Older" to="Again"' 'requires "gate is Open"; move from="Older" to="Again"'
exit $failed
