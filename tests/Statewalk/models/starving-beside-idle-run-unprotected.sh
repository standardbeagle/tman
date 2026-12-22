#!/bin/sh
# starving-beside-idle-run.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# without it.
set -u
here=$(dirname "$0")
model=$here/starving-beside-idle-run.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "starving-beside-idle-run-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "starving-beside-idle-run-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "starving-beside-idle-run-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "starving-beside-idle-run-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
starts='"kind is Ends and fin is Ended and srv in (Idle, IdleAgain) and ahead in (Nobody, KeptOut, RunEnded)'
# before 0.28.7: a starving run waits for every admitted run that is no hold or service, an idle server included
variant idle-run-waited-for 'deadlock|NoDeadlock' 'fin is Ended and srv in (Idle, IdleAgain)' 'fin is Ended and not (srv in (Idle, Working, IdleAgain))'
# an earlier hold or service that the server's booking keeps out holds its place against the run the rule would start
variant kept-out-waiter-ahead 'deadlock|NoDeadlock' "$starts" '"kind is Ends and fin is Ended and srv in (Idle, IdleAgain) and ahead in (Nobody, RunEnded)' \
  'state "KeptOut" terminal=#true' 'state "KeptOut"'
variant two-past-the-budget one-run-past-the-budget "$starts" '"kind is Ends and fin is Ended and srv in (Idle, IdleAgain) and ahead in (Nobody, KeptOut, RunRuns, RunEnded)'
# started whatever its memory: two hung 6 GB tests in an 8 GB queue
variant memory-not-asked memory-is-never-lent "$starts" '"kind in (Ends, TooLarge) and fin is Ended and srv in (Idle, IdleAgain) and ahead in (Nobody, KeptOut, RunEnded)'
variant slots-not-asked a-slot-is-never-lent "$starts" '"kind in (Ends, NeedsSlot) and fin is Ended and srv in (Idle, IdleAgain) and ahead in (Nobody, KeptOut, RunEnded)'
# a service started so leaves the queue over its budget for good once the server works again
variant services-too nothing-that-stays-starts-past-the-budget "$starts" '"kind in (Ends, Stays) and fin is Ended and srv in (Idle, IdleAgain) and ahead in (Nobody, KeptOut, RunEnded)'
# the idle server projected to end at its age again, by the bookings or by the measured room: every run with a history ends sooner, one after another
variant idle-end-projected no-later-run-delays-the-waiter '"kind in (TooLarge, NeedsSlot, Stays) and ahead in' '"kind in (Ends, TooLarge, NeedsSlot, Stays) and ahead in'
variant idle-end-projected-by-the-measured-room no-later-run-delays-the-waiter 'room is Short and kind in (TooLarge, NeedsSlot)' 'room is Short and kind in (Ends, TooLarge, NeedsSlot)'
# no end projected for a waiter that does need the idle server gone: nothing passes it, for as long as it waits
variant slot-holders-end-unknown 'deadlock|NoDeadlock' '"kind in (TooLarge, NeedsSlot, Stays) and ahead in' '"kind in (TooLarge, Stays) and ahead in'
variant memory-holders-end-unknown 'deadlock|NoDeadlock' '"kind in (TooLarge, NeedsSlot, Stays) and ahead in' '"kind in (NeedsSlot, Stays) and ahead in'
# a hold or service waiter taken to start once the idle server ends
variant kept-out-keeps-its-place 'deadlock|NoDeadlock' 'w in (Started, Ended, GivenBack) or kind is Stays' 'w in (Started, Ended, GivenBack)'
exit $failed
