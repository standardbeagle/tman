#!/bin/sh
# starving-beside-holds.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# before it.
set -u
here=$(dirname "$0")
model=$here/starving-beside-holds.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "starving-beside-holds-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "starving-beside-holds-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "starving-beside-holds-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "starving-beside-holds-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
in_line='and (w is Started or w is GivenBack or budget is OverForGood or budget is Under)'
in_line_old='and (w is Started or w is GivenBack or wk is Exclusive or (budget is Under and peer is Idle))'
# an admitted run's own work kept in line behind the waiter, as any later hold: the waiter waits for the admitted CI hold to end, which
# waits for its job's hold, which waits for the waiter (review of #115 finding 1, the same in #117)
variant owners-work-in-line 'deadlock|NoDeadlock' \
  'requires "fw is Queued"' "requires \"fw is Queued $in_line\"" \
  'requires "pw is Queued"' "requires \"pw is Queued $in_line\"" \
  'requires "cw is Queued"' "requires \"cw is Queued $in_line\""
# 0.28.2 as first written (#117 at f0618d6): no exemption while the peer is busy, so the peer's CI job's hold here waits for the waiter,
# which waits for the peer (review finding 8)
variant peer-busy-keeps-the-place 'deadlock|NoDeadlock' \
  'requires "pw is Queued"' "requires \"pw is Queued and (w is Started or w is GivenBack or (budget is Under and peer is Idle))\"" \
  '(kind1 is Small and budget is Under)' '(kind1 is Small and budget is Under and peer is Idle)' \
  '(kind2 is Small and budget is Under)' '(kind2 is Small and budget is Under and peer is Idle)'
# a waiter nothing can ever start (past the budget for good) still kept its place: holds that fit waited for its queue timeout (finding 9)
variant waits-on-a-dead-waiter 'no-hold-waits-on-a-waiter-that-never-starts' \
  'budget is OverForGood or (kind' '(kind'
# an exclusive waiter exempt whatever the budget: a hold on the measured room past it holds the exclusive run back (finding 10)
variant exclusive-always-exempt 'no-later-hold-delays-the-waiter' \
  'w is GivenBack or budget is OverForGood or (kind' 'w is GivenBack or wk is Exclusive or budget is OverForGood or (kind'
# #117 as reviewed (f0618d6): all of the above at once
variant pr117-as-reviewed 'deadlock|NoDeadlock|no-later-hold-delays-the-waiter|no-hold-waits-on-a-waiter-that-never-starts' \
  'requires "fw is Queued"' "requires \"fw is Queued $in_line_old\"" \
  'requires "pw is Queued"' "requires \"pw is Queued $in_line_old\"" \
  'requires "cw is Queued"' "requires \"cw is Queued $in_line_old\"" \
  'w is GivenBack or budget is OverForGood or (kind1 is Small and budget is Under)' 'w is GivenBack or wk is Exclusive or (kind1 is Small and budget is Under and peer is Idle)' \
  'w is GivenBack or budget is OverForGood or (kind2 is Small and budget is Under)' 'w is GivenBack or wk is Exclusive or (kind2 is Small and budget is Under and peer is Idle)'
# any TMAN_RUN_ID taken as an admitted run's work, whether or not it names one: a hold under a stale one passes the waiter it holds back
variant any-run-id-skips-the-line 'no-later-hold-delays-the-waiter' \
  'or kind1 is BigShort)' 'or kind1 is BigShort or kind1 is StaleLong)' \
  'or kind2 is BigShort)' 'or kind2 is BigShort or kind2 is StaleLong)'
# before 0.28.2 a hold kept no place behind any starving finite or exclusive run, whatever held it back
variant always-exempt 'no-later-hold-delays-the-waiter' \
  'w is GivenBack or budget is OverForGood or (kind' 'w is GivenBack or not (wk is Unset) or budget is OverForGood or (kind'
exit $failed
