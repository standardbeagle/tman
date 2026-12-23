#!/bin/sh
# recent-peak.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# without it.
set -u
here=$(dirname "$0")
model=$here/recent-peak.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "recent-peak-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "recent-peak-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "recent-peak-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "recent-peak-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before: the cores busy this moment (build1, 2026-12-23)
variant quiet-moment a-quiet-moment-is-not-room 'suite in (Quiet, Ended) and gate is Open' 'suite in (Gap, Quiet, Ended) and gate is Open'
# before: a gate that only records was not asked
variant measured-while-slowed no-start-past-the-cores-while-slowed 'suite in (Quiet, Ended) and gate is Open' 'suite in (Quiet, Ended)'
variant starving-while-slowed no-start-past-the-cores-while-slowed 'small in (Waits, Ended) and gate is Open and' 'small in (Waits, Ended) and'
# before: no limit on how far past the cores
variant any-excess at-most-a-quarter-past 'gate is Open and excess is Quarter"' 'gate is Open and excess in (Quarter, Beyond)"'
variant hold-takes-the-rest a-later-hold-leaves-the-quarter 'not (starved is Starving) and not' 'not'
# no longest wait: a machine that stays slowed, or holds that stay, keep the waiter out for good
variant no-longest-wait-slowed 'deadlock|NoDeadlock' 'small in (Waits, Ended)" // the starvation rule after' 'small in (Waits, Ended) and gate is Open" // the starvation rule after'
variant no-longest-wait-excess 'deadlock|NoDeadlock' 'small in (Waits, Ended)" // the starvation rule after' 'small in (Waits, Ended) and excess is Quarter" // the starvation rule after'
exit $failed
