#!/bin/sh
# race-hold-end.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/race-hold-end.kdl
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
open(out, "w").write(s)' "$model" "$tmp/$name.kdl" "$@" || { echo "race-hold-end-unprotected: $name: not built" >&2; failed=1; return; }
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "race-hold-end-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "race-hold-end-unprotected: $name: fails on $invariant, as it must"
  else
    echo "race-hold-end-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the release takes no lock: it ends the hold under a transfer that has read it, whose save brings the hold back
variant release-without-the-lock a-released-hold-is-over \
  'requires "not (t1 is Holding) and h1 in (Held, Moved)"' 'requires "h1 in (Held, Moved)"' \
  'state "Released" terminal=#true' 'state "Released"' \
  'effect instance="h1" from="Held" to="Moved"' 'effect instance="h1" from="Held" to="Moved"
        effect instance="h1" from="Released" to="Moved"
        add "pg.booked" "0"'
# the release saves the copy it read when it found the hold: a transfer since then is undone in the ended record
variant release-saves-its-copy a-transfer-is-not-undone \
  'effect instance="h1" from="Moved" to="MovedReleased"' 'effect instance="h1" from="Moved" to="Released"'
exit $failed
