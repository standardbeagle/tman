#!/bin/sh
# swap.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/swap.kdl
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
open(out, "w").write(s)' "$model" "$tmp/$name.kdl" "$@" || { echo "swap-unprotected: $name: not built" >&2; failed=1; return; }
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "swap-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "swap-unprotected: $name: fails on $invariant, as it must"
  else
    echo "swap-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# 0.29's waiter starts its pass from its path, whatever is there by now
variant passes-from-the-path a-waiter-can-always-pass \
  '// without the rule that a waiter'"'"'s pass is made by the program the waiter is: here a wide run is stranded' 'action "passFails" {
        requires "path is Bad"
        move from="WaitsOld" to="Stranded"
        move from="WaitsNew" to="Stranded"
        roles "tman"
    }'
# 0.29 writes back the fields it has a name for
variant a-rewrite-drops-what-it-does-not-know a-newer-tmans-field-stays 'move from="Written" to="Rewritten"' 'move from="Written" to="Dropped"'
# 0.29 has one last good config for every version
variant one-kept-config-for-all an-older-waiter-keeps-a-config-it-reads 'move from="OldReads" to="Beside"' 'move from="OldReads" to="Replaced"'
# a pass does not count what the other tman admitted
variant a-pass-counts-its-own-only never-overbooked ' and not (wide is Runs) and (job is Ended or held is Ended)' ''
# a pass does not know the reservation the other wrote
variant a-pass-reads-no-reservation a-reservation-keeps-its-place 'not (wide in (WaitsOld, WaitsNew)) and not (wide is Runs)' 'not (wide is Runs)'
# the installer ends what runs
variant the-swap-stops-runs a-swap-ends-no-run 'move from="Old" to="New"
        move from="Bad" to="New"
        roles "installer"' 'move from="Old" to="New"
        move from="Bad" to="New"
        roles "installer"
        effect machine="Under" from="Runs" to="Killed"'
exit $failed
