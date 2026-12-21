#!/bin/sh
# class-ceiling-passes.kdl with each rule put back as the code had it when #113 was reviewed: every variant must fail statewalk check on
# the invariant that rule now keeps. A variant that passes means the model no longer tells the code's rule from the one it replaced.
set -u
here=$(dirname "$0")
model=$here/class-ceiling-passes.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [<old text> <new text>]...: every occurrence of each old text is replaced
variant() {
  name=$1; invariant=$2; shift 2
  python3 - "$model" "$tmp/$name.kdl" "$@" <<'EOF' || { echo "class-ceiling-passes-unprotected: $name: text not found in $model" >&2; failed=1; return; }
import sys
src, out, pairs = sys.argv[1], sys.argv[2], sys.argv[3:]
s = open(src).read()
for old, new in zip(pairs[::2], pairs[1::2]):
    if old not in s:
        sys.stderr.write("not found: " + old + "\n"); sys.exit(1)
    s = s.replace(old, new)
open(out, "w").write(s)
EOF
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "class-ceiling-passes-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "class-ceiling-passes-unprotected: $name: fails on $invariant, as it must"
  else
    echo "class-ceiling-passes-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the drain as it was: a past-B member counted only while it did not fit (have + need(d) > ceiling), so once room came back, y's pass
# admitted its own next member into it before x's pass came
variant cross-queue-drain past-b-member-keeps-its-room \
  'count(Small, Admitted) + count(Small, TookRoom) + 2 + 1 <= 3' \
  'count(Small, Admitted) + count(Small, TookRoom) + 2 <= 3'
# the line as it was: classBlocked held only waiters this pass judged, and q's own pass leaves a joint member to the joint pass unjudged,
# so the joint member stayed in the line n was judged against, its class holding it or not
variant joint-unjudged nonmember-not-held-by-class \
  'requires "q is Room and not (j is Waits and count(Keeper, Admitted) + count(Keeper, Admitted) + count(Reserver, Admitted) + count(Reserver, Admitted) + 2 <= 3)"' \
  'requires "q is Room and not (j is Waits)"' \
  '+ 2 > 3 and count(Keeper, Admitted) + count(Keeper, Admitted) + count(Reserver, Admitted) + count(Reserver, Admitted) + 2 <= 3"' \
  '+ 2 > 3"'
# the holder as it was: stamped over every waiter, before any class was judged
variant held-reserver held-member-holds-no-reservation \
  '+ 2 > 3 and count(Keeper, Admitted) + count(Keeper, Admitted) + count(Joint, Admitted) + count(Joint, Admitted) + 2 <= 3"' \
  '+ 2 > 3"'
# the drain as it was, with no exemption: a past-B member that did not fit held every later member, its admitted parent's child too
variant child-drained child-of-admitted-run-not-drained \
  'count(Parent, Running) + count(Parent, Running) + 2 + 1 > 3 and not (p is Running)' \
  'count(Parent, Running) + count(Parent, Running) + 2 > 3'
# the room kept for a past-B member, without the exemption: the child of an admitted parent is held all the same
variant child-reserved child-of-admitted-run-not-drained \
  'count(Parent, Running) + count(Parent, Running) + 2 + 1 > 3 and not (p is Running)' \
  'count(Parent, Running) + count(Parent, Running) + 2 + 1 > 3'
exit $failed
