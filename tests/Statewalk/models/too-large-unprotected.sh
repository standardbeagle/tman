#!/bin/sh
# too-large.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# without it.
set -u
here=$(dirname "$0")
model=$here/too-large.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "too-large-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "too-large-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "too-large-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "too-large-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before: nothing refuses it, and it waits for ever beside an idle machine
variant hold-waits-for-ever 'deadlock|NoDeadlock' 'need is TooLarge and kind is Hold and size in (Known, KnownAgain)' 'need is TooLarge and kind is Hold and size in (Known, KnownAgain) and others is Busy and others is Gone'
# judged by what is free now: a hold that only has to wait is refused
variant refused-for-what-is-taken-now only-what-can-never-fit-is-refused 'need is TooLarge and kind is Hold and size in (Known, KnownAgain)' '(need is TooLarge or others is Busy) and kind is Hold and size in (Known, KnownAgain)'
# judged with a guess for the VM's size
variant refused-on-a-guess only-what-can-never-fit-is-refused 'need is TooLarge and kind is Hold and size in (Known, KnownAgain)' 'need is TooLarge and kind is Hold'
# judged with the last size WSL reported, however old
variant refused-on-an-old-size only-what-can-never-fit-is-refused 'need is TooLarge and kind is Hold and size in (Known, KnownAgain)' 'need is TooLarge and kind is Hold and size in (Known, KnownAgain, Old)'
# work that is already there refused, and a run refused that could start smaller
variant running-hold-refused a-running-hold-and-a-run-are-never-refused 'need is TooLarge and kind is Hold and size in (Known, KnownAgain)' 'need is TooLarge and kind in (Hold, RunningHold) and size in (Known, KnownAgain)'
variant run-refused a-running-hold-and-a-run-are-never-refused 'need is TooLarge and kind is Hold and size in (Known, KnownAgain)' 'need is TooLarge and kind in (Hold, Run) and size in (Known, KnownAgain)'
# a run that joined before the size was known is not cut: it waits for ever
variant run-not-cut 'deadlock|NoDeadlock' 'need is TooLarge and kind is Run and size in (Known, KnownAgain)' 'need is TooLarge and kind is Run and size in (Known, KnownAgain) and others is Busy and others is Gone'
# started alone past the machine instead
variant started-past-the-machine a-hold-never-starts-past-the-machine 'need is Possible and others is Gone' 'need in (Possible, TooLarge) and others is Gone'
exit $failed
