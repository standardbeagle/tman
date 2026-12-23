#!/bin/sh
# idle-takes.kdl with each protection taken out: every variant must fail statewalk check on what that protection exists for. A variant that
# passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/idle-takes.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "idle-takes-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "idle-takes-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "idle-takes-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "idle-takes-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
none='VIOLATION invariant '
# home starts a run while the offer stands
variant offered-run-started "${none}booked-on-one-machine" 'move from="Waits" to="Started"' 'move from="Waits" to="Started"
        move from="Offered" to="Started"'
# the offer ends while the taker still holds room
variant offer-lapses-first "${none}booked-on-one-machine" '        requires "booking in (None, NotNeeded)"
' ''
# a request that was delayed is taken after the offer has ended
variant late-request "${none}booked-on-one-machine" 'home is Offered and big in' 'big in'
# the taker starts the run before home has written the hand-over
variant started-before-the-hand-over "${none}runs-once" \
  '        requires "home is Moved"
' '' 'requires "booking in (None, NotNeeded)"' 'requires "not (booking in (Booked, BookedBehind))"'
# taken beside a reservation without asking when it ends
variant reservation-not-asked "${none}a-taken-run-never-delays-a-reservation" ' and length is Short"' '"'
variant pinned-run-offered "${none}a-pinned-run-stays" 'pin is Free and ' ''
# placed again at the end of the line
variant age-lost "${none}age-kept" 'set "home.age" "1"' 'set "home.age" "0"'
# the hub goes away after the hand-over and the booking lapses: nothing knows the run
variant no-ledger 'deadlock|NoDeadlock' 'move from="Away" to="Watches"' 'move from="Asks" to="Watches"'
# the hub goes away and the offer stands for good: home never starts the run (its request reaches the taker once, not again and again, or
# booking and lapsing for ever would hide the standstill)
variant offer-never-lapses 'deadlock|NoDeadlock' 'requires "booking in (None, NotNeeded)"' 'requires "booking is NotNeeded"' \
  'home is Offered and big' 'home is Offered and hub is Asks and big'
exit $failed
