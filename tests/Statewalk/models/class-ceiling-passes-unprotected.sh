#!/bin/sh
# class-ceiling-passes.kdl, class-ceiling-children.kdl and class-ceiling-config.kdl, each rule put back as the code had it before the reviews of #113: every
# variant must fail statewalk check on the invariant (or the deadlock) that rule now keeps out. And first, each protected model must
# pass with every action reachable: an action no reachable state enables is a guard that contradicts itself, and a model whose bad
# states nothing can reach proves nothing (the second review found all four of the first version's invariants vacuous so).
set -u
here=$(dirname "$0")
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
for m in class-ceiling-passes class-ceiling-children class-ceiling-config; do
  if ! out=$(statewalk check "$here/$m.kdl" --out "$tmp/out-$m" 2>&1); then
    echo "class-ceiling-passes-unprotected: $m: the protected model fails check:" >&2; printf '%s\n' "$out" >&2; failed=1
  elif printf '%s' "$out" | grep -q 'no reachable state enables'; then
    echo "class-ceiling-passes-unprotected: $m: an action no reachable state enables (a guard that cannot hold):" >&2
    printf '%s\n' "$out" | grep 'no reachable state enables' >&2; failed=1
  else
    echo "class-ceiling-passes-unprotected: $m: passes, every action reachable"
  fi
done
# <model> <name> <what it must break: an invariant's name, or "deadlock"> <old text> <new text> [<old text> <new text>]...
variant() {
  m=$1; name=$2; invariant=$3; shift 3
  if ! python3 - "$here/$m.kdl" "$tmp/$name.kdl" "$@" <<'EOF'
import sys
src, out, pairs = sys.argv[1], sys.argv[2], sys.argv[3:]
s = open(src).read()
for old, new in zip(pairs[::2], pairs[1::2]):
    if old not in s:
        sys.stderr.write("not found: " + old + "\n"); sys.exit(1)
    s = s.replace(old, new)
open(out, "w").write(s)
EOF
  then echo "class-ceiling-passes-unprotected: $name: text not found in $m.kdl" >&2; failed=1; return; fi
  if [ "$invariant" = deadlock ]; then want="VIOLATION deadlock"; else want="VIOLATION invariant $invariant"; fi
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "class-ceiling-passes-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$want"; then
    echo "class-ceiling-passes-unprotected: $name: fails on $invariant, as it must"
  else
    echo "class-ceiling-passes-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the drain as it was: a past-B member counted only while it did not fit (have + need(d) > ceiling), so once room came back, y's pass
# admitted its own next member into it before x's pass came
variant class-ceiling-passes cross-queue-drain owed-member-fits \
  'count(Small, Admitted) + 2 + 1 > 3' \
  'count(Small, Admitted) + 2 > 3'
# the line as it was: classBlocked held only waiters this pass judged, and q's own pass leaves a joint member to the joint pass unjudged,
# so the joint member stayed in the line n was judged against, its class holding it or not
variant class-ceiling-passes joint-unjudged nonmember-not-held-by-class \
  'requires "q is Room and not (j is Waits and count(Keeper, Admitted) + count(Keeper, Admitted) + count(Reserver, Admitted) + count(Reserver, Admitted) + 2 <= 3)"' \
  'requires "q is Room and not (j is Waits)"' \
  'requires "q is Room and j is Waits and count(Keeper, Admitted) + count(Keeper, Admitted) + count(Reserver, Admitted) + count(Reserver, Admitted) + 2 <= 3"' \
  'requires "q is Room and j is Waits"'
# the holder as it was: stamped over every waiter, before any class was judged
variant class-ceiling-passes held-reserver held-member-holds-no-reservation \
  'requires "not (n is ToldBehind) and count(Keeper, Admitted) + count(Keeper, Admitted) + count(Joint, Admitted) + count(Joint, Admitted) + 2 <= 3"
        move from="Waits" to="Stamped"' \
  'requires "not (n is ToldBehind)"
        move from="Waits" to="Stamped"'
# a hold's job's run, not known as the hold's work: held for the past-B member as any member is (the first review's drain, and the
# room kept for it since), it waits on h, h on p's room, p on it
variant class-ceiling-children job-run-drained deadlock \
  'requires "p is Running or (' \
  'requires "('
# a nested run of need 0 under members over the ceiling by growth: held by the ceiling check (have + 0 > ceiling), as it was
variant class-ceiling-children zero-need-held deadlock \
  'requires "need is Zero or ' \
  'requires "'
# a limit in two files as it was: applied from neither
variant class-ceiling-config limit-dropped declared-limit-applies \
  'move from="Stale" to="Strictest"' \
  'move from="Stale" to="NoCeiling"'
exit $failed
