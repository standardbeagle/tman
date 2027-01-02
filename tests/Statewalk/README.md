# Model-based state tests (statewalk)

Small models of tman's lifecycles, checked and driven by [statewalk](https://github.com/standardbeagle/statewalk)
(a private .NET tool for now). Each model names the states a client can tell apart through `tman list --json`
and `tman queue --json`, the actions between them, the refusals, and the bookings each queue must show.
statewalk proves the model sound (its own search, and TLC as a second opinion), generates a scenario per
transition, per pair of transitions and per reachable world with refusals to probe, and runs them against
the tman built from this checkout, comparing state and bookings after every step.

They run as four `models-*` tiers of the repository's [testwalk.kdl](../../testwalk.kdl) (`models-run`,
`models-queue-pairs`, `models-queue-rest`, `models-hold`), named only (together they take over an hour on a 2-core
runner, so `./test` leaves them out; `.github/workflows/models.yml` runs each as its own job, side by side, before a
merge: the label `merge-ready`). `./test --tier models` runs all four. TLC is the `tlc` tier, named only too:

```
./test --tier models              # every model: check, then every generated scenario against the Release tman
./test --tier tlc                 # TLC on every model (docker; the container is --rm, --network none, labelled)
./test --tier models --select models/hold.kdl   # one model: its gen, check and scenarios (a test id contains it)
./test --tier models-queue-pairs  # one tier, as one CI job runs it
```

Each `models-*` tier of testwalk.kdl builds tman (Release) and the driver into `.statewalk/` (its own `build`
nodes, run only when the tier runs, so the unit tier never pays for them) and its `statewalk gen` nodes
regenerate the scenarios into `.statewalk/features/<model>-<tier>/` on every run (one test each, `gen <model>`);
nothing generated is committed. Each `check` and `tlc` is one test (`check <model>`, `tlc <model>`), each
scenario one (`run <model> > <scenario>`), a `not_checked` scenario a skip. A failed scenario's finding carries
statewalk's expected/observed table and the shortest path that reproduces it, and statewalk's coverage
(`statewalk-coverage-<line>.json`) is copied with the tier's reports to the directory `WORKTRACK_TEST_REPORTS`
names, when it is set. A selection may name the model or `run <model>`: since testwalk 0.2.2 the latter pulls in the
model's `gen` node, whose scenarios the run reads (the tier clears them first). A model or scenario that does not load fails the
tier; a driver fault (statewalk exit 3, a scenario `error`) ends only its own node or scenario: the rest run,
what it kept from running is listed `NOT RUN`, and with no product failure the tier is `unreadable`, never a
pass or a fail. The driver finds the tman under test through `TMAN_BIN`, which the tier's `env` node sets
to an absolute path from testwalk's `{repo}` placeholder; the driver refuses a relative one.

| model | what it holds tman to |
|---|---|
| `run.kdl` | a run in a 1-slot queue: queued, running, exited ok / failed, killed while running, cancelled while queued, stopped by SIGTERM (queued or running: the owner's cancel, never "runner died"); the waiter is admitted when the slot frees; `booked.slots` always equals the admitted runs; kill on a finished run is refused (exit 3) |
| `also-queue.kdl` | `--also-queue`: a joint run books its cores in q and its slot in pg once each; one waiting for pg books nothing anywhere; a plain run that fits goes past it |
| `hold.kdl` | `tman hold --wait`: held, waiting, released (exit 0; 75 for a waiter), killed (held) or cancelled (waiting), owner gone; release or kill of an ended hold is refused |
| `polite-stop.kdl` | a command that is stopped: asked, given its grace, then killed by its own tman, or by who asked when that tman has gone. check only: `PoliteStopTests.cs` drives real programs. Variants in the file |
| `service-restart.kdl` | a service that is started again when it ends, and a person who stops or restarts it: a stop wins, a crash loop ends, one copy at a time, one booking until the last end; and tman recycling it: work is not cut off for what can wait, and early recyclings end as a crash loop. check only: `ServiceRestartTests.cs` and `ServiceRecycleTests.cs` drive real programs. Variants in the file |
| `terminal-resume.kdl` | the report that brings a service back after its terminal: one owner, taken back when a person ends the service, kept when the terminal or a signal does. check only: `TerminalMessagesTests.cs` drives a real one. Variants in the file |
| `hold-idle.kdl` | a hold whose work, or a run that, does nothing for two hours is charged no cores, and its booking again at the first CPU seen; work tman cannot see is never idle. check and TLC only: the CLI cannot move the clock. Variants in `hold-idle-unprotected.sh`, the rule before runs were covered among them |
| `measured-start.kdl` | a start the bookings refuse and the measured room allows: it fits the memory of the machine both surfaces share, by a fresh figure, and makes no waiting CI job start later. check and TLC only: `MachineMemoryTests.cs` has the figures. Variants in `measured-start-unprotected.sh` |
| `vm-hold.kdl` | a virtual machine's hold is charged its memory once: what the machine's process has now is in the host's use, the rest of its booking is still to come, and all of it while tman cannot find the machine. check and TLC only: `HoldUsageTests` has the figures. Variants in `vm-hold-unprotected.sh` |
| `machine-memory.kdl` | one account of a machine's memory and cores for Windows and its WSL VM: no admission on either side takes both past the machine, nor starts on less than is free now, and later work on either side leaves the room an earlier waiter is kept. check and TLC only: `MachineMemoryTests.cs` has the figures and the lock. Variants in `machine-memory-unprotected.sh` |
| `small-vm-reserve.kdl` | the user's programs inside a VM are covered by the machine's reserve, and hold no work back, only where the VM is at least twice the reserve; in a smaller one they are charged. check and TLC only: `OutsideLoadTests.cs` has the figures. Variants in `small-vm-reserve-unprotected.sh` |
| `start-now-limit.kdl` | `tman start-now` past the line, but never past a protected waiter it would delay (a CI hold, one past backfill-until, a promise), unless the user asks (proven, not claimed); the proven work of an admitted run and the held-up run itself are never refused. Recorded only until the machine has the window's key. check and TLC only: `start-now-limit-unprotected.sh` has the variants that must fail |
| `reservers-in-turn.kdl` | large runs that reserve the queue for their size, one after the other without end: a smaller run waits only behind those that joined before it, and only while one of them is younger than `backfill-until`. check and TLC only: `ReservationTests.cs`. Variants in `reservers-in-turn-unprotected.sh` |
| `take-back.kdl` | work taken back when memory runs short: asked to go down to nothing, frozen for 5 minutes at most, or stopped with its results kept; its machine gone and back, and another machine going on in its place. The freezing and the other machine are a proposal (scheduling.md §20), so check and TLC only. Variants in `take-back-unprotected.sh` |
| `take-back-ask.kdl` | the first step of that, built and off: a run asked for its room gets it again, also when nobody who knows of it watches any more; its wait is no stall; it is not asked again at once; its room is not offered to the line before it holds it again. check and TLC only: `TakeBackTests.cs`. Variants in `take-back-ask-unprotected.sh` |
| `take-back-stop.kdl` | the steps inside one run's tman when it is stopped to give its room back and starts again later: a kill, the command's own end and the end of tman in between. Built and off (scheduling.md §20). check and TLC only: `StopOrderTests.cs`, and `race-stop-goes-on.kdl` below for what others see. Variants in `take-back-stop-unprotected.sh` |
| `take-back-pause.kdl` | a run held still by the kernel's freezer, its mark, and everyone who may end the hold: the watcher, the run's own tman, a sweep. No run that is over stays held, none is held unmarked, none holds a lock others wait for. Built and off (scheduling.md §23). check and TLC only: `PauseTests.cs`. Variants in `take-back-pause-unprotected.sh` |
| `core-target.kdl` | what a start makes of the core target the watcher wrote (`"coreTarget": "on"`, off by default, scheduling.md §24): over the cores, a step over, under them, or in a word nobody vouches for any more; an older program in the watch; memory short. Nobody waits for ever, also under a target that stays low. Driven: see "The core target" below. `core-target-unprotected.sh` takes each of eight protections away |
| `yielding.kdl` | runs that yield their cores (label `cpu-weight=follows`, scheduling.md §25): the run the line is kept clear for never waits for cores that only such runs use, but for a starved one; memory counts as ever; a yielding one passes the head, leaves its memory and has a bound of its own; without the label or at ordinary priority nobody yields; and a yielding one never keeps the line clear for itself but among its own. Driven: see "Runs that yield" below. `yielding-unprotected.sh` takes each of eleven protections away |
| `few-cores.kdl` | what two earlier runs of a command say of the next one (`tman predict`, source `few`): its memory, and its cores only where neither was slowed by its CPU cap nor left unmeasured. Driven: see "Two earlier runs" below. Variants in the file |
| `fleet-line.kdl` | one line for all machines, each machine still deciding its own starts, and a hub that may go away: a run is given to one machine at a time and waits in one line only, and a large run past its time has one machine kept for it, never two. Design of scheduling.md §23.2; tman has `--line-since` of it, the line itself is not built. check and TLC only. Variants in `fleet-line-unprotected.sh` |
| `capped-limits.kdl` | the time limits of a run started at fewer cores: as much longer as it is slower, also after it was stopped and started again; a run that says it takes no fewer cores is never capped. check and TLC only: `CappedLimitsTests.cs`. Its variants are in the file |
| `pass-cutoff.kdl` | a waiter past `backfill-until` is passed by runs that end first only until its cutoff (projected start plus the slip budget); after it, once its way is clear it stays clear, however far earlier passers overran. tman records this rule and does not act on it (scheduling.md §17.1). check and TLC only: `PassLimitTests.cs` |
| `ci-hold-drains.kdl` | a CI job's hold past `backfill-until` drains for runs too; the work an admitted run waits for still passes, or the walk deadlocks. tman records this rule and does not act on it (scheduling.md §17.1). check and TLC only: `PassLimitTests.cs` |
| `hold-outside-load.kdl` | a starved CI hold that fits beside the bookings starts beside load nobody booked, and no later run takes that start; never past the bookings, never without memory really free. check and TLC only: `PassLimitTests.cs`. Variants in `hold-outside-load-unprotected.sh` |
| `budget-evaluators.kdl` | two tmans held to different CPUs judge one queue alike: the budget is the machine's, never what the asking tman is held to. check and TLC only: `MachineCpusTests.cs` has the figures. Variants in `budget-evaluators-unprotected.sh` |
| `starved-ci-hold.kdl` | a starved CI hold starts past the booked cores beside never-ending work only, one at a time, and only into memory a fresh reading shows free. check and TLC only: `PassLimitTests.cs` |
| `ci-hold-place.kdl` | a CI hold keeps its place before an older run from the moment it may start, and not before. check and TLC only: `PassLimitTests.cs` |
| `recent-peak.kdl` | a start past the booked cores fits what was left on average over the last 75 s, not a quiet moment; none while the gate says slowed; a starving run goes at most a quarter past, a later hold leaves it that quarter, and from backfill-until neither holds it. check and TLC only: `RecentPeakTests.cs` has the figures, `recent-peak-unprotected.sh` the variants that must fail |
| `peak-projection.kdl` | the head's start is projected from a remembered peak for 75 s, not to the end of the longest run: a run that does not end first is not let past it in a quiet moment and then still there when the head could start (INV-S2 with A9). A run that ends first may delay it, no longer than its own length; `peak-projection-unprotected.sh`: the peak kept for good, it fails |
| `peer-never-ends.kdl` | a run past the cores the other surface leaves starts alone beside work there that never ends (a container's hold, a service), never beside work that ends, never past the memory that work holds, and never in the room kept for an earlier waiter. check and TLC only: `LoneRunPeerTests.cs` has the figures. Variants in `peer-never-ends-unprotected.sh` |
| `too-large.kdl` | a hold above the most memory the machine could ever give is refused, a run above it is cut to it and starts alone once that is free; nothing is refused for memory that is only taken now, on an unknown or old VM size, or while its work already runs. check and TLC only: `MachineMemoryTests.cs` has the figures. Variants in `too-large-unprotected.sh` |
| `idle-takes.kdl` | design only (docs/design/scheduling.md §11 N10): an idle machine takes a run that waits on another. Booked on one machine at a time, started once, never in the way of a reservation on the taker, never a pinned run, its age kept, and never a run nobody would start, wherever the hub stops. check and TLC only. Variants in `idle-takes-unprotected.sh` |
| `outcome-declared.kdl` | a queue timeout, an exit 75 and a release are fleet faults by their facts, except where the caller declared otherwise: `queue-timeout=retry` on an attempt it books again, the exit hint `busy`, the release reason `no-room:` (a fault). Never from timing: its variant `timing` calls every 5-minute timeout retrying and fails `the-give-up-is-a-fault`. check and TLC only: `OutcomeTests` has the rule |
| `backfill.kdl` | a later run passes a waiter past `backfill-until` only when that one is projected to start no later for it: it ends first, or fits beside it. check and TLC only: `BackfillTests.cs` has the projection |
| `fewest-cores.kdl` | where runs may start at fewer cores than they asked for, a later run passes a waiter past `backfill-until` only if it also leaves its start at the fewest cores where it is. check and TLC only: `CpuCapTests.cs` has the projection |
| `nesting.kdl` | a run nests under its TMAN_RUN_ID (no queue, booking or ceiling) only while that names a live run that books cost, read from its record as admitted even before its runner saves it Running, or an unbooked run whose scope the child is really in (`/proc/self/cgroup`, never TMAN_MEM_SCOPE alone); a slots-only hold's work books its own cores and memory under the ceiling, and a made-up, ended or queued parent's books as its own (`unknown-parent`, `parent-not-admitted`), and the child of a run that joined no queue joins none either, under its own ceiling. A silent peer is asked again before its step books as its own. Work that books as its own never books again a slot its parent's tree holds, and is refused one it lacks (`nested-needs-slot`), as are the work's own nested runs, whose check reaches the hold through OuterId. A `peer:<id>` step nests only on an answer from the peer's store. check and TLC only: `NestingTests.cs` drives the rule. A run a peer-nested step starts nests too; a hold the id names decides over a label match; a child waits for a parent that says it is starting; a hold is not released under running work. Each protection taken out must fail check (`nesting-unprotected.sh`, twenty variants across the three files) |
| `nesting-slots.kdl` | slots are a resource (free, or held by a hold): a hold's work skips a slot its hold holds, waits like any run while the hold holds nothing, and is refused one it lacks while the hold keeps its own, as is the work's own nested run through `outerId`; no circular wait, never a wait for a held slot. Variants in `nesting-unprotected.sh` |
| `nesting-ids.kdl` | a parent with no queue marks itself starting before its record exists, and its child waits for the record (past 60 s: `parent-unsaved`, exit 75) rather than book beside it, unless the mark's runner died; a hold `TMAN_RUN_ID` names decides over a label match with another hold; a release and a run about to nest under the hold each write before they read, on one surface or across the physical-host peer, so a released hold pays for nothing running, and a release killed mid-scan stops no run on its surface (across the peer, for up to 60 s), nor loses its mark to the sweep. Variants in `nesting-unprotected.sh` |
| `class-ceiling.kdl` | a class of runs with a memory ceiling (`class "ci" { match-label; mem-ceiling }`): no admission takes the class's charge past its ceiling, and a member its class holds keeps no non-member waiting behind it. check and TLC only: `ClassCeilingTests.cs` has the figures; `class-ceiling-unprotected.sh` takes out the ceiling check and the no-head-of-line rule, and each must fail |
| `class-ceiling-passes.kdl` | how the passes keep the class's guarantees: one pass per queue, a joint member its own queue's pass leaves to the joint pass, and a reserver, with the code's rules as guards and bad states other actions reach (an owed past-`B` member always fits, no non-member waits behind a member its class holds, a held member holds no reservation). check and TLC only; `class-ceiling-passes-unprotected.sh` refuses any of these three models with an unreachable action; the model's own variants (`check --variants`) put back each rule as the reviewed code had it, and each must fail. Written in statewalk's data language (1.8.0 or later) |
| `class-ceiling-children.kdl` | liveness, as deadlock freedom: a member hold whose job's own run inherits its labels, with a past-`B` member waiting, and nested runs of need 0 under members grown past the ceiling. check and TLC only; variants in `class-ceiling-passes-unprotected.sh` |
| `class-ceiling-config.kdl` | a limit declared in tman.kdl and a drop-in binds at its strictest, never at none. check and TLC only; variant in `class-ceiling-passes-unprotected.sh` |
| `class-ceiling-tree.kdl` | a run nested in running work is charged once and in full, the larger of its parent's measure and its own: a pass that admits has room for everything measured, and one that says full is right. check and TLC only; variant in `class-ceiling-passes-unprotected.sh` |
| `class-ceiling-charge.kdl` | what a class charges against what its members really take: holds of one job and their retries, a hold's work (admitted or started on its booking) grown past the booking, a member booking no memory under a class past or exactly at its ceiling, and two passes under the class lock. check and TLC only; variants in `class-ceiling-passes-unprotected.sh` |
| `sizes.kdl` | a run books less than was asked only after the clean runs that show what the work needs; one near its size gives the cut back, and a run still on the old cut counts for nothing. check and TLC only: `SizingTests.cs` has the figures |
| `singleton.kdl` | `--name`: a second start is refused while the name is held; `--replace` kills the holder |
| `deadline.kdl` | `--max-time` and `--stall` on real 4s timeouts (tman has no clock a CLI client can move) |
| `race-*.kdl` | several tman processes racing for one record or lock: see "Race models" below |
| `admission.kdl`, `admission_lane.kdl` | admission past the bookings, replayed from build3's own traces: see "The admission models" below |
| `cpu-cap.kdl` | CPU-capped admission: a run that waits only on cores starts at the free cores, never under the floor, never with its memory short, never past a draining head whose start it would delay, judged on its stretched duration; once its projection fails and it is in the head's way, it is raised before anything else is admitted (`blocker-uncapped-first`, design §5 I5). check and TLC only (`CpuCapTests.cs` has the arithmetic); each protection taken out must fail check (`cpu-cap-unprotected.sh`); its page, [docs/state/cpu-cap.md](../../docs/state/cpu-cap.md), is generated (`state-docs.sh`) |
| `max-cpu-hold.kdl` | How max-cpu is held and when tman may cull on it: a limit (the default) is held by a kernel quota or, where none can be set, said once and left unheld — never culled (`a-limit-is-never-culled`); only `max-cpu-action kill` culls; a nested run ended by a limit names it to its outer run through the exit hint (`a-cull-is-named-to-the-outer-run`). check only; each protection taken out must fail check (`max-cpu-hold-unprotected.sh`); its page, [docs/state/max-cpu-hold.md](../../docs/state/max-cpu-hold.md), is generated (`state-docs.sh`) |
| `max-mem-cull.kdl` | When a run is ended for its max-mem: a sum over the limit counts shared memory twice, so the kernel's figure for the run's own cgroup, each process's share at two looks in a row, or (macOS, Windows) the sum at two looks in a row decides (`on-linux-only-memory-held-ends-a-run`, `a-start-never-ends-a-run`). check only; each protection taken out fails (`max-mem-cull-unprotected.sh`) |
| `swap.kdl` | An older and a newer tman on one store, the program at their path replaced forward, back and by a broken file while a run goes on, a hold is kept, one run waits with a reservation and one behind it (`never-overbooked`, `a-swap-ends-no-run`, `a-reservation-keeps-its-place`, `a-waiter-can-always-pass`, `a-newer-tmans-field-stays`, `an-older-waiter-keeps-a-config-it-reads`). check only; each protection taken out fails (`swap-unprotected.sh`); the real programs are swapped by `tests/CrossVersion/swap.py` |
| `swap-command.kdl` | `tman swap` on the Linux and the Windows side of one machine: a new program stays only when it answered as the old one did, a fault puts both sides back, and versions that cannot share a store wait for the runs to end (`what-stays-was-checked`, `undone-on-every-side`, `versions-that-clash-never-meet`). check only; each protection taken out fails (`swap-command-unprotected.sh`); `SwapTests` drive the command |

### Race models

The models above follow one run's lifecycle as one client sees it. The `race-*` models are about tman
processes racing for the same record or lock: each instance is a process (a runner, a sweep, an admission
pass, a second `--replace`), each action one atomic step of it, and the invariants the safety properties
the protection exists for. `check` and TLC explore every interleaving; the driver then forces each generated
one through real tman processes, by holding them at pause points. They are three tiers of testwalk.kdl
(`races-outcome`, which runs `race-start` too, `races-admit`, and `races-replace`, which runs `race-hold-end`, `race-hold-detach` and `race-stop-goes-on` too; named only: `./test --tier races` runs all three, and
`.github/workflows/models.yml` runs each as its own job beside the models), and their TLC runs in the
`tlc` tier with the others.

| model | the race | the protection it holds tman to |
|---|---|---|
| `race-outcome.kdl` | a sweep that read a run before its runner wrote "killed" and exited saved its stale copy as "child exit status unknown": exit 130 for a kill (the beagle-ab run.kdl failures) | a record is changed by anyone but its live runner only under the record lock, after reading it again, never once finished (`Store.ChangeIfStill`) |
| `race-start.kdl` | a runner killed between its command's start and the save of its record: the sweep ended the run as one that never started, and the command ran on where nothing could see it | the starting mark names the command, and a sweep that finds the runner gone ends it first (`Store.MarkStarted`) |
| `race-admit.kdl` | an admission pass that read a waiter saved the admission over the waiter's own end, written without the gate the pass held | the pass writes a waiter only while it is still waiting, read again under the record lock, which the waiter's ungated end takes too (`Store.SaveIfStill`) |
| `race-replace.kdl` | `--replace` against a holder with the name and no record yet killed nothing, and waited for a name nobody was told to give back | the replace kills whatever live run holds the name as it shows up (`Program.AwaitNameLock`) |
| `race-hold-end.kdl` | `tman release`, `tman kill` and the sweep each saved the copy of a detached hold they had read: a transfer that had loaded it brought a released hold back, and one that had completed was undone in the ended record | whoever ends a detached hold does it under the hold-owner lock a transfer holds, after reading it again, never once finished (`Reaper.EndDetachedHold`) |
| `race-hold-detach.kdl` | a `tman release` or `tman kill` that met a `hold --wait` between its admission and its detaching reported success and left it booked | the release reads what the hold is again until it has ended, and ends one that detached under it (`Reaper.EndHold`) |
| `race-stop-goes-on.kdl` | a run stopped to give its room back, seen from outside: whoever reads the store between the stop and the second start must not find it ended, nor a later run in its place | one save from running to queued, and the old place when it joins the line again (`StopOrder.GoesOnLater`, `Admission.ClaimAdmission`) |
| `race-lock-claim.kdl` | the lock sweep unlinking a lock between a claim's open and flock: two runs holding one name | claims hold the sweep's guard shared across both steps; the sweep unlinks only under it exclusively. check and TLC only: the window is inside one FileStream constructor |

Each was checked with its protection taken out, and fails where the code failed: `race-outcome` on
`start → killHeld → read s1 → runnerWrites → resume s1`, `race-admit` on `start r1 → enqueue r2 → exitOk r1 →
read p1 → kill r2 → writeLeft p1`, `race-replace` on `claim a → replaceEarly b → proceed a → giveUp b`,
`race-hold-end` on `hold h1 → read t1 → find r1 → end r1 → write t1`, and
`race-lock-claim` on `openFirst c1 → sweep → openFresh c2 → lockUnnamed c1 → lockFresh c2`. The unit tests in
`StaleCopyTests` force the first two the same way in process.

#### Pause points

`Seams.cs`, compiled only under `TMAN_STATEWALK_SEAMS`, which only the models tiers' build defines
(`-p:TmanStatewalkSeams=true`; `tman.csproj` puts its objects in `obj/statewalk-seams/`). A plain build, a
release and the unit tests' build carry no seam, not even a check that one is off: `SeamsCompiledOutTests`
reads the test build's assembly for the seam names, and CI's smoke step reads the published binary for them.
The driver gives each scenario a directory in `TMAN_SEAMS_DIR`; creating `<point>.arm` there makes the first
process to reach the point take the arm, write `<point>.<pid>.hit` and wait for `<point>.<pid>.go` (two minutes
at most); `<point>.off` switches a point off. The driver waits for the hit on the arm, never on a clock: while
`<point>.arm` is still there the process is on its way, however slow the machine; once it is gone, the process
holds the point or another process took it, and the step says which at once. Only a process still on its way
after 40 s (inside statewalk's 60 s request deadline) is reported as stuck.

| point | where | holds |
|---|---|---|
| `reap.loaded` | `Reaper.ReapOrphans`, after the store is read | a sweep with its copy of every record (`tman list` here) |
| `runner.final` | `Runner.Supervise`, outcome decided, before its save | a runner that has not yet written the outcome; for a run stopped to go on later, one that has saved it as queued and not joined the line again |
| `runner.started` | `Runner.RunAsync`, the command started and marked | the command runs and its record does not say so |
| `arbiter.admit` | `Arbiter.PassHeld`, admission decided, before its write | a pass holding the queue's gate (`tman _arbitrate q` here) |
| `run.named` | `Program.GatedRun`, name lock taken, before any record | a named run that holds the name and has no record |
| `transfer.loaded` | `HoldTransfer.Transfer`, hold read, before its new owner is written | a `tman hold transfer` holding the hold-owner lock |
| `hold.detach` | `CmdHold` with `--wait`, admitted, before the detached record is saved | a hold with a tman process that no longer looks for a kill request |
| `hold.stopped` | `CmdHold`, SIGTERM or SIGHUP handled | proof that the hold knows of the stop before it goes on |
| `hold.end` | `Reaper.EndDetachedHold`, before the lock is taken and the record read again | a `tman release` that found the hold (anything that ends a detached hold passes here) |
| `arbiter.request` (off) | `Arbiter.Request` | every waiter's own passes, so the driver's pass is the only one (fixture `q-slots-1-driver-passes`) |

### The admission models

Two models of what starts past the bookings, and of what still holds it, on numbers replayed from a real host:

- `admission.kdl`: measured admission, `tman start-now`, `tman prio` and the guard (the pressure watcher and the memory floor),
  for two waiters over three sizes of room;
- `admission_lane.kdl`: the light lane and its four seats beside an exclusive run, start-now, measured admission and the guard;
  and an exclusive waiter, asked to start now or not, which starts once no admitted run that ends by itself is left. It is here and
  not in `admission.kdl` because only here the holder can end, so both halves of that rule show.

They are the `admission-rooms` and `admission-lane` tiers of testwalk.kdl (named only: `./test --tier admission` runs both; `.github/workflows/models.yml` runs each
as a job of its own, on every push to main, and before the merge of a pull request that touches a file a pass reads), and their TLC runs in the `tlc` tier.

statewalk's guards read states only, so each model is written by a script of its name (`admission.py`, `admission_lane.py`),
which first evaluates every pass guard in every world a pass reads against an oracle of `Arbiter.PassHeld`, and refuses to
write a model in which a world enables no outcome, two, or another than the oracle's. Edit the script, then
`python3 tests/Statewalk/models/admission.py > tests/Statewalk/models/admission.kdl`.

Their scenarios are the scripts' too (`admission-walks.sh`, `walks.py`), not `statewalk gen`'s: gen writes a refusal scenario
for every reachable world, 8,352 of them here. The walks make every transition and every kind of pass (what it decides, under
which guard, mode and room, for which waiters in which order), each going on from where the last target left it. `statewalk run`
replays every step on the .kdl as well as on tman, so a walk that disagrees with the model is an error.

| machine | stands for | driven by |
|---|---|---|
| `Mode` | the measured switch and margin | `tuning.json` (`measured`, `measuredMargin`), over a machine config that says `observe` and a margin that would break every room |
| `Guard` | Calm, Short (memory, enforced), Full (the floor, enforced), Noticed (judged, not enforced), Unwatched (no fresh judgement), Reopening (one job) | `pressure.json`, written as the watcher writes it, with the replayed host's own judgements' figures |
| `Room` | what the host has in use: Busy fits no waiter, One fits one, Two fits two | the seam `host.usage` |
| `Line` | the order of w1 and w2 | `tman prio --label sw=w2 3` |
| `Waiter` w1, w2 | two runs of one real work, booked and predicted alike | `tman run --queue q`, `tman start-now`, its command's exit |
| `Working` hr | a hold of work already running | `tman hold --running` |
| `Arbiter` q | one admission pass, one action per outcome | `tman _arbitrate q` (the waiters' own passes are switched off) |

The lane's model adds, at the room that fits two waiters, so nothing there waits for want of room:

| machine | stands for | driven by |
|---|---|---|
| `Light` l1, l2 | light runs that ask for 640 MB: l1 by its own history, l2 by the machine config's `light` | `tman run`; booked at 256 MB it is on the lane, at 640 it is not |
| `Seats` | three more light runs, which take three of the four seats | three `tman run`s, admitted by their own joining passes |
| `Booker` | who books the queue: the holder, an exclusive run of the same size, nobody | the holder's exit, `tman run --exclusive` |
| `Sole` e | an exclusive waiter, last in line | `tman run --exclusive`, `tman start-now` |

There a waiter joins with the memory floor shut for the length of its own joining pass, so the pass that admits it is the model's.

**Replayed data.** `tests/Statewalk/replay/admission.json` is numbers only, derived by `derive-admission.py` from traces
copied read-only off the runners (`~/.tman/measured.jsonl`, `pressure.jsonl`, `history/`, `tman queue default --json`) on
2026-12-19: the queue's budget and margin; for each room a real moment of measured admission (memory in use, memory still
to come); the waiters' work (a real history key's peaks and cores, which the driver files in the store so tman predicts
from them); the holder, which stands for the work admitted at those moments (it books what kept the waiters out by
bookings, and is charged the least of the moments' still-to-come; the rest of each moment's to-come is reported as in use,
so tman's free room at each moment is the moment's own); a real container hold's booking; and the guard's judgements.
The light work is a real key too, with its own durations. Other durations are set to an hour, since a charge that decays as a run ages would move a room's band mid-scenario and the CLI
cannot move tman's clock (`MeasuredTests` holds the decay). Only build3's moments span all three rooms; the others' are kept
for their judgements, with the range they did span (`why`). The driver checks the premises as it goes: tman must predict
the holder and the waiters as the replay did, and every admitted run's charge must stay what the replay assumed; a premise
that breaks is a driver fault (the tier is unreadable), never a verdict. Nothing loads a real machine: every number is
recorded.

By design, not a gap: a guard that only observes closes nothing. The models' `Noticed` closes the measured room because memory trouble
is judged now; a pressure gate still closed or reopening in observe mode after the trouble has passed leaves the room open. (The
memory floor's gate is read by the room itself, so a floor that is not open closes it.)

Not modelled: work that joins behind an exclusive waiter, reservations, the starvation bound and backfill (unit tests), cores (the
replay's are checked never to decide, so CPU-capped admission, which only cores start, is `cpu-cap.kdl`'s), and `--also-queue`.

**State pages.** `docs/state/<model>.md` is generated from the model by `state-docs.sh` (its opening comment, a diagram per machine
from `statewalk check`, and `statewalk contract`), never written by hand; the admission tier runs `state-docs.sh --check`, which fails
when a page is not what its model generates. After a model change: `sh tests/Statewalk/models/state-docs.sh`. Today it covers
`cpu-cap.kdl`; add a model to its `models` list to give it a page.

### The core target

`core-target.kdl` is driven in the `races-outcome` tier, each transition once. Every kind of decision a pass makes is an action of its own, so that is every
kind of pass. Two runs share q: one works and books nearly half of the machine's cores, the other asks for more than is left. The other is
an agent's run of a repository in `take-back-repos`, for only such a run starts on what a target above the cores adds; that every other run starts by the cores
is `MeasuredTests`.

- **Driven:** the start or the wait of a real run, by a real pass (`tman _arbitrate q`), and what `tman queue --json` says of the gate and the free cores. The
  driver stands in for the watcher, the tuner and the host's use, as for the admission models: `pressure.json`, `tuning.json` and the seam `host.usage`. As an older
  program it writes no target, and a gate that is shut for switching between threads.
- **Not driven:** how the watcher comes to its word, since the CLI cannot make a machine slow. When the target moves is `CoreTargetTests`, what the runs lose
  `LostTimeTests`, when a program gives the watch up `WatchTurnTests`. In the model these are steps of the world, which the driver writes.

All figures are shares of the machine's own cores, so the scenarios are the same on any machine of four cores or more.

### Two earlier runs

`few-cores.kdl` is driven in the `races-outcome` tier, its pairs as well: each kind of run is asked about. The driver files the earlier runs as history lines, and every answer is the real `tman predict --json`. The
figures (rounding, the limits of the share) are `HistoryTests`, and what fleet-run books from the answer is tested there.

### Runs that yield

`yielding.kdl` is driven in the `races-outcome` tier, each transition once, in the way of the core target. Up to five real runs share q; the line is kept clear
for the head (`--reserve`), and every judgement is a pass of its own (`tman _arbitrate q`).

- **Driven:** who starts and who waits, and what `tman queue --json` says of a run (`yields`, `starved`). The driver stands in for the watcher (`pressure.json`, with
  the share of the yielding runs and who stands still), for the host's use (`host.usage`) and for what each run uses (`<name>.cores`), for no run may really take the machine.
- **Not driven:** that the kernel gives the other runs their cores. tman starts such a run and tells it so (`TMAN_CPU_YIELDS`); the weight is set by whoever starts the work.
  That a run is called starved after five minutes is `YieldingTests`.

#### `host.usage` and `<name>.cores`

The seam of the admission models and the core target's (`Seams.ReplayHostUsage`, compiled only under `TMAN_STATEWALK_SEAMS`, like the pause points):
`host.usage` in `TMAN_SEAMS_DIR` holds `<busy cores> <memory in use, MB>`, and `Admission.MeasureHost` answers with it. `<name>.cores`
holds the cores the run of that `--name` uses, in place of what was measured (`Seams.CoresOf`).

## The driver

`Tman.Statewalk.Driver` speaks statewalk's driver protocol v1 itself (no Statewalk.DriverKit, so the repo
needs nothing from outside nuget.org). It drives the CLI only:

- every scenario gets a fresh `TMAN_HOME` under a temp directory, with `TMAN_HOST_LOAD=off` and no
  inherited `TMAN_RUN_ID`/`TMAN_LABELS`; it never touches `~/.tman`;
- a run's command is `sh -c 'read x < FIFO; exit $x'`, so the driver decides when and how it exits;
- each run or hold carries the label `sw=<instance>`, which is how it is found in `tman list --all --json`;
- tman's CLI has no refusal codes, so the driver reads them from tman's sentence (`already active` is
  `name-taken`, `no live hold` is `not-live`); anything else comes back as `exit-<n>` with tman's words.

A model can only split one command by the room in the queue (`start` / `enqueue`, an exit with or without a
waiter behind it) with guards marked `bound=#true`, which are never probed. That is the model's
bookkeeping, not a tman rule.

## Not modelled

Reservations, starvation, backfill and history-based costs are not modelled, nor exclusive runs outside the
admission models: they are about ordering and arithmetic over many runs, which stay
unit tests.
