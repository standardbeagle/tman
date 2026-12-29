#!/bin/sh
# measured-start.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/measured-start.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "measured-start-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "measured-start-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "measured-start-unprotected: $name: fails on $invariant, as it must"
  else
    echo "measured-start-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the room this side measures decides alone, as it did where the machine's account only watches
variant blind no-start-into-the-users-memory \
  'requires "machine in (Both, One)" // protects: free on the machine, and known' 'requires "run is Waits"'
# no figure from the other surface is taken for room
variant unread-is-free not-known-is-not-free \
  'requires "machine in (Both, One)" // protects: free on the machine, and known' 'requires "not (machine is Short)"'
# a waiting job keeps no place against a start by the measured room
variant no-place-for-the-job a-waiting-job-starts-no-later \
  'requires "room is HoldsBoth" // protects: this side holds both' 'requires "run is Waits"'
# whether the job starts no later is asked of this side's room alone
variant place-by-this-side-alone a-waiting-job-starts-no-later \
  'requires "machine is Both" // protects: the machine holds both' 'requires "machine in (Both, One)"'
exit $failed
