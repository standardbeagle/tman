#!/bin/sh
# yielding.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# without it.
set -u
here=$(dirname "$0")
model=$here/yielding.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "yielding-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "yielding-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "yielding-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "yielding-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the cores of a yielding run are in use for everybody
variant counts-as-any no-wait-for-cores-that-only-yielding-runs-use 'tour in (Yields, Crowd)" bound' 'tour is Crowd" bound' 'tour is Plain" bound' 'tour in (Plain, Yields)" bound'
# a starved one goes on counting for nothing: it may never run again
variant starved-for-good what-does-not-yield-is-not-passed-over 'tour in (Yields, Crowd)" bound' 'tour in (Yields, Crowd, Starved)" bound'
# the priority alone, or the label alone, is enough
variant no-label what-does-not-yield-is-not-passed-over 'tour in (Yields, Crowd)" bound' 'tour in (Yields, Crowd, Plain)" bound'
# only the cores are looked at
variant memory-ignored no-start-without-its-memory 'work in (Absent, Ended) and tour in (Yields, Crowd)" bound' 'work in (Absent, Ended, OnMemory) and tour in (Yields, Crowd)" bound'
# what yields counts for nothing, so what does not is not looked at either
variant cores-ignored no-start-on-cores-others-use 'work in (Absent, Ended) and tour in (Yields, Crowd)" bound' 'work in (Absent, Ended, OnCores) and tour in (Yields, Crowd)" bound'
# whoever arrives later passes the head
variant all-pass only-what-takes-nothing-passes-the-head 'asks is Yielding and tour is Absent and front is Absent" bound' 'asks in (Yielding, Ordinary) and tour is Absent and front is Absent" bound'
# one that yields passes the head whatever memory it takes
variant memory-taken only-what-takes-nothing-passes-the-head 'asks is Yielding and tour is Absent and front is Absent" bound' 'asks in (Yielding, Large) and tour is Absent and front is Absent" bound'
# yielding runs are started for as long as they do little
variant no-bound yielding-runs-have-a-bound 'asks is Yielding and tour is Absent and front is Absent" bound' 'asks is Yielding and tour in (Absent, Crowd) and front is Absent" bound'
# the line is kept clear of cores for the head, whoever would use them
variant kept-clear what-takes-nothing-is-not-held-back 'asks is Ordinary and front is Absent" bound' 'asks in (Ordinary, Yielding) and front is Absent" bound'
# the line is kept clear for a yielding run too, as for any that reserved it or waited long enough
variant front-keeps-room what-yields-keeps-no-room 'asks is Yielding and front is Waits" bound' 'asks in (Yielding, Ordinary) and front is Waits" bound'
# a yielding run keeps no place before another
variant front-keeps-nothing what-yields-keeps-its-place-among-its-own 'asks is Ordinary and front is Waits" bound' 'asks in (Ordinary, Yielding) and front is Waits" bound'
exit $failed
