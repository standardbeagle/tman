#!/bin/sh
# core-target.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for
# (an invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one
# without it.
set -u
here=$(dirname "$0")
model=$here/core-target.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "core-target-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "core-target-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "core-target-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "core-target-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the last word of a watcher that is gone still counts: nobody could say that it is too much
variant old-word past-the-cores-only-by-a-target-that-counts 'target is Raised and watch is Watching" bound' 'target is Raised and watch in (Watching, Gone)" bound'
# a target over the cores lets everything in, however little it is over them
variant no-upper-limit past-the-cores-only-by-a-target-that-counts 'target is Raised and watch is Watching" bound' 'target in (Step, Raised) and watch is Watching" bound'
# a low target is not looked at
variant low-ignored a-low-target-keeps-the-room 'watch in (Watching, Older) and not (target is Low)"' 'watch in (Watching, Older)"'
# the setting opens whatever an older watcher shut
variant memory-opened nothing-starts-while-memory-is-short 'setting is On and gate is Switching"' 'setting is On and gate in (Switching, Memory)"'
# what switching shut holds nobody back, whatever the setting says
variant setting-ignored switching-holds-where-the-setting-is-off 'setting is On and gate is Switching"' 'gate is Switching"'
# the target holds for a start by the bookings too: a low one that does not rise keeps the last waiter out for good
variant low-for-good 'deadlock|NoDeadlock' 'target is Low" bound=#true // by the bookings' 'target is Low and load is Busy" bound=#true // by the bookings'
# with too few runs to judge by, the target stays where it was: over the cores nobody could say that it is too much
variant raised-unjudged 'deadlock|NoDeadlock' 'requires "watch is Watching" bound=#true // whoever runs' 'requires "watch is Watching and work is Runs" bound=#true // whoever runs'
# the oldest run makes the rules: everybody obeys the gate it shut
variant older-rules 'deadlock|NoDeadlock' 'setting is On and gate is Switching"' 'setting is Off and gate is Switching and gate is Open"' \
  'gate is Open or gate is Switching and setting is On) and not' 'gate is Open) and not'
exit $failed
