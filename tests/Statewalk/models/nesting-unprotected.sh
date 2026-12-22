#!/bin/sh
# nesting.kdl, nesting-slots.kdl and nesting-ids.kdl with one protection taken out at a time: every variant must fail statewalk check on the invariant that protection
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
model=$here/nesting-slots.kdl
# a hold's work waits for a slot its hold lacks while the hold keeps its own
variant slot-wait no-circular-wait \
  "requires \"sa is Free\" bound=#true${nl}    }${nl}    action \"admittedOnA\"" "}${nl}    action \"admittedOnA\"" \
  "requires \"sb is Free\" bound=#true${nl}    }${nl}    action \"admittedOnB\"" "}${nl}    action \"admittedOnB\""
# review of #97: SlotsFor zeroed only the main queue, and the also-queues went to admission whole, so the work waited on its own hold
variant held-slot-again never-waits-for-a-held-slot \
  "requires \"sa is Free\" bound=#true${nl}    }${nl}    action \"refusedSlot\"" "}${nl}    action \"refusedSlot\""
model=$here/nesting.kdl
# review of #97: a record admitted but not yet saved Running (State Queued, AdmittedUtc set) was read as not admitted
variant admitted-unsaved an-admitted-parents-child-nests \
  "requires \"p is Queued\" bound=#true${nl}        effect" \
  "requires \"p in (Queued, AdmittedUnsaved)\" bound=#true${nl}        effect"
# review of #97: TMAN_MEM_SCOPE was trusted as a string, so a child outside the scope nested under an unbooked parent
variant scope-trusted a-nested-run-is-paid-for 'requires "p is Scoped and place is InScope" bound=#true' 'requires "p is Scoped" bound=#true'
model=$here/nesting-slots.kdl
# review of #97: the slot check read only the work, which holds no slot, and not the hold its OuterId names
variant outer-unfollowed no-circular-wait \
  'requires "k1 is Runs and sa is Free"' 'requires "k1 is Runs"' \
  'requires "k2 is Runs and sb is Free"' 'requires "k2 is Runs"'
model=$here/nesting.kdl
# 0.28.4: the child of a run that joined no queue queued for itself (bt-e2e's servers on Windows, 2026-12-22)
variant no-queue-parent-queues a-run-that-joined-no-queue-queues-no-step 'requires "p is Unbounded and p is Ended"' 'requires "p is Unbounded"'
# 0.28.3: such a child nested, and skipped the machine's ceiling with the queue
variant no-queue-parent-ceiling a-run-not-nested-keeps-the-ceiling \
  "requires \"p is Unbounded\" bound=#true${nl}        effect instance=\"cl\" from=\"Unapplied\" to=\"Applied\"" \
  "requires \"p is Unbounded\" bound=#true"
# review of #121: a step of a run that named its reservation queued for itself while the peer was silent
variant silent-peer-queues-step a-silent-peer-queues-no-step-of-a-live-run 'requires "d is NestedRun and d is Done"' 'requires "d is NestedRun and link is Unreachable"'
# 0.28.4: a peer that did not answer once was taken for no parent
variant peer-asked-once a-silent-peer-is-asked-again 'requires "link is Unreachable and link is Reachable"' 'requires "link is Unreachable"'
# a `peer:` id trusted when the peer's store does not answer
variant peer-trusted a-peer-nested-step-is-paid-for \
  "move from=\"AskingAgain\" to=\"NestedRun\"${nl}        roles \"runner\"${nl}        requires \"q is PeerLive and link is Reachable\"" \
  "move from=\"AskingAgain\" to=\"NestedRun\"${nl}        roles \"runner\"${nl}        requires \"q is PeerLive or link is Unreachable\""
# review of #97 (3): tman release ended a hold whatever ran under it, leaving its nested work unpaid for
variant release-under-work a-nested-run-is-paid-for \
  "refused while a nested run is under it (CmdRelease)\" {${nl}        move from=\"CostLive\" to=\"Ended\"${nl}        roles \"runner\"${nl}        requires \"not (c is NestedRun)\"" \
  "refused while a nested run is under it (CmdRelease)\" {${nl}        move from=\"CostLive\" to=\"Ended\"${nl}        roles \"runner\""
model=$here/nesting-ids.kdl
# review of #97 (3): a parent that saved its record late (past ParentSaveWait) read as unknown, and its child booked beside it
variant parent-saved-late a-starting-parents-child-never-books-beside-it \
  'requires "sp in (Gone, DiedStarting)" bound=#true' 'requires "sp in (Gone, DiedStarting, Starting)" bound=#true'
model=$here/nesting.kdl
# review of #97 (3): the walk read every hop where the first one lived, so a run under a peer-nested step found no parent
variant peer-hop a-peer-nested-steps-run-nests-too \
  'requires "not (d is NestedRun) and not (d is Asked) and not (d is AskingAgain)"' 'requires "not (d is Asked)"'
model=$here/nesting-ids.kdl
# review of #97 (3): work labels that matched a hold overrode the hold TMAN_RUN_ID named
variant labels-override the-named-hold-decides \
  'requires "nh is Absent and mh is CostHold" bound=#true' \
  'requires "(nh is Absent and mh is CostHold) or (nh is SlotsOnly and mh in (CostHold, SlotsOnly))" bound=#true'
model=$here/nesting-ids.kdl
# review of #97 (4): a starting mark said nothing of its runner, so one left by a runner that died stopped every child naming it
variant leftover-mark a-dead-runners-mark-stops-no-child \
  'requires "sp is Starting" bound=#true' 'requires "sp in (Starting, DiedStarting)" bound=#true' \
  'requires "sp in (Gone, DiedStarting)" bound=#true' 'requires "sp is Gone" bound=#true'
# review of #97 (4): the release read only saved records, and a run whose record was not saved yet nested under a released hold
variant release-reads-no-marks a-released-hold-pays-for-nothing-running \
  'requires "rk in (Asked, Decided, Stopped, Done) and rp in (Asked, Decided, Stopped, Done)"' \
  'requires "rk in (Asked, Decided, Marked, Verified, Stopped, Done) and rp in (Asked, Decided, Marked, Verified, Stopped, Done)"'
# review of #97 (4): the run decided once and never looked at the hold again after it marked its start
variant run-looks-once a-released-hold-pays-for-nothing-running \
  "no live process is releasing it: the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\"${nl}        requires \"rh in (Live, ReleaserDead)\" bound=#true" \
  "no live process is releasing it: the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\""
# review of #97 (5): a run under `peer:<hold>` never looked at the hold again after it marked its start
variant peer-run-looks-once a-peer-run-of-a-released-hold-is-not-running \
  "PeerParentGoing): the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\"${nl}        requires \"rh in (Live, ReleaserDead)\" bound=#true" \
  "PeerParentGoing): the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\""
# review of #97 (5): a release mark named no releaser, so one a killed release left stopped every run under the hold for its life
variant releasing-mark-outlives-releaser a-dead-releaser-stops-no-local-run \
  "no live process is releasing it: the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\"${nl}        requires \"rh in (Live, ReleaserDead)\" bound=#true" \
  "no live process is releasing it: the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\"${nl}        requires \"rh is Live\" bound=#true" \
  "or is gone: parent-released, the mark taken back\" {${nl}        move from=\"Marked\" to=\"Stopped\"${nl}        roles \"runner\"${nl}        requires \"rh in (Releasing, Scanned, Released)\" bound=#true" \
  "or is gone: parent-released, the mark taken back\" {${nl}        move from=\"Marked\" to=\"Stopped\"${nl}        roles \"runner\"${nl}        requires \"rh in (Releasing, Scanned, Released, ReleaserDead)\" bound=#true"
# review of #97 (6): every release wrote one name, `runs/<hold>.releasing`, so a sweep that had read a dead releaser's mark there
# deleted the mark a later release had renamed over it, and a run about to nest saw no release and ran under a released hold
variant release-marks-share-a-name a-released-hold-pays-for-nothing-running \
  '    state "Scanned" observe=' \
  "    state \"ScannedUnmarked\" observe=\"the release scanned and goes on, but a sweep deleted its mark\"${nl}    state \"Scanned\" observe=" \
  '    action "releaseEnds" environment=#true' \
  "    action \"sweepDeletesALaterMark\" environment=#true description=\"the sweep deletes the one name, now this release's mark\" {${nl}        move from=\"Scanned\" to=\"ScannedUnmarked\"${nl}        roles \"runner\"${nl}        requires \"sw is ReadDead\"${nl}    }${nl}    action \"unmarkedReleaseEnds\" environment=#true description=\"the release ends the hold\" {${nl}        move from=\"ScannedUnmarked\" to=\"Released\"${nl}        roles \"runner\"${nl}    }${nl}    action \"releaseEnds\" environment=#true" \
  "no live process is releasing it: the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\"${nl}        requires \"rh in (Live, ReleaserDead)\" bound=#true" \
  "no live process is releasing it: the run starts its command\" {${nl}        move from=\"Marked\" to=\"Verified\"${nl}        roles \"runner\"${nl}        requires \"rh in (Live, ReleaserDead, ScannedUnmarked)\" bound=#true"
model=$here/nesting.kdl
# review of #97 (4): the release asked State != Queued, and read a hold admitted but not saved Running as one still in line
variant release-admitted-unsaved a-nested-run-is-paid-for \
  "from=\"AdmittedUnsaved\" to=\"Ended\"${nl}        roles \"runner\"${nl}        requires \"not (c is NestedRun)\"" \
  "from=\"AdmittedUnsaved\" to=\"Ended\"${nl}        roles \"runner\""
# review of #97 (4): the release never read the peer's store, where the steps nested under `peer:<hold>` are recorded
variant release-peer-unread a-peer-nested-step-is-paid-for \
  "${nl}        requires \"not (d is NestedRun) and link is Reachable\"" ""
exit $failed
