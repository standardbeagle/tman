#!/bin/sh
# hold-starvation-bound.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# before it.
set -u
here=$(dirname "$0")
model=$here/hold-starvation-bound.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "hold-starvation-bound-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "hold-starvation-bound-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "hold-starvation-bound-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "hold-starvation-bound-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the hold an admitted job's step took kept in line like any later hold with no prediction: the waiting hold waits for the admitted CI
# hold, which waits for its job's step, which waits for the waiting hold (review of #115, finding 1: tman hold never nested)
variant owners-work-in-line 'deadlock|NoDeadlock' \
  'requires "cw is Queued"' 'requires "cw is Queued and (h is Young or h is Started or h is GivenBack or fit is Never or outside is Heavy)"'
# a waiting hold that can never fit kept its place: later holds that fit waited for its queue timeout (finding 2, INV-D3)
variant never-fits-keeps-its-place 'no-hold-waits-where-passing-delays-nothing' \
  'h is GivenBack or fit is Never or' 'h is GivenBack or'
# outside load not counted against it (#115 at 921b94b): a hold only outside load keeps out kept its place, and later holds that fit
# waited behind it (final review, finding 1)
variant outside-not-counted 'no-hold-waits-where-passing-delays-nothing' \
  'h is GivenBack or fit is Never or outside is Heavy or' 'h is GivenBack or fit is Never or'
# only ending first passed it: a hold that fits beside its projected start was kept (finding 3)
variant beside-lost 'no-hold-waits-where-passing-delays-nothing' \
  'kind1 is Short or kind1 is Beside or' 'kind1 is Short or' \
  'kind2 is Short or kind2 is Beside or' 'kind2 is Short or'
# before 0.28.3 a later hold passed a waiting hold past backfill-until unless it was predicted to end after it could start: null passed
variant null-passes 'no-later-hold-delays-the-waiting-hold' \
  'kind1 is Short or kind1 is Beside or' 'kind1 is Short or kind1 is Beside or kind1 is Unknown or' \
  'kind2 is Short or kind2 is Beside or' 'kind2 is Short or kind2 is Beside or kind2 is Unknown or'
# #115 as reviewed (54667e1): the step's hold in line, no exclusion for a hold that never fits, ends-first only
variant pr115-as-reviewed 'deadlock|NoDeadlock|no-hold-waits-where-passing-delays-nothing' \
  'requires "cw is Queued"' 'requires "cw is Queued and (h is Young or h is Started or h is GivenBack)"' \
  'h is GivenBack or fit is Never or outside is Heavy or kind1 is Short or kind1 is Beside or' 'h is GivenBack or kind1 is Short or' \
  'h is GivenBack or fit is Never or outside is Heavy or kind2 is Short or kind2 is Beside or' 'h is GivenBack or kind2 is Short or'
exit $failed
