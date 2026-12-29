#!/bin/sh
# race-hold-detach.kdl with the protection taken out must fail statewalk check on the invariant it exists for. A variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/race-hold-detach.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>, the last two repeated for a variant of several changes
variant() {
  name=$1; invariant=$2; shift 2
  python3 -c '
import sys
model, out, *pairs = sys.argv[1:]
s = open(model).read()
for old, new in zip(pairs[::2], pairs[1::2]):
    if old not in s: sys.exit("text not found in the model: " + old)
    s = s.replace(old, new)
open(out, "w").write(s)' "$model" "$tmp/$name.kdl" "$@" || { echo "race-hold-detach-unprotected: $name: not built" >&2; failed=1; return; }
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "race-hold-detach-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "race-hold-detach-unprotected: $name: fails on $invariant, as it must"
  else
    echo "race-hold-detach-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the release goes on with the copy it read: it finds no process to kill, a live owner, and reports the hold released
variant release-does-not-look-again a-released-hold-is-over \
  'move from="Admitted" to="Released"' 'move from="Admitted" to="Held"' \
  'effect instance="r1" from="Waiting" to="Done"
        add "pg.booked" "-1"' 'effect instance="r1" from="Waiting" to="Done"'
# the hold does not look for a stop once it has saved itself detached
variant stop-is-lost a-stopped-hold-is-over \
  'effect instance="h1" from="Admitted" to="Stopped"
        add "pg.booked" "-1"' 'effect instance="h1" from="Admitted" to="Held"'
exit $failed
