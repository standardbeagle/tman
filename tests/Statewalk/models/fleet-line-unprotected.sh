#!/bin/sh
# fleet-line.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/fleet-line.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "fleet-line-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "fleet-line-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "fleet-line-unprotected: $name: fails on $invariant, as it must"
  else
    echo "fleet-line-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the gift is not looked at when the machine starts it: a gift that was withdrawn still starts it
variant started-without-a-gift runs-only-where-it-was-given \
  'move from="GivenA" to="Waits" {
            effect machine="Ticket" from="ForA" to="None"' \
  'move from="GivenA" to="RunsA" {
            effect machine="Ticket" from="ForA" to="None"'
# back in line while the machine still holds the gift: the next machine gets it as well
variant given-while-another-has-it in-one-line \
  'move from="GivenB" to="Waits" {
            effect machine="Ticket" from="ForB" to="None"' \
  'move from="GivenB" to="Waits" {
            effect machine="Ticket" from="ForB" to="ForB"'
# the owner does not leave the hub's line before it joins a machine's own
variant in-two-lines in-one-line \
  'requires "hub is Away and not (hub is Away) and ticket is None"' \
  'requires "hub is Away and ticket is None"'
# the hub comes back without what it had given
variant hub-forgets one-machine-has-it \
  '(r is GivenA or r is RunsA) and not (ticket is ForA)' \
  '(r is GivenA or r is RunsA)'
# a large run past its time, and nothing is kept for it: small runs take the machine for ever
variant nothing-kept a-kept-machine-is-kept \
  'move from="Waits" to="Overdue" {
            effect machine="Keep" from="Nothing" to="KeepsA"' \
  'move from="Waits" to="Overdue" {
            effect machine="Keep" from="Nothing" to="Nothing"'
# a machine is drained for every large run at once, and nothing runs anywhere
variant every-machine-drained one-machine-is-kept-at-most \
  'requires "b is Overdue and not (keep is KeepsA)"' \
  'requires "b is Overdue"'
# the kept machine is not given back when the large run starts: small runs are kept off it for ever (a livelock, which check does not see as a deadlock)
variant kept-for-ever kept-only-while-it-is-waited-for \
  'effect machine="RoomA" from="Free" to="Large"
            effect machine="Keep" from="KeepsA" to="Nothing"' \
  'effect machine="RoomA" from="Free" to="Large"'
# the same when it starts on the other machine
variant kept-for-one-that-left kept-only-while-it-is-waited-for \
  'effect machine="RoomB" from="Free" to="Large"
            effect machine="Keep" from="KeepsA" to="Nothing"' \
  'effect machine="RoomB" from="Free" to="Large"'
exit $failed
