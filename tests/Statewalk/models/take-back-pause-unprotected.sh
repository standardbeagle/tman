#!/bin/sh
# take-back-pause.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/take-back-pause.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  python3 -c 'import sys; sys.exit(sys.argv[2] not in open(sys.argv[1]).read())' "$model" "$old" || { echo "take-back-pause-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "take-back-pause-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "take-back-pause-unprotected: $name: fails on $invariant, as it must"
  else
    echo "take-back-pause-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# held first, marked after: a watcher that dies in between leaves a run nobody knows to be held
variant held-first held-is-marked \
  'move from="Looks" to="Marked" {
            effect machine="Mark" from="None" to="Set"' \
  'move from="Looks" to="Marked" {
            effect machine="Kernel" from="Free" to="Held"'
# the hold is not looked at again
variant not-looked-at-again no-lock-is-left-held \
  'requires "run is Runs and lock is Free"' \
  'requires "run is Runs"'
# nor whether the run is still there
variant ended-meanwhile an-ended-run-is-not-held \
  'move from="Checks" to="Looks" {
            effect machine="Kernel" from="Held" to="Free"
            effect machine="Mark" from="Set" to="None"
        }
        roles "watcher"
    }
    action "leavesItHeld"' \
  'move from="Checks" to="Looks"
        roles "watcher"
    }
    action "leavesItHeld"'
# whoever runs it, it is held
variant older-tman-held somebody-can-end-it \
  'time is Within and knows is New' \
  'time is Within'
# the sweep kills the tree and looks no further
variant swept-while-held an-ended-run-is-not-held \
  'move from="Runs" to="Ended" {
            effect machine="Kernel" from="Held" to="Free"' \
  'move from="Runs" to="Ended" {'
# the watcher alone ends a pause, and it died. The run's own tman lives on in this one, or its death would be the way out
whole=$model
model=$tmp/lives-on.kdl
python3 -c 'import sys; s=open(sys.argv[1]).read(); t="action \"ownTmanDies\" environment=#true {\n        requires \"run is Runs\""; assert s.count(t)==1; open(sys.argv[2],"w").write(s.replace(t,t.replace("is Runs","is Ended")))' "$whole" "$model"
if ! statewalk check "$model" --out "$tmp/out-lives-on" >/dev/null 2>&1; then
  echo "take-back-pause-unprotected: lives-on: must pass with every rule in place" >&2; failed=1
fi
variant nobody-else-ends-it deadlock \
  'requires "own is Up and knows is New and mark is Set and time is Over"' \
  'requires "own is Up and own is Gone"'
exit $failed
