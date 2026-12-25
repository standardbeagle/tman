#!/bin/sh
# max-mem-cull.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/max-mem-cull.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# the protected model reaches every action: a protection that holds only because a state is unreachable proves nothing
if out=$(statewalk check "$model" --out "$tmp/out-protected" 2>&1) && printf '%s' "$out" | grep -qF "no reachable state enables"; then
  echo "max-mem-cull-unprotected: the protected model has an unreachable action:" >&2; printf '%s\n' "$out" >&2; failed=1
fi
# <name> <invariant it must break> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; invariant=$2; shift 2
  python3 -c '
import sys
model, out, *pairs = sys.argv[1:]
text = open(model).read()
for old, new in zip(pairs[::2], pairs[1::2], strict=True):
    if old not in text: sys.exit(f"text not found in {model}: {old}")
    text = text.replace(old, new)
open(out, "w").write(text)' "$model" "$tmp/$name.kdl" "$@" || { echo "max-mem-cull-unprotected: $name: not made" >&2; failed=1; return; }
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "max-mem-cull-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "max-mem-cull-unprotected: $name: fails on $invariant, as it must"
  else
    echo "max-mem-cull-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# 0.29.0: the sum alone ended the run, wherever it was, at the first look
variant sum-culls on-linux-only-memory-held-ends-a-run 'requires "place is Kernel and memory is Above"' 'requires "place is Kernel and (memory is Above or child in (Starting, Forked))"'
# one look at the shares: a child still in its parent's address space has the parent's share too
variant one-look-at-shares on-linux-only-memory-held-ends-a-run 'requires "place is Shares and look is Due and' 'requires "place is Shares and'
# the sum taken for the shares, at every look: a forked child counts twice for as long as it lives
variant sum-for-shares on-linux-only-memory-held-ends-a-run \
  '(place is Shares and (memory is Above or child is Starting))' '(place is Shares and (memory is Above or child in (Starting, Forked)))' \
  'not (place is Sum and child is Forked)' 'not (place in (Shares, Sum) and child is Forked)' \
  'requires "place is Shares and look is Due and (memory is Above or child is Starting)"' 'requires "place is Shares and look is Due and (memory is Above or child in (Starting, Forked))"'
# one look at the sum, elsewhere: any start of a program can end the run
variant one-look-at-the-sum a-start-never-ends-a-run 'requires "place is Sum and look is Due and' 'requires "place is Sum and'
exit $failed
