#!/bin/sh
# hold-idle.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/hold-idle.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [an invariant to leave out]
variant() {
  name=$1; invariant=$2; old=$3; new=$4; drop=${5:-}
  python3 -c 'import sys; sys.exit(sys.argv[2] not in open(sys.argv[1]).read())' "$model" "$old" || { echo "hold-idle-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out, drop = sys.argv[1:]
s = open(m).read().replace(o, n)
s = "\n".join(l for l in s.split("\n") if not (drop and l.startswith("invariant \"" + drop + "\"")))
open(out, "w").write(s)' "$model" "$old" "$new" "$tmp/$name.kdl" "$drop"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "hold-idle-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "hold-idle-unprotected: $name: fails on $invariant, as it must"
  else
    echo "hold-idle-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the rule before runs were covered: an idle run keeps its cores booked
variant holds-only an-idle-run-keeps-no-cores 'set "share" "0" // protects: an idle run lends its cores' 'set "share" "1"'
variant wakes-uncharged a-working-run-is-charged 'set "share" "1" // protects: a run that works is charged' 'set "share" "0"'
variant unseen-is-idle an-unseen-run-is-charged 'set "share" "1" // protects: nothing seen is not nothing done' 'set "share" "0"'
# idle before anything sampled it: a run asleep in its first minutes would lose its booking
variant idle-when-young an-unseen-run-is-charged 'move from="Young" to="Working"' 'move from="Young" to="Young" { set "share" "0"; }'
# idle at the first reading, with nothing that measured its two hours: a guess
variant idle-unmeasured an-idle-run-was-measured 'move from="Young" to="Working"' 'move from="Young" to="Idle" { set "share" "0"; add "q.charged" "-1"; }'
# what a gap in the samples hid taken for quiet: averaged over hours, minutes of work read as nothing
variant gap-averaged an-idle-run-was-measured 'move from="Unseen" to="Working"
        roles "process"
    }
    action "serverReadingBackQuiet"' 'move from="Unseen" to="Idle" { set "share" "0"; add "q.charged" "-1"; }
        roles "process"
    }
    action "serverReadingBackQuiet"'
# the cores given to work that stays: the run wakes, the queue is over its budget for good, and nobody is admitted
variant service-borrows an-over-budget-queue-drains 'requires "server is Ended and starver is Waiting" // protects: an idle run'"'"'s cores go only to work that ends' 'requires "server in (Idle, Ended) and starver is Waiting"'
# as before: a starving run waits for every admitted run that is no hold or service, an idle server included
variant idle-work-waited-for nobody-waits-for-idle-work-to-end '"server in (Idle, Ended) and borrower is Absent"
        roles "process"
    }
    action "starverWaitsOnIdleWork" environment=#true description="witness: only a rule that waits for idle work to end enables this" {
        move from="Waiting" to="Stuck"
        requires "server is Idle and borrower is Absent and not (server in (Idle, Ended) and borrower is Absent)"' '"server is Ended and borrower is Absent"
        roles "process"
    }
    action "starverWaitsOnIdleWork" environment=#true description="witness: only a rule that waits for idle work to end enables this" {
        move from="Waiting" to="Stuck"
        requires "server is Idle and borrower is Absent and not (server is Ended and borrower is Absent)"'
variant two-past-the-budget one-run-past-the-budget 'requires "server in (Idle, Ended) and starver is Waiting" // protects: one run past the budget at a time' 'requires "server in (Idle, Ended)"'
# a run that wakes is charged in its own line and not in the queue's sum
variant wakes-unsummed the-queue-is-charged-the-sum 'set "share" "1" // protects: a run that works is charged
        add "q.charged" "1"' 'set "share" "1"'
exit $failed
