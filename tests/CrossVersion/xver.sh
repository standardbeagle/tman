#!/bin/bash
# An older tman (the one on PATH) and the build in this checkout running passes on ONE store, to prove what an older tman does with the
# records of a run that waits in several queues (--also-queue). Run it from anywhere inside the checkout; it needs `dotnet`, `python3` and an
# installed tman older than this build, and builds this one with its own version string so every line shows which binary spoke.
#
# Every precondition is checked: when one does not hold the script says "invalid: ..." and exits 4 (never a pass or a fail). Exit 0: every
# check passed; 1: a check failed; 4: invalid. TMAN_HOST_LOAD=off for every process, so only tman's own bookings count and the machine's
# own load cannot hold a queue.
#
# Shows, with both binaries on one store: (S1) old passes never admit a run that waits in two queues; (S2) the old tman counts an
# admitted joint run's cores and memory in its own queue and does not oversubscribe beside it; (S3) an old clean/ls/pass/sweep leaves the
# waiting record of a dead owner alone and the new tman ends it; (S3b) a live waiter's record is rewritten as it waits; (S5) an old sweep
# and an old kill of a live joint run: the other queue keeps counting it until it ends; (S4) two joint runs and one slot, an old and a new
# watcher running, never two holders.
cd "$(git rev-parse --show-toplevel)" || exit 4
set -u
export TMAN_HOST_LOAD=off
FAILS=0
invalid() { echo "invalid: $*"; cleanup; exit 4; }
pass() { echo "PASS: $*"; }
fail() { echo "FAIL: $*"; FAILS=$((FAILS + 1)); }
PIDS=()
cleanup() { for p in "${PIDS[@]:-}"; do [ -n "$p" ] && kill "$p" 2>/dev/null; done; [ -n "${H:-}" ] && TMAN_HOME=$H $NEW kill --all >/dev/null 2>&1; [ -n "${H:-}" ] && rm -rf "$H"; }
OLD=$(command -v tman); NEWDIR=/tmp/xver-new-$$; NEW=$NEWDIR/tman
dotnet build tman.csproj -c Release -p:Version=0.19.0-test -o "$NEWDIR" -v q >/tmp/xver-build.log 2>&1 || { tail -5 /tmp/xver-build.log; invalid "the new build failed"; }
[ -x "$NEW" ] || invalid "no new binary at $NEW"
OV=$($OLD --version); NV=$($NEW --version)
echo "old: $OV   new: $NV"
[ "$NV" = "tman 0.19.0-test" ] || invalid "the new build does not say 0.19.0-test ($NV)"
[ "$OV" != "$NV" ] || invalid "both binaries are the same version"
H=$(mktemp -d); export TMAN_HOME=$H
cat > $H/tman.kdl <<'KDL'
queue "default" { cores 4; mem "4g" }
queue "pg" { slots 1 }
KDL
unset TMAN_RUN_ID
cd $H
J() { $NEW ls --all --json 2>/dev/null | python3 -c "
import json,sys
runs=[r for r in json.load(sys.stdin)['runs'] if r.get('name')=='$1']
runs.sort(key=lambda r:r.get('queuedAt') or r.get('startedAt') or '')
print(runs[-1].get('$2') if runs else '')" ; }
wait_for() { local n=0; while [ $n -lt $(( $3 * 5 )) ]; do [ "$(J "$1" state)" = "$2" ] && return 0; sleep 0.2; n=$((n + 1)); done; return 1; }
qjson() { $1 queue "$2" --json 2>/dev/null | python3 -c "import json,sys; q=json.load(sys.stdin)['queues'][0]; print($3)"; }
runf() { $NEW run --queue default --also-queue pg --cores 1 --mem 256m --name "$1" -- "${@:2}" >$H/$1.log 2>&1 & PIDS+=($!); }

echo "== S0: what a script can ask without running anything"
$OLD run --help 2>&1 | grep -q -- '--also-queue' && fail "S0: the older tman claims to know --also-queue" || pass "S0: the older tman's run --help does not name --also-queue"
$NEW run --help 2>&1 | grep -q -- '--also-queue' && pass "S0: the new tman's run --help names --also-queue" || fail "S0: the new tman's run --help does not name --also-queue"
$NEW queue pg --json >/dev/null 2>&1 && pass "S0: tman queue pg --json exits 0 for a declared queue" || fail "S0: tman queue pg --json failed for a declared queue"
$NEW queue nosuchqueue --json >/dev/null 2>&1 && fail "S0: tman queue exits 0 for an undeclared queue" || pass "S0: tman queue exits non-zero for an undeclared queue"
[ "$(qjson $NEW pg "q['budget']['slots']")" = 1 ] && pass "S0: its json says the queue counts 1 slot (budget.slots)" || fail "S0: budget.slots of pg is not 1"
echo "== S1: the old version runs passes while the joint run waits, main has room and pg is full"
runf j0 sleep 90
wait_for j0 running 20 || invalid "j0 is not running (state $(J j0 state))"
runf j1 sh -c "sleep 3; echo ran > $H/j1.out"
wait_for j1 queued 10 || invalid "j1 is not queued (state $(J j1 state))"
sleep 2
[ "$(J j1 waitingForQueue)" = pg ] || invalid "j1 does not wait for pg ($(J j1 waitingForQueue))"
FREE=$(qjson $NEW default "q['free']['cores']")
python3 -c "import sys; sys.exit(0 if $FREE >= 1 else 1)" || invalid "the default queue has no room ($FREE cores free): the wait is not for pg alone"
echo "   j0 running, j1 queued for pg, default has $FREE cores free"
echo "== S2a: the OLD tman counts the admitted joint run's cores and memory in its own queue"
OB=$($OLD queue default --json 2>&1 | python3 -c "import json,sys; q=json.load(sys.stdin)['queues'][0]; print(q['booked']['cores'], q['booked']['memMb'], q['waitingCount'])")
echo "   old says booked cores/mem/waiting: $OB   ($OV)"
[ "$OB" = "1.0 256 0" ] || [ "$OB" = "1 256 0" ] && pass "old counts 1 core, 256 MB for the admitted joint run and no waiter (it does not list the waiting joint run)" || fail "old booked/waiting is '$OB', expected '1 256 0'"
for i in 1 2 3 4 5; do
  $OLD run --queue default --cores 1 --mem 64m --name old$i -- true >$H/old$i.log 2>&1 || invalid "old run $i did not finish ok: $(cat $H/old$i.log | tail -2)"
  $OLD _arbitrate default >/dev/null 2>&1 || invalid "the old _arbitrate pass failed ($?)"
done
echo "   five old runs (each runs an old pass at its join) and five old _arbitrate passes done"
[ "$(J j1 state)" = queued ] && pass "S1: the old passes never admitted the waiting joint run" || fail "S1: j1 is $(J j1 state) after the old passes"
[ ! -f $H/j1.out ] || fail "S1: j1 ran"
echo "== S2b: an old pass does not oversubscribe main beside the admitted joint run"
rm -f $H/big.ran
$OLD run --queue default --cores 4 --mem 1g --queue-timeout 4s --name big -- touch $H/big.ran >$H/big.log 2>&1; BRC=$?
[ ! -f $H/big.ran ] && [ $BRC -ne 0 ] && pass "S2b: a 4-core run waited and timed out beside j0's 1 core (exit $BRC)" || fail "S2b: a 4-core run started beside j0 (exit $BRC)"
echo "== release j0; the new waiter's pass admits j1 in both queues"
$NEW kill j0 >/dev/null 2>&1
wait_for j1 running 30 || { [ -f $H/j1.out ] || fail "S1: j1 was not admitted after the release (state $(J j1 state))"; }
for i in $(seq 1 40); do [ -f $H/j1.out ] && break; sleep 0.5; done
[ -f $H/j1.out ] && pass "S1: j1 admitted by the new pass after the release, and ran" || fail "S1: j1 never ran"

echo "== S3: a waiting record, its owner dead, and the sweep of each version"
runf j2 sleep 90
wait_for j2 running 20 || invalid "j2 is not running"
runf j3 true
wait_for j3 queued 10 || invalid "j3 is not queued"
J3ID=$(J j3 id); J3PID=$(J j3 runnerPid)
F=$H/runs/$J3ID.json
[ -f "$F" ] || invalid "no record file for j3 at $F"
grep -q '"Schema":3' $F || invalid "j3's record is not schema 3"
kill -9 "$J3PID" 2>/dev/null || invalid "could not kill j3's owner ($J3PID)"
sleep 1
kill -0 "$J3PID" 2>/dev/null && invalid "j3's owner is still alive"
SUM=$(sha256sum $F | cut -d' ' -f1)
$OLD clean >/dev/null 2>&1; $OLD ls >/dev/null 2>&1; $OLD _arbitrate default >/dev/null 2>&1
$OLD run --queue default --cores 1 --mem 64m --name oldsweep -- true >/dev/null 2>&1
[ -f $F ] && [ "$(sha256sum $F | cut -d' ' -f1)" = "$SUM" ] && pass "S3: the old clean, ls, pass and sweep left the dead owner's waiting record alone" || fail "S3: the old tman changed or removed it"
$NEW clean >/dev/null 2>&1
ST=$(J j3 state)
[ "$ST" != queued ] && [ -n "$ST" ] && pass "S3: the new tman ended it ($ST)" || fail "S3: the new tman left it ($ST)"
echo "   (info) the same, 10 days old, under the old clean:"
runf j4 true
wait_for j4 queued 10 || invalid "j4 is not queued"
F4=$H/runs/$(J j4 id).json; kill -9 "$(J j4 runnerPid)" 2>/dev/null; sleep 1
touch -d '10 days ago' $F4
$OLD clean >/dev/null 2>&1
[ -f $F4 ] && echo "   INFO: the old clean kept the 10-day-old record" || echo "   INFO: the old clean aged out a 10-day-old record of a dead owner (it ages out any file it cannot read, as it always has; a live waiter rewrites its record at every heartbeat, so this is only ever garbage)"
$NEW kill j2 >/dev/null 2>&1

echo "== S3b: a live waiter's record is rewritten as it waits"
runf j5 sleep 300
wait_for j5 running 20 || invalid "j5 not running"
runf j6 true
wait_for j6 queued 10 || invalid "j6 not queued"
F6=$H/runs/$(J j6 id).json
sleep 70
[ -f $F6 ] || invalid "j6's record is gone after 70 s: it was admitted or ended, so its age measures nothing"
AGE=$(( $(date +%s) - $(stat -c %Y $F6) ))
[ "$AGE" -lt 90 ] && pass "S3b: a waiting joint record was written $AGE s ago (its heartbeat keeps it young)" || fail "S3b: a waiting record is $AGE s old"
$NEW kill j5 >/dev/null 2>&1; $NEW kill j6 >/dev/null 2>&1; sleep 2

echo "== S5: the old version sweeps and kills a live joint run; pg keeps counting it until it ends"
runf k1 sleep 60
wait_for k1 running 20 || invalid "k1 is not running"
B0=$(qjson $NEW pg "q['booked']['slots']")
[ "$B0" = 1 ] || invalid "pg does not count k1 before the old tman acts (booked slots $B0)"
$OLD clean >/dev/null 2>&1; $OLD ls >/dev/null 2>&1; $OLD _arbitrate default >/dev/null 2>&1
$OLD run --queue default --cores 1 --mem 64m --name oldsweep2 -- true >/dev/null 2>&1
B1=$(qjson $NEW pg "q['booked']['slots']")
[ "$B1" = 1 ] && pass "S5: after an old clean, ls, pass and sweep pg still counts the live run" || fail "S5: pg booked slots $B1 after the old sweep"
$OLD kill k1 >/dev/null 2>&1
for i in $(seq 1 150); do [ "$(J k1 state)" != running ] && break; sleep 0.2; done
KR=$(J k1 killReason)
[ "$(J k1 state)" != running ] && [ -n "$KR" ] && pass "S5: the old tman's kill request ended the live joint run (state $(J k1 state), reason: $KR)" || fail "S5: k1 is $(J k1 state), reason '$KR' after the old kill"
sleep 1
B2=$(qjson $NEW pg "q['booked']['slots']")
[ "$B2" = 0 ] && pass "S5: the slot is free once it ended" || fail "S5: pg still booked $B2"
echo "== S4: two joint runs, one pg slot, an old and a new watcher running"
( while :; do $OLD _arbitrate default >/dev/null 2>&1; $OLD run --queue default --cores 1 --mem 64m --name oldw$RANDOM -- true >/dev/null 2>&1; sleep 0.3; done ) & PIDS+=($!)
for n in a1 a2; do runf $n sh -c "sleep 2; echo ran > $H/$n.out"; done
MAX=0; SEEN=0
for i in $(seq 1 300); do
  S=$($NEW queue pg --json 2>/dev/null | python3 -c "import json,sys; print(json.load(sys.stdin)['queues'][0]['booked']['slots'])" 2>/dev/null || echo 0)
  [ "${S:-0}" -gt "$MAX" ] && MAX=$S
  [ "${S:-0}" -ge 1 ] && SEEN=$((SEEN + 1))
  [ -f $H/a1.out ] && [ -f $H/a2.out ] && break
  sleep 0.2
done
[ $SEEN -ge 3 ] || invalid "pg was never seen held ($SEEN samples): the check measured nothing"
[ -f $H/a1.out ] && [ -f $H/a2.out ] && pass "S4: both joint runs ran" || fail "S4: a joint run never ran"
[ "$MAX" -le 1 ] && pass "S4: never more than $MAX holder of the single pg slot ($SEEN samples held)" || fail "S4: $MAX holders of one slot"
cleanup
echo "XVER RESULT: $FAILS failed ($OV and $NV)"
[ $FAILS -eq 0 ]
