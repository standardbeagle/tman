#!/bin/sh
# Writes the admission models' walks to <dir>, first refusing a committed .kdl that is not what its script writes today.
set -eu
out=$1; here=$(dirname "$0")
export PYTHONDONTWRITEBYTECODE=1
rm -rf "$out"; mkdir -p "$out"
for m in admission admission_lane; do
  python3 "$here/$m.py" > "$out/$m.kdl"
  cmp "$out/$m.kdl" "$here/$m.kdl" || { echo "$here/$m.kdl is stale: python3 $here/$m.py > $here/$m.kdl" >&2; exit 1; }
  rm "$out/$m.kdl"
  python3 "$here/$m.py" walks > "$out/$m.feature"
done
