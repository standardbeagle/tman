#!/bin/sh
# peak-projection.kdl with its protection taken out: the variant must fail statewalk check on the invariant the protection exists for. One that
# passes means the model no longer tells the rule from the one without it.
set -u
here=$(dirname "$0")
model=$here/peak-projection.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
# before: the peak counted for as long as the suite ran, so the head was projected to start at its end, and a run on its cores moved nothing
old='suite is Ended and head is Runs'
new='head is Runs or suite is Running'
grep -qF "$old" "$model" || { echo "peak-projection-unprotected: text not found in $model: $old" >&2; exit 1; }
sed "s/$old/$new/" "$model" > "$tmp/peak-for-good.kdl"
if out=$(statewalk check "$tmp/peak-for-good.kdl" --out "$tmp/out" 2>&1); then
  echo "peak-projection-unprotected: peak-for-good: passed check without its protection" >&2; exit 1
elif printf '%s' "$out" | grep -q 'a-pass-leaves-the-heads-start'; then
  echo "peak-projection-unprotected: peak-for-good: fails on a-pass-leaves-the-heads-start, as it must"
else
  echo "peak-projection-unprotected: peak-for-good: failed, but not on its invariant:" >&2; printf '%s\n' "$out" >&2; exit 1
fi
