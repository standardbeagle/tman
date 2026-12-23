#!/bin/sh
# machine-memory.kdl with each protection taken out: every variant must fail statewalk check on what that protection exists for. A variant that
# passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/machine-memory.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "machine-memory-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "machine-memory-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "machine-memory-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "machine-memory-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
over='VIOLATION invariant the-machine-is-never-overbooked'
# before 0.28.8: Windows' work judged without what the VM's has booked, and the reverse
variant windows-counts-only-itself "$over" \
  'not (big is Runs) and (first is Ended or (first is Runs and not (b in (Runs, RunsBeside)) and not (user in (Holds, Stays))))' 'not (big is Runs)'
variant the-vm-counts-only-itself "$over" \
  'not (big is Runs) and not (a is Runs and first in (Runs, Grown)) and not (first is Grown and user' 'not (first is Grown and user'
# two passes decide at the same moment and both save
variant no-lock "$over" 'not (a is Judged or big is Judged or b is Judged) and ' ''
# Windows judges by a reading sent before WSL's last admission
variant old-reading "$over" 'not (b in (RunsUnread, BesideUnread)) and ' ''
# a run past its booking counted with its booking
variant booking-not-use "$over" '(first is Runs and not (b in' '(first in (Runs, Grown) and not (b in'
# the account alone, without what is free now
variant no-live-figure 'VIOLATION invariant a-start-fits-what-is-free' \
  ' and not (user in (Holds, Stays))' '' ' and not (first is Grown and user in (Holds, Stays))' ''
# later work on the other surface takes each freed piece
variant room-not-kept 'VIOLATION invariant later-work-leaves-the-room-kept-for-an-earlier-waiter' ' and (not (big is Waits) or user in (Holds, Stays))' ''
# room kept for a waiter only the user's own programs keep out
variant room-kept-for-good 'deadlock|NoDeadlock' '(not (big is Waits) or user in (Holds, Stays))' 'not (big is Waits)'
# each surface leaves room for the other's waiter, whichever came first
variant each-waits-for-the-other 'deadlock|NoDeadlock' \
  'and not (a is Waits) and not (a is Runs)' 'and not (a is Waits) and not (b is Waits) and not (a is Runs)'
exit $failed
