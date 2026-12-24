#!/bin/sh
# peak-projection.kdl with its protection taken out: the variant must fail statewalk check on the invariant the protection exists for. One that
# passes means the model no longer tells the rule from the one without it.
set -u
here=$(dirname "$0")
model=$here/peak-projection.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
# before: the peak counted for as long as the suite ran, so in a quiet moment too the head was projected to start at its end
old='suite is Busy and head is Waits and later is Waits'
new='suite in (Busy, Quiet) and head is Waits and later is Waits'
grep -qF "$old" "$model" || { echo "peak-projection-unprotected: text not found in $model: $old" >&2; exit 1; }
sed "s/$old/$new/" "$model" > "$tmp/peak-for-good.kdl"
if out=$(statewalk check "$tmp/peak-for-good.kdl" --out "$tmp/out" 2>&1); then
  echo "peak-projection-unprotected: peak-for-good: passed check without its protection" >&2; exit 1
elif printf '%s' "$out" | grep -q 'no-run-let-in-on-a-quiet-moment-holds-the-head'; then
  echo "peak-projection-unprotected: peak-for-good: fails on no-run-let-in-on-a-quiet-moment-holds-the-head, as it must"
else
  echo "peak-projection-unprotected: peak-for-good: failed, but not on its invariant:" >&2; printf '%s\n' "$out" >&2; exit 1
fi
