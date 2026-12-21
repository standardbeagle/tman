#!/bin/sh
# cpu-cap.kdl with each protection of CPU-capped admission taken out: every variant must fail statewalk check on the invariant that
# protection exists for. A variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/cpu-cap.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old guard> <new guard>, the guard text taken from admitCapped's requires
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "cpu-cap-unprotected: $name: guard not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n,1))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "cpu-cap-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "cpu-cap-unprotected: $name: fails on $invariant, as it must"
  else
    echo "cpu-cap-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
guard='requires "cores is Some and mem is Fits and (not (h is Waits) or (a is Runs and (fit is Beside or len is Short)))"'
variant unstretched no-admission-keeps-a-draining-head-out "$guard" \
  'requires "cores is Some and mem is Fits and (not (h is Waits) or (a is Runs and (fit is Beside or len is Short or len is FullSpeed)))"'
variant past-the-head no-admission-keeps-a-draining-head-out "$guard" 'requires "cores is Some and mem is Fits"'
variant no-floor never-at-a-sliver "$guard" \
  'requires "(cores is Some or cores is Sliver) and mem is Fits and (not (h is Waits) or (a is Runs and (fit is Beside or len is Short)))"'
variant not-only-cores capped-only-for-cores "$guard" \
  'requires "(cores is Some or cores is Plenty) and mem is Fits and (not (h is Waits) or (a is Runs and (fit is Beside or len is Short)))"'
variant memory-cut memory-in-full "$guard" \
  'requires "cores is Some and (not (h is Waits) or (a is Runs and (fit is Beside or len is Short)))"'
variant admits-past-a-capped-blocker blocker-uncapped-first \
  'requires "a is Ended and not (w is Capped and h is Waits and fit is InTheWay and g is Held)"' 'requires "a is Ended"'
exit $failed
