#!/bin/sh
# nesting.kdl with one protection taken out at a time: every variant must fail statewalk check on the invariant that protection
# exists for. A variant that passes means the model no longer tells the protected rule from the unprotected one. Each variant
# is the code before a fix, so the model is shown to catch what the code once did.
set -u
here=$(dirname "$0")
model=$here/nesting.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [<old text> <new text> ...]; each old text must occur exactly once
variant() {
  name=$1; invariant=$2; shift 2
  if ! python3 - "$model" "$tmp/$name.kdl" "$@" <<'PY'
import sys
model, out, *pairs = sys.argv[1:]
s = open(model).read()
for old, new in zip(pairs[::2], pairs[1::2]):
    if s.count(old) != 1:
        sys.exit(f"text occurs {s.count(old)} times in the model, not once: {old}")
    s = s.replace(old, new)
open(out, "w").write(s)
PY
  then echo "nesting-unprotected: $name: could not be made from $model" >&2; failed=1; return; fi
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "nesting-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "nesting-unprotected: $name: fails on $invariant, as it must"
  else
    echo "nesting-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
nl='
'
# tman 0.27: any TMAN_RUN_ID nests, a made-up or ended one included
variant fake-parent a-nested-run-is-paid-for \
  "move from=\"Asked\" to=\"Waiting\"${nl}        roles \"runner\"${nl}        requires \"p in (Unknown, Ended)\" bound=#true" \
  "move from=\"Asked\" to=\"NestedRun\"${nl}        roles \"runner\"${nl}        requires \"p in (Unknown, Ended)\" bound=#true"
# a slots-only hold's work books its own cost but keeps the nested path's skip of the ceiling
variant slots-ceiling a-run-not-nested-keeps-the-ceiling \
  "requires \"p is SlotsLive\" bound=#true${nl}        effect instance=\"cl\" from=\"Unapplied\" to=\"Applied\"" \
  "requires \"p is SlotsLive\" bound=#true"
# a hold's work waits for a slot its hold lacks while the hold keeps its own
variant slot-wait no-circular-wait 'move from="AsksLacked" to="Refused"' 'move from="AsksLacked" to="WaitsForSlot"'
# review of #97: SlotsFor zeroed only the main queue, and the also-queues went to admission whole, so the work waited on its own hold
variant held-slot-again never-waits-for-a-held-slot 'move from="AsksHeld" to="Runs"' 'move from="AsksHeld" to="WaitsForHeldSlot"'
# review of #97: a record admitted but not yet saved Running (State Queued, AdmittedUtc set) was read as not admitted
variant admitted-unsaved an-admitted-parents-child-nests \
  "requires \"p is Queued\" bound=#true${nl}        effect" \
  "requires \"p in (Queued, AdmittedUnsaved)\" bound=#true${nl}        effect"
# review of #97: TMAN_MEM_SCOPE was trusted as a string, so a child outside the scope nested under an unbooked parent
variant scope-trusted a-nested-run-is-paid-for 'requires "p is Scoped and place is InScope" bound=#true' 'requires "p is Scoped" bound=#true'
# review of #97: the slot check read only the work, which holds no slot, and not the hold its OuterId names
variant outer-unfollowed no-circular-wait \
  "move from=\"Asked\" to=\"Refused\"${nl}        roles \"runner\"${nl}        requires \"k1 is Runs\"" \
  "move from=\"Asked\" to=\"WaitsForSlot\"${nl}        roles \"runner\"${nl}        requires \"k1 is Runs\"" \
  "move from=\"Asked\" to=\"Refused\"${nl}        roles \"runner\"${nl}        requires \"k2 is Runs\"" \
  "move from=\"Asked\" to=\"WaitsForSlot\"${nl}        roles \"runner\"${nl}        requires \"k2 is Runs\""
# a `peer:` id trusted when the peer's store does not answer
variant peer-trusted a-peer-nested-step-is-paid-for 'requires "q is PeerLive and link is Reachable"' 'requires "q is PeerLive or link is Unreachable"'
exit $failed
