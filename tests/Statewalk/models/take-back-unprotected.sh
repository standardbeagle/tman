#!/bin/sh
# take-back.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/take-back.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "take-back-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "take-back-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "take-back-unprotected: $name: fails on $invariant, as it must"
  else
    echo "take-back-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# nobody else may start by measured room while a run is frozen
variant room-of-a-frozen-run nobody-starts-over-a-frozen-run \
  'mem is Enough and not (r is Frozen) and r is Frozen' \
  'mem is Enough and r is Frozen'
# a run frozen past its 5 minutes that nobody stops lies there for ever
variant frozen-for-ever deadlock \
  'action "stoppedFrozen" description="after 5 minutes at the latest" {' \
  'action "stoppedFrozen" description="after 5 minutes at the latest" {
        requires "not (r is Frozen)"'
# a stop that clears the notes: the work is done again
variant stop-clears-notes proved-stays \
  'effect machine="Slot" from="Held" to="Free"
            effect machine="Booking" from="Raised" to="RaisedTwice"' \
  'effect machine="Notes" from="Some" to="None"
            effect machine="Booking" from="Raised" to="RaisedTwice"'
# the lost machine comes back and does not ask whether another has its run
variant back-without-asking one-has-the-run \
  'requires "r is Gone"
        move from="Down" to="Up" {' \
  'requires "r is Gone or r is Moved"
        move from="Down" to="Up" {
            effect machine="Run" from="Moved" to="Waits"'
# another machine takes the run and does not say so here
variant taken-in-silence one-has-the-run \
  'effect machine="Run" from="Back" to="Moved"' \
  'effect machine="Notes" from="Some" to="Some"'
# frozen with a database in hand
variant slot-not-looked-at no-slot-is-kept-by-a-run-that-does-nothing \
  'requires "not (slot is Held) and slot is Held"' \
  'requires "slot is Held"'
# stopped because the floor is shut, though no job waits on memory
variant stopped-on-a-forecast stopped-only-when-short \
  'requires "not (mem is Near) and mem is Near"' \
  'requires "mem is Near"'
# the same run is chosen again and again
variant always-the-same not-stopped-for-ever \
  'mem is Short and not (book is RaisedTwice) and book is RaisedTwice' \
  'mem is Short and book is RaisedTwice'
# back in line with the booking that was wrong
variant same-booking booked-larger-after-a-stop \
  'effect machine="Booking" from="Predicted" to="Raised"' \
  'effect machine="Booking" from="Raised" to="Raised"'
# promised for its size, and asked before a run that could give way too
variant promised-first promised-is-asked-last \
  'mem is Short and not (size is Promised and o is Runs) and size is Promised and o is Runs' \
  'mem is Short and size is Promised and o is Runs'
# promised for its size, and asked every time
variant promised-every-time promised-is-asked-once \
  'mem is Short and not (size is PromisedAndAsked) and size is PromisedAndAsked' \
  'mem is Short and size is PromisedAndAsked'
# the stop takes the promise away: it waits like a run that never had one
variant stop-breaks-the-promise promise-stays \
  'effect machine="Slot" from="Held" to="Free"
            effect machine="Booking" from="Raised" to="RaisedTwice"' \
  'effect machine="Slot" from="Held" to="Free"
            effect machine="Promise" from="Given" to="None"
            effect machine="Booking" from="Raised" to="RaisedTwice"'
exit $failed
