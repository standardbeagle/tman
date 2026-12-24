#!/bin/sh
# start-now-limit.kdl with its protection taken out: every variant must fail statewalk check on what that protection exists for (an
# invariant, or a deadlock: a wait that never ends). A variant that passes means the model no longer tells the rule from the one before it.
set -u
here=$(dirname "$0")
model=$here/start-now-limit.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "start-now-limit-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "start-now-limit-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "start-now-limit-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "start-now-limit-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
over='only-the-user-starts-over-a-protected-waiter'
delays='(p is Waits and room is ForOne and block is Ends and (kind is Plain or kind is ClaimsWork))'
# 0.28: start-now passes everyone, whoever asks (beagle-ab 2026-12-24: 1b587275, 68dabffb)
variant no-limit "$over" 'requires "(who is User) and' 'requires "(who is Unset or not (who is Unset)) and'
# the caller's own words taken for the user's
variant reason-overrides "$over" 'requires "(who is User) and' 'requires "(who is User or why is Given) and'
# a terminal or an agent that says it is the user or the window
variant claimed-user "$over" 'requires "(who is User) and' 'requires "(who is User or who is ClaimsUser) and'
# the id of an admitted run taken at the caller's word: any run passes by setting TMAN_RUN_ID
variant claimed-work 'claimed-work-passes-nobody' '(kind is Plain or kind is ClaimsWork)' '(kind is Plain)'
# judged when it is asked for, not at the pass that starts it: a waiter protected in between is passed
variant judged-only-when-asked "$over" \
  'not (why is Unset)"' "not (why is Unset) and (who is User or not $delays)\"" \
  'requires "(who is User) and' 'requires "(who is Unset or not (who is Unset)) and'
# the work of an admitted run refused as any other: the protected waiter waits for that run, which waits for its work
variant own-work-refused 'deadlock|NoDeadlock' 'block is Ends and (kind is Plain or kind is ClaimsWork))' 'block is Ends and not (kind is Older))'
# refused behind a waiter nothing will start: it serves nobody
variant refused-for-a-dead-waiter 'no-refusal-that-serves-nobody' 'room is ForOne and block is Ends and (kind is Plain or kind is ClaimsWork))' 'room is ForOne and (kind is Plain or kind is ClaimsWork))'
# refused though it fits beside the protected waiter: the machine idles for nothing
variant refused-though-it-fits-beside 'no-refusal-that-serves-nobody' 'p is Waits and room is ForOne and block is Ends and (kind is Plain or kind is ClaimsWork))' 'p is Waits and block is Ends and (kind is Plain or kind is ClaimsWork))'
exit $failed
