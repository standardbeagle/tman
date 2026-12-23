#!/bin/sh
# small-vm-reserve.kdl with each protection taken out: every variant must fail statewalk check on what that protection exists for. A variant that
# passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/small-vm-reserve.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <what it must fail on: an extended regex> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; expect=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "small-vm-reserve-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "small-vm-reserve-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qE "$expect"; then
    echo "small-vm-reserve-unprotected: $name: fails on $(printf '%s' "$out" | grep -oE "$expect" | head -1), as it must"
  else
    echo "small-vm-reserve-unprotected: $name: failed, but not on $expect:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before the fix: half the machine's reserve covers the user's programs in a VM that is smaller than the reserve
variant covered-in-a-small-vm 'VIOLATION invariant the-vm-holds-what-it-admits' 'vm is Large or (vm is Small and not (user in (Holds, Stays)))' 'not (vm is Unset)'
# the user's programs charged in full in every VM: work waits for good beside programs the reserve is there for
variant charged-in-a-large-vm 'deadlock|NoDeadlock' 'vm is Large or (vm is Small and not (user in (Holds, Stays)))' 'not (vm is Unset) and not (user in (Holds, Stays))'
exit $failed
