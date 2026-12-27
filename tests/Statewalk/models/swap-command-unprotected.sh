#!/bin/sh
# swap-command.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/swap-command.kdl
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
open(out, "w").write(s)' "$model" "$tmp/$name.kdl" "$@" || { echo "swap-command-unprotected: $name: not built" >&2; failed=1; return; }
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "swap-command-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "swap-command-unprotected: $name: fails on $invariant, as it must"
  else
    echo "swap-command-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# a new program stays without being asked
variant stays-unchecked what-stays-was-checked 'requires "newWindows is Good"' 'requires "newWindows in (Good, Faulty)"'
# the side that failed is put back, the other is not
variant one-side-put-back undone-on-every-side 'move from="BothIn" to="Undone"
        roles "installer"
        effect instance="linux" from="New" to="Old"' 'move from="BothIn" to="Undone"
        roles "installer"'
# nobody asks whether the versions can be mixed
variant mixes-unasked versions-that-clash-never-meet 'requires "versions is Mix or (versions is Clash and work is Ended)"' 'requires "versions in (Mix, Clash)"'
exit $failed
