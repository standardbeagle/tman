#!/bin/sh
# take-back-ask.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/take-back-ask.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "take-back-ask-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "take-back-ask-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "take-back-ask-unprotected: $name: fails on $invariant, as it must"
  else
    echo "take-back-ask-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# only the watcher gives the room back: one that died, or an older one, leaves the run without it for ever
variant only-the-watcher-gives-back deadlock \
  'requires "wait is Late"' \
  'requires "wait is Late and watch is Here"'
# its tman judges the run by its output while it was asked to do nothing
variant waiting-is-a-stall not-ended-for-doing-as-asked \
  'requires "not (r is Asked) and r is Asked"' \
  'requires "r is Asked"'
# the same run is asked as soon as it has its room again, and never comes to anything
variant no-rest not-asked-again-at-once \
  'mem is Short and watch is Here and not (rest is Resting) and rest is Resting' \
  'mem is Short and watch is Here and rest is Resting'
# it is charged what it uses now, which is nothing, and a waiter starts into the room it was just given back
variant room-not-kept nobody-passes-the-run-that-gave-way \
  'not (kept is Kept) and kept is Kept' \
  'kept is Kept'
exit $failed
