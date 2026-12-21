#!/bin/sh
# hold-starvation-bound.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists
# for. A variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/hold-starvation-bound.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [<old text> <new text>]...
variant() {
  name=$1; invariant=$2; shift 2
  cp "$model" "$tmp/$name.kdl"
  while [ $# -ge 2 ]; do
    old=$1; new=$2; shift 2
    grep -qF "$old" "$tmp/$name.kdl" || { echo "hold-starvation-bound-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
    python3 -c 'import sys; m,o,n=sys.argv[1:]; s=open(m).read(); open(m,"w").write(s.replace(o,n))' "$tmp/$name.kdl" "$old" "$new"
  done
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "hold-starvation-bound-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "hold-starvation-bound-unprotected: $name: fails on $invariant, as it must"
  else
    echo "hold-starvation-bound-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before 0.28.2 a later hold passed a waiting hold past the bound unless it was predicted to end after it could start: null passed (both
# later holds' rules)
variant null-passes no-later-hold-passes-a-starving-hold-unless-it-ends-first \
  'h is Starving and kind1 is Short' 'h is Starving and not (kind1 is Late)' \
  'h is Starving and kind2 is Short' 'h is Starving and not (kind2 is Late)'
exit $failed
