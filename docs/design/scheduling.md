# Scheduling design: tman, fleet-run, BeagleTerm, testwalk

Status: **v1, living** (2026-12-20). Changes go through pull requests to this file. Every new
scheduling PR in tman, fleet-run, the BeagleTerm daemon or testwalk cites the section, invariant, model
and scenario it touches. Questions that remain open are tracked as issues, listed in §19. Audience:
the maintainer deciding what to build next.

The fleet scheduler grew one measured fix at a time: sizes learned from past use, the focus rule for
filtered test runs, the unknown-end rule, measured admission, the light lane, CPU-capped admission,
short-run passes, guaranteed starts. Each fix was replayed against the records and helped. None was
checked against the questions every scheduler has to answer: starvation, fairness, priority
inversion, backfill bounds, deadlock, gang jobs, preemption, and the failure modes of a distributed
system. This document answers them in one place. For each concern it gives:

- **Owner:** the one layer that decides it. The core decides and the UIs show.
- **Now:** the mechanism in the code today, with citations.
- **Falls short:** where that mechanism fails, with evidence from records and replays.
- **Policy:** the rule chosen.
- **Invariant:** the policy stated as a property that can be checked.
- **Verified by:** a statewalk model invariant and a FleetSim or replay scenario.

The concerns come first, in sections 3 to 15. Section 16 ranks the gaps by harm and gives the smallest
change that closes each. Section 17 judges the changes in flight against the design. Section 18 is the
verification plan. **A new scheduling rule cites this document: the concern it addresses, its
invariant, and the model and sim scenario that verify it. A proposal that cannot is held.**

Code citations are `File.cs` `Member` in this repository unless another repository is named. Line
numbers drift, so members are named instead. "fleet-run" is `fleet-run` in the dev-setup repository.
"The daemon" is BeagleTerm's session server. Machines are named by size, not by host name.

---

## 1. The system in one page

### 1.1 Layers and what each owns

| Layer | Scope | Owns | Never decides |
|---|---|---|---|
| **tman** | one machine (one store per surface; WSL and Windows on one box are two surfaces of one `physical-host`) | admission and line order on that machine, holds, nested runs, reservations and backfill, measured sizes and predictions, `expectedStartAt`, the pressure gate, CPU quotas, promises on that machine | which machine a job goes to |
| **fleet-run** | the fleet | placement across machines, moves between queues, project caps, CI holds from the runner hooks, the hub ceiling, fleet-wide reports and alerts, the state review | admission on a machine: it asks tman and obeys the answer |
| **BeagleTerm daemon** | the user's window and the agents it launched | which spawns wait for an agent slot (it books each agent-launched CLI a slot in tman's `agents` queue, 5 slots on the hub; user-started terminals are to start at once), the user's overrides (start-now, prio) as UI, over-use messages to the launching agent | admission or placement: it shows what tman and fleet-run decided |
| **testwalk** | one test suite split into batches | the batch queue, the one report and its history, across the machines it is given | machine admission: each worker takes one tman hold per machine |

The rule from which every "owner" line below follows: **admission is local and authoritative;
placement is advisory.** A machine's tman is the only process that can see that machine's bookings,
use and pressure in one consistent read under its queue gate (`Arbiter.Pass`). Anything decided from
a distance (fleet-run's placement, BeagleTerm's panels, testwalk's batch plan) reads a snapshot that
may be stale by the time it acts, so it may only propose; tman disposes.

### 1.2 Resources

| Resource | Compressible? | Consequence |
|---|---|---|
| **Cores** | Yes. Too few cores slow a job down; they never kill it. | May be overcommitted, capped by quota (`Confinement`), and shared. |
| **Memory** (tmpfs included: a RAM-backed `/tmp` is memory) | No. Too little memory means reclaim, swap thrash, and then the kernel or `limits` killing the job. | Admitted only within the booked budget or the measured room (with its margin), under the floor and the pressure gate. The named exceptions are listed below. |
| **Slots** (`slots N`, `--also-queue pg`) | No. A slot is a counted thing: a database, a device. | Counted exactly. Starvation never passes a slot cap (`Admission.Admits`, the final branch). |
| **Agent slots** (tman's `agents` queue, 5 slots on the hub) | No. An agent slot is the hub's attention and memory. | Booked by the daemon for agent-launched CLIs only. |
| **Disk** | No. | Not booked by tman. fleet-run refuses a runner under its 20 GB disk floor at placement. |

**Named memory overcommits.** These are the only ways memory is admitted beyond the bookings and the
measured room. Each is bounded, and each is watched by the floor (which stops new admissions) and, under
§7 A3, by memory shedding:

| Overcommit | Bound |
|---|---|
| The lone-run rule: a run larger than the whole budget starts alone | one run, on an otherwise empty queue |
| The starvation start: a waiter past `S0` starts beside holds and services | one admission past the budget; none while the queue is over budget (`Admits`) |
| A hold of running work | the work is already running; booking it only makes it visible |
| Two surfaces admitting at the same instant | none where the machine keeps one memory account (§7 A7, `machine-memory "on"`); elsewhere one admission per surface, until the next pass |
| An exclusive waiter past `S0` starts beside unfinished *finite* runs, with no cores or memory check (`Admits`, exclusive branch: "past the starvation bound it stops waiting for finite runs too") | not while the queue is over budget; slots still bind. This design adds the measured-room check to it as to the starvation start (§3 S3) |

### 1.3 Job attributes and reporting cohorts

Attributes are orthogonal: a run can be CI, promised and exclusive at once. The policies read the
attributes. Reports use one cohort per run.

| Attribute | Values | Decided by |
|---|---|---|
| origin | user (started from the window, or acted on by the user's override), agent, CI | the daemon's spawn decision; the `kind=ci` label; the caller identity (§14 O4) |
| execution | finite, hold, service, nested | `tman run`, `tman hold`, `--service`, `TMAN_RUN_ID` (`Admission.Undrainable`, `NestedAsk`) |
| exclusivity | ordinary, exclusive | `exclusive true` |
| size | light (named, or 3+ runs ≤ 256 MB, ≤ 0.25 cores, p90 ≤ 30 s: `LightLane`); front-of-line (20 to 35% of the machine); promised (≥ 35%, or declared); other | the prediction, against the machine's budget |
| commitment | none, draining, promised | §3, §15 |
| owner | repository (from the checkout's git origin, as tman reads it since 0.26), then agent | §4 |

Reporting cohorts, first match wins: **CI** (origin CI), **big** (≥ 5 GB or ≥ 8 cores in the recorded
booking), **short** (predicted median ≤ 3 min), **small** (the rest of the finite runs). These are the
classes FleetSim reports (`Score`), always taken from the recorded booking so that a rule that resizes
bookings does not move runs between cohorts.

### 1.4 The constants that bound everything

These are the numbers the bounds below are made of. Changing any of them changes a bound, so a change
cites this table.

| Constant | Value | Where |
|---|---|---|
| Arbiter pass cadence / waiter backstop | 5 s / 10 s | `Arbiter.PassEvery`, `Admission.IdleBackstop` |
| Starvation bound `S0` | 5 min of line time (time the pressure gate held the line does not count) | `Admission.StarvationBound`, `Admission.InLine` |
| `backfill-until` `B` | 15 min by default, never under `S0` | `Admission.BackfillUntil` |
| Reservation lapse `Rl` | 30 min | `Admission.MaxReservationWait` |
| Queue timeout | 8 h | queue `queue-timeout` |
| Priority step / range | 5 min / −9..+9, so up to 90 min apart between two runs | `Admission.PriorityStep`, `MaxPriority` |
| CI head start | 10 min where configured (`priority { kind "ci"; head-start "10m" }`, on the two busiest runners; at most 2 h) | `QueuePriority` |
| Light lane | 4 seats per queue, and 8 for services, each at most 256 MB / 0.25 cores | `LightLane` |
| Unknown end | "its age again", at least 2 min | `Admission.PredictedEnd`, `Again` |
| Cap floor (CPU-capped admission) | half the predicted cores, and at least 1 | `Admission.CapFloor` (capped branch) |
| Kept room in `machine.gate` (§7 A7) | written again every 30 s, void after 2 min | `MachineGate.RenewKeepEvery`, `HostLoad.Fresh` |
| Measured margin | 0.10 of the budget (0.02 to 0.5) | `Measured.DefaultMargin` |
| Age of the other surface's memory reading | 2 min; older, and work that needs the machine's account waits (§7 A7) | `HostLoad.Fresh` |
| Pressure reopen | 1, then 2, then 4 jobs, 30 s apart | README "A struggling machine" |
| CI bypass (today; removed by §5 I2) | 300 s, then a running hold | dev-setup `job-started.sh` (`FLEET_CI_ADMIT_WAIT`) |
| Promise threshold / window | 35% of a machine (the early plays used 20%) / moment no earlier than join + 20 min and no later than join + 60 min (the early plays used a 30-min window) | FleetSim `Setting.Big`, `Within` (0.29) |
| Proposed: slip budget | 5 min initial, to be set from the projection-error data of §13 E4 | §3 S2 |
| Proposed: front-of-line shift / fair-share penalty | 20 min for 20–35% runs / 0 to 15 min, τ = 1 h, applies at Σ D ≥ 0.25 | §15 PM1, §4 F2 |
| Proposed: backpressure | 16 waiting runs per repository, fleet-wide | §4 F3 |
| Proposed: hung / idle hold | 3× p90 (2 h with no history) / no CPU for 2 h | §3 S4, §8 D4 |
| Proposed: promises | grace 2 min; at most 3 outstanding per machine | §15 PM5, PM7 |
| Proposed: shedding | two readings; ≥ 512 MB; SIGKILL after 10 s; reclaim 15 s; stuck at 30 s | §7 A3 |
| Proposed: retries | backoff 2 s × 2, cap 5 min, full jitter; 5 attempts; moves 3 | §11 N7, §8 D6 |
| Proposed: black hole / returning machine | 3 infra failures in 10 min / unreachable > 10 min | §11 N9, N8 |
| Proposed: intent records | kept 30 days on the runner | §11 N3 |

### 1.5 Principles

Every policy below applies one of these.

- **P1. Aging, never lanes.** A precedence is a bounded shift of a job's line time (`Admission.LineTime`):
  the CI head start, `prio`, the front-of-line shift of a 20 to 35% run, and the fair-share penalty
  proposed in §4. Two runs' line times can differ from their join times by at most the *spread* of
  these shifts (§3 INV-S4), so precedence alone cannot starve anyone. Three things bypass the line, each
  bounded on its own terms: the light lane (4 tiny seats, and 8 for services), the user's `start-now` (which still needs
  measured room), and a hold of work that is already running. (CI's bypass after 300 s is a fourth
  today; §5 I2 removes it.)
- **P2. Local admission is authoritative.** See §1.1.
- **P3. Never hold while waiting.** A principal that holds a booking does not wait for another
  booking, slot or lock. If it must, the wait is bounded and everything is released on timeout. This
  is the rule that rules out deadlock (§8). It was learned the hard way: a test runner gridlocked
  the 32-core runner by holding a queue booking while it waited for a Postgres slot.
- **P4. Compress cores, never memory.** Overcommit and cap cores; book memory at a prediction that
  errs high, with a margin. The named overcommits of §1.2 are the only exceptions.
- **P5. Ends err late, and nothing is unprojectable.** The ends of admitted runs and passers, which
  decide who may pass whom, are long ends (p90, the stretched duration of a capped run). A run with no
  estimate gets a finite one (its age again, at least 2 min), not "unknown", because "unknown" froze the
  line (§3). That estimate is *not* late for a young run, so it is used only where an early end is the
  safe side (deciding a waiter's projected start, which lets passers through only by the rules below);
  promises, which an early end would break, treat a no-history run as never ending (§15 PM3).
- **P6. Overcommit is expected; waiting is the signal.** Bookings over budget or a run over its
  booking are recorded for the predictions and alarm nobody. Action is taken on waits, sustained
  slowdown, or a severe spike (§14).
- **P7. Offline is normal.** Every fleet action survives a machine sleeping, a network moving, or
  either end restarting. A timeout never loses work silently (§11).
- **P8. Durations on a monotonic clock; wall time only for display and promises across machines.**
  Every duration a rule reads (in-line time, `S0`, `B`, the cutoff, leases, grace, backoff, deadlines)
  is measured on a monotonic clock that does not jump with the wall clock, and a run's record stores
  its monotonic marks with the boot they belong to. A machine that slept or rebooted does not count the
  gap as waiting: on wake, the gap is excluded from in-line time as pressure-held time is, so nobody
  becomes starving or draining merely because the lid was closed. Wall time appears only in what
  people read and in values sent between machines, which travel as durations measured from receipt
  (`expectedStartInSeconds`, `promisedInSeconds`, `--waited-seconds`, `--not-after` taken from the
  runner's own probe).

### 1.6 Which estimate is used where

| Use | Estimate | Why |
|---|---|---|
| A standing run's end, for passes and projections | **proposed:** p90, then its age again; CI hold: its job's p90; other holds and services: never. **Today** (checked): median, then p90, then age again | `Admission.PredictedEnd` (0.28 branch). Moving to p90 makes projected starts later, so promises and `P0` err late; it changes which passes qualify in both directions, measured by stream-of-shorts |
| A passer's end | p90 (stretched by §7 A4 if capped); a passer with no duration history has no end and may only fit beside | `BackfillEndsFirst`; errs late |
| A later hold's end, passing a hold past `B` (0.28.3) | its job's p90 wall time: a CI hold's from its job's history, a peer surface's CI hold (`on=peer`) from wall-only history of that job (`bucket\|ci:<job>\|<class>\|peer`, released holds only, once each, whoever released them); no history, or a waiting hold whose start cannot be projected, and it passes only by fitting beside | `BackfillEndsFirst` true, or `KeepsTheHeadsStart`, as for any drainer; a waiting hold drains nothing for finite runs, which still pass it by the plain rules. A peer job's use is measured on the peer, so none is filed here, and its prediction reports cores and memory as null (`wallOnly`) |
| A drainer's projected start | the earlier of the booked projection and (where `measured "on"`) the measured one | admission accepts a run that fits by either (`Admits`), so the start is when the first of them fits; built from the ends above, so it inherits their late bias |
| The ETA shown to people (`expectedStartAt`) | the waiter's projected start with every waiter and promise ahead of it standing (earlier drainers at their projected starts and p90 durations) | one figure, the one the line protects (§14 O2). **Today:** the measured room only, each waiter ahead as if it started now, one with no history for 5 min; those behind are left out (to 0.29.0 they counted too, and one with no history never ended: against 2,401 looks at 570 recorded waits, 2026-12-26, that was within 10 min of the real start in 42 %, and is now in 63 %; no figure in 39 % and 27 %) |
| Promises (`Earliest`, `Keeps`) | booked figures (bookings and predictions), not measured room | a promise must hold even if measured use grows to the booking |
| Memory booked | p90 peak × 1.1, latest peak as a floor; sizes: 5 clean runs' highest × 1.25 | `History.MemHeadroom`, `Sizing` |
| Memory still to come for an admitted run | the rest-of-run p90 peak per tenth of its life (`restPeakMb`), less what runs of its key had used by the same tenth (§13 E5) | `Measured.ToComeMb` |
| Cores still to come for an admitted run | half its booking less what it uses, in its first minute only (reported as `startingCores`); then none, for the host's busy cores show it. A hold: half of its booking less the most it used, in its first minute only | `Measured.ToComeCores` |

### 1.7 Index: concern → policy → invariant → check

| § | Concern | Policies | Invariants | Model | Sim scenario | Gap |
|---|---|---|---|---|---|---|
| 3 | Starvation | S0–S6, S2a, S3a–S3d | INV-S1–S6, S3b, S3c | `backfill.kdl`, `pass-cutoff.kdl`, `ci-hold-drains.kdl`, `starved-ci-hold.kdl`, `hold-outside-load.kdl`, `ci-hold-place.kdl`, `start-now-limit.kdl`, `starving-beside-holds.kdl`, `hold-starvation-bound.kdl` | stream-of-shorts, never-ending-hold | 1, 2, 8 |
| 4 | Fairness | F1–F5 | INV-F1..F3 | `fairness.kdl`, `share-cap.kdl` | one-project-flood, mixed-dimensions | 11, 20 |
| 5 | Priority inversion | I1–I5, I2a | INV-I1..I4 | `hold.kdl`, `admission_lane.kdl` | never-ending-hold, ci-burst | 2, 4, 12, 16 |
| 6 | HOL / backfill | H1–H4, C1–C9 | INV-S2, backfill.kdl's three, INV-C1–C4 | `backfill.kdl`, `class-ceiling.kdl`, `class-ceiling-passes.kdl`, `class-ceiling-children.kdl`, `class-ceiling-config.kdl` | short-run-pass, projection-error | 1, 25 |
| 7 | Admission / overcommit | A1–A7, A9, A10 | INV-A1..A11 | `admission.kdl`, `cpu-cap.kdl`, `memory-shed.kdl`, `machine-memory.kdl`, `measured-start.kdl`, `peer-never-ends.kdl`, `vm-hold.kdl`, `small-vm-reserve.kdl`, `too-large.kdl`, `recent-peak.kdl`, `peak-projection.kdl` | peaks-together, capped-stretch | 5 |
| 8 | Deadlock, livelock, holds | D1–D7 | INV-D1..D4 | `gang.kdl` | joint-runs, stuck-hold | 10, 17 |
| 9 | Gang jobs | G1–G4 | INV-G1, G2 | `gang.kdl`, testwalk `batches.kdl` | suite-across-machines, worker-lost | — |
| 10 | Preemption, draining | R1–R4 | INV-R1, R2 | `memory-shed.kdl`, `drain.kdl` | maintenance-drain, guard-oscillation | 14 |
| 11 | Distributed | N1–N10 | INV-N1..N6 | `move.kdl`, `partition.kdl`, `idle-takes.kdl` | burst-after-return, herd, stale-earliest, partition, skew, black-hole | 6, 7, 15 |
| 12 | Utilisation | W1–W3 | INV-W1 | admission models | pack-vs-spread | 18 |
| 13 | Prediction | E1–E6 | INV-E1 | `sizes.kdl` | `tman-replay predict`, capped-stretch | 19 |
| 14 | Observability, control | O1–O5 | INV-O1, O2 | admission models | recorded (reason breakdown), alert-replay | 3, 9, 13 |
| 15 | Promises | PM1–PM8, PM3a | INV-P1..P5 | `promise.kdl` | promises, promise-behind-hold, two-promises | 2 |
| 22 | Two versions on one machine | V1–V5 | INV-V1..V6 | `swap.kdl` | — (`tests/CrossVersion/swap.py`, real programs) | — |

---
## 2. Prior work this replaces or keeps

- dev-setup `docs/fleet-scheduler.md` ("One scheduler for the fleet", a proposal) was scored by four
  reviewers over four versions. Its median rose from 6.0 to 6.7, short of the target. Kept from it:
  the owner table, the fixed Windows/WSL memory split (kept where the machine has no shared account, §7 A7), "no lock across a call
  between sides" (A7's lock is a file held open during one pass, which its holder's death releases; no call is made to the other side under it), and its
  firm-job delay allowance, which becomes the slip budget inside §3's cutoff. Dropped: the Monte Carlo
  line simulation (50 to 200 draws for every admission). Its purpose, tolerating projection error, is
  served by a cutoff after which no new run may delay a drainer, with the budget set from the measured
  projection error (§13 E4). The gate
  between sides stays out of scope until its open problems close (§10); freezing is built (§23, rule 2).
- The replay notes of the 0.28 work (FleetSim, tman PR #78) list six sim scenarios. All six are in §18.

---

## 3. Starvation and aging

**Owner:** tman, per machine. fleet-run only moves a waiter that tman reports starved.

**Now.**
- *Line order.* A waiter's place is its line time (`Admission.LineTime`): the time it joined, less
  the CI head start, less `prio` × 5 min. `Admission.Position` and every reader order by it.
- *Backfill.* A later run may pass an earlier waiter that cannot fit. Against a plain waiter it
  passes unless both histories say it would still be running when the waiter could start
  (`BackfillEndsFirst`, `onlyWhenItFits`).
- *Draining.* From `backfill-until` (15 min) a waiter **drains** the queue (`Admission.Drains`), and
  so does a reservation's holder from the moment it joins. A drainer is passed only by a run
  predicted to end first (`BackfillEndsFirst`), or by one taken to run for ever that still leaves the
  drainer's projected start no later (`KeepsTheHeadsStart`, 0.27).
- *Starvation bound.* Past 5 min of line time a waiter starts as soon as no finite run is admitted,
  even beside holds, services and outside load, one admission past the budget
  (`Admits`, `StarvationStarts`). Until `B` that is at most a quarter past the cores, and not while the pressure gate says slowed (§7 A9). A run idle for 2 h (A1) is not waited for either, by a waiter that ends
  and whose memory and slots fit beside it: a server started without `--service` never ends, and nothing says so.
  The rule and every projection of a start (by the bookings, by the measured room, in the report) ask that
  one question (`StartsBesideIdle`): where they differ, later runs pass the waiter for as long as the idle
  run lasts, or none passes at all. An idle run of another queue that also books a slot here is judged as
  in its own queue. A starving run that needs the idle run's memory or slot waits for it to end. It keeps its place in
  line meanwhile, so a later starving run that only this rule could start waits with it, until the earlier one's queue
  timeout at the latest: a known limit, as it was before 0.28.7. A starving hold or
  service waits for it too, being charged the idle run's booking; for them it is projected to stay, so one that fits only
  after it has ended keeps no place in line (§8, exclusion (a)). An exclusive run waits until its own
  bound. Model `starving-beside-idle-run.kdl`. Time the pressure gate held the line does
  not count (`InLine`).
- *Holds behind a starving or exclusive run* (0.28.3). A later hold keeps no place behind a waiter that
  the starvation or exclusive rule starts beside holds whatever they book (`StartsBesideHolds`: an
  exclusive run, or a starving finite one) **while the hold leaves the bookings within the budget** and
  takes no slot the waiter needs. The rule then starts the waiter as soon as the admitted finite runs
  end (and, for a starving run, the peer surface is idle), whatever holds are admitted, so such a hold
  delays nothing. A hold that would take the bookings past the budget (it fits only the measured
  room), or that comes while they are past it, keeps its place like any later run: past `B` the waiter
  drains, and the hold passes only by ending first or fitting beside. Until 0.28.3 every such waiter
  counted, whatever held it back: beagle-ab 2026-12-21, a 4-core build run waited 52 min, past the
  bound from its fifth minute, while later CI holds (1-2.5 cores, some `on=peer`) were admitted at
  once, some on the measured room past the budget the rule needs. Two waits that could never end are
  excluded, here and wherever a hold keeps its place: a waiter nothing projected will ever let start
  keeps no place against a later hold (`StartReachable`, INV-D3), and a hold taken by an admitted
  run's own work (`RunRecord.WithinRun`, from `TMAN_RUN_ID`) keeps no place in line at all. Whether the
  peer is busy is not asked. A first version (reviewed as #117) also kept a hold waiting while the
  peer was busy, which made the peer's CI job's hold here wait for the peer: §8. Model:
  `starving-beside-holds.kdl`.
- *Unknown ends* (0.28, PR #76). An admitted run with no history, or past its p90, is projected to
  take its age again, at least 2 min (`PredictedEnd`). A CI job's hold ends as that job has. Before
  this, one such run made every start unprojectable, and nothing passed.
- *Reservations* lapse after 30 min (`LapsedReserver`).
- *A waiting hold drains for later holds* (0.28.3). A waiting hold drains nothing for finite runs: its
  admitted peers' owners may queue finite work behind it, which must still pass it. A later **hold**, though,
  used to pass it whenever the projection could not say it would still be running when the waiting hold
  could start (`BackfillEndsFirst` null passed). A hold with no wall prediction, or beside admitted holds
  whose end nobody predicts, always got null, so a stream of small holds could pass a big one for ever:
  beagle-ab 2026-12-21, a 4-core, 8 GB CI hold waited 45 min and was given back `no-room` while later
  holds (lint jobs, peer-surface CI jobs, a 30-min model job) were admitted at once. A waiting hold is now
  a waiter like any other for later holds (`Drains`): before `B` a plain one, from `B` a drainer, passed
  only by ending first or fitting beside its projected start. The §8 exclusions apply: a waiting hold that
  nothing projected lets fit keeps no place (its room kept by holds no history ends or by outside load, or
  larger than the budget while the peer is busy, where `Fits` admits a hold larger than the budget only on
  a queue empty on both sides), and a hold an admitted run's work took keeps none in line. To keep the safe
  passes, a peer surface's CI hold (`on=peer`) is predicted its job's wall time from wall-only history,
  filed once per hold and only for a hold that was released, not one killed or whose owner died (its use is
  the peer's, so none is filed). A release is not always the job's end: the Windows broker also releases
  when it stops or finds the job's worker gone, which files a wall time shorter than the job's. A queued CI
  hold on this surface already carries its job's prediction from the moment it joins (`History.PredictJob`).
  A first version (reviewed as #115) bounded it from `S0` with ends-first alone and kept the two waits §8
  excludes. Model: `hold-starvation-bound.kdl`.
- *The limit on passes* (after 0.28.8). S3b acts. S2's cutoff with S3's projection, S1 for a CI job's hold, and S6 are **recorded and hold nobody
  back**: replayed, the first two made no wait shorter (§17.1, *The cutoff and the drain*). They are what points 1 to 3 below asked for. Models: `pass-cutoff.kdl`, `ci-hold-drains.kdl`, `starved-ci-hold.kdl`, `start-now-limit.kdl`.

**Falls short.** Points 1 to 3 are why the limits were made. All three still hold while the limits only record.
1. *No cutoff once a waiter drains.* Each pass is judged on projections, and every error that
   lengthens the drainer's wait goes uncounted: a passer over its p90 (one in ten by definition), an
   admitted run over its median, a hold admitted past, outside load that grows. Passers keep coming,
   each harmless on paper. The replay notes say so directly: "Per-pass bounds alone starve big jobs
   (100 × 3 min)." Recorded: the longest big-job wait in the fleet replay was 104 min on the recorded
   week under 0.27, and 378 min at 1.5× load; 0.28 cut those to 61 and 137 (PR #76, 16 shaken plays).
   Shorter, but the set of runs that can delay a drainer still grows without limit.
2. *A head behind a never-ending hold.* `StartEta` projects holds and services never to end, so a head
   whose missing memory is held by a container or agent hold has no projected start that "fits".
   `KeepsTheHeadsStart` then refuses every passer, while the starvation rule would start the head
   beside the hold the moment the finite runs end. The projection does not model the rule. The
   replay notes record this as the priority inversion actually seen (§5).
3. *A CI job's hold drains nothing for runs.* It drains for later holds only, so finite runs keep passing it for as long as they fit.
   A merge batch's shard waited out its 45 min that way (2026-12-23). (A lapsed reservation used to drain nothing either; since 0.28 it drains
   past `backfill-until` as any waiter of its age does.)
4. *The queue timeout is the only unconditional bound, and it drops the job.* After 8 h a waiter ends
   as `queue-timeout`. The outcome is right (`infra-failed`), but nothing warns before it beyond the
   fleet-wide 15/45 min alerts.
5. *Pressure time is excluded without limit.* A machine whose gate stays closed for hours accrues no
   line time, by design. It needs its own alarm.

**Policy.**
- **S0. Thresholds are on time waited, never on shifted line time.** `S0` and `B` are measured on the
  waiter's own in-line time (`InLine`: time since it joined, less time the pressure gate held the line),
  never on `LineTime`. Shifts (`prio`, head starts, the fair-share penalty) change *order* only. So a CI
  run or a 20 to 35% run is not starving or draining at join. Drain status is sticky: once a waiter
  drains, no later change of `prio` or penalty undoes it. *Checked in code (0.28 branch):* this is
  already so. `Starving` and `PastBackfill` (which `Drains` uses) read `InLine` = now − `QueuedUtc` (or
  `AlsoFreeUtc` for a run also waiting on another queue, plus what it waited here before that queue last filled up), less pressure-held time;
  `LineTime` is used only to order. `InLine` never decreases while a run waits, so drain status is already sticky; only a run that waits for
  another queue is out of this line, at 0, while that queue is full, and then goes on from where it was. A move
  re-joins with a new `QueuedUtc`, which N4 fixes.
- **S1. Every finite waiter, and every CI hold, drains by `B`.** (For later *runs* a CI hold's drain is recorded only: §17.1.) The reservation lapse stops excluding a
  waiter from draining; since every reserver is past `B` when it lapses, a lapse then ends nothing but
  the label. The lapse's purpose, that a reserver must not idle the machine, is served by S2:
  fits-beside passes stay open after the cutoff. A CI job's hold (a hold with a `job` label, not a container's
  and not of work already running) drains like a finite run (its end is its job's p90). Other holds drain for later holds only: their
  owner's work may be queued behind them. Work an admitted run is itself waiting for (`WithinRun` or `OuterId` names a run that is admitted
  here, or the peer's) passes a CI hold as before, or that run, which the hold waits for, would never end (§8). Where the gates keep some runs out
  for memory, work whose `OuterId` is admitted here also passes a run that lacks memory, for as long as the outer run lives: several such runs, one
  after another, can keep a large one waiting that long.
- **S2. A backfill cutoff per drainer.** (Recorded only by default: the next drainer is stamped, and nothing is held back by it, §17.1. `pass-cutoff "on"` makes it hold on one machine.) When a waiter that drains is the next to be drained for, tman stamps on its record its
  projected start `P0` (§1.6) and its cutoff `C = P0 + slip-budget`. If it has no projected start yet
  (S3's last case), both are stamped when it gets one. They are immutable and survive tman restarts
  (they are on the record). A move re-stamps them on the new machine, since a projection made on one
  machine means nothing on another; the moved run keeps its age (§11 N4). The cutoff clock pauses while
  the pressure gate holds the line. Then:
  - Before `C`, a later run may pass the drainer by either existing rule: it **ends first** (its p90
    end ≤ the drainer's current projected start, *and* ≤ `C`; a run with no duration history never
    passes this way), or it **fits beside** (the drainer's projected start is no later with the passer
    taken to run for ever, `KeepsTheHeadsStart`).
  - From `C` on, only fits-beside passes remain, and the drainer's place is frozen against *every run
    not admitted by `C`*, whenever it joined and whatever its shifts or later fair-share changes: such a
    run may start ahead of the drainer only by fitting beside it. The only runs ahead are earlier
    drainers (each frozen the same way at its own cutoff). A fits-beside passer cannot delay the drainer in the
    bookings however long it runs, so the machine is not idled for it.
  - Bypasses after `C`: a light run is admitted only if it fits beside. The user's `start-now` and a
    hold of running work are admitted regardless; they are the two named exclusions from the bound
    below, and each is recorded on the drainer.
  - *When the cutoff binds.* `C` is kept as time in line (`CutoffSeconds`: the drainer's `InLine` when it is stamped, plus the time to `P0`,
    plus the budget), so the pause under the pressure gate needs no second clock. A waiter nothing here could ever let in
    keeps nobody back, before `C` or after it (`StartReachable`). Work an admitted run waits for is not held by it, as in S1. `P0` counts the starvation start beside holds (S3).
  - *Who is stamped.* Only the waiter that is next to be drained for. `P0` counts the running work and not the drainers ahead, so stamped
    behind another drainer `C` is too early by all of that one's own run, and room the waiter cannot use yet stands empty. The drainers ahead
    are a closed set and each has or gets its own cutoff, so every one's turn comes. One ahead with no `P0`, and a hold that only later holds
    wait behind, keep nobody's stamp back.
  - *As built, the line keeps its order.* No waiter is moved by a stamp. A head start is at most 15 min and `B` is never under it in the fleet's
    config, so whoever joins after a waiter began to drain cannot get ahead of it by a head start: the runs ahead of a drainer are a closed,
    finite set from max(`B`, head start) on. Only the user's own `prio` can still move a run past a drainer. That is a third
    deliberate, recorded act beside `start-now` and a hold of running work. The order of commitments below is what a promise needs (§15), and comes with it.
  - `scheduler { slip-budget "5m" }` sets the budget; `"off"` keeps the per-pass rules alone.
  - **One total order of commitments** (this rule and §15 PM3a are the same rule, written once here).
    A *commitment* is a drainer (from the moment it began draining) or a promise (from the moment it
    was made). All commitments on a queue form one list ordered by commitment time, then run id. The
    list decides everything between commitments:
    1. A commitment is never refused on account of a later commitment, at any pass. A drainer that
       crosses a later promise's moment starts anyway, and the promise is re-made with cause
       `yielded-to-older`; a promise whose run starts after a later drainer's cutoff is not a pass of
       that drainer.
    2. A commitment is protected against every *later* commitment and every non-commitment by its own
       rule: a drainer by its per-pass rules and its cutoff, a promise by `Keeps`.
    3. After a drainer's cutoff `C`, nothing that is not earlier in the list starts ahead of it except
       by fitting beside it, or as one of the two named bypasses (the user's `start-now`, a hold of
       running work).
    4. Plain waiters (no commitment) are ordered among themselves by `LineTime`; a waiter's shifts never
       move it past a commitment.
    After `B` this is conservative backfill for commitments only, and unrestricted backfill for
    everyone younger than `B`. §6 discusses the cost.
- **S3. Project the rule, not just the resources, but never past memory.** *Today* (checked) the starvation branch of `Admits` checks
  no cores or memory at all, only "not while over budget" and slots. This design changes that: the
  starvation start beside holds, and an exclusive run's start past `S0`, require the waiter to fit the
  *measured* room (holds charged at their measured use, the margin
  waived); it overrides the booked budget, never measured memory (A6 row 5). So a drainer past `S0`
  whose blockers, once the finite runs end, are only holds, services and outside load is projected to
  start at the last finite end *if it fits the measured room then*. If it does not fit even then, it has
  no projected start: reason `hold <id>`; any run that fits now is admitted (the head cannot start before
  the hold shrinks, so nothing is taken from it); the state review raises it after `S0`; and `P0`/`C`
  are stamped when the hold's measured use falls enough for a projection.
- **S3b. A starved CI hold starts beside what never ends.** A run past `S0` starts beside holds; a hold does so only on an empty queue, because
  holds let past the budget beside other holds piled up (22 cores booked on 6, 2026-12-12). So a CI job's hold behind containers that
  take the cores for days waits out its 45 min every time. It is started past the booked **cores** when all of this holds:
  it is a CI job's hold past `S0`; everything admitted in the queue says of itself that it never ends (a service, or a hold with
  `kind=container`; not a lease, an agent's hold or another CI job's, and never a guess from age); the peer surface is not busy with work of its
  own; its slots are free; and it is within the limit on starts past the cores (§7 A9). **Memory is never overbooked:** its booking fits the memory budget beside the
  bookings, and it fits the memory really free above the reserve in a fresh reading of the machine its job runs on (`on=peer`: the
  Windows machine's). With no fresh reading, or no room in it, it keeps its place and its note says which. The started hold does end, so the
  next starved hold no longer finds only never-ending work: one at a time per queue, also when several starve at the same check.
  **It keeps a place in line only for a start it can make** (INV-D3): with nothing admitted that ends, a hold the limit past the cores still
  keeps back holds no later run back, except one that never ends (a service would keep it out for good). The head start put a hold of 7 minutes before a run of 16 that could start, and nothing would
  have started until the hold was 15 minutes old. A run queued behind a service that waits can still wait that long.
- **S3c. A starved CI hold starts beside load nobody booked.** A run past `S0` starts beside outside load, because nothing says when that ends. A hold beside other
  bookings did not, and since nothing could start it, it kept no place either: a 6-core run queued 27 minutes after a 2.5-core hold was started past
  the budget beside that same load, and the hold ran out of its 45 minutes (12-core runner, 2026-12-24, 16:19 UTC; the outside load of that minute was not recorded,
  so this is the reading of the rules and the bookings, not of a trace). A CI job's hold past `S0` now starts when only holds and services are
  admitted, its booking fits the budget beside theirs, and only the outside load keeps it out. The bookings stay within the budget, so holds
  cannot pile up as they did on 2026-12-12. Memory is not taken past what is there: the hold fits beside the outside load too, and a fresh reading shows its
  memory free. Not while the peer surface is busy, and on a slowed machine only from `B`. Such a hold keeps its place in line; one without the memory
  does not (INV-D3).
- **S3d. Every pass says why.** A start that goes before an earlier waiter of its queue writes `passed` to `measured.jsonl`: the first waiter it went before, how many there
  were, how long that one has waited and for what room, and the rule that allowed it. Before this only passes that relied on a drainer's projection, or that a limit
  would have refused, left a trace, so the reason for the others had to be worked out from the bookings. It decides nothing. Not recorded: a hold for
  work that already runs, a pass in a second queue the run also books, and going before a waiter that its class or another queue's slot holds back. **No limit on the number of
  passes:** the cutoff (S2) is that limit, counted in delay and not in starts, and its replay gave no reason to turn it on (§17.1).
- **S2a. Edge rules that keep waits finite.** Work whose memory the machine could not give even when idle
  does not wait for that much. The most it could give is known where the machine keeps one memory account (§7 A7): the machine
  less the user's reserve and the VM, not what is free now. A run is booked at that most and starts alone once that much is free; a hold, whose figures are what
  its owner needs, is refused with `too-large`, what it asks and the most there is (INV-A8). It is asked at join and on every look, since the
  VM's size or an edit of the config may say so later. A size that is unknown or not fresh refuses nothing (a VM started again smaller counts at its old size for up to the 2 minutes a reading is fresh, as in the account), and a hold of running work is recorded, never refused.
  A stated limit: what Windows itself holds beyond the user's reserve with every program closed is not known to be permanent, so work between
  what that leaves and the most still waits out its timeout.
  Without the account the lone-run rule starts such work alone. A light run past 4× its p90 keeps its seat but is charged
  as an ordinary run from then on, and its key loses the light classification until 3 clean runs. When
  tman is unreachable on the hub, the daemon falls back to counting its own 5 agent slots rather than
  admitting agents without limit; the user's window terminals never wait (F5).
- **S2b. A drainer drains every queue it waits in.** A run with `--also-queue` that drains in its main
  queue also drains each other queue it waits on, with the same `P0` and cutoff for its slot there: a
  later run needing that slot passes it only by the per-pass rules. All-or-none acquisition prevents
  deadlock; this prevents the slot and the cores from being free at alternating moments for ever.
  Between runs that need the same slot the whole wait counts, the time the slot was taken included: past `B`, or once the queue
  drains for it, an older run is passed for it only by one that ends before it could start. The slots of all such older runs count
  together. For everyone else it stands in line only while the slot is free for it (`Admission.SlotTurn`; model `slot-turn.kdl`).
  Nested work that books nothing but such a slot waits in the line of the queue with the slots. It leaves a free slot to an older run
  that has waited past `B`, but only until it has itself waited `S0`, since that run may lack room the nested work's parent holds
  (`Admission.SlotOwedTo`; model `slot-turn-nested.kdl`).
  Not covered: other runs of different main queues, holds, and `start-now`.
- **S2c. `exclusive strict`.** A run that needs the machine alone for correctness (ports, whole-machine
  E2E, benchmarks) declares `exclusive strict`: it never starts beside a finite run, only when none is
  admitted, and drains from joining. Plain `exclusive` keeps today's behaviour (checked: past `S0` it
  starts beside unfinished finite runs), which makes it a preference with a 5-min limit.
- **S3a. On a machine where measured admission only observes.** Measured room is computed on every
  machine; `observe` means it never admits *more* than the bookings allow. It is still used in the safe
  direction: it may refuse a starvation start or an exclusive start past `S0` (S3), and it may withdraw
  a promise (PM4). It never admits a run the booked rule refuses. Where no measured reading exists (a
  machine without the sampler, or a reading older than 30 s), the starvation start falls back to
  today's rule (one admission past the booked budget, none while over) and the wait note says
  `measured: unavailable`.
- **S4. Guarantees per class, stated honestly.** Three different things are promised, and the table
  keeps them apart: an *SLO* (a p90 target on the recorded load), a *conditional bound* (holds when
  none of the listed exclusions apply), and the *unconditional bound* (the queue timeout, at which the
  run ends `infra-failed` with an alarm before it).

  | Class | SLO (p90 wait, recorded load) | Conditional bound | Alarm |
  |---|---|---|---|
  | user terminal (window) | 0 | not queued by the agent cap (on the daemon branch) | — |
  | light | next pass (≤ 5 s) | a seat frees when a light run ends (p90 ≤ 30 s; no hard end) | lane full or guard closed > 5 min |
  | agent spawn (agent slot) | ≤ 5 min | none: a slot frees only when an agent exits (agent slots never end on their own) | 15 min (the daemon's `stalled`), naming the five holders |
  | short | ≤ 2 min | as finite | 3× SLO |
  | small | ≤ 10 min | as finite | 2 × `B` |
  | CI | ≤ 5 min | as finite (a CI hold drains, S1) | 15 min, or a job failed `no-room` (I2a) |
  | big | ≤ 20 min (replays: p90 5 to 8 min, longest 61) | as finite | 45 min |
  | promised | starts by its moment | its moment + grace | a miss (§15) |
  | exclusive | ≤ `S0` + the admitted runs' remaining p90 | starts once no finite run is admitted, or past `S0` beside unfinished finite runs too (checked: `Admits` exclusive branch), never beside another exclusive run or ahead of an earlier reservation holder | 2 × `S0` + the longest admitted p90 |
  | hold (not CI) | as finite | as finite, but drains nothing | as small |
  | `start-now` | next pass when the measured room fits | none: it waits for room, never past it, and where it would delay a protected waiter it is refused on a machine with the window's key, else recorded (S6) | the reason, shown at once |

  **The closure property for a finite drainer.** Let `T_pre` be the latest actual end of the finite
  runs admitted before the drainer's cutoff `C` (every run admitted before `C`, whether it was ahead of
  it in line or passed it). This is a closure property, not a time bound: it says which runs the drainer
  can wait on, and the time follows from their actual ends. The time figures the scenarios check are
  separate (stream-of-shorts' head wait against `B` + slip budget + the p99 of the runs ahead). If the drainer is the earliest drainer in line, it starts no later than one pass after
  `max(C, T_pre)`, unless one of these holds it: the guard is closed; a maintenance drain; a counted
  slot held by a hold; an admitted exclusive run; the peer surface's work; the user reserve; a user
  `start-now` or a hold of running work admitted after `C`; a fits-beside passer that outgrew its
  booking under measured admission; growth of a hold or of outside load within its booking that
  leaves too little measured room; or a promise made before the drainer began draining (§15 PM3a; at
  most `promises-per-machine` such intervals, each its run's p90). After `C`, nothing else can be
  admitted ahead of it, so the set of runs it waits on is fixed. This bound is on *actual* ends, not
  estimates: a run in that set that never ends holds it. So tman flags any run in a drainer's `T_pre`
  set that passes 3× its p90 (or, with no history, 2 h) as `hung` in the drainer's wait note and to the
  state review; it does not end it (R1). A later drainer's bound is the earlier drainers' bounds plus
  its own runs ahead.
- **S5. A queue timeout is reached only through an alarm.** At half the queue timeout, tman marks the
  waiter `overdue` in `tman queue --json`, and fleet-run's state review raises it, naming the reason
  from the wait note (§14).
- **S6. `start-now` passes the line, not a protected waiter.** The concern: `start-now` was unbounded. Anyone could ask for it, any
  number of times, and it passed every waiter. On beagle-ab, 2026-12-24, one agent started two of its own runs that way (3 cores after
  14 min in line, 2.8 cores after 78 s). Both passed a run that had waited 43 min at the first of them and a merge batch's hold.
  - *Protected* are a waiter of the kind the queue's `priority` names (the CI holds, a merge batch's among them), a waiter past
    `backfill-until` (a drainer, S1), and a promised run (§15).
  - A `start-now` is refused while the run would delay a protected waiter: that waiter has a projected start, and it is later with the
    asked run beside it for ever (the *fits beside* test of S2). The refusal names the waiter, how long it has waited, its projected start
    and when the asked run is expected to fit; the command exits 5 and leaves the run its place in line.
  - A refusal takes away the request and nothing else. While the cutoff and a CI hold's drain only record (§17.1), the ordinary rules may
    still start the run past that waiter, as they would have without the request.
  - The user's own request, proven by the window's token (O4), starts it all the same, and is recorded on the waiter it passed. A
    `--reason` is text: it is recorded and decides nothing, and so is a caller's word that it is the user or the window.
  - *Record-only until a machine takes the token.* The user's own click must never be refused for want of a token, so the limit and
    the token are installed together. Where tman has no window key yet, it logs what it would have refused
    (`start-now-would-refuse`, with the protected waiter and both projected starts) and starts the run as before. Until then it is
    judged only at the pass that starts the run, since there is nothing to tell the caller.
  - Never refused: a run that is itself a protected waiter and an earlier commitment than the one it would delay (the one total order
    of S2: the held-up run itself may be started, but not past an older one); the work of an admitted run, since the
    protected waiter may be waiting for that very run; and any run while the protected waiter has no projected start (S3), for
    refusing it would serve nobody.
  - A hold asked for delays an older plain run only by a slot or by the machine's own memory (§7, A7): the starvation rule (S3) starts
    that run beside a hold past the queue's budget, so the hold does not make it later. Another CI hold it does delay.
  - *Whose work a run is* is read from tman's own record, never from the caller: `TMAN_RUN_ID` is a string anyone can set, and today's
    `WithinRun` is that string. A run counts as the work of admitted run P only when tman finds the asking process, as it joins, in the
    memory scope P's record made (`Nesting.ProvenScope`) or below a process P's record names by pid and start time. The finding is stored
    with the run. Without it (another id, a peer's run that cannot be checked here) the run is an ordinary one for S6; it still has its
    ordinary place in line, so real work that could not be proven is never stuck because of S6.
  - It is judged under the queue's gate twice, by one function: when it is asked, so that the caller hears it at once, and at the pass
    that would start the run, since a waiter may join or become protected in between. Refused at the pass, the request is taken off the
    record with the same reason, and logged (`start-now-refused`).

**Invariants.**
- `INV-S1 drains-by-B`: a finite waiter or CI hold with in-line time ≥ `B` is a drainer, and stays one. (For a CI hold and later runs: true of the
  recorded judgement, not of what starts, while §17.1 stands.)
- `INV-S2 no-pass-after-cutoff` (true of the recorded judgement, not of what starts, while §17.1 stands): at or after a drainer's cutoff `C`, nothing is admitted ahead of it
  except a run already ahead of it in line when it began to drain, one the user moved ahead by `prio`, a fits-beside passer, a user `start-now`, work an admitted
  run waits for, or a hold of running work; every run admitted ahead
  of it before `C` was projected to end by `min(C, projected start)` or to fit beside it.
- `INV-S3 starving-starts`: a waiter past `S0` with no finite run admitted is admitted at the next
  pass, unless, until `B`, §7 A9 holds it (too far past the cores, or the machine is slowed), or it does not fit the measured room, or a counted slot, an admitted exclusive run, the
  peer surface's work (of what never ends there, only its memory: A7), the user reserve, the guard, a maintenance drain or a promise's moment holds it.
- `INV-S3b starved-hold-starts-alone`: a CI job's hold started past the booked cores stands beside never-ending work only, at most one such
  start is unfinished in a queue, and no such start takes the memory booked past the budget or the memory really free below the reserve.
  While the hold may not start yet and nothing admitted ends, it holds no run back that ends. Models: `starved-ci-hold.kdl`, `ci-hold-place.kdl`.
- `INV-S3c startable-hold-is-not-passed`: while a CI job's starved hold fits the budget beside the bookings of holds and services and its memory is really
  free, the starvation rule starts no later run past the budget (a `start-now`, a light run, an admitted run's own work, a busy peer surface and a
  slowed machine before `backfill-until` are outside it); and no hold is started past the bookings by S3c. Model: `hold-outside-load.kdl`.
- `INV-S4 aging-bounded`: for any two finite waiters a and b, neither a bypass (light lane, user
  `start-now`, running hold), if a joined more than the shift spread before b, a is ahead of b in line. The spread is the largest possible difference between two runs' total
  shifts: 90 min of `prio` (−9 against +9), 15 min of fair-share penalty, and the head starts a single
  run can carry (the CI head start, 10 min where configured, plus up to 20 min front-of-line), so
  135 min at the configured head start (a head start set to its 2 h maximum adds 110 min; `short-first` adds its own time, 10 min where it is on). Nearly all of
  it is the user's `prio`, which only the user can set (§14 O4). Among agents' runs, which may only
  lower their own `prio` (to −9, 45 min), which carry no CI head start, it is 45 + 15 + 20 = 80 min.
- `INV-S5 every-waiter-starts` (liveness, TLC, with the queue timeout disabled in the model).
  *Fairness assumption, stated:* strong fairness of admission per waiter — a waiter that is admissible
  at infinitely many passes is eventually admitted. The environment assumptions: every finite run ends;
  every *finite* hold (a CI job's) is released; the guard reopens; no maintenance drain; no waiter needs
  more than the machine. Under these, every finite waiter is eventually admitted or cancelled by its
  owner. Several starving waiters are admitted one pass at a time, in commitment order. Removing the
  cutoff must break `no-pass-after-cutoff` (safety), which is the protection-removed check.
- `INV-S6 start-now-delays-nobody-protected` (recorded only until the machine has the window's key): no run started by a `start-now` without the window's token gives a protected waiter a later
  projected start, except as an earlier commitment or as an admitted run's own work by tman's record; and none is refused when it would not.
- **Day-long holds are outside the bounded-wait claims.** Agent holds and container holds legitimately
  last for days. They are not waiters the bounds speak of, and the bounds do not assume they end. Their
  own rule: such a hold is admitted like any hold, it never queues behind itself (its own work runs on
  its booking, I1), it drains nothing, and while it stands the space it books is simply not part of the
  machine for the bounds above. A waiter that needs its memory, or its cores beside other work, has no bound (a run larger than the cores it leaves
  starts alone: INV-A6), only the `hold <id>`
  reason and the state review's alarm.

**Verified by.**
- Model: `tests/Statewalk/models/start-now-limit.kdl` (S6); its variants without the limit, with a reason, a claimed
  user or a claimed parent run taken at the caller's word, judged only when asked, refusing an admitted run's own work, and refusing where nobody is delayed must each fail. Replay cases, beagle-ab 2026-12-24:
  `1b587275` (01:40Z) and `68dabffb` (01:44Z), started by `start-now` past `e297c2b1` and the CI hold `86bd45f1`; and for the cutoff
  (S2) the CI hold `c681bd70` (01:16Z), let past `e297c2b1` 18 min after that one joined.
- Models: `ci-hold-drains.kdl` (S1 for a CI hold: later runs stop passing it, and the work an admitted job waits for does not; without that
  exception the walk ends in a deadlock) and `starved-ci-hold.kdl` (S3b: variants that start two at one check, count a lease as
  never-ending, or do not read the free memory must each fail). Replay: merge batch 86's shards, and what S3b costs ordinary runs.
- Model: `tests/Statewalk/models/pass-cutoff.kdl` (S2): passers that overrun their p90, before and after the cutoff. Without the cutoff,
  or with a passer exempt from it, the walk must fail.
- Model, still to come: extend `tests/Statewalk/models/backfill.kdl` with a second drainer and a lapsed reserver
  (`drains-by-B`). Add a `head-behind-hold` world for S3 (one admitted finite
  run, one hold, a head that fits the measured room only once the finite run ends) and one where it
  does not fit even then. `every-waiter-starts` under TLC with the fairness assumptions above.
- Sim: **stream-of-shorts** (100 runs of 3 min, one every 30 s, behind a 10 GB head on a 32-core
  runner). Pass if the head starts within one pass of `max(C, T_pre)` in every play, short-run p90
  ≤ 2 min, and short runs keep starting after `C` whenever they fit beside. **never-ending-hold** (a
  container hold holding part of the head's memory, plus the recorded short stream). Pass if the head
  starts ≤ last finite end + 1 min when it fits the measured room then, and passers run meanwhile.
  **recorded** at 1× and 1.5×: longest big wait must not exceed 0.28's 61/137 min, and CI p90 must not
  rise more than 25% (PR #76's rollback rule).

---

## 4. Fairness across projects, agents and the user

**Owner:** tman decides order on each machine, fair share included. fleet-run applies backpressure on
submission. The daemon decides which spawns wait for an agent slot. The user sits outside all three:
see the user's precedence below.

**Now.**
- *Order is first come, first served* by line time, plus the CI head start and `prio`
  (`LineTime`). Nothing counts how much one project or agent has already had. Fifty runs from one
  agent's loop join ahead of a second project's first run, and are served first.
- `prio` is self-service. `fleet-run prio` and `tman prio` accept −9..9 from anyone with ssh to a
  runner, and fleet-run's `keep_place` raises a waiting run's `prio` label one step per 5 min it
  waited, up to 9 (`fleet-run.sh` `keep_place`). That is a second aging on top of tman's line time,
  so a fleet-run waiter ages twice as fast as one started with a bare `tman run`.
  `fleet-run prio --project` writes a priority file on the *caller's* machine only.
- *Project caps:* `fleet-caps` warns about worker counts. It refuses nothing. The earlier proposal's
  "a project over 60% of a side's cores or memory starts nothing more" was never built. (A fleet-wide
  percentage cap does not fit this fleet: one 32-core runner is over half of its cores, so one project
  using it alone would exceed any such cap.)
- *Agents:* the daemon books every agent-launched CLI a slot in tman's `agents` queue (5 slots on the
  hub; `FleetAllocations.AdmitAgentAsync`), and fails open when tman is absent. The user decided on
  2026-12-20 that user-started terminals start at once, after a user's terminal waited 5 h 23 min
  behind five agent slots; that change is still on a branch (`fix/user-spawns-start-at-once`). The
  daemon's queue controls already let an agent only start or move its own run and only *lower* its
  own project (`FleetQueueControl`), but tman and fleet-run enforce nothing of the kind.
- *The user on a runner:* `user-reserve` keeps cores and memory no queue may book
  (README "User reserve"). The user's own load eats into the reserve first.

**Falls short.**
1. No share accounting at all. A project that floods a runner gets that runner, and nothing measures
   how often that happens: neither the records' reports nor FleetSim break waits down by owner yet
   (§18 adds it).
2. Precedence is unauthenticated and self-service, so it inflates: any agent can claim `prio 9`,
   and `keep_place` hands `prio 9` to every run that waits 45 min. Once everyone is at 9, `prio`
   means nothing.
3. Memory-bound and CPU-bound machines are judged by one dimension each. The 32-core runner is short
   of memory and the 12-core one is short of cores (median 0.37 free cores at admission). A share
   counted in cores alone would favour the memory hog on the first, and the reverse on the second.

**Policy.**
- **F1. Decayed dominant-resource demand, per owner, per machine.** This is decayed-usage fair share
  with a dominant-resource metric. It is *not* DRF allocation and does not inherit DRF's
  strategy-proofness; it only orders the line. For each owner o and resource r ∈ {cores, memory, each
  counted slot of a queue with ≥ 2}, tman keeps an exponentially weighted average of the fraction of the machine's budget the
  owner's admitted runs *used* (measured cores and memory; slots held), with a 1-hour time constant:
  `u(o,r) ← u(o,r) · e^(−Δt/τ) + (use(o,r) / budget(r)) · (1 − e^(−Δt/τ))`, τ = 3600 s, updated at each
  pass, and `D(o) = max_r u(o,r)`. **Waiting never adds to an owner's own penalty**: an owner whose runs
  only wait has `D = 0`, so its penalty is 0, while its presence raises n and so raises every
  over-share owner's penalty. Waiting is rewarded, never penalised. A flood at submit is F3's job, not
  F2's. Slots count only in queues with two or more of them (holding a 1-of-1 database is the whole of
  it by definition, and says nothing about fairness). The owner is the repository tman reads from the checkout's git
  origin (0.26's `repo`); a run with no repository is owned by its agent (the daemon's process identity,
  §14 O4), never a free-form label, so a flooder cannot reset its share by renaming a label. There is no
  hierarchy: agents within one repository share its penalty.
- **F2. Fairness is a bounded penalty in line time (P1).** Among the owners with a run waiting or
  admitted (n of them), `share(o) = D(o) / Σ D`, `fair = 1/n`, and an owner's waiters move back by
  `Δ(o) = clamp(15 min × (share(o)/fair − 1), 0, 15 min)`. It is only a penalty: an owner under its
  share gets no bonus, so the shift spread stays 15 min. It applies only when n ≥ 2 and Σ D ≥ 0.25. A
  bounded penalty orders the line; it is not a service guarantee. A backlog submitted long before a
  late owner still runs first, and F3 is what limits a backlog's size. Δ is recomputed once a minute,
  not every pass, and the gate has hysteresis (on at Σ D ≥ 0.25, off below 0.15), so the line does not
  oscillate. The user's own runs (origin user, F5) carry no penalty, whatever repository they are in.
  *Built first, smaller:* `fair-turns` places an agent's run 2 min behind its join time for each other run of that agent waiting or running in
  the queue, at most 10 min, stamped once when it joins (`TurnBackSeconds`). No clock, no hysteresis: the order of two waiters never changes. By agent, not
  by repository: by the `session` label, else `agent`, which fleet-run fills with the run's own name; the label is the caller's word. The bound stays inside F2's 15 min, so INV-S4 holds as written. F2 itself is not built.
  *Built beside it:* `short-first "10m"` places a run that is over soon (`ShortHead`: a median of 3 min at most over three or more runs like it) that much ahead of
  its join time, by the same stamp. On one runner on 29 December 579 of 900 runs took under 3 min, used 16% of the core time and waited 40 h. Replayed on
  recorded days, short runs waited 7.2 → 5.2 h on that runner and 6.7 → 4.5 h on the next, runs over 10 min 1.6 → 2.0 and 3.3 → 3.3 h, CI 0.4 → 0.8 and 1.2 → 0.9 h; on
  two small runners all runs together gained nothing. The replay waits less than the runners do, so it shows the direction only. Not above
  the CI head start, or a short run passes a CI job that came first. It adds itself to the spread of INV-S4: a run waits for the short ones of that time and no later ones.
- **F3. Backpressure, not refusal: a soft cap.** fleet-run counts an owner's (repository's) waiting
  runs across the fleet from the probes it already makes. Above 16 waiting runs per repository, a new
  submission waits on the client side, holding nothing anywhere (P3), until the count falls. It is a
  soft cap: concurrent clients that probe at once can overshoot it by their number. A held submission
  accrues no line age (its ledger age starts when it is sent), waits in submit order per repository,
  and is reported as `backpressure` in the fleet view; a hold longer than 15 min is raised to the state
  review like a long wait, so waiting moved outside tman's queues is still measured. The user's own
  submissions are never held.
- **F4. `prio` belongs to the user; aging belongs to tman.** `tman prio` and `start-now` record who
  asked. The daemon offers them only on the user's click; its rule that an agent may only *lower* its
  own project (`FleetQueueControl`) moves into tman, the one owner (§14 O4). fleet-run's `keep_place`
  stops raising `prio`: a waiter already ages in tman, and a moved waiter keeps its age (§11 N4).
- **F5. The user's precedence is capacity, not order.** The user never competes in the line. The user
  gets (a) the `user-reserve` on each machine, which no queue may book, (b) window terminals that
  never wait for the agent cap, and (c) `start-now` and positive `prio`. Nothing an agent does can take
  those away.

**Invariants.**
- `INV-F1 fair-shift-bounded`: 0 ≤ Δ(o) ≤ 15 min for every owner; Δ = 0 when n = 1 or Σ D < 0.25.
- `INV-F2 no-agent-promotes`: no waiter's priority is above 0 unless the user set it.
- `INV-F3 backpressure-holds-nothing`: a submission held by F3 has no booking, hold or queue entry on
  any machine.

**Verified by.**
- Model: a new `fairness.kdl`, with two owners, one flooding and one arriving late, and a `Share`
  machine per owner (Under, Fair, Over). Invariants: `fair-shift-bounded`; the late owner's first run
  is ahead of every flooder run that joined less than Δ(flooder) before it.
- Sim: **one-project-flood** (one project submits 200 short runs at once on the recorded window). Pass if,
  with F2 and F3 together, the other projects' p90 wait rises no more than 20% against the window
  without the flood, and the flooder's last run finishes no more than 15 min later than under FCFS. **mixed-dimensions** (the
  CPU-bound and memory-bound runners played together; informational until the 12-core runner is
  calibrated, §13 E3). It is measurement only (report each owner's dominant usage and the penalty it drew)
  until the 12-core runner matches. FleetSim gains a per-owner breakdown of waits for both.

---

## 5. Priority inversion

**Owner:** tman, for every inversion inside one machine. fleet-run, for CI holds and moves. The daemon,
for agent holds.

**Now.** The cases that exist, and what each does today:

| Case | Inversion | Today |
|---|---|---|
| A big head waits on memory held by a never-ending hold (container, agent) while small work streams past | high waits on low, unprojectably | no pass (`KeepsTheHeadsStart` false); the head starts when the finite runs end, by the starvation rule |
| A hold's own work queued behind other work while the hold's booking sits idle | the holder waits on the waiters | `HoldOfSameWork` lets a run with the same `task`/`step`/`run` labels use the hold's booking; otherwise it books again |
| A CI job's hold waits, then the hook re-books it `--running` past the budget after 300 s | CI jumps the line over everyone, uncounted | `job-started.sh` re-books with a `::warning` |
| A low-priority exclusive run holds the queue | everything waits for one run | bounded by the exclusive run's own end; no `--max-time` required |
| A CPU-capped run holds a slot or runs exclusive | a slow run holds what others need, slower because of the cap | the quota stays at its floor until the run ends |
| A reservation's holder is low-priority | later high-priority runs wait behind it | the holder is the first reserver by line time, so `prio` moves it; non-reservers wait or pass by the per-pass rule |
| A nested run waits for a slot its parent does not hold | the parent's booking idles while its child waits | the nested run books the slot itself and says so; bounded, since no slot holder waits for cores (README "One run in several queues") |
| The five gridlock: tests held a queue booking while waiting on a Postgres `flock` | classic hold-and-wait | fixed by `--also-queue` (all or none); the `flock` users have been moved off |

**Falls short.**
1. The container-hold case is unbounded for the small runs behind the head: they wait for the head,
   the head waits for the finite runs, and nothing passes. §3 S3 fixes the projection. The hold's
   charge was also too high: FleetSim charged long-lived holds their lifetime peak and judged the
   busiest runner 1.54× as full as measured admission did. `holdpeak` 0.4 fits the record (PR #78).
2. CI holds escape the budget after 5 minutes. That is a CI lane, which breaks P1, and it is the case
   recorded as 22 cores booked on a 6-core surface.
3. `HoldOfSameWork` depends on labels the caller must remember to pass. A hold's work that misses
   them books twice and waits behind its own hold's memory (fleet-sched-live's
   `waits-for-its-own-hold` detector).

**Policy.**
- **I1. Work under an admitted hold never queues (inheritance by nesting).** Anything a hold's owner
  starts runs on the hold's booking, the way a nested run does. The CI hook exports `TMAN_RUN_ID` of
  the hold into the job's environment. The daemon does the same for an agent hold. Label matching
  stays as the fallback.
- **I1a. Nesting needs a real parent that pays** (`Nesting.cs`, model `nesting.kdl`). `TMAN_RUN_ID`
  is a claim, so tman checks it against the live records before it skips anything:
  - a live run (or hold) that books cores or memory: nested as before, with no queue, no project
    slot, no booking and no ceiling;
  - a live run tman started un-nested that books nothing (no queue): nested only while the child is
    inside that run's own memory scope, matched whole (`Nesting.ProvenScope`): a cgroup leaf by its
    full path, and a `tman-<its id>.scope` unit only where systemd puts one (below the user manager,
    in slices), never a directory of that name made inside another unit's delegated cgroup.
    `TMAN_MEM_SCOPE` names the scope, but it is a string any caller can set, so it is never proof on
    its own. The bound is the
    scope: a nested run never leaves it (its own `limit-mem` is dropped, a `max-cpu` it would need a
    new cgroup for is culled instead), so the whole tree stays under the parent's ceiling and any CPU
    quota the scope carries. Test: `RunCeilingTests.AnUnqueuedParentsChild_AskingForMoreThanTheParentsCeiling_StaysInsideIt`;
  - a live run on this surface that joined no queue, and whose scope does not hold the child (no limit or
    ceiling, no systemd user session, Windows): nested, joining no queue and booking nothing, but under its
    own limits and the machine's ceiling, which no parent's scope holds for it. This is no way past the
    queue that `--no-queue` on the child is not, so queueing it protects nothing (P1), and it can wait on
    its own parent: 0.28.4 queued it, and bt-e2e's servers on Windows waited behind the room their run
    had reserved by a hold on the other surface, until the run gave up (2026-12-22). A run that did join
    a queue and books no cores or memory there (a slot alone) is no such parent: its children book as
    their own (`parent-unbounded`), as those of an unbooked run on the peer do. Such work should still
    name its reservation (`TMAN_RUN_ID=peer:<hold id>`), so that it is linked to what pays for it;
  - a live hold that books no cores or memory (an agent hold, which books one slot): the run books its
    own cores and memory and is held to the ceiling. Its record names the hold (`outerId`), not a
    parent. The same work of such a hold found by labels (I1's fallback) is treated the same way.
    Labels are only the fallback: when `TMAN_RUN_ID` names a live hold, that hold decides, and a
    label match with another hold is not read;
  - a run that books as its own under a live parent (that hold, or a run that books a slot alone)
    never books a slot the parent's tree already holds, whether its main queue or an also-queue asks
    for it (`Nesting.SlotsFor`, `AlsoFor`), and is refused one the tree lacks (`nested-needs-slot`,
    D5). The tree is every run it is part of: up through `parentId` and `outerId` (`Nesting.HeldAlong`),
    so a nested run of a hold's work reaches the hold, though the work itself holds no slot. A tree
    deeper than the walk's bound (16 records) is not known whole, so a run that would wait for a slot
    is refused (`nested-needs-slot`) rather than judged on part of it;
  - a parent whose record shows no admission (`parent-not-admitted`), or an id no live record has, made
    up or ended (`unknown-parent`): not nested, and the run books as its own. Admission stamps
    `AdmittedUtc` and leaves the record `Queued` until the runner has started the command and saved it
    `Running`, so a child that starts at once reads that shape; it is admitted
    (`Nesting.IsAdmitted`). A parent with no queue saves its record only after its command has
    started (the record carries the child's pid), so it marks itself starting first
    (`runs/<id>.starting`, `Store.MarkStarting`): a child that finds the mark waits for the record, and
    stops after 60 s with `parent-unsaved` (exit 75, an infrastructure stop) rather than book beside a
    parent that may hold what it asks for. The mark names the runner that wrote it (pid and start), so
    a mark whose runner died before it could take it back (killed, or a throw between the start and the
    save, which now takes it back too) is no start under way, and the sweep removes it; a mark an older
    tman wrote, which names no runner, counts for 60 s. Without the mark the wait is the short
    `ParentSaveWait`, and the short waits of one slot walk end together, so ancestors that ended and
    were compacted cost it once, not once each;
  - a peer that does not answer has said nothing of the hold: it is asked 3 times, a second apart, before its
    step books as its own, and the step's record keeps why (`notNested`), since a server started in a hidden
    window shows its stderr to nobody. A step further down, inside a live run here that joined no queue, nests
    under that run while the peer is silent: naming the reservation must not be worse than not naming it;
  - a parent ends its tree before it is released: `tman release` refuses a hold (admitted, by
    `Nesting.IsAdmitted`, not by a `Running` state) while a run is its work: a live record naming it as
    `parentId` or `outerId`, a starting mark naming it (a run whose record is not saved yet), or a run
    on the physical-host peer naming `peer:<hold>`; and it refuses when the peer's store does not
    answer within 10 s, since that work cannot be shown absent (a peer store with no `runs/` directory
    has had no tman run there, and has no work). The release and a run about to nest each write
    before they read: the release marks the hold releasing (`runs/<id>.<nonce>.releasing`) and then looks; the
    run writes its starting mark and then looks at the hold again (`Nesting.VerifyParentStillHolds`),
    stopping with `parent-released` (exit 75) if it is going. A run under `peer:<hold>` looks in the
    peer's store, for the hold's release mark and its record, and a peer that does not answer stops
    it too. Of two that cross, one sees the other, on one surface or across two (model
    `nesting-ids.kdl`). Both marks are written whole (a temporary file renamed over the mark), so a
    rewrite never shows a reader an empty one, and a run that cannot write its mark does not run. Each
    names the process that wrote it: a release killed mid-scan, like a runner killed mid-start, leaves
    a mark that stops nothing once that process is gone, and the sweep removes it. Each release writes
    a mark of its own (`runs/<hold>.<nonce>.releasing`), never over another's: the sweep reads a mark,
    finds its writer dead and deletes it, two steps apart, and a shared name let a release that wrote
    between them lose its mark to that delete. On Windows both marks are replaced as a record is
    (`StoreRename.Replace`) and read sharing delete, so a reader never refuses the rewrite. Across the
    surfaces a writer cannot be asked whether it lives, so a mark there counts for 60 s from its
    write. `--force` marks the hold releasing too, releases it whatever runs under it, and names the
    runs left, which run on with nothing booking them. A hold is still ended under its work in two
    ways: `--force`, and the sweep ending a detached hold whose owner process is gone
    (`Reaper.EndIfOwnerGone`), whose tree is then the owner's leftover. Where this surface has no
    physical-host peer configured, the peer's store cannot be found, so a release here cannot see
    work there; and a broker restart that loses its holds is the known gap: its jobs re-book (below);
  - `peer:<id>`: a record of the physical-host peer surface. A Windows runner's CI hold is booked in
    the WSL surface's tman (its NETWORK SERVICE jobs cannot own a hold on Windows), while the job's
    steps ask the Windows tman, and dev-setup's broker passes them `peer:<hold id>`. The record is read
    from the peer's store through the channel admission already uses (`physical-host ... peer`,
    within `PeerTimeout`), and judged by the same rules. A WSL peer whose share gives no answer (Windows refuses
    `\\wsl.localhost` to a scheduled task's S4U logon, every time) is read inside its distro with `wsl.exe`, never
    starting one that is stopped (`WslPeer`): the record, and for the second look a fresh release mark, in the same
    order as on the share. The first walk ignores that mark on either way in, and nests. Each hop of the walk is read where its id
    lives, so a run a peer-nested step starts reads the step here and its parent on the peer. A non-hex id is never read. A peer that
    cannot be asked (no physical-host peer configured, no answer in time) shows nothing, so the step
    books as its own (`unknown-parent`), and the note says why: a record of a schema this tman does not
    read is named as such (a joint waiter's schema is read, as a parent not admitted yet). A peer hold's slots are the peer's queues, never a queue of
    the same name here. Known limit: a job the broker re-books after a restart lost its hold keeps the
    old id, so its later steps book as their own.

  Before this, any value nested. A made-up id skipped every queue, booking and the ceiling, which is
  gap 9's self-service precedence again, this time without even a flag. It also made the CI hook's
  fixed `ci-<runner>` work by accident, so the hook now exports the job's real hold id. The order of
  rollout follows from that: dev-setup ships the hook change first (the real id nests under 0.27 too),
  and the tman rule follows.

  **Why the model missed four faults, and what changed.** An independent review of the first version
  found four the model had passed: a parent admitted but not yet saved `Running` read as queued; a
  hold's work booking an also-queue slot its hold held; a hold's work's nested run waiting for a slot
  while the hold kept another; and `TMAN_MEM_SCOPE` trusted as a string. Each was outside what
  `nesting.kdl` could say, not a violation it overlooked:
  - it modelled the parent's state as the runner holds it in memory, not as the child reads it from the
    store, so the window between admission and the saved `Running` did not exist in it;
  - the hold's work could only ask for a slot its hold lacked, so "asks for one it holds" had no state,
    and `no-circular-wait` held because the only action was the refusal;
  - "inside the parent's scope" was a fact of the parent's state, so a child outside the scope with
    the variable set could not be written down;
  - there was one level of work: nothing ran under the work, so the `outerId` link was never walked;
  - its unprotected variants were hand copies that nothing ran, and they had already drifted.

  So a model is written from what the deciding process can observe (the record, `/proc/self/cgroup`),
  every input the code branches on gets a state in it, including the ones the rule says are harmless,
  and each protection is shown by a variant that takes it out and fails: `nesting-unprotected.sh`
  makes the variants from the model itself and runs in the races tier, the code before each
  fix among them. A model whose invariant can only hold because no action can break it proves nothing.

  A second review found the same shape again: the slot invariants held because nothing could reach
  the waiting states, and a variant only added the forbidden move. Slots are now a resource in the
  model (free, or held by a hold), the wait is a real move guarded by what the code reads (the tree
  holds no slot), and a variant takes the guard away. The same review added four cases the model
  could not say: the walk crossing to the peer at a later hop, a named hold against a label match, a
  parent whose record is not saved yet, and a release under running work (twelve variants).

  A fourth review found two guards in the model that the code did not have. `nesting.kdl` let a
  peer's hold end only while no step nested under it, and let a hold be released only from `Running`
  with the work's record saved, so the invariants held; the code read neither the peer's store nor a
  run whose record was not saved, and asked `State != Queued` where admission is `IsAdmitted`. A
  guard on an environment action is a claim about code, and nothing checked the claim: the variants
  only take out guards someone already knew were protections. So each guard on a release, an end or
  a wait now names the code that enforces it, and has a variant (the code without it) and a .NET
  test that fails on the code before the fix; a guard nobody can point to code for is a fault in the
  model. The same review found a third kind of state the models lacked, the process that dies
  between two writes: a runner killed between its starting mark and its save, which the `.starting`
  model had no state for (`DiedStarting`), and a run that decided, then marked, then started, which
  the release model had collapsed into one step (`Decided`, `Marked`, `Verified`). Seventeen
  variants.

  A fifth review found the same omission one level out. The release model's run lived on the hold's
  surface, so the cross-surface run (a step under `peer:<hold>`, whose verify returned at once) had
  no machine, and "one sees the other" was proved only for the case that had it. And the marks were
  modelled as atomic and immortal while the code wrote one in place (truncate, then write) and left a
  release's behind when the release died. The lesson is the third reading of the same rule: every
  writer the model has must be modelled as able to stop between any two of its steps, every reader on
  every surface that acts on the rule needs its own machine, and a protection argued for "the run"
  holds only for the runs the model names. The models now have a peer run (`rp`) and a releaser that
  dies mid-scan (`ReleaserDead`), and two more variants.

  A sixth review found the cleanup of that fix modelled as atomic: the sweep that removes a dead
  releaser's mark reads it and deletes it in two steps, and the model had no sweep at all, so a later
  release writing the same name between them went unseen. The rule, a fourth time: a cleaner is a
  writer too, with its own steps, and a file two writers can write is one whose reader's verdict
  can be stale by the time it acts. The model now has the sweep (`sw`) and the release's scan apart
  from its end (`Scanned`), and the variant with one shared name fails. The claim about a dead
  releaser is scoped to its own surface: across the peer its mark counts for 60 s.
- **I2. CI ages; it does not jump.** Drop the `--running` re-book. A CI hold gets the 10-min head start
  (P1), drains from `B` like a finite run (S1), and, as a hold, never waits for its own work. If CI must start within N minutes, the runner's
  project declares promises (§15) and gets a promised start, which is admitted by the same rule as
  everything else and counted in the budget.
- **I2a. What the CI job does while its hold waits.** The runner job is already dispatched by GitHub,
  so after the 300 s, the hook no longer re-books. It waits on, and the wait note shows the job as
  `ci-waiting`. If it is still waiting at the job's own timeout budget less its p90, the hook fails the
  job as `infra-failed: no-room` with that cause in the job log. GitHub does not re-run a failed job by
  itself; a re-run is the workflow's own retry step where one exists, or a person's. A CI job the
  runners can never fit then shows up as a failure with a cause, not as a hidden overcommit.
- **I3. Exclusive runs carry a time limit.** `exclusive true` requires `--max-time` (default 2 h), so
  the inversion it causes is bounded by a number on its record.
- **I4. The projection models the starvation rule** (§3 S3), so a head behind a hold is projectable
  and passers fill the gap safely, as long as the head fits the measured room beside the hold.
- **I5. A capped run that blocks others is un-capped first.** When cores free up, a CPU-capped run
  that holds a counted slot, runs exclusive, or is what a drainer waits on is raised toward its
  prediction before any new admission is made. Its quota never goes down after admission.
- **I6. A capped run is never ended for being capped.** Its `max-time` and `stall` limits are predicted ÷ granted cores times as long, and stay so
  when it is stopped and starts again, because `max-time` counts the slow start too (`Admission.LimitStretch`; model `capped-limits.kdl`). A run
  whose result depends on its speed says so (`cores=whole`, or `cpu-capped-not` for its repository) and is not capped.
**Invariants.**
- `INV-I1 no-self-wait`: no waiter is the descendant, or the same work, of an admitted hold.
- `INV-I2 ci-in-budget`: a CI hold is admitted only by `Admits` (or as a running hold of work that
  already exists, which books it in full).
- `INV-I3 exclusive-bounded`: every admitted exclusive run has a finite `MaxTime`.
- `INV-I4 blocker-uncapped-first`: no admission is made while a capped run that blocks a waiter is
  below its prediction and the freed cores would raise it.

**Verified by.**
- Model: extend `hold.kdl` with "the owner starts work": the work must run without a second
  admission (`no-self-wait`). Add an exclusive run with a time limit to `admission_lane.kdl`.
- Sim: **never-ending-hold** (§3). **ci-burst**: 20 CI holds in 2 minutes on the 32-core runner
  beside the recorded window (repeated on the 12-core runner once that is calibrated, §13 E3). Pass if
  no booking exceeds the budget through the CI path, and CI p90 ≤ 10 min with the head start alone.

---

## 6. Head-of-line blocking and backfill correctness

**Owner:** tman.

**Now.** `Arbiter.Pass` walks the line in order and admits every waiter that `Admits` allows. What may
pass an earlier waiter:

| Earlier waiter | A later run may pass if … | Code |
|---|---|---|
| plain, before `B` | it fits now, and not both histories say it would still run when the earlier one could start; a service always would, so it passes the first waiter only where that one's projected start is no later with it running, and where one with no projected start can still start | `BackfillEndsFirst(onlyWhenItFits)`, `StartsOf`, `StartReachable` |
| drainer (past `B`, or a reservation) | its p90 ends before the drainer's projected start (never true of a service: it stays, whatever its earlier runs took), **or** the drainer's projected start (booked and measured) is no later with the passer running for ever; where runs are capped, for both the start at the cores it asked for and the one at its fewest | `BackfillEndsFirst`, `KeepsTheHeadsStart`, `AtFewestCores` |
| exclusive, before `S0` | any finite run that fits | `Admits`, exclusive branch |
| any | a light run (4 seats), a hold of running work, a `start-now` | `LightLane`, `HeldRunning`, `Arbiter.Pass` |
| held by its class's memory ceiling (§6.1) | anyone outside the class, always; a member of the class, unless the held one is past `B` and the member would take the room it needs (any queue); never work a member books (`RunClass.BookedBy`) | `RunClass.Blocker`, `RunClass.HeldWaiters`, `Arbiter.Pass` |

A service can still keep an earlier waiter out for good in three cases, as before that rule: the waiter's only projected start is by the measured
room and both take slots (`StartsOf` gives none there); the waiter drains the queue and the service, let in by the measured room, books what the
starvation rule would need for it (the loop over drainers does not ask `StartReachable`); the waiter is exclusive and younger than `S0`.

Earlier passers count as staying for ever (`PassedIt`), so two passers cannot each spend the same gap.
This is the strongest guarantee tman gives, and statewalk checks it: `backfill.kdl`
`no-passer-keeps-the-head-out`, `nor-do-several-together`,
`nobody-passes-a-head-without-a-projected-start`.

In the classic terms: before `B` no waiter has a reservation, so backfill is unrestricted (the
starvation start at `S0` is what protects the head then). From `B` each drainer's projected start is
protected, which is EASY's head reservation generalised to every drainer, so among waiters older than `B` this is conservative
backfill (a reservation for every drainer), with a "fits beside" extension. Waiters younger than `B`
have none. The cost of conservative backfill is idle capacity, and it is bounded here because
drainers are few (a waiter becomes one only after 15 min) and fits-beside passes remain open.

**Falls short.**
1. *No cutoff: the set of runs ahead of a drainer is never closed* (§3, falls short 1).
2. *A head with a reservation and nothing in its way still idles the machine.* A drainer whose start
   is unprojectable (behind a hold, §5) refuses every passer. One recorded case: a small run, 2 cores
   and 0.8 GB, sat at position 2 on a runner with 16.8 free cores and 6.7 GB free memory for over
   3 minutes, because the queue was "draining for" an E2E run (fleet-run trace, 2026-12-20).
3. *Measured and booked projections can disagree.* A passer must move neither
   (`KeepsTheHeadsStart`), which is safe. But `expectedStartAt` (measured) and `predictedStartAt`
   (booked) are both reported, and a reader cannot tell which one the line will honour. (Admission
   starts the drainer when *either* fits, so the line's start is the earlier one, §1.6.)
4. *CPU-capped runs stretch.* A capped run's end is its prediction × predicted ÷ granted cores
   (capped admission branch). It is projected correctly, but a stream of capped passers is slow by
   construction, and each one spends slip.
5. *"Fits beside" looked at the earlier waiter's full core count only* (to 0.28.8). A run that may be started at fewer cores
   (`CapFloor`) can have an earlier start at those, and a passer could take it away, which broke the promise to the earlier waiter.
   **Fixed after 0.28.8:** where runs are capped (`cpu-capped "on"`), a passer is judged against both starts of a drainer, at the cores it
   asked for and at its fewest (`Admission.AtFewestCores`); each must be kept, by ending before it or by fitting beside it. Model
   `fewest-cores.kdl`; the variants that look at the full count only, or let a passer end between the two starts, fail. What is kept is the
   moment of the start, not the size of the grant: `Uncaps` raises that later.
   *What the replay says: no difference.* In 8 of 11 windows (two machines, 21 and 22 December) nothing changes; in the other three all waiters
   together wait 3 min more, 12 more and 6 less, where today's rule replayed is 207, 127 and 227 min away from the record (§18.1). No gain
   and no loss is shown. The rule rests on the promise (§3) and on its model.
6. *A known limit: the projections take holds, the machine's other side and load outside tman to stay as they are.* If a hold is given back
   early, or the other side's work ends, the earlier waiter could have started then, and a run let past by the projection can now delay it.
   Nothing says when these end, and counting them as gone at any moment would let nobody pass (§17.1, "Past a drainer that is itself kept
   out"). **Not changed.**

**Policy.**
- **H1. Keep the per-pass rules; add the cutoff.** Keep `BackfillEndsFirst` and `KeepsTheHeadsStart`
  exactly. Add the cutoff of §3 S2: ends-first passes are allowed only before `C`, and a passer's p90
  end must also be ≤ `C`. This does not bound how late a passer actually ends; nothing can, short of
  ending it. It bounds *which* runs can delay the drainer: after `C` that set is closed, and a run in it
  that runs far past its p90 is flagged `hung` (S4). A passer with no duration history has no end to
  judge, so it never passes ends-first; it may only fit beside. §13 E4 records how often passers
  overrun.
- **H2. A short-run pass is a pass, not a lane.** The proposed rule, "a run predicted under N minutes
  may pass a drainer", is admitted only as a case of H1: it obeys the cutoff, and it never passes a
  promised run whose moment it would cross (§15). Without that, 100 runs × 3 min starve the head even
  though each one is "short".
- **H3. Name which projection a drainer is waiting on.** The wait note carries `projectedStartBy:
  booked | measured`: the earlier of the two, since `Admits` admits on either (§1.6). The ETA shown is
  that projection; it is a projection, not a promise. Only §15 promises.
- **H4. Choose the slip budget from data.** Before S2 ships, §13 E4 logs, per drain, the projected
  start against the real one. `slip-budget` is set to the p75 of that error on the recorded window, so
  that one ordinary projection error does not spend it, and is reviewed with the state review's
  bounded steps. Past `C` the machine is not frozen: fits-beside passes remain.

**Invariants.** `INV-S2 no-pass-after-cutoff`, and the three `backfill.kdl` invariants, kept. `fewest-cores.kdl` states
`no-passer-takes-the-heads-earliest-start` for a drainer with two possible starts.

**Verified by.**
- Model: `pass-cutoff.kdl` (§3), with an overrunning passer: after `C`, an
  ends-first passer is refused, and a fits-beside passer still admitted.
- Sim: **stream-of-shorts** (§3); **short-run-pass** (the proposed rule, at N = 3 min, with and
  without the cutoff). Pass if, with the cutoff, the longest big wait stays within 0.28's figures while
  short p90 improves, and the idle-while-waiting core-hours (§12 W2's measure) do not rise more than 10%
  against 0.28. Without the cutoff the sim is expected to show the starvation the replay notes predict.
  **projection-error**: the same with every run's real duration drawn at its p99. Pass if every drainer
  still starts within one pass of `max(C, T_pre)`.

### 6.1 A class's memory ceiling

**Owner:** tman (`RunClass`, `Arbiter.Pass`). **Why.** A CI runner's jobs run in a systemd slice whose `MemoryMax` is the slice's,
and their holds were admitted against the whole host: tman could admit more CI holds than the slice can hold, and the kernel then
chose which job lost. Booked CI-hold memory on build3: p50 6.0 GB, p90 10.5 GB, p99 21 GB, max 27.8 GB; 91 of 3,767 holds (2.4%)
booked over 16 GB. `class "ci" { match-label "kind" "ci"; mem-ceiling "24g" }` (usually in a `tman.d` drop-in) declares it.

**Policy.**
- **C1. The charge.** A member's charge in its class is what admission charges it everywhere (`Admission.ChargeOf`): the larger of
  its booking and its measured use now, cut to the ceiling. Measured use is in because the slice holds real pages, not bookings: a
  member over its booking takes that much of the slice. A waiter needs its booking, cut to the ceiling, never its prediction: the
  ceiling is a hard limit, and the measured room's margin is the queue's, not the slice's. A member larger than the ceiling therefore
  starts alone, charged as all of it (the lone-run rule of a queue). A hold is measured nothing (its process does nothing; its work
  runs outside it, `HoldUsageTests`), so a hold is charged with the work it books (C8). A member that books no memory and that nothing
  books is charged only its measured use: for a hold, nothing, for as long as it lives. It is still held by a full class (C8).
- **C2. Every door.** A member that would take the class past its ceiling is not admitted by the line, the light lane, `start-now`,
  measured admission or CPU-capped admission (C6). A hold of running work is admitted as the queue admits it (its work is there already, §5) and counts.
- **C3. No head-of-line blocking.** A member its class holds is ahead of nobody outside the class: it is left out of the line other
  waiters are judged against, exactly as a waiter blocked only by another queue's slot is (`BlockedByAlsoQueue`). So it neither
  drains the queue past `B` nor holds the queue's reservation (`--reserve`: it is not stamped the holder, and no note names it), and
  keeps no place ahead of a non-member. Draining or reserving the queue for it would idle the host for a limit that is not the
  queue's: only members leaving the class frees its room. Each pass finds the held members over the WHOLE line, every queue's,
  before it judges any (`RunClass.HeldWaiters`): a joint member its own queue's pass leaves to the joint pass is held all the same.
- **C4. Starvation inside the class.** Before `B` a later member that fits passes a held one (backfill inside the class, no
  projection). Once a member has waited past `B` (the queue's `backfill-until`), the class keeps its room: a later member, in any
  queue, waits when taking its need would leave the past-`B` member none (have + need(past-`B`) + need(later) > ceiling), whether the
  past-`B` member fits now or not; a later member that leaves it room still passes. Non-members still pass (C3). The room is kept
  until the past-`B` member is admitted: its own queue's budget, not the class, may be what holds it then, and the class waits for
  that too (the queue's own starvation bound, §3, is what ends that wait). There is no ends-first or fits-beside pass inside the
  class past `B`: the class's room comes back only as members end, and nothing projects that today.
- **C5. One lock across queues, taken where it is needed.** Members may wait in different queues, and a pass holds only its own
  queues' gates, so a pass whose line holds a member, or work a member books (`RunClass.Concerns`: its admission raises the booker's
  charge, member or not), takes one lock more (`classes`), after the gates: two passes cannot each admit into the same room, nor one
  raise the charge another pass has read. A pass whose line holds none admits none and takes no lock (it used to take it for every pass, so
  every queue on the machine waited on every other's). A member that joins after that look is left to the pass its joining wakes.
- **C6. CPU-capped admission (§5 I5).** A member its class holds is not started capped either: the cap is one more door and C2
  closes it. A capped member books its memory in full, so its class charge is what it would be uncapped, and raising a capped run
  toward its prediction raises its cores only, never its charge in a class.
- **C7. Wakes.** A member's end wakes every queue (`RunClass.WakeOnMemberEnd`), not just its own: the room it leaves may be what a
  member in another queue waits for, and that queue otherwise passed only on its backstop.
- **C8. Work a member books.** A run a member, or work one books, books (`RunClass.BookedBy`) is never held, by the ceiling or by the
  drain: its booker waits on it, so holding it held the booker, and with it the room everyone waits for, for ever. Its booker is its
  parent (`TMAN_RUN_ID`), admitted or running, when the parent's tree is charged to the class (it or a live ancestor is a member, or
  work a member's labels book; the chain is walked to its top, so a member nested at any depth is booked), the admitted hold of the same work (`task`/`step`/`run`), or an admitted member hold whose every label it carries
  when the hold's labels name more than the class does. That last is how a CI job's own `tman run` arrives: it inherits its hold's
  labels through `TMAN_LABELS`, has no run id, and queues as an ordinary member. A nested run booking only another queue's slot
  arrives as the first, at need 0. Booked work is charged with its booker (`RunClass.HeldMb`). A nested run is in its parent's
  tree, so the parent's measured use counts it; but a measure lags (a run not sampled yet, a tree sampler that failed) and work started
  on a booking has no booking of its own, so a tree is charged the larger of its parent's charge and the sum of its nested runs'
  charges. A run whose parent chain loops (a corrupt store) books nothing by its parent: each run in it is charged as unbooked, an
  over-count rather than a loop charged to nobody. A hold's work is not in the hold's tree, so a hold is charged the larger of its
  booking and what its work charges, admitted or merely running: a run of the hold's task, step and run, and a nested run, start on
  their booker's booking with no pass (`Program.GatedRun`: `booked`), so they are never admitted, and counting only admitted work
  charged them to nobody (found checking the fourth review). A hold is never booked: an admitted hold is the hold of its own work, and a retry of a job books
  its own room.
  Three rules this replaced, each wrong:
  - The first keyed the exemption on the parent id, which a queued run never carries, so it reached nothing.
  - The second (535addf) charged booked work nothing and let every run of need 0 pass. So:
    - an admitted hold of a job was the hold of its own work, and it and its retries were charged nothing;
    - a job's run grown past its hold's booking was counted nowhere;
    - a member booking no memory passed a full class.
  The models are `class-ceiling-children.kdl` (liveness) and `class-ceiling-charge.kdl` (the charge).
  **Trust boundary.** Labels are the caller's word: a process of the same user that sets an admitted hold's labels is taken as the
  hold's work. It skips the class's wait, and never the host's room. Its charge is the hold's: until the hold's work takes more than
  the hold's booking, it costs the class nothing more.
  Matching the hold's process tree instead is not possible: the CI hook takes the hold, and the job's runs are not its descendants.
- **C9. A limit in two files** (`tman.d`) binds at its strictest: every copy of a class applies, each a ceiling of its own; the
  user's reserve is the larger of each field; the run ceiling the lower. It is a config error all the same (stderr, `tman queue`,
  `configErrors`). Applied from neither, as any other duplicate is, a limit vanished: the hook's drop-in plus a hand edit of
  `tman.kdl` admitted every member on the host's room alone. A duplicated queue fails closed (its runs refuse to start); a
  duplicated switch, priority, `limits`, `physical-host` or `cgroup` reverts to its default.

**Invariants.** `INV-C1 class-charge-within-ceiling`: no admission of a member takes the class's charge past its ceiling. Growth after
admission can, and so can work a member books (C8); then no member that needs anything is admitted until the charge is
back under, and none that needs nothing until it is below the ceiling. The charge is cut to the ceiling per member, so a class past it
reads exactly at it: a member of need 0 was let through there. `INV-C2 nonmember-not-held-by-class`: a non-member
waits only for its queue's own rules, never for a member its class holds, joint or not. `INV-C3 past-b-member-keeps-its-room`: no
pass, in any queue, admits a member into the room a past-`B` member needs. `INV-C4 held-member-holds-no-reservation`. The class never
holds work a member books (`class-ceiling-children.kdl`: no deadlock), and charges it with its booker
(`class-ceiling-charge.kdl`: `holds-within-ceiling`, `booked-work-counted`, `no-admission-past-ceiling`).

**Falls short.** Booked work is admitted past the ceiling if its booker's booking is too small for it. Holding it would hold its
booker for ever, so the class charges it and holds everything else instead. A member's ceiling wait counts toward its queue's
starvation bound like any wait. A member booking no memory is charged only its measured use (C1).

**Verified by.** Model `class-ceiling.kdl` for what a class guarantees (check and TLC; `class-ceiling-unprotected.sh` takes out the
ceiling check and the no-head-of-line rule, and each must fail its invariant). For how the code keeps it,
`class-ceiling-passes.kdl` (the passes), `class-ceiling-children.kdl` (liveness, as deadlock freedom) and `class-ceiling-config.kdl`
(a limit in two files), all check and TLC. `class-ceiling-passes-unprotected.sh` first refuses any of the three with an action no
reachable state enables, then puts back each rule the reviews of #113 found broken; each variant must fail: `cross-queue-drain`,
`joint-unjudged`, `held-reserver`, `job-run-drained`, `zero-need-held`, `limit-dropped`, and against `class-ceiling-charge.kdl`
`self-booked`, `overage-dropped`, `direct-work-uncharged`, `need-zero-exempt`, `need-zero-at-ceiling`, `booked-lockless`, and against
`class-ceiling-tree.kdl` `tree-counted-twice` (`full-means-full`) and `unsampled-parent` (`room-means-room`).
`ClassCeilingTests` covers:
- the charge, the lone member, and a member over its booking;
- the drain past `B` in one queue and across two, and the wake;
- the joint member and the reservation;
- a job's own run and a nested slot run, both started through the real `tman` binary;
- a nested run's charge (under admitted and under running work, a member's grandchild, under a parent not sampled yet or measured
  below it), a member nested 20 deep, a hold's grown work and work started on its booking, holds of one job and their retries, and a member
  booking no memory under a class past and exactly at its ceiling;
- a limit in two files, two copies of a class in the report, a drop-in line like the bundle's file marker, and a drop-in named
  with a line break beside one named with a backslash and an n, a backslash in a drop-in's name, and a bundle's Windows path read
  back as it is on disk;
- the class lock, busy and not, for a line with a member and one with booked work only;
- not tested: the per-admission re-read of the charge (`HeldMb`, O(n²) in the live records per class), cheap at a machine's tens to
  hundreds of records;
- start-now, the light lane, CPU-capped admission, and a member past the starvation bound;
- a size.learned booking and its not being passed down, and the report.

The pages under `docs/state/` are generated from the seven models.

**Not checked, and why.** Some things are left unchecked:
- statewalk 1.3.1 checks safety and deadlocks only. "The past-`B` member is eventually admitted" is checked as the safety property
  that an owed member always fits (`owed-member-fits`), so its queue's next pass, which every member's end now wakes, admits it.
  Liveness that is a deadlock (a child holding its parent) is checked as deadlock freedom in a finite model.
- Two passes of two queues are not run concurrently in a test: the `classes` lock (C5) serializes them, and the busy-gate test pins
  that a pass with a member in its line takes the lock.
- A pass with no member in its line reads the class charge unlocked. Only its non-members' view of which members are held depends
  on that read, and the next pass corrects it.
- The reservation holder is stamped from the charge at the start of the pass. A member that pass admits can leave a stamped reserver
  held; it is then left out of the line (C3) from the next pass on. The stamp's lapse clock runs meanwhile.
- A drop-in rewritten in place (truncate, then write) can be read empty for a moment, which reads as the class removed. Write a
  drop-in by rename, as the CI hooks do. A drop-in that fails to parse keeps the last good config for the arbiter (`LiveQueue.ForArbiter`).
- A member's end wakes every queue again each time its finished record is saved again: a spurious pass, harmless.
- A parent cycle in the store (a parent id naming a run that names it back) books nothing by its parent, so each member in it is
  charged as unbooked: the class over-counts. Tman never writes one; only a corrupt store holds it.
- A pass takes the class lock only when its line holds a member or booked work as it reads the store. A waiter that becomes booked
  after that read (its hold admitted by another queue's pass a moment later) is skipped by this pass and judged by the next one,
  which its queue's own events or the 10 s backstop bring. Nothing wakes its queue on the admission that books it.

**Why the first model missed them.** The review of #113 found the code broke C3, C4 and INV-C2 while `class-ceiling.kdl` passed,
and it could not have failed. Its guards were its invariants written another way (`admitOther` required only that the queue had
room, which is INV-C2's own statement), so every invariant held by construction, and the unprotected variants proved only that
deleting a guard deletes the guarantee. And it had one queue and one pass that saw every waiter, so the three things the bugs were
made of were not in it: a pass that does not judge a waiter it sees (a joint member), a second queue whose pass comes first, and a
reservation chosen before the class was judged. `class-ceiling-passes.kdl` is written the other way round, and that is the lesson
for every model here: **a guard is the code's rule, as the code computes it (here the class arithmetic, unit for unit), and an
invariant is the requirement**. A model whose guards restate its invariants checks nothing; a model without the code's sources of
difference (each queue's own pass, waiters a pass skips, an order of steps) cannot see the bugs that live there.

The second version still checked nothing, and the second review found out why: its four invariants were vacuous. Each bad state had
an action of its own whose guard was the rule AND its negation (`have + 3 <= 3 and have + 3 > 3`), so no protected world reached it,
and statewalk said as much ("no reachable state enables"). The variants failed only because they rewrote the contradiction away:
guards restating invariants again, one level down. The rule now is that **the bad state must be reachable by actions that do not
mention it**, and the rule's guard alone keeps it out:
- an owed past-`B` member, reached when room comes back, whatever the passes do;
- a verdict that stands until the next change wakes the next pass;
- a deadlock that a finite model reaches on its own.

And **a protected model with an unreachable action fails**: the unprotected script now refuses one before it runs any variant. Each
variant puts back the OLD rule, so each is a bug the code actually had.

The third version missed the two holes its own fix made, because it modelled what holding does and never what charging does.
`class-ceiling-children.kdl` had the booked run's charge out of the state altogether: nothing in it took memory, so "charged nothing"
could not be wrong there. And every booker in it ended only after its run, so each rule's fallback branch (the run once its booker
is gone) was written and never reached. That is the reachability rule one level down: **every branch of a guard must be reached, not
only every action**. And a model must **carry the quantity its invariant is about**, here what members really take, beside what the
rule computes from it. `class-ceiling-charge.kdl` does: each charge is judged against the members' real use, a hold's work grows
past its booking, holds of one job retry, and a member books nothing. The children model now has bookers that end before their runs.

The fourth version (b596795) missed three more, each a quantity or an actor the model left out:
- the charge is cut to the ceiling per member, so a class past it reads exactly at it, and a member of need 0 passed there (`have +
  0 > ceiling` is false at equality). The model grew its member from below the ceiling straight past it, never to exactly it, so the
  boundary was never judged. **Put each guard's boundary value in the model, not only both sides of it.**
- a run admitted outside any pass (booked work starts on its booker's booking) is running but never admitted. The model had only
  pass-admitted work, so "counted only if admitted" could not be wrong there. **Model every way a state is entered, not the usual one.**
- a pass that admits work a member books changes the charge but took no lock. The model had one pass. **Where a rule reads shared
  state under a lock, model a second actor that writes it.**

The fifth version (33a9f98) charged a run nested in running work twice: only an admitted parent booked its nested run, and the
fourth version's fix made running-but-unadmitted work count. The charge model had work and its booker, never work nested in work, and
its invariants bounded only under-charging, so an over-charge could not fail anything. `class-ceiling-tree.kdl` checks the other
side: a pass that tells a member the class is full is right (`full-means-full`). **When a quantity can be wrong both ways, bound both
ways**, and **when a fix widens what a predicate admits (admitted, now also running), re-check every rule that reads the narrower
one**.

The sixth version (62c4c18) charged such a tree only its parent's measure, so a nested run measured at its full size under a parent
not sampled yet was charged nothing, and the bundle escaped a backslash it never decoded. That model's tell-full guard was the exact
negation of its one invariant, so it passed by construction and bound only one side. The lesson was written down without being
applied. `class-ceiling-tree.kdl` now gives the parent its own measure (unsampled, small, big) and states each side as its own
invariant over what is measured: `room-means-room` (admitted means everything measured fits) and `full-means-full`. **An invariant
written as the negation of a guard checks nothing: state it over the quantities the guard is meant to stand for**, and **a value
that is written encoded is read through its decoder, tested by round-trip**. Its own text claimed a parent cycle was "charged once" with no test behind it; it was charged
nothing (each run's booker the other). **A claim in a comment is a test not yet written.**

---

## 7. Admission vs. overcommit

**Owner:** tman.

**Now.**
- *Booked admission:* a run's cost is its prediction (memory: p90 peak × 1.1, or the latest peak if
  higher; cores: p90 of mean cores; `History.MemHeadroom`). Fallbacks, in order: key, shape, work,
  stem (0.28), pooled, few (2 runs: highest peak and, where both say them, highest mean cores, each × 1.25), queue default.
- *Measured admission* (`Measured`, 0.24): free memory = budget − in use − what admitted work may still
  add (`restPeakMb` from each run's memory curve) − margin. Free cores = budget − busy cores − cores
  of runs too new to show. On (`measured "on"`) on two runners, observe elsewhere.
- *CPU-capped admission* (branch `feat/cpu-capped-admission`): a run whose memory fits but whose cores
  do not starts at the free cores, held there by a CPU quota, never under half its prediction or under
  1 core. Memory and slots are booked in full.
- *The guard:* the pressure watcher closes admission on memory stall or CPU thrash. The floor closes
  it when memory in use plus a minute of growth (half a minute with a shared reserve, §23.1) passes 95%. A run's growth is carried no further than the
  largest of its booking, its predicted peak and what it has needed already, until it needs nine tenths of that. Reopening is gradual (1, 2, 4).
- *Kernel limits:* `limits` (record mode on two runners) and `run-ceiling` (the hub) hold a run to a
  multiple of its booking. A run that outgrows it is ended, recorded, and booked higher next time.
- *Overcommit is expected* (the user, 2026-12-19). Booked over budget, or a run over its booking,
  with nobody waiting and the machine healthy, alarms nobody.

**Falls short.**
1. *Memory overcommit is possible by design and has no victim policy.* Measured admission admits
   against real use. A burst of runs that all reach their peaks together can exceed memory. The floor
   only stops *new* admissions. What happens next is decided by the kernel's OOM killer or by
   `limits`, not by tman. FleetSim reports 1.6 to 3.0 over-host hours per played week. That index is
   too high (it counts every run at its peak from its first minute), but it is not zero.
2. *Two surfaces on one machine kept two memory accounts.* A Windows CI job books in WSL and was judged by the VM's memory. On build4
   (32 GB, a 4 GB VM) one 2.8 GB job left 0.7 GB, so a second waited beside 20 GB free (2026-12-22). On a machine with a large VM the two
   could be promised more than the machine has, and each could admit in the same instant. A7 replaces this; until it is `on` on a machine, the
   old account decides there.
3. *The CPU-capped stretch is a guess.* Stretch = predicted ÷ granted cores assumes linear speed-up.
   A test phase near 1 core (PR #77: builds peak 9 to 16 cores, the test phase about 1) runs at its
   normal speed when capped. That errs late, which is safe (P5), but it makes a capped passer look
   longer than it is, so fewer pass. A build phase capped hard runs much slower than its mean says.
4. *Bookings still far exceed use where measured admission only observes.* 6,050 core-hours booked
   against 925 used (2026-12-04 to 15). The ratio has improved since, but it is not re-measured.
5. *A quiet moment counts as free room.* Free cores come from one reading, at most 30 s wide. A test suite is quiet between
   its phases, so a run started in such a gap meets the next phase. build1, 2026-12-23: 6.0 busy cores of 6 at 19:16Z, 3.9 at 19:17Z, when a
   2-core hold was started on them; the starvation rule then added a 5-core run, and at 19:23Z the pressure gate said slowed, at 7.6 booked of 6.
   A9 replaces this.

**Policy.**
- **A1. Cores: compress.** Admit on measured cores (with the pressure guard), cap with quotas, and
  let CPU-capped admission start memory-fitting runs. CPU overcommit is acceptable until the
  pressure watcher says thrash (> 2 queued threads per CPU **and** > 3× the usual switches).
  - *Idle work lends its cores, under booked admission too.* A run or a hold's work that used no CPU for 2 h (every sample under 2%
    of a core, the newest under 10 min old) is charged what it uses now, not its cores booked, until a sample shows CPU again. Waking
    never waits and never stops anyone: cores compress, so both run slower until the borrower ends. So an idle *run's* cores go only to work that
    ends: lent to a hold or a service, they would leave the queue over its budget with nothing in it to wait for, and it would admit nobody.
    What it lends can still be less than a waiter needs, so past the starvation bound a waiter that ends starts beside it (§3). If the
    server then works again, the queue stays over its budget until that waiter ends or the server has been quiet for another 2 h.
    Two limits stay: a hold's idle cores go to anything (as since 0.27), so two holds can still do that, and a server started without
    `--service` borrows as a run. Memory and slots stay charged,
    since neither compresses. What tman has no sample of is never idle. Work outside a run's process tree (containers, a build server) is not in
    its samples, so runs lend only where the host's load is measured (Linux): it is charged there as unattributed load, after the user's
    reserve has taken what fits in it. CPU used in a gap between samples counts as if used in 10 min; quiet from before the first sample counts only where the
    kernel's count for the run's scope and its own tman's readings both prove it. A reading from more than a minute in the future, left by a
    clock that was set back, proves nothing and is taken again. Model `hold-idle.kdl`.
- **A2. Memory: admit on prediction plus margin, never on hope.** Measured admission stays guarded by
  the floor. The margin is tuned only by the state review, within [0.05, 0.30], at most 20% a step
  (`review_subjects/fleet.py`).
  - *A virtual machine is charged once.* Its hold (labels `kind=vm`, `vm=<name>`) is owned by a script that waits for the machine, whose own process
    belongs to another service. Read from the owner, a 6 GB machine showed nothing: its memory was in the host's use and, whole, in what was still to
    come (32-core runner, 2026-12-24: measured memory at -3.3 GB with 42 runs waiting). tman reads the process that runs the machine instead, and what is still
    to come is the booking less what that process has *now*, not its peak: a machine started again takes its memory a second time. A
    machine tman cannot find has no reading, keeps its whole booking and is never idle. Model `vm-hold.kdl`.
- **A3. Memory shedding: a best-effort mitigation, decided by tman** (§10). It cannot prevent every
  kernel OOM (pressure is sampled every few seconds and memory can grow faster; a killed process may
  release memory slowly), so it is a mitigation with an escalation path, not a guarantee.
  - *Trigger:* the floor is breached (memory in use plus a minute of growth, or half of one by §23.1, > 95%) *and* memory stall
    is above the pressure threshold, on two consecutive readings.
  - *Eligible:* finite runs that are not user-origin, not promised, not holds or services, and not
    nested under a finite run (that parent is the candidate); work nested under a *hold* (a CI job's
    steps, an agent's runs, §5 I1) is eligible as itself, so I1 does not make it immune. At least 512 MB (a smaller run frees too little to matter).
  - *Victim order:* the highest score `memory freed now ÷ work lost`, where *memory freed now* is the
    run's current resident use (what ending it returns at once) and *work lost* is its age × its mean
    cores so far (at least 1 core-minute). So a large run that has done little is chosen before a young
    small one (which frees little) and before an old one (whose work is costly); ties go to the larger
    current overshoot over its booking.
  - *In flight:* the victim gets SIGTERM, then SIGKILL after 10 s. Nothing else is shed until it has
    exited *and* one more reading has been taken (a reclaim window of 15 s). A victim that has not exited
    30 s after SIGKILL (uninterruptible sleep) is recorded `shed-stuck`, and the next victim is chosen.
  - *No eligible victim:* nothing is shed. The event is recorded as `memory-emergency: no-victim`,
    raised severe to the state review, and the kernel decides.
  - *Outcome:* the run ends `infra-failed: memory-shed`. fleet-run retries it once elsewhere as a new
    attempt of the same intent (§11 N3) only if it was submitted through fleet-run and is retry-safe (a
    shed CI step is not retried by tman or fleet-run; its job fails `memory-shed` and GitHub's own retry
    policy, if any, applies): kinds `test`, `build` and `lint` are
    safe by default, anything else only with `retry: safe` on its submit. Memory before and after the
    shed is recorded on the event.
  - *Ship order:* record mode first, for two weeks of fleet use. Enforce on one runner only if, in that
    record: every recorded OOM kill or `limits` end during a memory emergency was preceded by a
    would-shed event; at least 80% of would-be victims had outgrown their booking; and would-shed
    events number fewer than one a day per runner. Enforcement also waits for the intent ledger (§11),
    which its retry needs.
- **A4. Stretch by the key's uncapped CPU curve.** tman records mean cores per tenth of a run's life for
  runs that were *not* capped (a capped run's own curve never exceeds its grant, so it would make every
  stretch 1). For a capped run with k tenths remaining, the stretch on its remaining time is the sum over
  those tenths of `max(1, cores_tenth ÷ granted)` ÷ k. Without a curve, stretch =
  p90 *peak* cores ÷ granted (errs late, P5). (The whole-run mean would be nearly a no-op, since the
  booking already is the p90 of mean cores.)
- **A5. Overcommit alarms only on its effects** (§14): waits, sustained slowdown, or a severe spike.
- **A9. Past the core limit only on cores that stayed free, and never onto a machine that is already slowed** (concern: admission / overcommit).
  Three parts, each for starts that take the booked cores past the budget. A start the bookings allow is judged as before. A `start-now` is judged by the
  first two parts like any measured start. Outside A9: exclusive runs (they start beside holds only), a run larger than the whole budget with
  nothing else booked, neither by runs nor by outside load, and the light lane, which has its own bound.
  - *Free cores are what was left on average over the last 75 s, or is left now if that is less.* The pressure watcher keeps its readings of busy cores (one every 5 s, each the
    mean of 30 s) in its state; busy cores are their average, each counted until the next, or the reading now if that is higher. Until 2026-12-29 it was the highest
    of them. That left a machine of 32 with many runs idle: with someone waiting, 3 cores were free on average in 131 of 300 looks (54 minutes), and
    in 83% of those still were over the next two minutes; the busiest moment left 3 in 36, and those held no better (75%). The gap on build1 above stays shut: 6.0 falling to 3.9 is about 5 of 6 on average. On a machine two surfaces share (WSL and Windows) each reading
    also keeps the other surface's unbooked load of that moment, and is judged by the budget that load left then: a dip there is no more room than a dip
    here. Load there that turns into a booking within the 75 s counts twice until the window has passed it, which only delays a start past the bookings. Fewer than 75 s of readings (a watcher that has just started)
    is not known, and not known is not free: no start past the bookings until the window is full. A run that has just ended still counts for up to
    75 s, which only makes a start past the bookings later. Projections (`StartEta`, `ExpectedStart`) use this figure for 75 s and what is free now after
    that. Carried further, a minute's peak would project a head past `B` behind the longest admitted run, and a later run let past on that would then delay it (INV-S2;
    `peak-projection.kdl`).
    A run that ends before the head's start by the bookings still passes on the bookings alone, as §6 lets it, and may take cores the head would
    have had after the 75 s: the head then waits for that run, never past its start by the bookings. While the machine is slowed the reported
    `expectedStartAt` gives no time for a start past the bookings, for nobody knows when that ends.
    A watcher that takes over from another reads for 30 s before it judges; the readings before that stay, up to 60 s without one, so a peak
    inside such a gap is missed. The user's own load is taken off as it is now, from the peak too: where it was higher at the peak, the difference counts
    against the queue for up to 75 s, and never is more free than the reading now says.
  - *No start past the core limit while the gate says slowed*, whether or not the gate is enforced there: not by measured room, not CPU-capped, not by the
    starvation rule. Not known (no fresh watcher state) stops the measured and capped starts, as today; it does not stop a starving one.
  - *The starvation rule goes at most a quarter past the core limit*: what is booked, the waiter with it, is at most 1.25 × the budget.
    A run booked alone past that is measured against its own booking instead, so it still starts on an idle machine.
  - *The longest wait.* The last two parts hold a starving waiter only until `B` (15 min of its own waiting time). From then on it starts by the
    rule as it was: as soon as no finite run is admitted, one start past the budget. So neither part can starve anyone; each costs a waiter at most `B` − `S0` = 10 min
    beyond what it waited before, plus the runs let past meanwhile, which §3 already bounds.
  - *Order is untouched*, but for the runs that end first (above). No part changes a place in line, a drainer's protection (INV-S2) or a head start: each only refuses a start, and the refused
    waiter keeps its place. So a reserver that starves is held up to 10 min longer too, and what waits behind it with it. A later hold that would use up the quarter an earlier starving waiter still fits in keeps its place behind it.
    That lasts at most until `B`, and does not apply while the peer surface is busy: the rule does not start the waiter then, and the
    hold may be the peer's own.
  - *Why 75 s.* From the records of 20 to 23 December, of starts past the core limit (worked out from one-minute samples, not a replay). "Full" is the CPU
    full within 10 min of the start; the waits are upper estimates.

    | Machine | Starts | Refused at 75 s | Full after: refused / let in | Median extra wait | Refused at 310 s | Full after: refused / let in | Median extra wait |
    |---|---|---|---|---|---|---|---|
    | build1 | 129 | 48% | 24% / 9% | 7 min | 62% | 21% / 8% | 16 min |
    | beagle-ab | 62 | 77% | 27% / 14% | 13 min | 95% | 24% / 33% | not worked out |
    | build3 | 160 | 4% | 14% / 1% | 1 min | 10% | 12% / 1% | not worked out |

    Every run's time lost to a full CPU in the 15 min after such a start, mean with the 5 to 95% range of a resampling: build1 92 s [40, 155] after a refused start and 1 s [−25, 30]
    after one let in, an effect larger than its error. beagle-ab 123 s [55, 199] and 162 s [46, 304]: no separation. build3 588 s [244, 933] and 305 s [257, 350]: few refused, the ranges touch.
    So the rule is shown to help on build1, refuses few starts on build3, and on beagle-ab costs waiting without a shown gain.
    Runs killed by their own time limit (limits of two hours left out) while measured admission was on, and the time before: beagle-ab 3 of 524 and 0 of 1,056, build1 2 of 262 and 0 of 399,
    beagle-ab2 2 of 23 and 0 of 479. Not all of them started past the core limit, and the limit of the test suite in four of them was itself short, so this shows a cost of load, not of these starts alone.
    A longer window adds waiting and separates no better. beagle-ab2 had 9 such starts, too few to say.
  - *What it costs in waiting*, replayed (`tman-replay moment`, §18.1): minutes waited by all waiters. The error is how far the old rule replayed is from the record; a smaller effect shows nothing.

    | Window (UTC) | Recorded | Old rule | This rule | Effect | Error | Bookings alone | Longest wait, old / this |
    |---|---|---|---|---|---|---|---|
    | build1 22 Dec 04:15–16:00 | 2,150 | 3,075 | 4,477 | +1,402 | 925 | 10,579 | 63 / 84 min |
    | build1 22 Dec 16:00–04:00 | 1,844 | 5,836 | 9,111 | +3,275 | 3,992 | 22,170 | 159 / 188 min |
    | build1 23 Dec 04:00–19:30 | 185 | 382 | 377 | −5 | 197 | 3,345 | 25 / 21 min |
    | beagle-ab 21 Dec 10:00–24:00 | 2,694 | 2,759 | 4,052 | +1,293 | 65 | 6,586 | 162 / 163 min |
    | beagle-ab 22 Dec 00:00–12:00 | 2,550 | 3,060 | 3,526 | +466 | 510 | 4,550 | 109 / 160 min |
    | beagle-ab 22 Dec 12:00–04:00 | 2,839 | 12,034 | 11,416 | −618 | 9,195 | 8,853 | 221 / 250 min |
    | beagle-ab 23 Dec 04:00–19:30 | 1,246 | 776 | 1,250 | +474 | 470 | 1,451 | 48 / 89 min |
    | beagle-ab2 23 Dec 17:21–19:25 | 52 | 106 | 106 | +0 | 54 | 599 | 17 / 17 min |
    | build3 22 Dec 05:25–17:00 | 6,837 | 7,900 | 8,269 | +369 | 1,063 | not run | 49 / 68 min |
    | build3 22 Dec 17:00 – 23 Dec 19:30 | 7,378 | 6,427 | 6,993 | +566 | 951 | not run | 36 / 36 min |

    Clear of its error in two windows, build1's first and beagle-ab's first, where it adds 46 and 47% to the waiting; at the error on beagle-ab on 23 December, below it in the other seven. The
    direction is the same in most: this rule costs waiting. Nearly all of it comes from the 75 s; the quarter and the slowed part cost almost nothing. Against the bookings alone (measured
    admission off) it still waits less by more than the error in build1's three windows, beagle-ab's first two and beagle-ab2's; beagle-ab's third is worse than off, but its error is too large to say.
    The replay keeps each run's recorded length, so it cannot show the time a less crowded machine saves: the gain rests on the table above, on build1 only.
  - *Why a quarter.* This is a judgement, not a measured threshold: in the records no size of excess separates the starts that hurt from those that did not.
    The build1 case of 23 December was 27% past.
  - *The gate itself still only records on the runners.* Enforcing it there would hold every start while it is closed, also those within the
    bookings: 30 starts on build1, 17 on beagle-ab2, 10 on build3 and none on beagle-ab in the recorded days, of which 3, 1, 0 and 0 were measured starts past the core limit, plus 6 and 5 starvation starts on
    build1 and beagle-ab2. The part above refuses those 15 (a starving one until `B`) and leaves the rest alone. Proposal: do not enforce the gate on the runners now; look again once this part has run for a week.
- **A10. A start by the measured room fits the machine itself, and leaves a waiting CI job its start** (concern: admission / overcommit, line order).
  Two parts, both for starts the bookings refuse and measured admission would allow. A start the bookings allow is judged as before, and so is `start-now`: what
  may pass a waiter there still goes by the measured room's own projection. A start held to fewer cores (I5) is judged by the same two doors: by the measured room,
  with both parts of this rule, and otherwise by the bookings, without them. `tman queue` gives the pass's answer. Its expected start
  counts on no more of this memory than there is now: a run that it does not hold is expected once the bookings let it in, or without a time.
  - *The machine's own memory.* The measured room is this kernel's. Where the machine has another surface (A7), its memory is not in it: a WSL VM that
    has 5 GB to spare says nothing of Windows, which may have none. So the start also has to fit what A7 calls free now, whether A7's account
    decides there or only watches (`observe`, the default). No fresh figure is no room, and nor is an account that could not be reckoned; that is stricter than A7, which lets work
    in the VM go on by its queue then, because no queue holds this start. What the pass has started comes off first. Where the
    account is `off`, or does not count this work, nothing changes. A waiter ahead that this memory does not hold has no projected start by the measured
    room, because nothing says when the memory comes back; what may pass it is judged by the bookings alone. So a run that fits what is free can take memory a larger waiting
    job would need once more comes back. Refusing that would stop every such start for as long as a job waits that the machine cannot hold.
  - *A waiting CI job*, on a machine with one surface too. A plain waiter is passed until `B`. The hold of a CI job (`kind=ci` with a `job`) is not passed by a start of this kind from the first minute, unless the
    newcomer ends before the job's projected start or leaves it no later, as for a waiter that drains. Its job gives up after a limit, and what it would lose is
    lost to a start nobody was promised. Work that the job of an admitted hold waits for is excepted (§8). So is a job the bookings can never let in, however much ends (its
    size and the standing holds are past the queue): it keeps no place, as before this rule.
  - *The longest wait.* No bound moves. A run refused here is still a waiter of the line, and starts by the bookings, by `S0` and by `B` as it would
    on a machine without measured admission.
  - *Evidence.* 24 December, some 14 hours, measured admission only watching, Windows' free memory read every 15 s; what a start would have added is worked out, not
    measured. An 8-core machine with 32 GB would have started 58 waiters by measured room, and 57 of them would have taken Windows below the user's reserve within
    the time they gained; the rule keeps at most 3. A 12-core one with 64 GB, earlier that day: 29 starts, none below, all kept.
  - *What it does not catch.* A second 8-core machine: 83 starts, 14 below; the rule keeps 76 to 81, and 10 to 12 of the 14 are among them. Counted with what the runs used
    in the end instead of their bookings it is 6 or 7. Not the runs: none used more than it booked. The VM's file cache grew by up to 6.9 GB after the start, which A7's count by use
    leaves out, and Windows' own programs by up to 2.8 GB. Nothing known at the start tells these from the others. A margin of 1 GB holds back 8 to 12 more
    and catches 2; one of 2 GB holds back 21 to 25 more, and 5 are left; the lowest reading of the last 30 minutes holds back 35 or 36, and 5 are left; the VM at its full size holds
    back 41 or more, and 7 or 8 are left. So no margin. The shortfall was 2.5 GB at most, always with more cache than that in the VM: handing it back is the remedy, and until
    something does, a fall after the start is the pressure gate's.
  Model `measured-start.kdl`.
- **A7. One account of a machine's memory and cores for both surfaces** (concern: admission / overcommit). `machine-memory "off|observe|on"`
  in `scheduler`; observe is the default where there is a `physical-host` with a peer, and only records where it would decide otherwise.
  - *Who is judged by it.* Work whose memory is Windows': everything Windows' tman runs, and what WSL books for Windows (`on=peer`). It is
    not judged by the VM's memory at all. Work inside the VM is judged by its queue, as before, and by the account too where the VM is counted by use.
  - *The account:* the machine less the user's reserve, less what the other surface has admitted, less the VM. The VM counts at its full
    configured size (`machine-memory-vm "size"`), since its Windows side cannot refuse it that memory; or, where that would leave nothing, at the
    larger of its bookings and what it holds (`"use"`), in one sum with the Windows work.
  - *What is free now decides last.* A job starts only if Windows' free physical memory covers its booking, the user's reserve and what
    admitted work may still add (its booking less what it was seen to hold), whatever the account says. What the pass itself has started comes off first.
  - *A run past its booking* counts with what it holds plus the growth its own history predicts, never with its booking.
  - *Cores* are one sum too: both surfaces' bookings stay within the machine's cores less the reserve, whatever the VM was given. A run
    alone in its queue is not alone while this surface's other queues have work: past the budget it waits for them, as for the other surface.
  - *Work that never ends is not waited for*, on the other surface or in this surface's other queues, with or without this account: a service, or the hold of a standing container (label
    `kind=container`). A run past the cores would wait for it for ever (INV-D3). It starts alone past the queue's budget, as with that surface
    idle, but what such work on the other surface holds of the memory stays held: the run's memory has to fit what this surface has left beside it, and a run it does not
    fit once all that is projected to end has ended keeps no place, in its own queue or here. An exclusive run is the exception where there is no account: it starts whatever the budget. Of such
    work in this surface's other queues only the account takes the memory off; without it no queue sees another's. Every other hold counts as work that ends: a CI job's, a lease, an agent's.
    A peer known only by its reading says there whether all it books never ends; an older tman does not say, and is waited for. Model `peer-never-ends.kdl`.
  - *Without this account* (`observe` or `off`) no room is kept over both surfaces, so a stream of jobs there can keep a large run here waiting without a bound.
  - *One step.* A pass that may admit holds one lock both surfaces take: `machine.gate` in the Windows store, held open. Reading the bookings,
    judging and saving the admission happen under it. A pass that cannot get it starts nothing and stays owed. Before it saves an admission it writes the time
    into the locked file, so a surface that knows the other's bookings only from a sent reading can tell that the reading is older than them.
  - *Not known is not free.* With no fresh Windows figure, no reachable store or no lock, work judged by the account waits and says so. There is no fallback
    to the VM's figure or to "unlimited". Work inside the VM goes on by its queue. A hold of work that already runs is recorded, never refused; it
    is not announced in the lock, so a surface with a lost reading sees it one reading late. A figure carried over from an earlier pass keeps the time it
    was measured at. A fault in the account ends no pass: observe goes on without it, on treats it as not known, and `measured.jsonl` has a `fault` line.
  - *INV-S2 holds over both sides.* The first waiter this account keeps out, and that ending work of ours will let start, writes the room it waits
    for into the locked file: its place in line, cores, memory. Later work on the other surface, and in this surface's other queues, leaves that
    room. Place in line is one order over both surfaces and an earlier waiter ignores a later one's room, so two of them never wait for each other. Work that
    admitted work waits for passes (§8): a hold taken by a job's step, and the step of a slots-only hold. A hold that is not its queue's reserver keeps its room from
    later holds only. It is written again every 30 s and lapses after 2 min, so a pass that died keeps nothing.
    A waiter held by nothing but such a room does not hold the line behind it: smaller work that leaves the room passes it as it passes any
    waiter that does not fit. Not one that drains its queue: nothing says when the room comes back, so nothing can show the pass would not delay it.
  - *A waiter that only the user's own programs keep out keeps no room* (INV-D3): nobody knows when they end.
  Model `machine-memory.kdl`.
  - *The user's programs inside a VM* are covered by the VM's half of the reserve, and not charged beside its queue, only where the VM is
    at least twice the reserve (`Capacity.HoldsReserve`; the floor uses the same rule, and also on a machine with one surface, where admission always covers the whole reserve). A smaller VM's budget has nothing left out
    for the reserve, so there their memory is charged in full. The other side keeps its own half and no more, so what the small VM
    does not cover is charged once too often, never once too little. The same holds in a small VM whose budget is cut by the
    machine's memory and not by its own size: the reserve is already out of that budget (16 GB machine, 8 GB VM, 6 GB reserve, 5 GB budget),
    and the user's memory comes off it as well. A run can wait longer there, until that memory drops; build4's budget is cut by its own size. build4's 3.9 GB distro on a machine
    that reserves 6 GB counted 3 GB of them as nothing (2026-12-23). Model `small-vm-reserve.kdl`.
- **A6. One precedence table for admission.** Today the order lives in the shape of `Admits`. The doc
  of record is this table; every row is a predicate, and the projection calls the same predicates
  (P5). A row may be overridden only by the rows named in its last column.

  | # | Predicate | Overridden by |
  |---|---|---|
  | 1 | Guard open (pressure, floor, maintenance drain); where pressure only records, it still stops starts past the core limit (A9) | running hold; past the core limit, a starving waiter from `B` |
  | 2 | Counted slots free (`slots`, `--also-queue`, agent slots) | nothing |
  | 3 | No admitted exclusive run (and, for an exclusive waiter, nothing admitted) | a non-strict exclusive waiter past `S0` beside unfinished finite runs; never an `exclusive strict` one |
  | 4 | Peer surface's work leaves room (past the cores alone, only beside work there that never ends, A7); where the machine keeps one account, its memory and what is free now (A7) | nothing: not the lone-run rule, a starvation start, measured room, or `start-now`. An exclusive start passes the cores, and without the account the bookings' memory too; never the account's |
  | 5 | Memory fits: booked budget, or measured room with margin | lone-run rule; starvation start (past the booked budget only, one past and none while over; never past measured room, margin waived; with no fresh measured reading, today's rule, S3a); running hold |
  | 6 | Cores fit the bookings, or what was left on average over the last 75 s (A9), or CPU-capped admission at ≥ the floor | starvation start: to 1.25 × the budget from `S0`, without that limit from `B` (A9) |
  | 7 | User reserve untouched | `start-now` by the user only |
  | 8 | Line order: every earlier waiter is passed by a per-pass rule and its cutoff (§3 S2) | light lane (after a drainer's `C`, only if it fits beside); the user's `start-now`; running hold; a promised run at its moment passes a waiter whose commitment is younger than the promise (PM3a) |
  | 9 | No promise's moment crossed (§15 `Keeps`) | running hold; the user's `start-now`; a drainer older than the promise (PM3a) |

  A running hold books work that already exists, so rows 3 and 4 do not stop it either: it is recorded,
  never refused.

**Invariants.**
- `INV-A1 memory-never-capped`: a capped admission books its memory in full (cpu-cap.kdl
  `memory-in-full`, kept).
- `INV-A2 guard-wins`: while the guard is closed nothing new is admitted, except a running hold
  (admission models, kept).
- `INV-A3 one-shed-at-a-time`: tman ends at most one run until that run has exited and a reclaim
  window has passed, or has been recorded `shed-stuck`.
- `INV-A4 only-eligible-shed`: a shed run is never user-origin, promised, a hold, a service, or nested
  under a finite run (work nested under a hold is eligible).
- `INV-A5 one-machine-account`: no admission takes the memory of both surfaces' work together past the machine less the user's reserve, however
  the two admit in time; and none starts while less than its booking and the reserve is free (`machine-memory.kdl`
  `the-machine-is-never-overbooked`, `a-start-fits-what-is-free`). Later work on either surface leaves the room an earlier waiter is
  kept (`later-work-leaves-the-room-kept-for-an-earlier-waiter`). Work that outgrows its booking can still pass it, and then nothing more starts.
- `INV-A6 never-ending-work-is-not-waited-for`: a run, not an exclusive one, past the cores that work which never ends leaves starts once it is otherwise alone on the machine, never past the
  memory that work holds, never beside work of the other surface that ends, and never in the room kept for an earlier waiter there (`peer-never-ends.kdl`: a wait for
  ever is a deadlock; `past-the-cores-only-alone`, `memory-that-stays-held-is-never-passed`, `an-earlier-waiter-keeps-its-room`).
- `INV-A7 reserve-only-where-held`: a surface takes the user's memory as covered by the reserve only on a machine of its own or in a VM of twice the reserve or more, and
  then never makes work wait for it (`small-vm-reserve.kdl` `the-vm-holds-what-it-admits`; the waiting is a deadlock).
- `INV-A8 what-can-never-fit-does-not-wait`: a hold above the most memory the account could ever leave is refused, a run above it is cut to it, and
  nothing is refused for what is only taken now or for a size that is unknown or old (`too-large.kdl` `only-what-can-never-fit-is-refused`,
  `a-running-hold-and-a-run-are-never-refused`; the waiting is a deadlock).
- `INV-A9 past-the-cores-only-on-lasting-room`: a start past the core limit fits what was left on average over the last 75 s, or is a starving waiter's; before `B` no such start
  happens while the machine is slowed, and a starving one stays within 1.25 × the budget; from `B` nothing in A9 holds a starving waiter (`recent-peak.kdl`:
  `a-quiet-moment-is-not-room`, `no-start-past-the-cores-while-slowed`, `at-most-a-quarter-past`, `a-later-hold-leaves-the-quarter`; the waiting without the bound is a deadlock). Tests: `RecentPeakTests`.
- `INV-A10 a-virtual-machine-is-charged-once`: with a reading of the machine as it is, its hold's memory in use and still to come add up to its booking (or to
  its use, where that is more); without a reading, all of its booking is still to come. Except that a machine whose
  memory has been level for an hour is expected to take no more, as any hold.
- `INV-A11 a-measured-start-fits-the-machine`: a start by the measured room that the bookings refuse happens, where the machine has an account that counts it, only with a fresh
  figure of the machine's own memory that holds it beyond the user's reserve, and never makes a waiting CI job that the bookings can let in start later by any projection there is (`measured-start.kdl`: `no-start-into-the-users-memory`,
  `not-known-is-not-free`, `a-waiting-job-starts-no-later`).

**Verified by.**
- Models: `admission.kdl` and `cpu-cap.kdl`, kept; `machine-memory.kdl` (A7), whose variants without the shared account, the lock,
  the written time, real use, the live figure or the kept room each fail; `peer-never-ends.kdl` (INV-A6), whose variants are in
  `peer-never-ends-unprotected.sh`; `small-vm-reserve.kdl` (INV-A7), whose two variants fail;
  `too-large.kdl` (INV-A8), variants in `too-large-unprotected.sh`. `vm-hold.kdl` (INV-A10), variants in `vm-hold-unprotected.sh`. `measured-start.kdl` (INV-A11), variants in `measured-start-unprotected.sh`. `recent-peak.kdl` (INV-A9), one failing variant for each part and one
  without the longest wait. Add `memory-shed.kdl`: Floor (Open, Breached),
  Stall (Low, High), Shed (Idle, Terminating, Reclaiming), three runs with flags (user, promised,
  hold) and one with none. Invariants `only-eligible-shed`, `one-shed-at-a-time`, and
  `no-victim-is-recorded`.
- Sim: **peaks-together** (the recorded window with every run's peak aligned in its first minute: the
  sim's existing "over the host" index). Pass if over-host hours do not rise against measured
  admission off. **capped-stretch**: needs real capped runs, which FleetSim does not have, so it is
  measured on the capped runner's record once capped admission runs there. Pass if the median error
  of projected against real end is under 25%. Memory shedding likewise cannot be validated in
  FleetSim (it does not model reclaim): its gate is the two weeks of record mode.

---

## 8. Deadlock and holds

**Owner:** each layer for its own locks. tman for gates, slots and holds. fleet-run for moves and the
repository lock. The daemon for leases and agent slots. testwalk for its batch holds. The rule
that keeps them composable, P3, is everyone's.

**Now.** The four Coffman conditions are mutual exclusion, hold-and-wait, no preemption and circular
wait. Breaking any one of them prevents deadlock. Where each resource stands:

| Resource | Mutual exclusion | Hold-and-wait | Circular wait | Verdict |
|---|---|---|---|---|
| Queue gates (`Arbiter.Pass`) | yes | bounded: each gate is taken with a bounded wait, and all are given back if one is not got | broken: gates are taken in one sorted order (`Arbiter.GatesOf`) | deadlock-free |
| `--also-queue` slots | yes | broken: all or none in one record write | — | deadlock-free (README) |
| Nested runs | no own booking | broken: a nested run books nothing; it runs on its parent's booking (`NestedAsk`) | — | deadlock-free, except the next row |
| Nested run needing a slot its parent lacks | yes | **present**: the parent's booking stays while the child waits for the slot | **possible**: two parents holding slots A and B whose children each wait for the other's slot | deadlock possible; today it relies on no slot holder waiting for anything |
| A hold whose owner's work queues behind it | yes | **present**: the hold books, its work waits in the same line | broken twice: the owner's finite runs pass it (a CI job's hold, where it drains for runs, still lets by work linked to an admitted run), and a hold the owner's work takes keeps no place in line (`WithinRun`) | live, but the work waits up to `S0` behind its own booking |
| A class member's own work (§6.1) | the class's ceiling | **present**: a member hold books, its job's run (inheriting its labels) or a nested run waits in a class it fills | broken: the class neither holds nor charges work an admitted run books (`RunClass.BookedBy`), nor a run of need 0. The starvation rule does NOT break it, unlike the row above: the class judges before `Admits`, and nothing passes a ceiling | live (`class-ceiling-children.kdl`, as deadlock freedom); work the hold's labels do not name (a run that drops them) still waits on its hold's room |
| A later hold kept behind a waiter (backfill, draining, a starving or exclusive run; 0.28.3) | yes | none added: the waiting run holds nothing | broken where it could close: a hold an admitted run's work took keeps no place, and a waiter nothing can start keeps none (below) | deadlock-free, under the `TMAN_RUN_ID` assumption below |
| fleet-run move | — | none: a move is `kill --queued`, then join elsewhere; it moves only on a confirmed cancel (`move.kdl` `moved-only-when-cancelled`) | — | safe |
| BeagleTerm leases (whole machine) | yes | a lease holder may then wait in that machine's tman queue | not modelled | **unknown**: bounded by the 2-min TTL only if the holder stops renewing |
| testwalk batch holds | yes | first hold waits; extras use `AdmitsNow` and a 10 s wait, so no blocking wait while holding (`SlotCapacity`) | — | safe on one machine |
| A `flock` taken inside a booking (the five gridlock) | yes | **present** | present across queue + lock | deadlocked a 32-core runner once; removed by moving to `--also-queue` |

**Which holds keep their place, and why no cycle forms (0.28.3).** One rule, stated once. A later hold
`H` that would fit now keeps its place behind an earlier waiter `W` in exactly these cases, and passes
`W` only by ending first or by leaving `W`'s projected start where it was (`BackfillEndsFirst`,
`KeepsTheHeadsStart`); `W` drains from `B`, and before `B` a plain waiter is passed unless both
histories say `H` would still run when `W` could start:
- `W` is a run the starvation or exclusive rule starts beside holds, and `H` would take the bookings
  past the budget, or comes while they are past it, or takes a slot `W` needs. Within the budget `H`
  does not move `W`'s start, so it keeps no place (§3).
- `W` is any other waiter: a plain one, a reservation's holder, or a hold. A waiting hold drains (from
  `B`) for later holds; a CI job's hold drains for finite runs as well where that limit acts (recorded only, §17.1), except work an admitted run waits for (S1). Any other hold is
  passed by finite runs, since its admitted peers' owners may queue theirs behind it.

Two exclusions hold in every case. **(a)** `W`'s start must be reachable: something the projections
count on ending must be able to let it start (`StartReachable`: it fits once every projected run has
ended; for a run the starvation or exclusive rule starts, what stays keeps the bookings within the
budget and its slots free; a hold fits beside what stays and the outside load, or nothing stays and the
peer is idle, when the starvation rule starts it on the empty queue whatever the load or its size). What
stays is services and holds no history ends and, for a hold or a service, a run idle for 2 h, whose
booking it is charged (A1). Outside load is not counted against a run, which the starvation
or exclusive rule starts beside it. It is counted against a hold: no rule starts a hold past it beside other
bookings, and nothing says when it ends (unbooked memory often does not). Each pass judges it afresh, so a
hold has its place again once the load drops; until then later holds pass it. A waiter nothing can start keeps no place: otherwise `H` waits for `W`'s queue
timeout (8 h) with room for it, which breaks INV-D3. **(b)** `H` keeps no place in line at all when an
admitted run's own work took it (`WithinRun`, the `TMAN_RUN_ID` its process carried: a CI job's later
steps carry the job's hold, `peer:<id>` on a Windows runner; a tman run's children carry that run).
The run it names must be admitted or running here, or be the peer's (`peer:<id>`, whose store a pass
does not read: `TakenByAdmittedWork`). A `TMAN_RUN_ID` that names no such run (a stale environment, or
an id no record has: the CI hooks once wrote `ci-<runner>`) is no run's work, nothing can be waiting
on it, and the hold keeps its place like any hold; taken at its word, it passed every waiter for as long
as that environment lasted.

Why no cycle forms. A cycle needs `W` to wait on something that waits on `H`. `W` waits on four kinds
of thing: admitted finite runs ending, admitted holds projected to end (a CI job's hold) ending, the
peer surface going idle (a starving run), and slots. Each of them waits on `H` only if its work took
`H`. That work carries `TMAN_RUN_ID`: a finite run's children get it from tman, a CI job's steps from
the job-started hook, the peer's CI job's steps from its hook, so `H` is excluded by (b). Work that
holds no record (an agent session, a container) books through a hold no history ends, which no
projection counts on, so `W` never waits for it, by (a). Nor does a kept hold wait on outside load: a
waiting hold that load keeps out keeps no place, by (a), and a run starts beside it. What is left of `W`'s wait ends on its own:
finite runs end, a CI job ends within its time limit, the peer's work ends on its own clock. So a
kept hold waits at most until `W` starts or ends first. The claim this replaces, *a hold's work runs
nested on its booking or as finite runs*, was false: `tman hold` never nested (a testwalk batch hold
in a CI job queued as a later hold), and a first version of this rule (#117 as reviewed) also kept
`H` waiting while the peer was busy, which closed `W` → peer → its CI job → `H` → `W`. Model:
`starving-beside-holds.kdl`, whose environment moves wait on what they really wait on, so a rule that
keeps such an `H` in line leaves a world with no step (a deadlock in `check`); each version reviewed
fails it (`starving-beside-holds-unprotected.sh`).

The same argument covers, where that limit acts (recorded only, §17.1), a finite run `R` kept behind a draining CI hold `W` (§3 S1): what `W` waits for waits on `R` only if its
work started `R`, and then `R` carries that work's id (`WithinRun`, or `OuterId` for a run tman found nested) and passes. Model:
`ci-hold-drains.kdl`; without that exception the walk ends in a deadlock.

**Falls short.**
1. P3 is a memory, not a check. The gridlock happened because a runner script held a booking while
   it waited on a lock. Nothing stops the next script from doing the same.
2. A nested run may take a slot its parent lacks. Two parents holding different slots, each with a
   child waiting for the other's, wait for ever. Nothing in tman prevents it.
3. Leases compose with queues in an unmodelled way. A lease holder that then queues in tman for that
   machine holds the machine while it waits. The lease model covers the lease alone.
4. The hold-then-work wait (row 5) is live but slow. The work waits up to 5 min behind its own
   booking unless the labels match (§5 I1 removes it).
5. *Unlinked work behind a CI hold.* A finite run an admitted job waits for, started with `TMAN_RUN_ID` removed, would wait behind a draining CI
   hold unless it ends first or fits beside. The wait ends with the hold's own no-room limit (45 min in the fleet's hook) or the job's time limit.
6. *The `TMAN_RUN_ID` assumption.* Work a waiter waits for, which takes a hold here with
   `TMAN_RUN_ID` removed, can still close a cycle: fleet-run takes its holds that way on purpose (a
   hold is its owner's booking), so a CI job's step whose fleet-run books on the same machine waits on
   a hold that keeps its place behind a waiter waiting for that job. The job's time limit ends it.
   The same holds for any CI integration that books a job's hold but does not hand its id to the job's
   steps as `TMAN_RUN_ID` (the fleet's hooks do, `peer:<id>` on Windows), and a `peer:<id>` is taken at
   its word, since the peer's store is not read.
7. *Livelock is not treated.* A release-and-retry (D2, G3), a move (§11) and a shed-and-retry (§7) can
   each repeat for ever without a cap.

**Policy.**
- **D1. A global acquisition order.** When one principal must hold several things, it takes them in
  this order: (1) a whole-machine lease (daemon), (2) the machine's tman admission, with all queues
  and slots in one step, (3) nothing else. A lock taken inside an admission is a defect. `--also-queue`
  replaces it.
- **D2. Waits while holding are bounded and release everything.** Any wait that must happen while
  holding (a lease holder waiting for admission, testwalk's first hold) carries a timeout. On timeout
  it gives back everything and re-enters at its original line time (§11), so it loses no place.
- **D3. Holds lend to their own work** (§5 I1). The hold-then-work wait goes away.
- **D4. A detector, not just a rule.** tman's sweep flags a run that is admitted and has used no CPU
  for 10 min while one of its own descendants waits in a queue or on a lock. That is the
  `waits-for-its-own-hold` detector of fleet-sched-live, moved into tman. It lands in the wait note
  and the state review as `held-while-waiting`. Separately, a hold that has used no CPU and no
  memory growth for 2 h, with no live descendant, is flagged `idle-hold` to the state review, which
  asks its owner. Nothing ends it (a hold books work tman did not start).

- **D5. A nested run whose parent holds a slot uses only what its parent holds.** A nested run that
  needs a counted slot its parent did not book is refused at once with `nested-needs-slot`, never
  queued, when the parent holds at least one slot. The parent books it up front with `--also-queue`.
  (A parent may also release its whole booking and re-join with the larger set; it re-joins at its
  original line time, D2.) A parent that holds no slot cannot be part of a circular wait, so its
  children book and wait for slots as any run does: CI steps nest under their job's hold, which books
  cores and memory and no slot, and they need slots such as a database's. A run whose parent does not
  book it (I1a: a slots-only hold's work, the child of an unbooked run) books its own slots, except
  those its parent's tree holds, and is refused the same way when that tree holds one and lacks the
  one it asks for. The tree is every run the child is part of, up through `parentId` and `outerId`:
  a nested run of a hold's work is refused while the hold keeps its slot. Model:
  `tests/Statewalk/models/nested-slot.kdl` (`no-slot-holder-waits`, `no-circular-wait`).
- **D6. Every retry has a cap and backoff.** Release-and-retry (D2, G3): at most 5 attempts, with N7's
  backoff; then the principal fails with `infra-failed: gave-up` and names what it waited for. Moves:
  at most 3 (as today). Shed-and-retry: once. A model invariant checks that each loop terminates.
- **D7. A hold whose owner is gone is released.** A hold with a local runner is reaped when that
  process is gone, as admitted runs are (`Reaper.RunnerAlive`). A hold whose owner is elsewhere (a CI
  job, an agent on the hub) carries a lease its owner renews every 60 s. A lapsed lease alone proves
  nothing (offline is normal, P7), so tman releases the hold only when the lease has lapsed for 5 min
  *and* local evidence says its work is gone. For a container hold that evidence is the container's
  own state: the container named or labelled on the hold (`tman hold --container <name|label>`) is not
  running, by the runtime's own answer. For any other hold it is that no process carrying its
  `TMAN_RUN_ID` (I1) runs on the machine. Released holds are recorded `hold-owner-gone`. A lapsed hold whose work still runs keeps its
  booking and is flagged `owner-silent`. Nothing else ends a hold.
**Invariants.**
- `INV-D1 no-hold-and-wait`: no principal is both admitted in queue Q and waiting in queue Q′
  (or on a lease) unless the wait is bounded and releases the admission on timeout.
- `INV-D2 gate-order`: every pass takes gates in sorted order (holds today).
- `INV-D3 progress` (liveness, TLC): under the fairness assumption of `INV-S5` (strong fairness of
  admission per waiter), every finite run eventually ending, every finite hold eventually released,
  day-long holds treated as fixed capacity, the guard eventually reopening and no maintenance drain: from every reachable state in which
  some waiter fits an empty machine, some admission eventually happens.
- `INV-D4 retry-terminates`: every retry loop ends within its cap.

**Verified by.**
- Models: a new `gang.kdl` with two queues, two joint runs taking A+B and B+A, two parents holding
  slots A and B with children asking for B and A (refused under D5), a lease holder joining a queue,
  and simultaneous retries. Invariants `no-hold-and-wait` and `progress` under TLC (statewalk's
  `check` covers safety, TLC liveness). `also-queue.kdl` is kept.
- Sim: **joint-runs** (AlsoQueues across two queues, the replay notes' scenario 5). Pass if no state
  persists in which a waiter fits and nothing is admitted for more than one pass interval.
  **stuck-hold** (a hold whose owner never exits and never uses CPU). Pass if it is flagged
  `idle-hold` at 2 h, and a hold whose work waits on it is flagged `held-while-waiting` within 10 min. (No rule ends a hold: it books work tman did not start, so only its owner
  or the user ends it. The flag goes to the state review, which asks the owner. Its cores are lent while it does nothing: A1.)

---

## 9. Gang and multi-resource jobs

**Owner:** tman for several resources on one machine. testwalk for a suite across machines. fleet-run
for anything else that spans machines.

**Now.**
- *On one machine:* `--also-queue` admits cores, memory and up to four counted resources in one step
  (all or none). An E2E stack on a Windows+WSL machine books the other surface's share with an
  `on=peer` hold, which the peer reads as its own booking (README "Work booked for the other side").
- *Across machines:* nothing is atomic. testwalk Phase 1 runs on one machine and grows by non-blocking
  extra holds (`SlotCapacity`, branch `feat/batch-model`). The Phase 2 design (a shared queue across
  runners, testwalk as coordinator, one tman hold per worker machine) is decided in principle (the
  user's card, 2026-12-20). It is not written down in any repository yet.

**Falls short.**
1. A true gang (needs k machines at once, or nothing) has no mechanism. Building one invites the
   classic failure: hold one machine, wait for the next, deadlock or idle.
2. The Phase 2 design is unwritten, so its acquisition rule is unchecked against P3.

**Policy.**
- **G1. Make work malleable, not gang.** A suite split into batches is a *moldable* job: it is useful
  with 1 worker and faster with k. testwalk Phase 2 takes each worker's machine independently, one
  tman hold per machine, and every worker pulls batches from testwalk's queue. A worker that cannot
  get a machine costs only speed. No worker waits for another worker's machine.
- **G2. One machine, all resources at once.** Anything that needs several resources on one machine
  uses `--also-queue` (or one hold with all of them). Never a second booking or a lock.
- **G3. A real cross-machine gang is all-or-nothing: two-phase reserve, then an activation barrier.**
  Build it only if the records show 5 or more such jobs a week (the earlier proposal's threshold).
  - *Phase 1, reserve.* The coordinator writes the gang to its ledger, then asks each machine, in a
    fixed order (by machine name), for a **prepared reservation**: a hold that books the member's
    resources and runs nothing. Each is held under a coordinator lease renewed every 30 s and lost
    after 2 min of silence. A machine that cannot admit it now answers `refused` at once; it never
    queues a prepared reservation (P3: nothing waits while holding).
  - *Any refusal, any timeout (30 s per machine), or a lost lease:* the coordinator releases every
    prepared reservation it holds and re-plans after N7's backoff, at most D6's 5 attempts. A machine
    whose lease lapses releases its reservation by itself.
  - *Phase 2, commit.* Only when every machine has answered `prepared` does the coordinator write
    `commit` to its ledger, then tell each machine to start its member. A machine starts a member only
    if its prepared reservation is still held.
  - *Activation barrier.* Started members do no work until each has seen a ready message *directly from
    every other member* (peer to peer, not relayed by the coordinator, so a coordinator crash cannot
    release one member alone), with a 2-min barrier timeout. All-or-nothing covers the *start*; a member
    that dies after the barrier ends the gang as a failure, and the coordinator ends every other member. A member whose barrier times out exits
    `infra-failed: gang-incomplete`.
  - *Bounded partial work, accepted.* No barrier over a lossy network can guarantee that every member
    starts or none does (the two generals problem): a last ready message can be lost, so one member
    starts while another times out. The rule accepts that, and bounds it. Partial work lasts at most
    one barrier timeout (2 min) before the coordinator, or each member's own barrier timeout, ends every
    member. The gang is then requeued **once**, recorded `gang-incomplete` with which members started;
    a second incompleteness fails it. A restarted coordinator reads `commit` from its ledger and finishes
    the commits while the leases hold, else ends all members. Ending gang members is a named cause of
    tman ending a run (INV-R1, `gang-incomplete`).
  - Promises (§15) are used only to choose a moment for phase 1, never as the reservation itself.
- **G4. testwalk's drain is per worker.** A worker that voids 3 batches in 10 min drains its machine
  (as Phase 1 does), and its unreported tests go back to the front of the shared queue with that
  machine avoided. It never retries on the same machine in a loop. A batch handed to a new worker is a
  new batch attempt, and the first result per batch wins: a late result from the old attempt (a
  partitioned worker that returns) is recorded and discarded, so every test reports once.

**Invariants.**
- `INV-G1 bounded-partial-gang`: no machine starts a member without a held prepared reservation; no
  prepared reservation outlives its lease by more than one pass; partial work (some members working,
  not all) lasts at most one barrier timeout, after which every member is ended; and a gang is requeued
  at most once.
- `INV-G2 voided-work-moves`: a test voided on worker w is next tried on a worker ≠ w, if one exists.

**Verified by.**
- Models: testwalk's `batches.kdl` is extended to two workers on two machines, with a machine that
  goes away (`voided-work-moves`, `given-up-drains`). `gang.kdl` (§8) checks G3: a coordinator that crashes after phase 1, after one commit, and after all
  commits; a machine refusing; a lease lapsing mid-commit.
- Sim: **suite-across-machines**: a 40-min suite split into 20-s batches over the recorded window, with
  1 to 4 workers. Pass if the suite's finish time falls with more workers and no other class's p90 rises
  more than 10%. **worker-lost**: one worker's machine goes offline mid-suite. Pass if every test still
  reports once.

---

## 10. Preemption and draining

**Owner:** tman, for anything that ends or slows a run on its machine. fleet-run, for draining a
runner for maintenance. The user, for everything else.

**Now.**
- tman never pauses or ends a run to make room. "Nothing is paused or ended" (README "A struggling
  machine"). The only things that end a run are the run's own limits (`limits` in enforce mode,
  `run-ceiling`, `--max-time`, `--stall`), the kernel's OOM killer, and the user or agent.
- Draining exists in four forms: a reservation, `backfill-until`, an exclusive waiter, and (0.29) a
  promise. All of them stop *new* admissions. None stops a running run.
- fleet-run has no runner drain command. A runner leaves the fleet by being switched off or made
  unreachable. The CI runner watch pages when one is offline for 120 s.
- The earlier proposal designed freezing (cgroup freeze) for a thrashing machine. It was left out:
  a frozen job's own timers keep running, and a crash must not thaw it into a shortage. §23 answers both.

**Falls short.**
1. No victim policy for a memory emergency (§7). The kernel picks the victim, usually the largest
   process, which is usually the run with the most work done.
2. Maintenance means pulling the plug. Runs in flight are lost (`infra-failed`) and waiters move only
   after the probe timeout.
3. A user who wants a big run now can only `start-now`, which waits for measured room anyway. That is
   correct: no preemption is the right default.

**Policy.**
- **R1. No preemption for scheduling.** Builds and tests have no checkpoints. Ending one to start
  another wastes all the work done, and the waits being fixed are minutes, not hours. Priority,
  promises and draining act only on what starts next.
- **R2. One exception: memory shedding** (§7 A3; §20 T2 proposes freezing before ending, and going on from kept results). It is decided by tman, ends one eligible run at a
  time, and fleet-run retries the run once on another machine. It never ends a user run, a promised
  run, a hold or a service.
- **R3. CPU pressure: admit less, never kill.** On CPU thrash the guard closes and reopens on its
  ramp, as today. Quotas of admitted runs are never lowered (I5): lowering one stretches a run that
  may hold a slot. A machine whose guard closes twice within 10 min reopens at one admission per
  reopen, and each further close in that window doubles the wait before reopening (30 s, 60 s, 120 s, 240 s,
  480 s, 960 s, then 20 min), until it stays clean for 10 min. Against a guard that re-closes at once,
  that is at most 8 closes in the first hour and 3 an hour after. Freezing was left out
  here until its two open problems were solved; §23 has it.
- **R4. `drain` for maintenance.** `tman drain [--until T]` stops admissions on the machine and
  publishes `draining: maintenance` in `tman queue --json`. fleet-run then places nothing there and
  moves its waiters away. Running runs finish. The machine reports `drained` when nothing finite is
  admitted. A promise whose moment falls inside a maintenance drain is moved to another machine, or
  marked missed with the cause `maintenance` (§15).

**Invariants.**
- `INV-R1 no-scheduling-kill`: tman ends no run to make room for another. The causes tman may end a
  run with are the run's own bounds (`limits`, `run-ceiling`, `--max-time`, `--stall`), its caller
  leaving (`caller-gone`), the queue timeout, and `memory-shed`. `gang-incomplete` (§9 G3) ends the members of a gang that did not all start. None is chosen by line
  position.
- `INV-R2 drain-admits-nothing`: while drained for maintenance, only running holds are admitted.

**Verified by.**
- Models: `memory-shed.kdl` (§7). A new `drain.kdl` with Machine (Open, Draining, Drained), runs
  in flight, waiters and a promise. Invariants `drain-admits-nothing`, `drained-only-when-empty`, and
  `promise-moved-or-missed-with-cause`.
- Sim: **maintenance-drain**: drain the 32-core runner for 2 h in the middle of the recorded window.
  Pass if no run is lost, its waiters start elsewhere within one reprobe interval (45 s), and every
  promise there is either moved or reported missed with the cause. **guard-oscillation**: load held at
  the floor's boundary for an hour. Pass if the guard closes no more than 8 times in the first hour
  and 3 an hour after, with R3's damping.

---

## 11. Distributed concerns

**Owner:** fleet-run for placement, moves, retries, the intent ledger and the fleet view. tman for
at-most-once admission of an attempt on its machine. The daemon for leases and durable delivery of user actions.

**Now.**
- *Placement under stale information.* fleet-run asks every runner in parallel over ssh at placement
  (`tman queue default --json --cores N --mem M`), with no cache (probe timeout 30 s, 4 s for a host
  known to be silent). It ranks the answers (`rank_hosts`). Finish-first, uncommitted on the
  `feat/finish-first` work, picks the smallest `expectedStart + lasts_on(host)`.
- *Double placement* is accepted: "Two agents probing at once can both pick the same runner; its
  queue then orders them." Nothing reserves a choice between probe and run.
- *Moves.* Every 30 s plus 0 to 15 s of jitter, an unpinned waiter re-probes. It moves to a runner
  that admits it now, to a saturated one after 2 or 10 min, or at once when its queue drains for
  another. At most 3 moves. A move is `tman kill --queued`, then a read of the run's record; it
  moves only on `cancelled` (`move.kdl` `runs-once`, `moved-only-when-cancelled`).
- *Partitions.* A queued run whose fleet-run lifeline is silent for 90 s is killed on the runner. A
  started run is not. The client prints UNKNOWN after about 15 min (ssh ServerAlive 30 × 30) and does
  not re-place.
- *Idempotent submit.* None. Each invocation gets a fresh `frun` id, so a resubmit after a client
  crash runs the work twice. `--name` only stops two runs sharing one worktree.
- *Retries.* `git push` 3 times (2 s, 4 s). Cancel confirmation every reprobe for 5 min. No
  exponential backoff.
- *Thundering herd.* No incident is recorded. Reprobe jitter is the only defence.
- *Clock skew.* `expectedStartAt` and `predictedStartAt` are absolute times in the runner's clock.
  tman's own peer reading refuses a clock more than 2 min ahead (README "The peer's unbooked
  load counts too").
- *Offline as normal.* A probe treats a silent host as absent (`silent-host.kdl`). A machine that
  returns is simply probed again.

**Falls short.**
1. *Finish-first herds.* All placers read the same `expectedStartAt` and pick the same "earliest"
   runner. Each estimate is stale as soon as the others join. The earlier proposal measured start
   estimates a median 5 to 6 min early over 1,893 waits, which biases every placer toward the same
   runner.
2. *The move check assumes the target starts at once* and ignores its saturation.
3. *Lost waits on a partition.* The runner kills the queued run after 90 s of silence. The client
   learns nothing for 15 min and never re-places it.
4. *No submit idempotency.*
5. *A move loses the run's place.* The moved run joins the new line at the back, and `keep_place`
   compensates by raising `prio`, which inflates priority (§4).
6. *Absolute times across machines.* A placer that compares `expectedStartAt` from two runners
   compares two clocks.
7. *A black hole attracts the fleet.* A runner that fails runs fast (a broken toolchain, a full disk)
   empties its queue quickest, so finish-first ranks it first.
8. *No crash recovery is designed.* A tman restart rebuilds the line from its records, but a fleet-run
   client that crashes mid-submit leaves nothing that says what it was doing.

**Policy.**
- **N1. Placement proposes; admission disposes** (P2). Double placement is harmless by construction:
  both runs queue, and tman orders them. What must never happen is a double *start* of one intent
  (N3).
- **N2. Herding is corrected by moves, not prevented by placement.** Placers that probe in the same
  second see the same answers, and nothing short of a shared coordinator (which P2 rules out) can make
  them choose differently. So: finish-first scores a runner by the run's expected start there plus its
  expected duration there (`lasts_on(host)`, the original objective), plus the runs *this* placer sent
  there since that probe. Ties within 60 s go to the runner with more free cores now. The move check
  uses the target's expected start for this run's size, never 0. What actually bounds the harm is the
  reprobe: an unpinned waiter re-probes every 30 to 45 s and moves to a runner that admits it now, so a
  herd lasts at most one reprobe interval plus a move. The herd scenarios measure that time.
- **N3. At-most-once start per attempt, with a durable intent ledger and fencing.** fleet-run mints an
  *intent id* per logical submit and writes, before any submit leaves the client, a ledger record
  (`~/.local/state/fleet-run/intents/<id>.json`, rename-on-write, held under a per-intent lock file)
  holding the intent, its attempt number, the one runner the attempt is bound to, and its accumulated
  line age. States: `assigned` → `queued` → `started` → `finished`, or `cancelled-before-start`, or
  `unknown`. An attempt is bound to one runner for life; a second runner always gets attempt + 1.
  - On the runner, tman writes the intent and attempt into the run record in the same record write
    that *queues* it (join, not admission, so a duplicate is refused while still queued), refuses an attempt it already holds (answering with that run's record), and
    refuses any attempt of an intent that it has *tombstoned*, or any attempt numbered lower than the
    highest it has seen for that intent. It keeps intent records and tombstones for 30 days.
  - *Every submit expires.* The client takes the runner's own `now` from the probe it just made (N5)
    and sends `--not-after <runner-now + 15 min>`, a time on the *runner's* clock, so no skew enters. The
    runner checks it inside the same record write that records the attempt, and refuses a submit past
    it. A remote process that was delayed or survived its ssh session is therefore refused by the
    deadline, not by any ssh guarantee. Since no submit can be admitted more than 15 min after it was
    sent, a 30-day tombstone always outlives it; and the client's ledger refuses to resume an intent
    older than 29 days, so no attempt can arrive after its runner forgot the intent.
  - On an uncertain acknowledgement (timeout, client crash, partition), the client does not ask "is it
    there?" — absence proves nothing while a submit may be in flight. It asks the bound runner to
    **cancel-before-start** the attempt. The runner writes a tombstone for that attempt in one record
    write whether or not the submit has arrived, and answers `cancelled` or `already-started`. A
    delayed submit that arrives later finds the tombstone and is refused. Only after `cancelled` may
    the client place attempt + 1 elsewhere.
  - If the bound runner stays unreachable, the client chooses at-most-once: it waits (N7's backoff)
    and reports `unknown: <runner> unreachable`. A machine that cannot be reached is not "lost": its run
    may still be running. `--at-least-once` on the submit lets the client place attempt + 1 elsewhere
    after 10 min; the result then names both attempts, and the returning runner is told to cancel the
    old one before it is placed on again.
  - A retry after a run *ended* (memory-shed, a confirmed infra failure) is attempt + 1, recorded as
    `replaces: <attempt>`. INV-N1 is per attempt; the ledger shows all.
- **N4. A move keeps its age, in seconds.** fleet-run passes `--waited-seconds S` on a move, where S is
  the line age the ledger holds (pressure-excluded time is not counted, as `InLine` does not count it).
  tman sets the new join time to its own `now − S`. S is capped by the ledger's first-submit age, and
  tman accepts the flag only with fleet-run's token (§14 O4), so the two ship together. `keep_place` is
  retired. A drainer's `P0` and cutoff are re-stamped on the new machine (§3 S2).
  Until tman has the flag, `keep_place` stands in for it with a limit: the kept age travels as `prio`, at most as many
  steps as leave the run behind every waiter on the new machine whose room is kept (a reservation's holder, or a waiter
  past `backfill-until`), and a machine whose probe does not list its waiters gets no kept age. Without the limit a run that
  arrived with `prio` 9 was admitted into the room of a reservation, whose holder then waited for it to end (measured on 0.28.8).
- **N4b. A line on a machine that is switching away empties itself.** Some runners serve only in one of their host's modes, and
  the switch to the other waits until nothing waits or runs there. The marker that says so stops new placements, but
  what is already in line would go on starting there for hours. So a run that reads the marker leaves the line, by these rules:
  - Target first: it leaves only when another awake runner is known that can hold it, one that admits it, else the line
    where tman expects it to start first. The marker is read again right before the cancel. With no target it stays.
  - One at a time: a run's probe counts those that joined a line just before it, so a full line of runs spreads out.
  - It does not count as one of the run's moves, once per writing of the marker. A second one on the same writing does.
  - The move itself is N3's and N4's: never started twice, its age kept, INV-S2 unchanged on the new machine.
  - A marker that cannot be read is no reason to leave; a run pinned to the machine stays.
  - Limit: a CI hold, or a run given to tman directly, has no client that could move it. It stays in line, and the switch
    waits for it.
- **N5. Relative times on the wire.** `tman queue --json` adds `now` (the runner's clock) beside every
  absolute time, plus `expectedStartInSeconds`. Placers compare seconds, never two clocks. A reading
  whose `now` differs from the placer's clock by more than 2 min is still placed on its seconds, and
  raises a `clock-skew` finding for the state review.
- **N6. Partitions re-place, through the ledger.** When the runner kills a queued run for lifeline
  silence, it records `cancelled: caller-gone`. The client, on reconnect, reads that and re-places the
  intent as attempt + 1 with its ledger age. A client that never reconnects (its agent gone): the
  ledger lives on the hub, and the state review lists records in `assigned`/`queued`/`unknown` older
  than 15 min as `stranded`. Nothing re-runs them automatically, since the agent that wanted the work
  is gone; `fleet-run resume <intent>` (by the user or a new agent) re-places one, taking its lock. A *started* run whose client
  is gone keeps running (offline is normal), and its outcome is collected from the run record.
- **N7. Backoff with jitter for everything that retries:** base 2 s, factor 2, cap 5 min, full
  jitter. That covers probes of a silent host, cancel confirmation, re-placement after a partition,
  and the retries of D6.
- **N8. A returning machine ramps.** A machine cannot tell it was unreachable; fleet-run can. The first
  probe fleet-run makes after a host was silent for more than 10 min carries `--returning`, and that
  machine's tman then reopens admission gradually (1, 2, 4 per pass, the pressure gate's ramp). The ramp is enforced by the
  machine itself, since there is no fleet-wide coordinator; waiters that move to it and do not start
  move on at the next reprobe.
- **N9. A black hole is placed last.** A runner with 3 or more `infra-failed` starts in 10 min, from **2 or
  more distinct submitters or commits** in that window (from its own records, reported in the probe),
  is ranked after every healthy runner that can take the run,
  and raised to the state review, until it has 10 clean minutes. If it is the only runner that can take
  the run, the run waits rather than go there, and says so. After 10 min it gets one canary placement;
  a clean canary restores it, a failed one restarts the 10 min. A run that ends with a failing verdict
  in under a tenth of its key's median duration counts as an infra failure for this rule (a broken
  toolchain fails builds fast); the distinct-submitter rule keeps one agent's broken commit from
  demoting a healthy runner for everyone.
- **N10. An idle machine takes a waiting run. Proposed, not built** (the numbers and the alternatives
  are in §17.1; nothing here is switched on, and in the replay it adds nothing to the moves of today). Today the waiter asks: N2's re-probe, every 30 to 45 s. Under N10 the taking
  follows room: when a machine has room its own line does not use, it takes the run, anywhere in the fleet, that
  has waited longest and that it would admit now. Each machine keeps its own line, its own gate and its own last check:
  the taker admits the run by its ordinary rules (`Admits`), on its own figures for measured memory and for load nobody
  booked. fleet-run on the hub drives the exchange and decides nothing.
  - *Which runs.* A run pinned with `--host` never moves, nor does an admitted run, a hold or a service.
  - *Its place while it moves.* (1) **Offer:** under home's gate the entry is marked offered. It keeps its place, its age and any room
    kept for it, and home does not start it while the offer stands (60 s; it lapses by itself). (2) **Book:** the taker books it
    under its own gate as the newest run there, or refuses. It is never put in the taker's line, so it is behind
    every run that waits there and passes one only as any later run may (§6): with a reservation or a
    drainer on the taker it is taken only if it ends before that one's projected start or fits beside it. INV-S2 is
    therefore the taker's own, unchanged. The booking lapses after 30 s, always before the offer does, and a request that
    arrives late is refused by `--not-after` (N3). (3) **Hand over:** home writes `moved` in one record write, only
    while the offer stands. That write is the hand-over; before it the run is home's, after it the taker's. (4) **Start:** the taker
    starts the run only after `moved`.
  - *Nothing starves.* A refused or lapsed offer changes nothing at home: the run never left its place. One that was handed over
    and lost its booking is placed again from the ledger with its age (N4, N6). The taker takes the longest waiter
    that fits, by line time, so a steady stream of new runs cannot keep an old one from being asked for. A run is taken at most 3 times (N2's
    limit on moves). A run too big for every idle machine keeps its reservation at home, which no move touches.
  - *The hub is away.* No more runs are taken. Offers and bookings lapse, each line goes on by itself, and a run
    handed over is resumed from the ledger. Nothing is lost and nothing starts twice.
  - *A machine someone is using* is not idle for this rule. For a machine that is not a runner, fleet-run's lending rule decides that
    (keyboard and mouse, a full-screen program, a terminal typed in), and N10 leaves it as it is.

**Invariants.**
- `INV-N1 runs-once`: an attempt of an intent is started on at most one machine (`move.kdl` and
  `silent-run.kdl` `never-on-two-hosts`, kept and extended to attempts). Under the default
  (at-most-once), an intent has at most one *running* attempt at any moment.
- `INV-N2 age-kept`: a moved run's line age on the new runner equals its ledger age.
- `INV-N3 no-silent-loss`: every intent in the ledger reaches `finished`, `cancelled-before-start`
  by its owner, or a reported `unknown` naming the runner. None ends unreported.
- `INV-N4 ledger-before-submit`: no submit reaches a runner without an `assigned` ledger record. The
  ledger lives on the machine where fleet-run runs (the hub for agents); if it cannot be written the
  submit fails at once with `ledger-unavailable`, never runs unrecorded. CI hooks do not submit through
  fleet-run and do not need it.
- `INV-N5 tombstone-wins`: a submit of an attempt the runner has tombstoned is never admitted.
- `INV-N6 taken-once` (N10, proposed): a run that is offered is booked on at most one machine and started on at most one; it is
  started on the taker only after home's record says `moved`; it never passes or delays a run that holds a
  reservation on the taker; a pinned run is never offered; and it keeps its line age through every
  outcome of the exchange.

**Verified by.**
- Models: `move.kdl` with an attempt id, a client crash between submit and acknowledgement, and a
  retry choosing a second runner (`runs-once`). A new `partition.kdl`: client, ledger, two runners and
  links (Up, Down); a queued run during Down, a started run during Down, a client that never returns.
  A submit delayed past a cancel-before-start. Invariants `no-silent-loss`, `runs-once`,
  `ledger-before-submit`, `tombstone-wins`, and `started-run-survives-partition`.
- Model (N10): `idle-takes.kdl`: home, taker, hub, a run of the taker's own line that holds a reservation, and a hub that may stop at
  any step for good. Invariants `runs-once`, `booked-on-one-machine`, `a-taken-run-never-delays-a-reservation`,
  `a-pinned-run-stays`, `age-kept`; a run nobody would start is a deadlock. `idle-takes-unprotected.sh` takes out the
  offer, the order of the two limits, the late refusal, the wait for `moved`, the reservation check, the pin check, the age, the ledger and the
  offer's end, one at a time; each variant fails.
- Sim: **burst-after-return**: take the 32-core runner offline for 2 h at a busy hour, then bring it
  back. Pass if its admissions in the first 5 min follow the ramp, no over-host spike occurs, and the
  waiters on other runners drain within 20 min. **herd**: 10 placers submit the same size at the same
  second to two equal runners, 200 seeded repetitions. Placement alone is expected to send most to one
  (every placer reads the same answers). Pass if, in every repetition, no runner is idle while the other
  has a waiter that fits it for longer than one reprobe interval plus 30 s. **stale-earliest**: one
  runner looks 3 min earliest on a 60-s-stale probe while several placers submit. Pass if the waiters it
  cannot start move within one reprobe interval and the total wait is no worse than with a fresh probe
  by more than that interval per waiter. **skew**: one
  runner's clock 5 min fast. Pass if placement on seconds equals placement with true clocks, and a
  `clock-skew` finding is raised. **black-hole**: one runner fails every run in 5 s, beside a healthy
  one. Pass if after 3 failures it receives no new placement for 10 min.

---

## 12. Work conservation and utilisation

**Owner:** tman inside a machine. fleet-run across machines.

**Now.**
- Inside a machine, `Arbiter.Pass` admits every waiter that fits by the rules, in line order. Idle
  capacity while someone waits has four causes, each with its own fix shipped or in flight:

  | Cause | Fix |
  |---|---|
  | Bookings above use | measured admission (on for two runners, observe elsewhere), sizes from past use (0.27/0.28) |
  | An unprojectable head refuses every passer | unknown-end rule (0.28); S3 here for holds |
  | A run that waits only for cores | CPU-capped admission |
  | A draining head | the "fits beside" pass (0.27) |

- Across machines: fleet-run moves a waiter that another runner admits now (at most 3 times), and lends an idle owner
  machine that is not a runner after 2 min (`lend.kdl` `owner-keeps-half`; build1, beagle-ab2 and build4-linux
  are runners since 21 Dec 2026, so no lending limit applies to them). The state review flags `waiting-with-room`
  (10 min while measured room fits) and `idle-while-queued` (another host has 8 GB and 4 cores free
  by measure).

**Falls short.**
1. *Idle runners while work waits*, recorded repeatedly: an 8-core machine idle while 7 runs waited on
   the 32-core runner; three runs waiting 25 to 32 min on a draining machine while another had room; 20
   runs behind a 10 GB run with 28 cores idle (PR #76). fleet-run's replay says finish-first would
   have saved 31 of 108 hours waited.
2. *Promises idle capacity on purpose.* In early FleetSim plays (before the hold calibration),
   promises for jobs over 20% of a machine were kept 99.8% of the time, but small-run hours waited
   rose from 28 to 43 (+52%), idle GB-hours doubled (193 to 393) and CI hours rose from 3.7 to 13.7
   on the recorded window. A guard that holds room for a moment 20 min away is conservative backfill,
   with conservative backfill's cost.
3. *No bin-packing.* Placement prefers the runner with the most free memory (`rank_hosts` step 3).
   That spreads small runs over every runner and fragments the large holes that big runs need.

**Policy.**
- **W1. Work-conserving except for named reasons.** Inside a machine, capacity may sit idle while a
  waiter fits only for one of the reasons in §14 O1's vocabulary other than `fits-next-pass`: the
  guard, a maintenance drain, a drainer's projected start (before its cutoff) or its cutoff (after),
  a promise's moment, an exclusive run, a counted slot, the peer surface, or the user reserve. The wait
  note names it. Anything else is a defect.
- **W2. Pack small, spread big.** For a run that fits now on several runners, fleet-run picks the
  runner where it fits with the *least* room left over (best fit), keeping large holes for big runs.
  For a run that fits nowhere now, it picks by finish-first (N2). This is the classic best-fit rule for
  fragmentation. It is chosen only if the sim shows big-run waits fall and small-run p90 rises no more than 10%.
- **W3. The cost of promises is set by their moment, not by a late guard.** A late guard (refusing
  only near the moment) cannot keep a promise: a long run admitted just before the guard opens
  crosses the moment. So `Keeps` applies from the moment the promise is made (§15 PM3). Its idle cost
  is bounded instead by the two settings that decide how much it refuses: the eligibility threshold
  (35%), and `within`, which places the moment later and so lets more newcomers end in time.

**Invariants.**
- `INV-W1 idle-has-a-reason`: if a waiter fits the measured room and is not admitted at a pass, its
  wait note carries one of W1's reasons.

**Verified by.**
- Model: the admission models gain the reasons as observed fields, and `idle-has-a-reason` is checked
  in every world.
- Sim: the recorded window, comparing idle core-hours and GB-hours while waiting, per setting. FleetSim
  already reports `IdleGbHours` and `IdleCoreHours`. **pack-vs-spread** (W2 on and off). Pass if big
  waits fall and small p90 does not rise more than 10%.

---

## 13. Prediction and its errors

**Owner:** tman (`History`, `Sizing`). fleet-run reads the prediction from the chosen runner's tman.
It never makes its own, except its 4-core/3 GB default when no runner predicts.

**Now.**
- *Estimators.* Memory: p90 peak × 1.1, the latest peak as a floor (`History.MemHeadroom`). Cores:
  p90 of mean cores. Duration: median and p90. Rest-of-run memory peak per tenth of a run's life
  (`restPeakMb`). CI job holds: p90 peak × 1.25 (`JobHeadroom`). Agent holds (fleet-run
  `agent-holds.py`): the kind's p90 × 1.25 after 12 samples, else 512 MB.
- *Cold start.* key → shape → work → stem (0.28) → pooled → few (2 runs, highest × 1.25) → the
  queue default. `few` answers cores as well, the higher mean × 1.25, unless one of the runs was slowed by its CPU cap for over 20% of its time or its cores
  were not measured: then none, and the default stands (`few-cores.kdl`). fleet-run books them rounded up, 1 to 4, where no `--cores` was given; a prediction's cores are a floor in
  tman's own admission as ever. Replayed over the 7 days to 2 January 2027 on four runners, 453 third runs: 302 core-hours at the default of 4, 241 by this rule, 114 used. A filtered test run learns only from filtered runs (0.28); of its own key, shape or work, runs of unknown focus (filed before 0.28) count until 3 known-filtered ones exist (0.28.1). The replays: the stem level
  serves 129 runs, booked 33 GB-h for 23 used, against 37 before.
- *Sizes from past use* (`sizes "on"` for test/build/lint): 5 memory-clean runs book their highest
  need × 1.25, never above what was asked (0.28).
- *Under-prediction.* `limits` (record, or enforce) ends a run past a multiple of its booking and
  books the next one higher. Measured admission counts a warm run's growth.
- *Over-prediction.* Measured admission admits beside it. Sizes cut it.
- *Feedback faults found so far.* (a) The change factor scaled memory: 55 GB-h booked for work that
  peaked at 25, over 196 runs. Fixed in 0.27. PR #77 also takes it off cores and duration: used÷booked
  cores p90 went from 1.78 to 1.14 over 566 factored runs. (b) FleetSim charged long-lived holds their
  lifetime peak. It judged the busiest runner 1.54× as full as measured admission did, and played
  340 h waited against 150 recorded. `holdpeak` 0.4 plays 174 against 150 (PR #78). (c) The
  12-core CPU-bound runner plays 38 h against 65 recorded at every setting: the sim has no outside CPU
  load. PR #79 records busy cores so this can be fitted.
- `tman predict --errors` reports use ÷ prediction by source. The state review flags under-predict
  (> 15% outgrew, or p90 ratio > 1.2) and over-predict (median ratio < 0.35).

**Falls short.**
1. *Durations are biased early where it matters.* Start estimates were a median 5 to 6 min early
   (1,893 waits). Every projection that lets a passer through relies on durations, so an early bias
   spends the drainer's time. Today nothing measures that bias per pass.
2. *Feedback loops are unguarded.* Capping a run lowers its observed cores. Sizes cut a booking, and
   the next run is measured under the cut. The capped run is handled (a capped run that used its whole
   grant is read at its prediction), but there is no general rule.
3. *The sim is not fitted on CPU-bound machines*, so any rule whose effect is on cores is unverified
   there.
4. *Young runs are charged their whole predicted peak as memory still to come.* A live reading on the
   32-core runner (taken during this review) had 18 waiters and measured free memory of −0.86 GB while the kernel
   reported 11 GB available. Of the 7.5 GB "to come", 4.2 GB was two young test runs charged their
   full predicted peak (they had used 0.47 and 2.0 GB), 1.6 GB fresh agent holds, 1 GB CI, 0.7 GB new
   containers. The rest-of-run curve has no error band for a run in its first tenths, so the charge is
   the worst case for every young run at once.
5. *Memory safety has three stacked reserves with no single owner:* the budget (90% of memory), the
   measured margin (10% of the budget) and the host's earlyoom. Each was set for its own reason; their
   sum is not designed.

**Policy.**
- **E1. Errors are bounded where they land.** A duration error moves a drainer's `T_pre` but cannot
  add runs ahead of it after its cutoff (§3). A memory error is caught by the floor and, as a
  best-effort mitigation, by the shedding rule (§7).
- **E2. Censored data raises, never lowers.** A run that hit a quota, a limit, a cap or a cut counts as
  "at least this much" for that resource. It may raise a prediction and never lower one. This
  generalises the capped-run rule and the earlier proposal's clean-run rule.
- **E3. Calibrate the sim before trusting it for a rule, and judge it on held-out weeks.** A sim
  result is evidence only on machines whose played results match the record, per cohort (CI, big,
  short, small), on three figures: total hours waited within 20%, p90 wait within 25%, and the longest
  wait within 50%. Fitted settings (`holdpeak`, outside load) are fitted on one window and judged on a
  later, disjoint one of at least a full week. Today: the 32-core runner matches on total hours (174
  against 150 on the fitting window, and 70 against 59 on a second, later window: a first holdout
  check, still shorter than a week). The
  12-core runner does not match at all (it plays 38 h against 65 recorded, at every setting, since the
  sim has no outside CPU load), until busy cores are recorded (PR #79). Rules that act mainly on cores
  wait for that. Every pass criterion below is reported over 16 shaken plays with the spread
  (min–max) of the plays, and a waiting-time criterion passes only if it holds in at least 15 of 16. A safety
  criterion (no booking over budget, no run lost, no double start, every test reported once) must hold
  in all 16. Criteria are on *deltas between settings played on the same shaken loads* (paired plays),
  not on absolute figures: a calibration error that is the same under both settings cancels in the
  delta. A delta smaller than the spread between paired plays is reported as "no difference", never as
  a pass.
- **E4. Track the projection error the line uses.** Each admission logs the passer's projected end
  and each drainer's projected start, and each end logs the real time. `tman predict --errors` gains
  `--projection`, which reports the bias of the ends that backfill relied on. This ships *before* the
  cutoff (§6 H4 sets the slip budget from it).
- **E5. Bound the young-run charge.** For a run in its first three tenths, memory to come is the p90,
  over past runs of its key, of *each run's own* growth from that tenth to its peak (peak − use at that
  tenth, computed per run before taking the quantile, since quantiles do not subtract). That growth
  *is* the to-come figure (current use is already counted as in use), never below the run's growth
  over the last minute, as far as the floor carries it (`Measured.GrowthMb`). Each run's charge then reflects
  how far through its curve it is. Logged with E4 (predicted to-come against what came), and gated on
  the peaks-together scenario.
- **E5a. A run with no prediction is charged what it has shown.** E5 needs a curve, and a run that joined
  with no prediction has none: every first run of anything, and every run whose name is unique to it
  (`qgrouprepos-4`). Such a run was charged its booking less its use for its whole life. On the 32-core
  runner (2026-12-21 01:46Z) two of them, booked 3 GB each and using about 200 MB, held 5 GB of the
  queue's room, and 22 runs waited with measured free at −4.0 GB. The rule must not depend on callers
  booking well, so: once such a run has run `young-charge-after` (N), its memory to come is
  `min(booking, k × the most it has needed so far) − use`, never below its growth over the last minute (`Measured.GrowthMb`);
  before N, its booking less its use, as now. A run with a prediction keeps E5's charge.

  *N and k, from recorded need curves* (each history entry's need per tenth of its life, `memNeedCurve`,
  with its duration; the peak seen by N counts only tenths wholly past by N, so it errs low). Of the runs
  still going at N, the share whose final peak outgrew k × the peak seen by N:

  | runner | N | k = 2.0 | k = 2.5 | k = 3.0 |
  |---|---|---|---|---|
  | 32-core (1705 runs with a curve) | 3 min | 9.0% (29 of 322) | 3.4% | 1.2% |
  | 32-core | 5 min | 7.9% (18 of 228) | **0.9% (2 of 228)** | 0.4% |
  | 12-core (148 runs) | 3 min | 17.0% (9 of 53) | 9.4% | 5.7% |
  | 12-core | 5 min | 9.5% (4 of 42) | **0% (0 of 42)** | 0% |

  **N = 5 min, k = 2.5.** At 3 minutes the 12-core runner's runs are still climbing (p90 ratio 2.18);
  at 5 the misses are under 1% on both, and a run shorter than 5 minutes (86% of the 32-core runner's
  runs with a curve) ends before the rule could act, so nothing is lost by waiting for it. The two
  figures are settings (`young-charge-after`, `young-charge-k`); turning the rule off (`young-charge
  "off"`) restores the booking charge. A miss is bounded where it lands: the run grows past what was
  charged, the floor and the shedding of §7 act, and E4's log records the to-come it outgrew.

  Model: `tests/Statewalk/models/young-charge.kdl` (`fresh-charged-its-booking`,
  `a-prediction-is-charged-by-its-curve`, `never-over-its-booking`,
  `nested-and-unsampled-keep-their-booking`), each failing in its unprotected variant
  (`young-charge-unprotected.sh`). The first version's model had one kind of run, so it could not tell a
  nested or unsampled run from a plain one, and the review that found the under-charge found it in the
  code: a rule that reads a figure some runs do not have (`MemNeedMb` with no sampler) needs each kind of
  run that lacks it as a state in the model, or the model proves the rule only for the runs that have it. Replay: `tman-replay queue-now` on the moment above. Ships
  in 0.28.2, ahead of the rest of step 3, because it is the case that needs no history to fix.

  "No prediction" means no memory prediction: a prediction with no memory figure and no curve is charged
  this way too. A nested run keeps its booking (it is its parent's work, as the floor reads it), and so
  does a run with no sampler (`samples "off"`), which has no peak so far, only its use now. `observe`
  logs what it would have charged and charges the booking; every run it served logs a `young-charge`
  line at its end (`needAtChargeMb`, `k`, `chargedMb`, `finalNeedMb`, `outgrown`) while measured
  admission is not off, which is how the 0.9% is checked live.
- **E6. One owner per memory reserve.** The budget is the host's share for tman (set by the machine's
  setup); the measured margin is tman's allowance for prediction error (tuned only by the state
  review, A2); earlyoom is the host's last resort and is set below the floor, so it fires only after
  tman's floor and shedding have acted. Tuning one never compensates for another; the review reports
  all three together.

  *The margin's rule (decided 2026-12-21).* The margin goes from 0.10 to 0.05 of the budget, and the
  budget stays at 90% of physical memory. Its owner is tman's measured admission (`Measured.Margin`),
  and nothing else changes to make up for it. Evidence, from the calibrated sim (holdpeak 0.4, 16
  shaken plays, the week to 12-20 at 1x): every cohort waits less than under 0.28 (small 64 → 59 h,
  big 47 → 40 h, CI 11.5 → 10.4 h, short p90 3.1 → 2.4 min), and the longest big wait is the best
  of the variants played (57 min, against 61 for 0.28, 63 for a 95% budget and 71 for both). Freeing
  both reserves admitted more small work and delayed big starts, so only the margin moves. The cost
  is time near the floor: hours with summed peaks over 90% of physical rise from 0.4 to 0.5 a week
  (1.8 to 1.9 at 1.5x). The sim has no OOM-kill model, so that is exposure, not kills.

  *When it goes live.* With step 4, not before. Shedding runs in record mode first, and for that
  period the would-shed check is also evaluated as if the margin were 0.05, beside the live 0.10
  (`measured.jsonl` `would-shed` events, tagged with the margin). Go if, over at least one full week
  on each machine where measured admission is on, the 0.05 check would have shed at most once per
  machine-week and earlyoom fired no more often than at 0.10. Otherwise no-go: the margin stays at
  0.10 and the figures go to the state review. Rollback after going live: back to 0.10, one setting.

**Invariants.**
- `INV-E1 censored-raises`: a history entry flagged censored never lowers the prediction of its
  resource (`sizes.kdl` `no-cut-before-the-clean-runs-at-the-asked-figure`, extended).

**Verified by.**
- Model: `sizes.kdl` with a Censored state for runs ended by a limit or held by a cap.
- Replay: `tman-replay predict`, by source. Pass if no source's memory p90 use÷prediction exceeds 1.0,
  and the share of runs that outgrew their prediction stays ≤ 5%. Sim calibration as in E3, reported
  with every sim result.

---

## 14. Observability and control

**Owner:** the core computes every reason and ETA: tman per machine, fleet-run for the fleet. The
daemon and `bctl fleet top` display them and offer the user's controls. Nothing is re-derived in a UI
(the outcome vocabulary rule, 2026-12-17).

**Now.**
- *Per waiter:* the wait note (position, the budget judged by, the reservation it is behind, the
  guard's reason, the other queue's slot, the capped figure), `predictedStartAt` (bookings),
  `expectedStartAt` (measured room, p90 ends), `waitingForOutside`, `measuredSince`, `priority`,
  `startNowAt`/`startNowBy`.
- *The daemon* maps them to five reasons (`FleetAggregator.WaitReasonOf`: holds the machine alone,
  memory full, cores full, no free slots, behind earlier runs) and a bottleneck verdict
  (`BottleneckOf`: false when tman says it fits by measure). A wait over 15 min is `stalled`.
- *Controls:* `tman start-now` and `tman prio` (anyone with ssh). In the daemon an agent may start or
  move only its own run, and only **lower** its own project (`FleetQueueControl`). The window may do
  anything.
- *Alerts:* the state review (checks every 15 min, an Opus review every 3 h), fleet.py's waits
  (15 min, severe at 45), oom-risk, slowed, no-answer. fleet-summary's fault rates (35% over 2 h, 20%
  over 24 h). The daemon's over-use rule messages the launching agent first, and the user after 5 min
  or on oom-risk.

**Falls short.**
1. Two ETAs per waiter (`predictedStartAt`, `expectedStartAt`) and a third in the daemon
   (`FleetEstimates`, from p90 walls). A user cannot tell which one the line will honour (§6).
2. The reasons are lossy. "Behind earlier runs" covers a drain, a reservation, a promise guard and
   plain order. These have different fixes.
3. Precedence controls are not tied to the user in tman or fleet-run, only in the daemon.
4. There are no per-class SLOs, so "waited 15 min" means the same for a 30-s test as for a
   40-min suite.

**Policy.**
- **O1. One reason vocabulary, decided by tman.** Every waiter has one primary reason and may list
  others. The primary is the first that holds, in A6's precedence order:
  `guard <pressure|floor>`, `maintenance`, `slots <queue>`, `exclusive <id>`, `peer-busy`, `memory`,
  `cores`, `user-reserve`, `hold <id>`, `outside-load`, `draining-for <id>` (with its cutoff and any
  `hung` run in its way), `cutoff-passed`,
  `reservation <id>`, `promise <id>`, `behind-line`, `ci-waiting`, `fits-next-pass`. The daemon shows
  it as written and never re-derives it.
- **O2. One ETA, labelled a projection.** `expectedStartAt` is the drainer's projected start of §1.6
  (the earlier of booked and measured, since admission accepts either), with
  `expectedStartInSeconds`. It is what passes are judged against; it is not a promise, and it moves
  when ends move. Only a promised run has a moment (§15). `predictedStartAt` stays for one release as a
  deprecated alias. The daemon stops making its own estimate.
- **O3. SLOs per class** (§3 S4's table) are the alert thresholds. One rule replaces the generic 15/45
  min: alert when a class's wait passes its alarm figure while the reason is not `guard` (a struggling
  machine alerts on its own), or when a class's p90 over the last hour passes 2× its target. This is the
  user's rule: "overcommit is expected; step in on waits, sustained slowdown, or a severe spike".
  - *Waits:* per class, as above.
  - *Sustained slowdown:* the pressure guard closed for more than 10 min in an hour, or the
    state review's `slowed` for more than 7 min.
  - *Severe spike:* oom-risk (under 10% memory available), or a memory shed (§7).
  - *Not alerts:* bookings over budget, a run over its booking with nobody waiting, a full queue
    with every waiter inside its SLO.
- **O4. Overrides belong to the user; identity is a trust boundary.** `start-now`, positive `prio` and
  `--waited-seconds` change the line, so tman needs to know who asked. An agent may ask for its own run's `start-now` within S6; past a
  protected waiter it is the user's alone.
  - *Mechanism* (built: the window's grant, as `tman start-now <id> --grant -`; the rest is the design): tman takes these only as `tman ctl <verb>` over the same ssh connection fleet-run and
    the daemon already use, with the token on stdin (never on the command line, which `ps` shows). fleet-run presents a token tman minted for it (`tman token issue --for fleet-run`, stored
    0600 in its config); the window presents one it signs for a single request (next point). fleet-run's token permits `--waited-seconds` and moves, never positive
    priority. A plain ssh caller with no token may lower its own run and nothing else. An agent's `start-now`
    needs no token and is bounded by S6; only the window's token starts a run past a protected waiter.
  - *For the window, a file is not enough.* Agents run under the user's uid on the hub and the runners, so a stored token there proves
    nothing about the window. The window signs instead: its private key stays on the user's own computer, in the system's credential
    store, and signs one request on the user's click (verb, run id, machine, a random number, an expiry of a minute). tman holds the
    public key, checks the signature against the run it would start, and takes each signature once. It arrives on stdin, and neither it
    nor the key is ever printed, logged or put in a record: those say `by: window` and nothing more. A caller that says `window`, `user`
    or a user name without a valid signature is an ordinary caller.
  - *Limits, stated:* a process of the same uid could replace the public key on a runner, or ask the credential store on the user's
    own computer; and anyone with the same uid on the runner can read fleet-run's token file. The threat closed is
    an agent naming a precedence it was not given through its own tools, not a hostile user.
  - *The grant:* `<payload>.<signature>`, both base64url. The payload is JSON: `verb`, `run` (the full id), `host` (`host.name` of `tman queue
    --json`), `exp` (unix seconds, at most a minute ahead) and `nonce`. The signature is ECDSA P-256 with SHA-256 over
    `tman-window-grant-v1` and a newline, then the payload. The public keys are in `window-keys` in the store, which nobody but its owner may
    write. An older tman that rewrites the record drops the proof, and the request is then an ordinary one.
  - *Until shipped for `prio`:* tman records `by` (the caller's claim) on both, and the state review logs any
    positive priority not from the window as a finding.
- **O5. The launching agent hears first** (the over-use rule, kept). The user hears when the agent
  cannot resolve it, or for an SLO breach that no agent owns.

**Invariants.**
- `INV-O1 one-reason`: every waiter in `tman queue --json` has exactly one primary reason, and it is
  consistent with the pass (a waiter whose reason is `fits-next-pass` is admitted at the next pass,
  unless a newer event changed the room).
- `INV-O2 user-overrides`: no `start-now` past a protected waiter (S6), and no positive `prio`, takes effect without the window's token.

**Verified by.**
- Model: the admission models observe the reason. statewalk compares it with the oracle (`Arbiter`)
  at every step.
- Sim: the sim emits the reason for every second of every wait. The recorded window's breakdown of
  waited hours by reason is the report the maintainer reads first. **alert-replay**: O3's thresholds
  played over the held-out week and 1.5× load. Pass if the alerts fired are no more than 3 a day at 1×,
  and every severe wait (> 45 min) in the record fires one.
- Test: an injectable clock (`TMAN_CLOCK=<file>`, read by tman's time source in test builds only) so
  `statewalk run` can drive `S0`, `B`, the cutoff, a promise's moment and the grace against the real
  tman. Without it the timer rules are checked only in the model.

---

## 15. Promises (0.29 guaranteed starts)

**Owner:** tman, per machine: it makes, keeps and reports promises. fleet-run chooses the machine, and
does not move a promised run once its machine has promised it. The user's settings and a project's
declaration decide who is eligible.

**The decision** (the user, 2026-12-20): "big jobs also need a guarantee run by setup and priority, so
no jobs that will interfere with that time will run". Refined the same day: a strict check for jobs over
35% of a machine plus projects that declare it; jobs of 20 to 35% go through the front of the line;
both limits are settings.

**Now** (the FleetSim branch, not yet in tman):
- `Promises.Keeps(c, promised, standing, room, now)`: a newcomer c may start only if, for every promise p
  with a moment `By`, either c's p90 ends before p's moment, or p still fits at its moment beside what
  is predicted to stand then. Earlier promises stand in front of later ones. Standing runs end at their
  predicted end; holds and runs past their history (End = null) stand for ever.
- `Promises.Earliest`: the first moment a claim fits beside what is predicted to stand.
- FleetSim settings: `big` (the share that earns a promise), `within` (the moment = join + 20 min),
  `lead` (front of the line this long before the moment), `guard`, `ciowed` (CI owed a start after N
  min), `both` (promises beside the line's rules).
- Played results (early FleetSim runs of 2026-12-20, the recorded window, 8 shaken plays, before the hold calibration of PR #78,
  so the absolute hours are high; the deltas are the point):

  | Setting | small h | big h | promises kept | idle GB-h | CI h |
  |---|---|---|---|---|---|
  | no promises | 28.1 | 12.3 | — | 193 | 3.7 |
  | big = 0.2, within 30 min | 42.8 | 14.7 | 490/491 | 393 | 13.7 |
  | big = 0.2, within 30, CI owed after 5 min | 54.1 | 15.1 | 478/486 | 431 | 10.7 |
  | big = 2 (none eligible), CI owed after 5 | 52.2 | 15.9 | — | 420 | 9.0 |

  Promises are kept, but a guard held from the moment the promise is made idles the machine and costs
  every other class (W3). "CI owed" costs everyone and breaks promises.

**Falls short.**
1. *A promise that cannot be projected freezes the machine.* `Keeps` returns false for every newcomer
   when `Earliest(p)` is null, which happens whenever a hold or an unprojected run stands in p's way
   for ever. This is the old unprojectable-head freeze (§3), reintroduced for a whole machine.
2. *The guard's cost is high in the early plays* (the table above). Those plays used `within` 30 and
   an uncalibrated hold charge, so the cost must be measured again before it decides anything.
3. *The bypasses are unaccounted.* `start-now`, the light lane and a hold of running work can each cross
   a promise. Nothing records which one broke it.
4. *Nothing says what a missed promise means:* who is told, whether it is made again, and how it counts.
5. *Promises can crowd.* Several promises on one machine, each 35% or more, cannot all be kept within
   20 min. Each is made beside the earlier ones, so later moments move out, but the sim has not played
   more than one at a time.

**Policy.**
- **PM1. Eligibility.** A run is promised when its *prediction from its own history* (key, shape
  or work level, not the submitter's `--cores`/`--mem` ask) books ≥ 35% of the machine's cores or memory, or its
  project declares `promise true`. A cold run, with no history of its own, is not promised, so inflating
  a first ask earns nothing. Runs of 20 to 35% get the front of the line (a 20-min head start, counted in
  INV-S4's spread), on the same history rule. Both thresholds are settings. A CI run can be promised;
  its cohort for reports stays CI (§1.3). Before its moment a promised run waits in line like any other:
  it starts early if it fits, and it drains from `B`.
  - *First step, built and off* (`promise-share`, `Admission.ReservesBySize`): such a run gets the reservation `--reserve` gives, from the
    moment it joins. That is a drain and not yet a moment: PM2 to PM8 do not apply, one run per queue has it, it lapses after 30 min, and it is made
    whether or not a start can be projected. S6 protects its holder. The share is of the queue's budget, the front of the line for 20 to
    35% is not built, and nothing turns it on before the replay shows what the other runs pay. One share does not fit all machines: over
    22 to 24 December 0.33 promises 135 of 3,371 runs on the largest, all by memory, and about a third of the runs on the smaller ones, by cores.
  - *What the replay says of it: leave it off.* Simulated, the work of 22 to 24 December on four machines, about 296 runs above a third of their
    home machine; hours waited in all against the same growth rule without the promise, ± the standard error over six shaken works. With
    today's growth rule the promised runs do not gain and the others wait longer: at 0.33 promised +3.4 ± 1.9, others +22.9 ± 16.1; at 0.5
    promised +7.7 ± 2.8, others +50.4 ± 24.3. With the growth rule as built (overlap 0.5, apart, keep whole) 0.33 shows nothing (+0.8 ± 5.1,
    others -1.2 ± 19.1), and at 0.5 the promised runs gain nothing (-1.5 ± 4.5) while the others wait less (-31.3 ± 4.2). That last figure is one of many
    comparisons and 0.33 does not show it, so nothing is built on it. The 32-core machine had only 7 such runs: this says little about it.
  - *Nor does it make up for the limit on `start-now` (S6).* Simulated, 24 to 25 December on four machines, every tenth job asked for with
    `start-now` (about 118 runs); hours waited in all against neither rule, ± the standard error over eight shaken works. The promise alone (0.33):
    asked-for runs +0.6 ± 0.7, others -2.0 ± 7.2. The limit alone: asked-for runs +21.7 ± 1.6 (26.6 to 48.2 h, median 7 to 24 min), others
    -12.8 ± 9.8. Both: asked-for runs +23.3 ± 0.9, others -2.8 ± 6.8. So the limit costs the asked-for runs what it is meant to cost them, and what
    it gives the others is hardly more than the error. One stretch of days, with batches and holidays, and the simulator does not match the
    recorded waits of most groups of runs: read the differences, not the hours.
  - *Several in turn* (`reservers-in-turn.kdl`). A reservation changes what a later run may do only while its holder is younger than `B`:
    from `B` on it drains anyway. A run waits only behind reservers that joined before it, and their clocks run side by side, so however many there
    are, their reservations add at most `B` to its wait (and the head start of a higher priority). An exclusive run was the exception: it
    waited for each holder's own 30 min. Behind a reservation made for size it now waits for the starvation bound at most.
- **PM2. The moment: the next feasible interval, beside every commitment.** Each outstanding promise p
  occupies its booked cores, memory and slots over the interval `[By_p, By_p + p90_p]`; each drainer
  older than the new run occupies its booking from its projected start for its p90. On join, tman finds
  the first t ≥ join + `within` (within = 20 min) at which the new claim fits, for its whole p90
  duration, beside the standing runs (to their p90 ends) and every such interval, evaluated on booked
  figures (§1.6). `By = t`, unless t is later than join + 3 × `within` (60 min), in which case no promise is made
  and the run waits as an ordinary one (reason `promise: no-room-within-60m`). Because the scan starts at join + `within` and checks the whole interval, a
  gap that closes later is skipped correctly, and because older drainers are in the scan, a promise
  never takes a drainer's projected start. The moment is stored in the machine's clock, with
  `promisedInSeconds` on the wire (N5).
- **PM3. `Keeps` decides every admission from the moment the promise is made.** A newcomer is
  admitted only if the joint schedule of all outstanding promises (every interval together, not each
  promise alone) still fits beside it; that is, for *every* outstanding promise, its p90 end is before that promise's moment or the
  promised run still fits over its interval beside it (a newcomer with no duration history counts as
  never ending). That keeps every outstanding promise feasible on the projections after every
  admission. Refusal happens only for a newcomer that would cross a moment *and* take the room. There is
  no late-guard window: a late guard lets a long run admitted just before it opens cross the moment.
  Its cost is managed by PM1's threshold and `within` (W3), and measured.
- **PM3a. The one total order of commitments** (§3 S2) decides between a promise and a drainer:
  earlier commitment time wins, then run id, at every pass. `Keeps` applies only to runs later in that
  list or with no commitment. Neither can wait for the other, so there is no deadlock.
- **PM4. An unprojectable promise is never made.** Promises use booked figures only (§1.6). That is
  the conservative side, accepted: where bookings far exceed use (the runners with measured admission
  on), fewer promises will be made than the room would allow. Revisit after measured admission has
  data on how often a promise made on measured figures would have been missed (tracked in §19). If no
  interval fits on bookings within PM2's 60 min (for example because holds book the room), no promise
  is made, or an outstanding one is withdrawn with the cause `infeasible`; the run is an ordinary
  waiter, where S3's measured-room projection may still start it early. Nothing is ever refused for a
  promise that does not exist, so no promise can freeze a machine.
- **PM5. Declaring promises buys a moment, not the line.** A declared project's runs get feasibility
  checks (PM3), which do refuse others' crossing runs, and that is a real precedence. It is bounded:
  promises are made behind older drainers (PM2), so they cannot starve a waiter already past `B`; at most
  `promises-per-machine` (default 3) may be outstanding on a machine, after which a new eligible run waits
  as an ordinary one; and the declaring project still pays the fair-share penalty (F2).
- **PM6. The bypasses, in order of precedence:** a hold of running work is always admitted (the load is
  already there); the user's `start-now` is honoured; a light run passes only if its p90 (≤ 30 s) ends
  before every moment. An agent's `start-now` that would delay a promised run is refused where the machine has the window's key (S6), so there none crosses a promise. Any bypass that does cross one
  is recorded as the cause when the promise is missed.
- **PM7. A missed promise** is a promised run that has not started by `By + grace` (grace = 2 min, one
  pass interval and a little more):
  - Recorded on the run: `promise {by, startedAt, lateSeconds, cause}`. The cause is one of
    `overran` (an admitted run passed its projected end), `held-running`, `user-start-now`, `guard`
    (pressure or floor), `peer-busy`, `maintenance`, `infeasible`, `yielded-to-older` (PM3a), or `moved`.
  - Made again once: a new moment by PM2's scan with *all* outstanding promises standing, earlier or
    later-made, so the re-promise moves none of them. A second miss is not followed by a third promise;
    the run stays a drainer whose cutoff is already past.
  - Reported: the state review counts misses by cause. Alerts: a miss later than 15 min, or 2 misses
    on one machine in an hour. A single short miss is a finding, not an alert (P6).
  - Not a failure of the run. Its outcome is its own (the vocabulary rule).
- **PM8. Placement.** fleet-run sends a promised run to the machine with the earliest promised moment
  (PM2 from each probe). Once a machine has promised a run, fleet-run does not move it unless the
  promise is withdrawn or missed. A move cancels the promise (cause `moved`).

**How promises interact with the other concerns.**

| § | Concern | Interaction | Rule |
|---|---|---|---|
| 3 | Starvation | a promise is a strong drain; it must not starve others | it refuses only crossing runs that take its room (PM3); a promised run that loses its promise is a drainer with a cutoff |
| 4 | Fairness | declared projects could crowd the machine | fair-share penalty still applies (PM5); later promises move out (PM2) |
| 5 | Inversion | a promise behind a never-ending hold | S3/PM4: projected beside holds if the memory fits, else withdrawn |
| 6 | HOL / backfill | the promise check is conservative backfill for promised runs | `Keeps` for promises; per-pass rules and cutoffs for drainers |
| 7 | Admission | promised claims and standing runs use predictions | capped runs stand to their stretched end; measured room may admit past bookings but never past `Keeps` |
| 8 | Deadlock | a promise holds nothing | none needed |
| 9 | Gang | a cross-machine gang is promises at one moment | G3 |
| 10 | Preemption | a promise never preempts | a maintenance drain moves or misses it (R4) |
| 11 | Distributed | a promise is local; placement reads it | PM8; moment in the machine's clock, seconds on the wire |
| 12 | Utilisation | the check idles capacity | PM1's threshold and `within` bound it; measured in the sim |
| 13 | Prediction | p90 ends decide every pass | an overrun is a miss with cause `overran`; feeds the projection-error report (E4) |
| 14 | Observability | the user sees the moment and misses | reason `promise <id>`; `promisedAt`/`promisedInSeconds` per waiter |

**Invariants.**
- `INV-P1 kept-or-caused`: every promised run starts by `By + grace`, or carries a miss cause from PM7.
- `INV-P2 no-freeze`: while a promise exists, a newcomer that ends before the moment, or fits beside it
  at the moment, is never refused on the promise's account. A promise with no projected start is
  withdrawn, never left to refuse everything.
- `INV-P3 feasible-preserved`: after every admission other than a recorded bypass, every outstanding
  promise is still projected to fit at its moment.
- `INV-P4 agents-do-not-cross`: no admission by an agent's `start-now` crosses a promise.
- `INV-P5 older-commitment-first`: no drainer that began draining before a promise was made is ever
  refused on that promise's account, and no promised run at its moment is held behind a waiter with a
  younger or no commitment.

**Verified by.**
- Model: a new `promise.kdl` with a promised run (Waiting, Guarded, Started, Missed), a standing
  finite run (Runs, Overran, Ended), a hold, a passer (Short, Long, Light) and the user's start-now.
  Invariants `kept-or-caused`, `no-freeze`, `feasible-preserved`, `agents-do-not-cross`, with two promises outstanding. The admission oracle
  (`admission.py`) gains the promise check.
- Sim (FleetSim, calibrated as in E3): the recorded window and 1.5× load, `big = 0.35`, with `within` at 20, 30 and 45 min. Pass if promises are kept ≥ 99% and, at some `within` ≤ 45 min,
  small-run hours rise no more than 15% against no promises and idle GB-hours no more than 25%. If no
  `within` passes, promises ship for declared projects only. **promise-behind-hold**:
  pass if the machine keeps admitting passers that end in time. **two-promises**: two 40% runs joining
  a minute apart, and a 30-min newcomer arriving between them. Pass if the second moment is set beside
  the first, the newcomer is refused if it would cross either, and both are kept.

---

## 16. Gaps, ranked by harm

Harm is judged by what the user loses: hours waited, work killed, or the fleet's word broken. Each gap
has the smallest change that closes it.

Ranks are by harm. Rows 21–24 were found in review, and rows 25–26 on beagle-ab (2026-12-21); they
are ranked by the harm noted in each row, not by their number. "Quick" marks a gap closed by one change with no dependency, which ships at once
whatever its rank (§17 explains where the order of work departs from the ranking).

| # | Gap | Harm | Smallest change | Owner | Quick |
|---|---|---|---|---|---|
| 1 | (Built, record only: §17.1) No backfill cutoff: the set of runs that can delay a drainer is never closed | big runs wait 61 to 137 min in replays (longest), unbounded in principle; blocks 0.29 | **Cutoff** (S2): stamp `P0` and `C` when a waiter drains; ends-first passes only before `C` and ending by `C`; fits-beside passes stay. Slip budget from E4 data | tman | |
| 2 | (Built, comes with 1) A head (or a 0.29 promise) unprojectable behind a hold refuses every passer | idle machine while runs wait; with promises, the whole machine | **Project the starvation rule within the measured room** (S3/PM4); withdraw an infeasible promise | tman | |
| 3 | The user's window terminal waits behind the 5 agent slots on main | recorded: a user terminal waited 5 h 23 min | merge `fix/user-spawns-start-at-once` | daemon | yes, in progress |
| 4 | CI holds re-booked `--running` past the budget after 300 s | uncounted overcommit (22 cores booked on 6); memory risk | remove the re-book; the job waits, then fails `no-room` at its budget (I2a) | fleet-run | yes, in progress |
| 5 | No memory victim policy | the kernel ends the biggest run, usually the one with the most work done | A3: record mode for two weeks, then enforce on one runner | tman | |
| 6 | No durable intent ledger: lost waits on a partition, double starts on retry, nothing to resume after a client crash | a run silently not done, or done twice | N3/N6: ledger before submit, attempt id in the admitting record write, reconcile with the assigned runner first | fleet-run, tman | |
| 7 | Finish-first herds placers and favours a black hole; the move check ignores the target | the 31 of 108 hours it saves can be lost; flapping | N2 (score with `lasts_on`, own sends, target ETA; moves correct herds) and N9 | fleet-run | |
| 8 | A lapsed reservation never drains again | a big run that asked for priority waits behind a plain one | S1: drop the lapse exclusion in `Drains` | tman | yes, in progress |
| 9 | Precedence is self-service: `prio 9` for anyone, `keep_place` raises every mover to 9, no caller identity | priority stops meaning anything; aging counted twice | retire `keep_place` (needs N4); caller tokens (O4). Its cheapest form, any `TMAN_RUN_ID` nesting past queue, booking and ceiling, is closed by I1a | tman, fleet-run | |
| 10 | A nested run may wait for a slot its parent lacks | two parents can deadlock on two slots | D5: refuse at once, `nested-needs-slot`, when the parent holds a slot | tman | yes, in progress |
| 11 | No fair share between projects | one project's flood takes a runner | F1/F2: decayed dominant-resource penalty, 0 to 15 min | tman | |
| 12 | A hold's own work queues behind it unless labels match | work waits up to 5 min behind its own booking, double booked | I1: export the hold's `TMAN_RUN_ID` from the CI hook (the real hold id, not `ci-<runner>`) and the daemon's agent holds; I1a: tman nests only under a live parent that books cost, and a slots-only hold's work books its own cores and memory | fleet-run, daemon, tman | yes, in progress |
| 13 | Three ETAs and lossy wait reasons | the user cannot tell why a run waits or when it may start | O1/O2 | tman, daemon | |
| 14 | No maintenance drain | runs lost when a runner is taken down | R4 | tman, fleet-run | |
| 15 | Absolute times compared across machines | a skewed clock misplaces runs | N5 | tman | yes, in progress |
| 16 | Exclusive runs without a time limit; capped runs that block others stay capped | one run holds a queue indefinitely, or slowly | I3 and I5 | tman | |
| 17 | A lease holder that then queues, and retries with no cap | a machine idle behind its own holder; livelock | D2 bounded with release; D6 caps; model in `gang.kdl` | daemon, all | |
| 18 | Placement spreads small runs, fragmenting big holes | big runs wait for holes that exist only in sum | W2, after a sim shows it helps | fleet-run | |
| 19 | Projection bias unmeasured; sim calibrated on aggregate hours with no held-out week | rules judged on evidence that may not hold per class | E3 per-cohort calibration with a holdout; E4 | tman | |
| 20 | No submit backpressure | one agent can queue hundreds of runs across the fleet | F3: client-side wait above 16 per repository | fleet-run | |
| 21 | Young runs are charged their whole predicted peak as memory to come | live: measured free −0.86 GB while the kernel reported 11 GB available, 18 runs waiting (harm between gaps 4 and 5) | E5: charge the quantile of per-run growth from the same tenth | tman | |
| 21a | A young run with no prediction is charged its whole booking as memory to come, for its whole life | live: two runs booked 3 GB each, used 200 MB, held 5 GB of room while 22 waited (2026-12-21) | E5a: after 5 min, min(booking, 2.5 × its peak so far) | tman | 0.28.2 |
| 22 | A hold whose remote owner died books memory for ever | leaked bookings; `INV-D3` cannot hold | D7: owner lease plus local evidence the work is gone | tman | |
| 23 | `--also-queue` runs can starve on alternating free resources; `exclusive` is only a 5-min preference | a slot user waits indefinitely; an exclusive E2E shares the machine | S2b, S2c | tman | |
| 24 | A promise and a drainer can each wait for the other | deadlock at the moment | PM3a: older commitment first | tman | |
| 25 | CI holds admitted against the whole host while their jobs run in a slice with a smaller `MemoryMax` | the slice's kernel ends a job tman admitted; 2.4% of CI holds book over 16 GB | a class with a memory ceiling (§6.1, C1–C9), with a `tman.d` drop-in for the CI hooks to own | tman, dev-setup | yes, closed by the class ceiling |
| 26 | WSL VM overhead is charged to the WSL surface as Windows outside load | beagle-ab: `vmmemWSL` and `wslhost` time beyond the guest's own measured cores, about 1.6 + 1.9 cores, counts as Windows outside load against the WSL surface, which shrinks the WSL budget for the WSL surface's own work (harm between gaps 18 and 19) | **proposed:** attribute the overhead to the guest surface's runs as a factor on their measured cores, not to the peer's outside load | tman | |
| 27 | §15 promise eligibility reads history cores that CI holds do not have | a CI hold's history has cores 0 until its hook reports usage (`tman release --cpu-seconds --peak-mem`), so a promise would be judged on no cores (0.29; harm with gap 2) | where history has no cores, fall back to the booking | tman | 0.29 |
| 28 | Without the machine account (`observe`, `off`) no room is kept over both surfaces | WSL CI jobs one after another can hold a large Windows run for as long as they come: beagle-ab2 2026-12-23, a run of 4 cores waited 6 min beside WSL work until its caller ended (it was not proven unbounded there) | `machine-memory "on"` keeps the room (bound B, §7 A7); switching a machine on is the user's decision | tman config | |

---

## 17. The changes in flight, judged against this design

| Change | Fits? | Verdict |
|---|---|---|
| **0.28** (PR #76): stem level, focused runs, unknown end = age again, CI hold ends as its job, `expectedStartAt`, sizes past use × 1.25, nested-ask warning | yes. The unknown-end rule is P5; the cold-start levels are §13; the nested warning serves P3 | **Ship**, with its rollback rule (revert the unknown-end commit if CI p90 wait rises > 25%). Add `now`/seconds to the new `expectedStartAt` (N5) before fleet-run depends on it |
| **Change factor off cores and duration** (PR #77) | yes: a feedback fault fixed (§13, E1) | **Ship** |
| **CPU-capped admission** (branch `feat/cpu-capped-admission`, no PR yet) | yes: compress cores (A1); judged by `Admits`; memory in full | **Ship with three changes:** stretch by the run's CPU curve (A4), un-cap blockers first (I5), and default it to `observe` on machines the sim does not match (E3: the 12-core runner plays 38 h against 65 recorded). `on` where measured admission is on |
| **FleetSim** (PR #78) and **busy cores** (PR #79) | yes: the verification infrastructure of §18 and the calibration of E3 | **Ship first.** Every other rule's evidence depends on them |
| **Proposed short-run pass** (a run predicted under N min may pass a drainer) | only as a case of the cutoff (H2) | **Change, then wait** for gap 1. As a standalone per-pass rule it is the "100 × 3 min" starvation the replay notes warn about |
| **0.29 promises** (`Promises.cs`, FleetSim settings) | yes in purpose; three defects | **Change, then ship after gaps 1 and 2 and a held-out calibration:** `Keeps` from the moment of promise across all promises (PM2/PM3; `Keeps` already checks every promise), withdraw rather than freeze when unprojectable (PM4, fixing the `Earliest == null` → false freeze), record miss causes (PM7). Choose `within` from the sim. Do not adopt `ciowed`: it cost everyone and broke promises in the played weeks |
| **finish-first placement** (dev-setup, uncommitted on `feat/finish-first`) | yes: placement proposes (N1), and the replay says it saves 31 of 108 hours | **Change, then ship after the intent ledger:** herd damping and the target's ETA in the move check (N2), seconds not clock times (N5), black-hole demotion (N9). Keep age on a move (N4, from the ledger) in the same change, which retires `keep_place` |
| **User spawns start at once** (BeagleTerm branch) | yes: F5 | **Ship** |
| **testwalk Phase 2** (shared batch queue) | yes, if it follows G1 | **Write it down first**, with `bounded-partial-gang` and `voided-work-moves` as its model invariants |
| **Idle machines take waiting runs** (N10) | yes: each machine keeps its line and its last check, and INV-S2 is the taker's own | **Not built, and no reason to yet:** the replay shows no gain over the moves fleet-run makes today (§17.1). First find out why fewer runs move than its rule allows. If N10 is taken up again it needs the intent ledger (N3) and age on a move (N4) |
| One line for the whole fleet; a head start or an early booking for merge batches; a waiting CI booking that keeps its room; passing a drainer that is itself kept out (#127); a guessed duration for runs without a history | no, or no gain | **Not built.** §17.1 has the numbers and what they do not cover |
| Freezing (earlier proposal) | yes | **Built,** off by default: `take-back "pause"` (§23, rule 2) |
| The cross-side gate (earlier proposal) | not yet | **Wait.** Its open problems stand (§2) |

**Order of work.** Each step ships with its model and sim scenario from §18, and states its rollback.

0. *At once, independent — in progress (started 2026-12-20 by other agents):* merge the user-spawn
   branch (gap 3); remove the CI re-book with I2a (gap 4; safe before S1 because the job fails `no-room`
   only at its own time budget, and the ci-burst scenario then checks CI p90); the lapsed-reserver fix
   (gap 8); the nested-slot refusal (gap 10); export `TMAN_RUN_ID` from holds (gap 12); `now` and
   seconds on the wire (gap 15). Rollback: revert the one change.
1. *Evidence first:* PR #78 and PR #79; FleetSim's additions (§18.3); the E4 projection log; the
   injectable clock; a held-out calibration week. Every later step's evidence depends on these.
2. *Ship 0.28 (PR #76) and PR #77*, with 0.28's own rollback rule (revert the unknown-end commit if CI
   p90 wait rises > 25%).
3. *The cutoff and S3* (gaps 1, 2; the cutoff records only, and acts or is removed on new evidence: §17.1), with `slip-budget` from step 1's data, together with E5's young-run
   charge (gap 21), S2b (gap 23's slot half) and the p90 standing ends. Each is behind its own setting
   (`slip-budget`, `starve-measured`, `young-charge`, `drain-also-queues`, `standing-end "p90"`), and
   turning all five off restores 0.28 exactly.
4. *Memory shedding in record mode* starts here, in parallel (gap 5). Enforcement waits for step 6's
   ledger (its retry needs attempts) and for A3's three record-mode criteria. (Ranked 5th, it ships
   later than its rank because enforcing it without data would kill work on a guess.) Rollback:
   back to record mode. The measured margin's move from 0.10 to 0.05 (E6) is judged in this step's
   record mode and goes live only on E6's go measure; rollback: margin 0.10.
5. *CPU-capped admission* with A4 and I5 (observe on unmatched machines). Rollback: `cpu-cap "off"`.
6. *Caller tokens (O4), the intent ledger, then finish-first* with N2, N4, N5 and N9 (gaps 6, 7, 9).
   Tokens come first because N4's `--waited-seconds` needs fleet-run's token; the ledger before
   finish-first because N4's age travels in it. Rollback: finish-first falls back to today's ranking;
   the ledger and tokens stay (they only add checks).
7. *0.29 promises* with PM1–PM4, PM3a (gap 24) and PM7, after step 3 and the held-out calibration. Rollback:
   `promises "off"` (no promise is made; outstanding ones are withdrawn with a cause).
8. *Then, in this order:* one reason vocabulary and ETA (gap 13, since every later alert reads it);
   maintenance drain (14); exclusive limits and un-capping (16); fair share and backpressure (11, 20);
   lease bounds and retry caps (17); hold owner leases (22); `exclusive strict` (23); the detectors and
   alarms (D4, S5, O3), guard damping (R3), the returning-machine ramp (N8), censored data (E2) and the
   reserve owners (E6); best fit if its sim passes (18). Each is behind its own setting,
   and its rollback is that setting.

---

### 17.1 Considered with numbers, and not built

Replays of 21 to 22 December 2026 (FleetSim, the recorded arrivals and the measured load of the four Linux runners). "±" is the standard error
over the plays. A figure from one play carries none and is worth less. *Longest* figures in the shifted plays are mostly the order of
runs changing by chance, so they bound a cost and do not measure it. **All of these are two busy days, not a week.** The merge-batch
and kept-room rules are measured again once 0.28.8 has run for a few ordinary days; nobody should propose them again before that.

*Three faults in the one-machine replay* (`tman-replay moment`), found on 23 December, after figures from it had been written here. It counted a run
cancelled while it waited as waiting to the end of the window; it judged every moment by one core budget, the last record's, though the
12-core runner's moves between 3.6 and 10 cores within hours; and its "recorded" total counted waiting after the window's end. All three are fixed, each with a test.
Replaced here: the replay of the capped start (§6, item 5) and the "recorded" column and error of the #127 table below. FleetSim shares none of them: it
steps the budget through its recorded values and counts a wait when a run starts (next paragraph). What the one-machine replay can and cannot show is in §18.1.

*Runs that left the line.* The FleetSim tables count a wait when a run starts, so a run cancelled while it waited is missing. Where one
rule starts a run and the other sees it cancelled, the two sums cover different runs. Counted again with every such wait up to the cancel,
no verdict changes. A: the same figures. C: the other runs wait 3.4 h more per play instead of 3.3. Kept room, one runner: all
other runs +0.7 ± 0.2 h instead of +0.5; four runners: merge jobs −1.7 ± 0.7, other CI +2.8 ± 4.4, all other runs +9 ± 12 h instead of
−1.4, +2.4 and +6. Fleet table: 27 to 29 h more in each row (*Runs never move* 39 h), the differences between the moving rules the same within 1 h: *One line* 419 h
instead of 390 and *Taken only when it finishes earlier* 397 instead of 370, against 420 instead of 392 for fleet-run's own rule.
The tables below keep the first counting.

**Merge batches: a head start (A), and a booking made when the batch is built (C).** One runner, 21 Dec 10:00 to
22 Dec 17:32 UTC, the recorded play and 8 shifted ones, 13 merge jobs.

| | Merge jobs' waits per play | Batch 17 | Longest merge wait | Longest extra wait, another big run | Longest extra wait, a small run |
|---|---|---|---|---|---|
| Recorded | 83 min | 33.9 | 33.9 | – | – |
| Today's rules, replayed | 96 min | 30.0 | 34.0 | – | – |
| A: 15 min head start | 94 min | 28.4 | 29.3 | 1.9 min | 22 min |
| C: books when the batch is built | 76 min | 10.6 | 45.6 | 35 min | 103 min |
| C, one open booking at a time | 111 min | 9.5 | 50.8 | 34 min | 83 min |

A gains nothing (2 of 96 min). C moves the wait: other runs wait about 3.3 h more per play, about 13 runs per play
more than 5 min longer, and one merge job waits longer than today. *Not covered:* single jobs are not matched well (one waited 15.4 min and none in
the replay); only the four test shards can gain at all, with a median notice of 7.5 min; 9 of batches 5 to 19 were rebuilt, split or dropped,
and a booking made for them would have been for nothing. **Not built.**

**A waiting CI booking keeps its room after 15 min.** Today a CI hold past the bound holds back only later holds (`Drains`). The rule would hold back ordinary runs behind it too,
unless they end before its start or fit beside it. Nine plays each.

| | One runner, 21 Dec 10:00 to 22 Dec 17:32 | Four runners, 21 Dec 06:00 to 22 Dec 22:30 |
|---|---|---|
| Merge jobs | 96 → 96 min per play | 12.9 → 11.5 h (−1.4 ± 0.7) |
| Other CI bookings | 29.7 → 29.9 h (+0.2 ± 0.1) | 110.0 → 112.4 h (+2.4 ± 4.2) |
| All other runs | 42.4 → 42.9 h (+0.5 ± 0.2) | 404 → 410 h (+6 ± 12); the largest runner alone 211 → 224 h (+13 ± 11) |
| Longest extra wait, big / small run | 26 / 78 min | 100 / 157 min |
| Runs waiting > 5 min longer / shorter, per play | 1 / 1 | 399 / 365 |

The jobs it is for gain nothing on their own runner, and what the four runners show is within its error. *Not covered:* single
bookings are not matched well, and the self-wait below is not in the replay. **Not switched on.**

> **Open concern: a booking that waits on its own work.** A CI booking can wait on work whose owner queues more runs behind that same booking.
> If the booking then holds those runs back, it waits on itself: they wait for its room, it waits for them (P3, §8). Today it cannot
> happen, because a CI hold holds back no ordinary run. Any later version of this rule, or of C, must model
> the case first: the owner's runs behind the booking, a variant that fails without the protection, and what breaks the cycle.

**The cutoff and the drain (S2, S1 for a CI job's hold).** Built, and **record only: nobody turns either on without new evidence.** Replayed with
`tman-replay moment --compare` from the records of the three largest runners, 21 to 24 December. Each part was compared with the
same rules without it. Minutes waited by all runs together, in the windows where the cutoff changed anything:

| Window | Recorded | Without the cutoff | With it (5 min budget) | Longest wait, without → with | Replay's own error per run, median / p90 |
|---|---|---|---|---|---|
| 12 cores, 21 Dec 10:00 to 24:00 | 2694 | 2770 | 2861 | 162 → 162 | 1.8 / 17.1 |
| the same, by bookings alone | 2694 | 6624 | 7081 | 171 → 171 | 8.9 / 54.2 |
| 12 cores, 22 Dec 15:30 to 04:00 | 2443 | 9980 | 11435 | 213 → 213 | 79.7 / 124.8 |
| 8 cores, 22 Dec 04:15 to 16:00 | 2150 | 3073 | 3449 | 61 → 61 | 1.9 / 19.6 |
| 8 cores, 22 Dec 16:00 to 04:00 | 1844 | 5957 | 6855 | 159 → 168 | 21.2 / 59.2 |
| 8 cores, 23 Dec 04:00 to 19:30, by bookings alone | 290 | 3684 | 3712 | 87 → 87 | 13.6 / 38.5 |
| 32 cores, 23 Dec 14:00 to 02:40 | 4915 | 4316 | 4625 | 33 → 33 | 0.8 / 10.1 |

- *The cutoff shortens no longest wait, and adds waiting in each of these windows.* The per-pass rules already hold a drainer near its first projected start: without the
  cutoff the median drainer started between 6.5 min early and on time, 75% within 9 min and 90% within 24. A larger budget only makes the
  rule do less: at 30 min it changed nothing in most windows and was worse in the rest, at 60 min likewise. The lateness it was meant to end is real but
  rare (at most 105 min for one run, 9 to 69 in the other windows), and the cutoff did not end it.
- *The drain gives CI jobs no reliable gain.* Total waiting rose in every window where it changed anything (by 8 to 1374 min). CI holds themselves waited less in one
  window (1682 → 1568 min) and the same or more in the others. The longest wait was never shorter, and once longer (167 → 213).
- *S3's projection* comes with the cutoff, which is set from it. Alone it changed one window, for the worse (8953 → 9980), so it is not used otherwise.
- *S3b acts.* It changed no window and cost ordinary runs nothing; it answers a wait that otherwise lasts until the hold gives up.
- *The recorded cases.* None of the named late starts (the CI holds of merge batch 86, `c681bd70`, `86bd45f1`; the runs `1b587275`, `68dabffb`, `fa81fa9b`,
  `7e4128b6`, `6d60128f`, `ea7cc648`) starts earlier with the limits, and two start later (`09c0a717` by 11 min, `61c95742` by 25 s).
- *Limits.* A replay keeps every run's recorded length, so it shows waiting added and not time saved by a quieter machine. Most differences are smaller than
  its own error, so it does not prove the rules harmful either. It gives no reason to turn them on.

What is recorded, in `measured.jsonl`: `pass-would-wait` when a run starts that a limit would have held back (`limits`: `cutoff`, `drain`, both, or
`cutoff+drain` when only the two together would; `behind`: the waiter it would have waited for), and `drainer-started` when such a waiter starts (`lateSeconds` against the
start first projected for it, `pastCutoffSeconds` against its cutoff). After three ordinary days each part is decided on that data: it acts, or its
code is removed. There is no alert of its own; one long delay shows in the fleet's waiting-run alert.
A run started with its cores capped is not judged by these limits and leaves no `pass-would-wait`, so where measured admission is on the count is too
low: a decision to remove the code may not rest on that machine's count alone.

**An end for a CI job's hold whose job has no recorded duration.** Such a hold is projected to stay (`Projected`), so a waiting hold that needs its
room has no projected start and keeps no place, and the starvation rule may start a later run past the budget there. The rule would count it as
ending for two hours, or three times its job's p90 where that is longer. Four runners' records from 20 to 24 December, replayed with the rule off
and on, as recorded and in six shuffled orders. The change over the shuffled orders, with its standard error:

| | 22 Dec 23:30 to 24 Dec 19:30 | 20 Dec 00:30 to 22 Dec 23:30 |
|---|---|---|
| Holds passed that way without the rule, mean of an order | 0.2 | 0 |
| ... with it | 0 | 0 |
| Hours waited by all holds | -2.6 ± 3.7 | +8.8 ± 9.5 |
| Holds that waited over 60 min | -1.0 ± 1.3 | +12.8 ± 8.7 |
| Hours waited by all runs | +6.0 ± 8.3 | -1.3 ± 1.4 |

What it prevents came up in one of the fourteen plays, once, and nobody waited measurably less. Not built.

**Past a drainer that is itself kept out (issue #127).** A drainer that fits, but is kept out by an earlier waiter, is projected to start
"now", so no later run can end before it and the line stands still: on the largest runner on 22 Dec, 18:00:25 to 18:06:04 UTC, nothing started
while 24 to 28 runs waited. The rule would project the drainer no earlier than the waiter that keeps it out. The *strict* form also never delays
the first waiter: it relies on no end that is a guess (runs without a history or past their p90, holds, the other side, outside load), and it adds
two checks, that a plain first waiter keeps its start and that the drainer keeps its earliest start by any rule. The *loose* form takes holds to
stay and runs without a history to last as long again, asks only the booked room, and leaves both checks out. The records of that runner,
replayed from three starting points; minutes waited by all runs together:

| Window, UTC | Recorded | Today's rule | Strict | Loose |
|---|---|---|---|---|
| 17:25 to 18:15 | 703 | 784 | 847 | 738 |
| 17:40 to 18:15 | 638 | 682 | 756 | 663 |
| 17:55 to 18:10 | 355 | 358 | 358 | 303 |
| Longest time without a start, 17:55 to 18:10 | 339 s | 315 s | 315 s | 135 s |

- *Strict: no benefit.* It let no run through in any window. At 36 to 75% of its tries the run asking had no history, so nothing says when it ends; at nearly all
  others the first waiter might start at once if a hold were given back or a guessed end came early. The extra waiting is the price of the two
  checks: in the first window about 52 min for the first waiter's, 11 min for the drainer's. The worst single delay was 21 min, for a small run.
- *Loose: can delay the first waiter* whenever one of its assumptions is wrong, which no rule here may do (INV-S2). How often that
  would happen was not measured. Single small runs waited up to 22 min longer.
- *Limits.* One afternoon on one machine. Today's rule replayed lies 81, 44 and 3 min above the recording. In the first window neither form differs by
  more than that; in the second strict is worse by more (74 min) and loose is not better (19); in the third loose is better by more (55), but there the
  small error is chance: 7 runs that really started did not start in the replay. The decision does not rest on these minutes: strict lets nobody through, and loose may delay the first waiter.

**Not built,** and the loose form is not run in record-only mode either. What would help is fewer runs without a history and holds that state an
end.

**A duration for runs without a history.** 755 of 4,394 queued runs (17%) had no prediction, so nothing says when they end, and they pass a waiter only where they fit beside it. The
rule would give such a run the 90th percentile of the last 32 runs with the same repository and kind (at least 3), for the time only, never for memory or cores. Replayed on
top of the capped start, against that alone, in the 11 windows of §18.1:

- *Waiting:* less in three windows (85, 41 and 1 min), more in four (22, 59, 80 and 97 min), the same in four. Every one is smaller than the
  replay's error in its window.
- *First waiters:* later in more cases than sooner in four windows, single ones by up to 31 min on the 32-core runner and 48 min on the 12-core
  one; the last is more than the replay's largest error for a first waiter in that window (35 min).
- *Ends that were wrong:* on the 32-core runner 22 passers ran past their stated end while a first waiter was ready, against 12 without the rule.

The bar was that waiting drops in every window and no first waiter starts later beyond the replay's error. It was missed. **Not built.**

**One line for the whole fleet, and ways to let idle machines take runs.** Four runners, 21 Dec 06:00 to
22 Dec 22:30 UTC, the mean of six shifted plays. The other machines run the work 1.7 times slower than the largest runner (from
the 5 to 11 commands per machine seen on both).

| Hours waited | Small | Big | CI | Total | Small p90 | Big p90 | Longest big wait | Extra running hours |
|---|---|---|---|---|---|---|---|---|
| *Runs never move* (each stays where it was recorded; **not** what happens today) | 304 ± 9 | 89 ± 2 | 117 ± 6 | 509 | 20 min | 30 min | 124 ± 10 min | – |
| **Today: fleet-run's rule since 21 Dec 14:34 UTC** | 195 ± 8 | 81 ± 2 | 116 ± 13 | 392 | 12 | 25 | 113 ± 7 | 12.4 |
| that rule, asked again every 5 s, moves unlimited | 199 ± 10 | 87 ± 6 | 95 ± 6 | 381 | 12 | 26 | 125 ± 12 | 12.8 |
| that rule, age kept to the second | 221 ± 9 | 86 ± 4 | 100 ± 3 | 407 | 14 | 26 | 98 ± 8 | 11.8 |
| that rule and N10 | 205 ± 12 | 83 ± 7 | 110 ± 6 | 397 | 13 | 25 | 105 ± 8 | 11.5 |
| Idle machines take (N10) | 194 ± 14 | 83 ± 7 | 108 ± 5 | 385 | 12 | 23 | 118 ± 21 | 12.1 |
| One line for the fleet | 195 ± 6 | 81 ± 5 | 114 ± 14 | 390 | 12 | 23 | 116 ± 5 | 11.2 |
| Taken only when it finishes earlier there | 189 ± 10 | 79 ± 6 | 102 ± 8 | 370 | 12 | 23 | 125 ± 12 | 7.6 |

- *What to compare with.* fleet-run places a run on any runner that admits it and moves a waiter that another runner admits, asking
  every 30 to 45 s, at most 3 times. Since build1 and beagle-ab2 became runners (21 Dec 14:34 UTC) that holds for them too, with no lending
  limit. The first row has none of this. An earlier version of this
  table called it "today" and showed a gain of about 120 h for N10; that gain is what moving runs at all brings, and fleet-run already moves them.
- *N10 adds nothing to that rule.* Against it, all runs together wait 5 h more (± 25); taking only, without re-probes, 4 h more (± 23).
  Costs of adding it: some runs wait 179 h more in all and others 175 h less, mostly the order changing by chance; the longest extra wait is 120 min for a big run and 96 min
  for a small one. **Not built.** The rule (§11) and its model stay as the design to use if a later measurement gives a reason.
- *No limit of today's rule costs anything that can be measured.* The limit of 3 moves was reached by 2 runs in six plays, and lifting it changes nothing. Asking every 5 s: −12 ± 23 h. Age kept to the second instead of in steps of 5 min: +15 ± 19 h. **None
  of them is changed.**
- *One line for the fleet* is **rejected** in this form. §23 has another: the order is shared, the admission stays each machine's own.
  The reasons against this one: it gains nothing over today's rule, and it needs a coordinator every admission depends on (P2 rules it
  out), a new answer for a hub that is away, and a second place where a big run's reservation could be broken.
- *If one is ever built: N10, not "only when it finishes earlier".* The two are within each other's error in every column of waiting. "Finishes
  earlier" needs three more things to be right: the run's duration, each machine's speed for that work, and the projected start at home (medians
  5 to 6 min early, "Falls short" 1). Speeds are known for few commands. N10 needs none of them: room now. In the shifted plays its longest
  big wait is no worse (118 against 125 min). *Against it:* it costs more running time (12.1 against 7.6 h), and in the one play of the arrivals
  as recorded its longest wait was worse (140 against 95 min).

> **Open question: the rule moves fewer runs than it should.** For the runs that may move and arrived after 21 Dec 14:34 UTC, fleet-run's own rule
> gives 142 h of waiting per play in the replay, where the same runs really waited 241 h. (Without any move the replay is close to what happened: 248 h
> against 221 h recorded, for the slightly smaller set it finishes.) The rule places about half of them on another machine
> than fleet-run did; fleet-run recorded 222 moves in that time. So about 100 h of waiting lie between the rule and what happened, far more than any
> new rule above would gain. The replay leaves out runs pinned with `--host` (11 of the 167 waits still in the logs, 2 of 25 h, so they do not
> explain it), what a machine lacks (tags, SDKs), the 2 min before a move to a saturated runner, and bookings cut to fewer cores. fleet-run
> does not record why a re-probe found no room, so this cannot be settled from the logs. Next: fleet-run logs, per waiting run and machine, each
> change of the reason it did not move, without changing what it does; the hours are then split by cause over two ordinary days.

*Limits of the four-runner figures.* Two days; build4-linux is missing; waits in the shifted plays differ from the recorded ones by machine (the
calibration fails for CI bookings on every large runner). The four-runner column of the kept-room table above was replayed without moves.

**A drainer that can't start keeps short runs out** (24 December). Considered: let a run that ends in time pass such a drainer. *Not built.*

*The gap is real.* A waiter past `backfill-until` lets nothing pass that would still run at its projected start. For the second drainer in line that
projection knows nothing of the first one: if it fits the room free now, its start is "now". Nothing ends before now, so every shorter run is kept
out, while the first drainer keeps the second one out too. The room stays empty until the first one starts. The same happens when the first
drainer waits for an earlier passer that is taken to stay for ever. A model of each confirmed it. The promise to the first drainer is never at risk.

*Two rules were tried:* **(1)** a drainer the first one keeps out may be passed by a run whose p90 ends by the first one's earliest start; **(2)** an earlier passer
counts both as staying and as ending. Differences to today's rule, mean of six shifted plays ± standard error, four runners:

| Arrivals | Rules | All runs, waited h | Runs waiting >15 min | CI holds, waited h | Big runs later than projected |
|---|---|---|---|---|---|
| 20 to 22 Dec | 2 | +3.9 ± 4.9 | +10.5 ± 11.9 | +4.1 ± 7.8 | −0.7 ± 1.1 |
| 20 to 22 Dec | 1 and 2 | +6.0 ± 2.3 | +15.7 ± 4.5 | −3.4 ± 2.2 | +1.5 ± 0.8 |
| 22 to 24 Dec | 2 | +24.2 ± 16.6 | not kept | +8.2 ± 3.4 | +24.8 ± 14.7 |
| 22 to 24 Dec | 1 and 2 | +29.1 ± 17.7 | +50 ± 40 | +4.7 ± 2.3 | +24.7 ± 12.8 |
| 24 Dec, a full evening (2 h) | 2 | −1.1 ± 0.6 | −4.5 ± 1.7 | −0.1 ± 0.1 | −2.2 ± 1.2 |
| 24 Dec, a full evening (2 h) | 1 and 2 | −0.8 ± 0.6 | −2.3 ± 1.8 | −0.4 ± 0.4 | −1.2 ± 1.9 |

- *Closing the gap doesn't shorten the waits.* Over whole days they get longer or stay within the error, and more big runs may start later than projected. The
  room a passer fills is room the next drainer would have had a little later.
- *The evening's small gain isn't enough.* It is 1 h of 43, while the replay of that evening is 26 h away from what was recorded (37 against 63 h), and CI
  holds had a raised priority then.
- *Look at it again* only if a recorded line shows room empty for this reason for hours, not minutes.

**Short runs from other machines past a kept room** (25 December). A machine that keeps room for a large run lets a waiter of its own line pass if it ends before the
large run's projected start. A run that waits elsewhere gets no such chance: fleet-run's question "would you take this run now?" does not carry the run's length, so the
answer is "full". Considered: send the predicted length with the question. The admission rule itself would stay as it is. *Not built.*

Measured over 24.5 h, 24 to 25 December, with a look every 2 min at the lines of the runners: 728 looks, in 708 of which the largest runner was keeping room. 630 runs
waited on the other machines, 1,265 h in all. The gain counts the runs fleet-run may move that would have fitted there and ended before the large run's projected start.
Room is given out once, and the hours are what these runs went on waiting after that moment:

| A run counts as ending in time if this ends before the large run's start | Runs | Hours | Share of all waiting |
|---|---|---|---|
| its usual (median) length | 30 | 25.3 | 2.0 % |
| twice that | 16 | 12.4 | 1.0 % |
| three times that | 9 | 9.3 | 0.7 % |

- *The gain is about 1 %.* The median alone is no safe limit, so the first row can't be had. These hours are an upper bound too: the effect of the moved runs on the largest
  runner's own line was not replayed.
- *A promised start could slip.* In the history of four machines (3,856 finished runs) one run in ten took more than 1.2 to 1.75 times its cautious prediction, which already is
  the 90th percentile of earlier runs. On the largest runner it was 1.3 times, and 1.85 times for runs predicted at 1 to 5 min. The large run then waits until such a run ends. A
  margin makes that rarer and can't rule it out; the cutoff that keeps such delays from adding up (§3, S2) only records.
- *Limits.* One day, and not an ordinary one. Eight runs on one machine make up 18.6 of the 25.3 h.
- *Look at it again* only when a running job can be paused (§20, §21.5) and that is in use: a run that takes too long could then give the room back, and the large run would start on time.

**A run whose machine is gone, and results kept for a whole run** (25 December). Two ways to save work that is done twice. *Neither is built.*

- *A started run goes on elsewhere when its machine stops answering* (§11, N3's `--at-least-once`, with the notes of §20 copied to where the run was started). In the three days
  up to the evening of 25 December fleet-run wrote down the end of 5,681 runs. For none did it note a lost connection or machine; ten ended without a record, so their cause is not known.
  tman's own records of those days name one run whose supervisor died, after one core-hour.
- *The whole run's result is used again for the same content and command.* Since fleet-run labels a run with both, 15.7 h on 25 December, 1,208 runs on four machines had used 181.5 core-hours.
  Five of them repeated an earlier one, 0.2 core-hours together, and only three of those repeated a pass. A run started again after a change is another run by this measure, and that is what people and agents do.
- *Where the repeated work is.* 279 of those runs, 59.1 core-hours or a third, gave a command that had run before, on other content. That is the upper bound for results kept per test, by the inputs each test names:
  the change always touches some of them, and a test that failed runs again. How much of it can be had is not measured.
- *What follows.* Results per test come first, in the suites that repeat most. A result is used only where the inputs a test names are proven to be all it reads.
- *Look at the first one again* when machines come and go by design, as GitHub's hosted ones do (§21.3).
- *Limits.* One day for the second and third figure, and not an ordinary one. On the largest machine booked memory is the brake, not cores, so core-hours saved do not shorten the line by as much.

## 18. Verification plan

### 18.1 What each tool can prove

| Tool | Proves | Cannot prove |
|---|---|---|
| statewalk `check` + TLC | safety invariants over every interleaving of a small model; TLC adds liveness (`progress`, `every-waiter-starts`) under stated fairness assumptions | anything about time or numbers beyond the model's abstraction |
| statewalk `run` (driver) | that the real tman / fleet-run follows the model, step by step, through the CLI | timing rules, until tman reads an injectable clock (`TMAN_CLOCK`, §14); then `S0`, `B`, the cutoff, moments and grace too |
| `BackfillTests`, `CpuCapTests`, unit tests | the arithmetic of projections and passes | interaction over hours |
| FleetSim (`tman-replay sim`) | waits, promises kept, idle capacity and over-host time over recorded windows, under any setting, with shaken and scaled load | slowdown under contention; outside CPU load (until PR #79's data); partitions and clocks (it is one process) |
| `tman-replay moment` | what the real rules do with one machine's recorded line, step by step, and whether a rule changes anything there at all | which of two rules waits less, unless they differ by more than its error (below) |
| `tman-replay predict` | prediction error by source | the scheduling consequences of that error |
| fleet-run's pytest + models | placement, moves, lifelines, silent hosts | fleet-wide waits (FleetSim does that) |

**Two options of `tman-replay moment`.** A closed gate stops nothing in it, as on the runners, where the gate only records; `--gate-holds` replays a machine that
enforces it (the hub). `--bookings-only` adds a pass with measured admission off, and without CPU-capped starts, which that switches off too. The replay takes a
machine for slowed at any recorded closure, a shortage of memory included, so it holds a little more than A9 does.

**The error of `tman-replay moment`.** The unchanged rules, replayed, against what was recorded. A difference between two rules that is smaller than
this counts as no difference. "First waiters" are the runs that were first past 15 min at some moment; their starts are compared where both have one in the window.

| Window, UTC | Waited, recorded → replayed, min | First waiters' starts, off by median / worst, min | Started only in the record / only in the replay |
|---|---|---|---|
| 12 cores, 21 Dec 14:00 to 15:30 | 605 → 655 (+8%) | 13 / 25 | 1 / 6 of 42 |
| 12 cores, 21 Dec 16:00 to 17:30 | 621 → 653 (+5%) | 5 / 23 | 2 / 3 of 44 |
| 12 cores, 22 Dec 07:00 to 08:30 | 668 → 795 (+19%) | 12 / 35 | 3 / 5 of 40 |
| 12 cores, 22 Dec 19:00 to 21:00 | 1108 → 930 (−16%) | 18 / 41 | 0 / 4 of 43 |
| 32 cores, 21 Dec 14:00 to 15:30 | 874 → 1081 (+24%) | 10 / 44 | 2 / 5 of 131 |
| 32 cores, 21 Dec 16:00 to 17:45 | 1064 → 1045 (−2%) | 6 / 25 | 0 / 6 of 199 |
| 32 cores, 22 Dec 05:30 to 07:00 | 1554 → 1175 (−24%) | 7 / 19 | 8 / 23 of 223 |
| 32 cores, 22 Dec 07:00 to 08:30 | 1641 → 2017 (+23%) | 12 / 33 | 2 / 15 of 232 |
| 32 cores, 22 Dec 08:30 to 10:00 | 1051 → 1303 (+24%) | 4 / 16 | 5 / 8 of 183 |
| 32 cores, 22 Dec 10:00 to 11:45 | 1629 → 1856 (+14%) | 5 / 34 | 7 / 11 of 219 |
| 32 cores, 22 Dec 17:25 to 18:12 | 666 → 738 (+11%) | 5 / 26 | 6 / 2 of 99 |

The totals are 2 to 24% off. Part of that is not the tool's: every window was recorded under an older tman than the rules replayed, and the two parts
cannot be told apart from these recordings.

**A replay result may support a scheduling decision only when its effect is larger than the baseline error of that same window.** Otherwise the replay shows
whether a rule acts, and the decision rests on the invariants and the models. Before the replay is used again, for the room kept for a waiting CI booking too (§17.1), the
baseline is recorded afresh under the version that is then running, over a few ordinary days.

What moves in reality, over these windows, and what the replay does with it:

| Input | How far it moves | In the replay |
|---|---|---|
| Core budget | 12-core runner 3.6 to 10 within a window; 32-core runner constant | each moment's sample |
| Memory budget | 12-core runner 42,280 to 43,357 MB; 32-core runner constant | constant; the samples do not carry it |
| Measured room | from one sample to the next (60 s) a median of 0.5 to 6 cores and 0.3 to 2.1 GB, one in ten steps over 3.8 to 15 cores and 3.9 to 7.7 GB | the nearest sample, corrected by the runs that differ; not what happens within the minute |
| User's reserve, load outside tman, containers | reserve 0 to 1 core and 0 to 4 GB | inside each sample's room; taken as the same under either rule |
| "Closed" | 0 to 6 samples per window | each moment's sample |
| Holds | 8 to 46 join the line per window; 21 to 161 are of work already running | the first are queued by the rules, the others start as recorded; both last as recorded |
| Runs cancelled, or moved to another machine | 13 to 44 per window, 12 to 65% of the line | leave at the recorded moment, unless the replay started them before it. Another rule might have led to another move |
| Run lengths | the same work's longest run is a median of 2 to 5 times its shortest | as recorded, stretched by a cap; not slower or faster for another neighbour |
| Runs started at fewer cores | 0 to 4 per window | started by the rules; raising the cap later is not replayed |
| Priority changed by hand, start-now | none in these windows | the last recorded value |
| Second queue, classes, the pressure watcher's refusal by size | one run of a second queue in three windows | not modelled |
| The rules themselves | every window was recorded under an older tman than the rules replayed | not separable from the replay's own error |

### 18.2 Models to add or extend

**Lesson (0.28.3): a model whose environment moves freely cannot see a wait that never ends.**
`starving-beside-holds.kdl` and `hold-starvation-bound.kdl` passed as first written, and a review then
found cycles and an INV-D3 break in the rules they checked. Three things hid them. They had no
liveness property: `check` has none, and their invariants only said who was admitted, never that
anyone eventually was. Their environment moved unconditionally: admitted holds ended whenever they
liked, so nothing the waiter waited for could ever wait on a hold behind it. And they built the
design's claim in rather than checking it: "a hold's work runs nested" was a comment, so no hold in the
model was an admitted run's work. Every scheduling model now follows four rules. An environment move
waits on what its product counterpart waits on (a hold ends once the work it books has run, including
holds that work took). Progress is checked as `check`'s deadlock search over those guarded moves, so a
wait that never ends is a world with no step. A waiter is given up only when nothing can start it
(its timeout ending a waiter that could start would hide the cycle). And a claim that X never waits on
Y is modelled as an X that may, so the rule has to prove it; a wait on a waiter that can never start
is shown by a witness step that only a rule keeping it waiting enables.

| Model | Repository | New invariants | § |
|---|---|---|---|
| `pass-cutoff.kdl` (new) | tman | `once-clear-the-way-stays-clear` | 3, 6 |
| `ci-hold-drains.kdl` (new) | tman | `no-later-run-keeps-the-ci-hold-out` | 3, 8 |
| `hold-outside-load.kdl` (new) | tman | `a-startable-hold-is-not-passed`, `holds-stay-within-the-budget`, `never-on-a-guess-at-the-memory` | 3 |
| `budget-evaluators.kdl` (new) | tman | `nobody-is-left-waiting-by-who-asks`, `nobody-is-started-by-who-asks` | 1 |
| `starved-ci-hold.kdl` (new) | tman | `one-starved-hold-at-a-time`, `only-beside-what-never-ends`, `never-on-a-guess-at-the-memory` | 3 |
| `ci-hold-place.kdl` (new) | tman | `no-place-for-a-start-it-cannot-make`, `a-hold-that-can-start-goes-first`, `one-start-past-the-cores` | 3 |
| `backfill.kdl` + second drainer, lapsed reserver, head behind hold (fits / does not fit) | tman | `drains-by-B`, `head-behind-hold-projectable`, `every-waiter-starts` (TLC) | 3, 6 |
| `fairness.kdl` (new) | tman | `fair-shift-bounded`, `late-owner-ahead-within-penalty` | 4 |
| `hold.kdl` + owner starts work | tman | `no-self-wait` | 5, 8 |
| `admission_lane.kdl` + exclusive with a time limit, capped blocker | tman | `exclusive-bounded`, `blocker-uncapped-first` | 5 |
| `memory-shed.kdl` (new) | tman | `only-eligible-shed`, `one-shed-at-a-time`, `no-victim-is-recorded` | 7, 10 |
| `gang.kdl` (new): joint runs A+B/B+A, two parents with opposite slots, lease holder queueing, retries | tman (lease half in BeagleTerm) | `no-hold-and-wait`, `progress` (TLC), `bounded-partial-gang`, `retry-terminates` | 8, 9 |
| `drain.kdl` (new) | tman | `drain-admits-nothing`, `drained-only-when-empty`, `promise-moved-or-missed-with-cause` | 10 |
| `move.kdl` + attempt id, client crash, second-runner retry | dev-setup | `runs-once` (by attempt), `age-kept` | 11 |
| `partition.kdl` (new): client, ledger, two runners | dev-setup | `no-silent-loss`, `ledger-before-submit`, `started-run-survives-partition` | 11 |
| `idle-takes.kdl` (N10, design only) | tman | `runs-once`, `booked-on-one-machine`, `a-taken-run-never-delays-a-reservation`, `a-pinned-run-stays`, `age-kept` | 11 |
| `share-cap.kdl` (new): backpressure | dev-setup | `backpressure-holds-nothing` | 4 |
| `sizes.kdl` + Censored | tman | `censored-raises` | 13 |
| `peer-never-ends.kdl` (new) | tman | `past-the-cores-only-alone`, `memory-that-stays-held-is-never-passed`, `an-earlier-waiter-keeps-its-room`, `later-work-leaves-the-runs-room` | 7 |
| `start-now-limit.kdl` (new) | tman | `only-the-user-starts-over-a-protected-waiter`, `claimed-work-passes-nobody`, `no-refusal-that-serves-nobody` | 3, 14 |
| `too-large.kdl` (new) | tman | `only-what-can-never-fit-is-refused`, `a-running-hold-and-a-run-are-never-refused`, `a-hold-never-starts-past-the-machine` | 7 |
| `measured-start.kdl` (new) | tman | `no-start-into-the-users-memory`, `not-known-is-not-free`, `a-waiting-job-starts-no-later` | 7 |
| `recent-peak.kdl` (new) | tman | `a-quiet-moment-is-not-room`, `no-start-past-the-cores-while-slowed`, `at-most-a-quarter-past`, `a-later-hold-leaves-the-quarter` | 7 |
| `peak-projection.kdl` (new) | tman | `no-run-let-in-on-a-quiet-moment-holds-the-head` | 1 |
| admission models + observed reason | tman | `one-reason`, `idle-has-a-reason` | 12, 14 |
| `promise.kdl` (new), two promises | tman | `kept-or-caused`, `no-freeze`, `feasible-preserved`, `agents-do-not-cross`, `older-commitment-first` | 15 |
| `batches.kdl` + two workers, machine lost | testwalk | `voided-work-moves`, `given-up-drains` | 9 |
| agent-slot queue (new) | BeagleTerm | `the-user-never-waits` (on the branch), `fifo-among-agents` | 4 |

One composed model, `admission-all.kdl`, joins the backfill cutoff, the starvation start, fair-share
shifts, a promise and a user `start-now` in one world, with invariants `no-pass-after-cutoff`,
`feasible-preserved`, `starving-starts` and `older-commitment-first` checked together, and TLC
`progress` over it (which is what would catch a promise and a drainer waiting on each other): the separate models above cannot see a
shifted newcomer landing ahead of a drainer, or a starving waiter meeting a promise.

Each model is checked with its protection removed as well, and must fail there, as the race models
already are (tests/Statewalk/README "Race models"). A model that passes without its protection proves
nothing.

### 18.3 Sim scenarios, including adversarial ones

Every scenario runs on the recorded window (2026-12-17 12:00 to 12-20 22:30, about 3.4 days) and, once
recorded, on a later held-out week, at 1× and 1.5×, 16 shaken plays. Each reports per cohort: n, p50,
p90, max, hours; promises kept and late; over-host hours; idle GB-hours and core-hours while someone
waited; CI hours; unserved. The gate rules are §13 E3's: waiting criteria are deltas against the
baseline played on the same shakes and pass in at least 15 of 16; safety criteria pass in all 16. Results count only on machines that match the record per E3; scenarios on the 12-core runner
are informational until it does.

| Scenario | Construction | Pass criterion | § |
|---|---|---|---|
| **recorded** | the window as recorded, paired against 0.28 on the same shakes | longest big no worse than 0.28 played on the same shakes; CI p90 ≤ +25% | all |
| **stream-of-shorts** (adversarial) | 100 runs of 3 min, one every 30 s, behind a 10 GB head on the 32-core runner | head's wait ≤ `B` + slip budget + the p99 of the runs admitted ahead of it; short p90 ≤ 2 min; shorts keep starting after `C` when they fit beside | 3, 6 |
| **projection-error** (adversarial) | stream-of-shorts with every real duration at its p99 | no run is admitted ahead of a drainer after `C` except by fitting beside (checked from the trace); each drainer's wait ≤ `B` + slip budget + the p99 ends ahead | 6, 13 |
| **short-run-pass** | the proposed rule at N = 3 min, with and without the cutoff | with: longest big within 0.28's, short p90 better, idle core-hours ≤ +10%. Without: shows the starvation | 6 |
| **never-ending-hold** (adversarial) | a container hold holds part of the head's memory, plus the short stream | head starts ≤ last finite end + 1 min when it fits the measured room then; passers run meanwhile | 3, 5 |
| **stuck-hold** (adversarial) | a hold whose owner never exits and never uses CPU | flagged `idle-hold` at 2 h (D4); nothing else blocked beyond its booking | 8 |
| **ci-burst** | 20 CI holds in 2 min on the 32-core runner (12-core once matched) | no booking over budget via CI; CI p90 ≤ 10 min | 5 |
| **one-project-flood** (adversarial) | one project submits 200 short runs at once | with F2 + F3: others' p90 ≤ +20%; the flooder's last run done ≤ 15 min later than under FCFS | 4 |
| **mixed-dimensions** | CPU-bound and memory-bound runners together (informational until matched) | measurement only: report each owner's dominant usage over time and the penalty it drew; no pass criterion until the 12-core runner matches | 4 |
| **peaks-together** (adversarial) | every run at its peak from its first minute | over-host hours no worse than with measured admission off | 7 |
| **capped-stretch** | the capped runner's record (not FleetSim) | median error of projected capped ends < 25% | 7, 13 |
| **joint-runs** | AlsoQueues over two queues | no state where a waiter fits and nothing is admitted for > 1 pass | 8 |
| **suite-across-machines** | a 40-min suite as 20-s batches, 1 to 4 workers | finish time falls with workers; other cohorts' p90 ≤ +10% | 9 |
| **worker-lost** | a worker's machine goes offline mid-suite | every test reports once | 9, 11 |
| **maintenance-drain** | drain the 32-core runner for 2 h mid-week | no run lost; waiters start elsewhere within 45 s; promises moved or missed with cause | 10 |
| **guard-oscillation** (adversarial) | load held at the floor's boundary for an hour | ≤ 8 guard closes in the first hour, ≤ 3 an hour after | 10 |
| **burst-after-return** (adversarial) | the 32-core runner offline 2 h at a busy hour, then back | admissions follow the ramp; no over-host spike; others' waiters drain within 20 min | 11 |
| **herd** (adversarial) | 10 placers submit the same size in one second, 200 seeded repetitions, two equal runners | in every repetition, no runner idle while the other has a waiter that fits it for longer than one reprobe interval + 30 s (placement alone is expected to herd) | 11 |
| **stale-earliest** (adversarial) | one runner looks 3 min earliest on a 60-s-stale probe; several placers | the waiters it cannot start move within one reprobe interval | 11 |
| **black-hole** (adversarial) | one runner fails every run in 5 s | after 3 failures, no placement there for 10 min | 11 |
| **partition** (adversarial; fleet-run tests, not FleetSim) | the link to a runner drops for 10 min with runs queued and running; a client that never returns | queued runs re-placed as attempt + 1 after a tombstoned cancel; running runs finish and report; the stranded client's intents listed `stranded`, never re-run automatically | 11 |
| **skew** (adversarial; fleet-run tests) | one runner's clock 5 min fast | placement on seconds equals placement with true clocks; a `clock-skew` finding | 11 |
| **pack-vs-spread** | W2 on and off | big waits fall; small p90 ≤ +10% | 12 |
| **alert-replay** | O3's thresholds over the held-out week and 1.5× | ≤ 3 alerts a day at 1×; every recorded wait > 45 min fires one | 14 |
| **promises** | `big = 0.35`, `within` 20 / 30 / 45 | kept ≥ 99%; at some `within`, small hours ≤ +15% and idle GB-h ≤ +25% | 15 |
| **promise-behind-hold** (adversarial) | a promise whose machine holds a never-ending hold | passers that end in time still start; the promise is projected or withdrawn, never frozen | 15 |
| **two-promises** (adversarial) | two 40% runs a minute apart and a 30-min newcomer between them | second moment set beside the first; the newcomer refused if it would cross either moment *and* take the room; both kept | 15 |
| **promise-vs-older-drainer** (adversarial) | a drainer whose projection was 20 min early meets a later-made promise; and a plain waiter that joined first but began draining after the promise | the older commitment starts first in both; the promise is re-made with `yielded-to-older` in the first; no deadlock | 15 |
| **gang-crash** (fleet-run tests) | coordinator killed after phase 1, after one commit, after all commits | no member does work alone; every reservation released within lease + one pass | 9 |

FleetSim needs these additions: a hold that never ends (and its CPU), a machine going offline and
back, several placers with probe staleness, a failing runner, owner labels, the cutoff setting, and
per-play reason output. Partitions and clock skew stay in fleet-run's tests and models, because
FleetSim is one process with one clock. Memory shedding and capped stretch need the real record:
FleetSim does not model reclaim or slowdown.

### 18.4 Where they run

- Models: `.github/workflows/models.yml`, once before a merge (the label `merge-ready`), for a pull
  request that touches a file a pass reads. TLC in the `tlc` tier, on every push.
- Sims: through fleet-run (never on the hub), on the pull request that changes a rule, with the result
  table in the pull request body, as PR #76 does. The rollback rule of each change is stated in its
  body.
- State docs: generated from the models (`tests/Statewalk/models/state-docs.sh` on the capped-admission
  branch), never drawn by hand. A drift fails the check.

---

## 19. Open questions (tracked as issues)

Everything else in this document is a decided rule. These are the questions it leaves open, each with
the data or decision that closes it:

| Issue | Question | Section |
|---|---|---|
| #84 | Promises on measured figures, once measured admission has data | §15 PM4 |
| #85 | Sim calibration per cohort and on a held-out full week; fitting the CPU-bound runner | §13 E3, §18 |
| #86 | The runner's single linearization point for a started run, and its restart recovery | §11 N3 |
| #87 | Fair-share penalty lag at the start of a flood (τ, the gate, F3's cap) | §4 F1–F3 |
| #88 | Herd duration under repeated moves; shedding against earlyoom ordering | §11 N2, §7 A3, §13 E6 |
| #89 | Attesting a moved run's waited time | §11 N4 |

A change that closes one edits the section it names and this table, in the same pull request.

---

## 20. Taking work back (proposed 25 December 2026)

Sections 3 to 15 decide what may start. Nothing in them can take back what has started, so every rule must be careful: a run books its worst
case for its whole life, and room is kept for growth that mostly does not come. This section adds the missing half. It is a proposal: each step below
ships alone, with its model, a trial on one machine and a way back.

**What is measured** (four Linux runners, tman's samples of 24 and 25 December, taken while runs wait)

| | 32 cores | 12 cores | 8 cores | 6 cores |
|---|---|---|---|---|
| Kept free for growth while runs wait, median / p90, GB | 9.5 / 13.7 | 2.7 / 7.0 | 3.8 / 6.8 | 3.8 / 7.0 |
| Growth that came within 2 min, new starts included, p90 / p99, GB | 2.6 / 5.4 | 0.6 / 2.2 | 0.8 / 2.3 | 0.7 / 2.1 |
| Growth within 15 min, p90 / p99, GB | 7.3 / 10.3 | 2.8 / 6.4 | 3.2 / 5.2 | 2.5 / 4.7 |
| Busy cores while runs wait, mean | 7.7 | 4.6 | 3.0 | 2.3 |

The first two rows are the case for this section: a machine that can take work back within 2 min
needs to keep the growth of 2 min, not the growth of every run's whole life.

**The replay.** 24 December 12:00 to 25 December 17:30 UTC, 4,189 jobs. "Sizes wrong" makes two runs in five use 1.5 or 2.5 times their recorded peak, unknown to the rule; three plays.

| Rule | Waiting, h | p90 wait, min | Arrival to end, mean, min | Idle cores while runs wait, core-h | Work lost, CPU-h |
|---|---|---|---|---|---|
| Recorded | 1,686 | 61 | | | |
| Today's rule, replayed | 1,209 | 41 | 26.4 | 903 | 0 |
| Real use on the 32-core machine only | 499 | 16 | 13.5 | 563 | 0 |
| Real use everywhere | 182 | 8 | 8.3 | 316 | 0 |
| Real use everywhere, 20% kept free | 271 | 13 | 9.7 | 469 | 0 |
| Real use, whole runs on any machine | 16 | 0.2 | 6.1 | 102 | 0.2 |
| Real use, small parts on their own machine | 319 | 13 | 8.5 | 497 | 0 |
| Real use, small parts on any machine | 43 | 1.7 | 3.5 | 246 | 0 |
| *Sizes wrong:* real use, a stopped run starts from nothing | 689 to 2,280 | 32 to 39 | 18 to 54 | 646 to 659 | 19 to 97 |
| *Sizes wrong:* the same, results kept | 504 to 638 | 24 to 29 | 14 to 17 | 584 to 606 | 9 to 32 |
| *Sizes wrong:* results kept, booking corrected after a stop | 362 to 441 | 16 to 21 | 13 to 15 | 699 to 726 | 3 |
| *Sizes wrong:* the same, 20% kept free, whole runs on any machine | 28 to 39 | 0.7 to 1.2 | 6.3 to 6.5 | 211 to 250 | 0.8 |

*What it does not show.* Today's rule is replayed 28% below the record, and 41% above it on the day before (268 h against 190), so only effects of a factor of two or more count.
The model is simple: a run keeps its recorded length unless the cores are full, its memory comes in over its first fifth, a part costs 10% more, a move costs nothing,
and a Windows machine around a WSL one is not in it, so *everywhere* is an upper bound until §7 A7 counts there. A run that was cancelled while it waited is given its predicted size.

**What the room of T1 costs.** A second replay, cut from a slightly later record (3,184 jobs) with each machine's own p99 of growth within 2 min kept free. Its rows compare with each other, not with the table above.
"Sizes wrong" is with results kept and the booking corrected after a stop, two plays.

| Rule | Waiting, h | p90 wait, min | Arrival to end, mean, min | Stops | Work lost, CPU-h |
|---|---|---|---|---|---|
| Real use, no room for growth | 132 | 8 | 8.4 | 3 | 0.1 |
| Real use, p99 of growth kept free | 230 | 15 | 10.4 | 0 | 0 |
| *Sizes wrong:* no room for growth | 290 and 368 | 19 and 21 | 13.0 and 16.5 | 150 and 174 | 2.7 and 3.0 |
| *Sizes wrong:* p99 of growth kept free | 580 and 743 | 37 and 49 | 20.6 and 26.8 | 60 and 79 | 1.3 and 1.5 |

Today's rule had 876 h on nearly the same record (3,582 jobs; real use 132 h, with the p99 225 h). So the p99 is the careful way in, still about a quarter of today's waiting, and it doubles the waiting to halve
the stops. Once the net has proved itself it should come down, one machine at a time. The replay takes it that a stop always comes in time; whether it does is what the p99 is kept for.

**What follows, in order of value**

- **T1. Keep the growth of the reaction time, not of the whole life** (changes §13 E5's use, not the prediction). Room kept for growth is the smaller of today's sum and the machine's
  own p99 of growth within 2 min over the last 7 days. It needs T2: without a net, wrong sizes make it worse than today (2,280 h against 1,209).
  Three limits: with a run let past a waiting head, every growth counts whole, in both projections of the head's start (INV-S2); runs under 60 s old count whole, outside the p99, since the samples were
  taken while starts were held back by the full sum; only samples with waiters make the p99, and it is never less than the largest single growth.
- **T1b. Book closer to need, after T1.** 25 December, one machine, 24 h, 2,895 jobs, replayed with tman's own arithmetic, each run's memory every 15 s and the need of all its runs (three calibrations, six plays each):
  booking need × 1.1 takes 13 to 18% off the waiting by itself, T1 41 to 46%, both 53 to 56%. Need × 1.25 brings nothing (-1 to +1%). Of 910 runs, 23 outgrow today's booking, 30 at × 1.1 (by 0.4 GB in the middle,
  3.8 GB at most) and 55 at × 1.0, which is too tight. The machine never went over its floor in any play, but the replay has no memory kills. So × 1.1 comes as a change of its own, with fresh figures once T1 is in service.
  Two things stay out of it: a run's memory ceiling is worked out from what today's rule would have booked, and a run back in line after a stop keeps its 1.25 times.
- **T2. The net.** When memory is short (§7 A3's trigger), one run gives way: agents' runs before merge batches, and of those the one whose stop loses least. People's work, services, holds
  and runs whose owner or the user reserved the room never; a run promised only for its size (PM1) comes last, once at most (*Agreed for the steps that act*). A test run whose runner keeps results is asked to stop at the end of the pieces it is in; one that does not answer in time, or while memory runs out faster, is frozen, or stopped if it cannot be. What it had proved stays (T3), and it goes back to its place in line with its booking raised to 1.25 times what it had reached.
  Without that last rule it starts again with the same wrong size and is stopped again.
- **T3. Every result is kept at once.** testwalk's recorded pieces are the checkpoint that R1 said tests lack. So a test run is first asked to stop at the end of a piece; freezing is the short emergency brake. A runner notes each passed test on disk as it ends. A run cut short is gone on from: same inputs, only passes, one holder at a time, and only a run that did not come to its
  end. A finished run clears its notes, so a suite run twice runs twice. First built in dev-setup's pytest runner; for other suites it belongs in testwalk (`resume`, its `batches.jsonl`), not in tman.
- **T4. Whole runs go to any machine with room.** This is N10 and finish-first; §17.1 found no gain in N10 under *bookings*. Under real use the replay finds the largest one, so it is measured again after T1.
- **T5. Small parts.** They shorten a run (6.1 to 3.5 min) and make a stop nearly free. On one machine they shorten no wait. testwalk's batches are the place for them.
- **Not built: skipping a whole run whose answer is known.** Of 567 finished runs that carried tree and command, none repeated a pair that had passed.
- **Not built either: skipping single tests whose inputs are the same.** 25 December, four machines, 15.7 h, 181.5 core-hours: runs of the same command on other content took 59.1 core-hours, but what had
  changed between them reaches nearly every test. In the .NET suites every repeat changed code or tests, and a test's inputs are the built assemblies, so nothing is proven unchanged. In the largest Python suite
  about 2% of the test files name nothing that changed, followed all the way (0.3 of 12.2 core-hours); counting only what a test file names itself, which proves nothing, it would be 7.9. Worth another look
  only with a record of the files each test really opens.

**Freezing, and the two problems §10 left open**

- *A frozen run's own timers go on.* A test that fails or times out in a part that overlapped a freeze is void and runs again; it is never counted as failed. A frozen run is stopped after 5 min.
- *A crash must not thaw it into a shortage.* The freeze is the kernel's (`cgroup.freeze`), so tman's death changes nothing; the next tman reads the state from the cgroup. A frozen process can still be killed.
- *What it holds.* A run that holds a counted slot, or whose owner waits for it inside another booking, is not frozen but stopped: frozen, it would keep a database from others for as long as it lies there (P3).
- *Memory.* Freezing frees nothing by itself; `memory.reclaim` on the frozen group pushes it out to swap. Where swap is short the run is stopped.
  Measured once, 25 December, on the 32-core machine, for a test process of 907 MB: frozen in 4 ms; 4.7 s to push it down to 120 MB of RAM (110 of them the compressed copy of what lay in swap); a run of 700 MB
  went through in that room under a cap of 1.2 GB for both; first sign of life 0.6 s after the thaw; nothing was killed. Its swap was at its cap of 900 MB, so swap, not time, is the limit.

**Agreed for the steps that act** (25 December). Two steps, each its own change, both off by default and only for the repositories the machine's config lists.

*First, ask only.* The run's room file goes to 0, and gets its room back when the shortage ends. Nothing is frozen or stopped, so a run that does not answer costs nothing but the line that says so.

- *Whose runs.* Only a run labelled `by=agent`. fleet-run writes it when it finds an agent's session, or when who started the operation says so. The `agent` label proves nothing, since every run has one: of 45 test runs in line on two machines
  only 3 named a session. Without the mark a run is the user's. Holds, builds and e2e runs are not asked; when nobody can be, the line gives the memory held per kind, a nested run's once.
- *Who follows.* The runner writes its pid and that process's start time to `runs/<id>.follows` and deletes it at the end. tman believes it only while that very process lives and belongs to the run; a bare file would outlive its reader,
  and the second command of a run would seem to follow. Not following is left alone.
- *Whose owner waits for it* inside another booking (`OuterId`, `ProvenWithin`): left alone, since stopping it fails its owner's step. An `OuterId` on the machine's other side counts as live, for this store cannot see it end.
- *Promised for its size:* not asked in this step.

*Then, stop.* One that follows but does not answer in time is frozen, or stopped where a freeze is no good (a counted slot, short swap).

- *The run comes back by itself, and tman does it:* the `tman run` that supervises it stays, takes its old place in line with 1.25 times what it had reached, and starts the same command with `TMAN_RESTART` set, which tells the test runner to go on from its notes.
  tman holds the place, the booking and the promise; fleet-run would join as a new run, and could not do it for one it did not start. fleet-run sees one run that takes longer. It acts only when the machine itself is gone.
  Only a run that follows its room file comes back like this, for only its command is known to go on where it was.
- *The limits it is judged by* are the machine config's when it joins the line again, not those of its first start.
- *Its clocks.* `max-time` counts all its starts together, without the waits between them. `queue-timeout` never ends a run that was given back: it would lose its place for having made room.
- *Promised for its size:* only when no other run may give way, at most once, and it keeps its place and its promise. Having just started it has worked least, so the usual choice would take the one that waited longest, every time.
- *The record.* Two lines in the stop log with the run's id: one before the stop, one with what came of it (ended, frozen, no answer). After a crash between them the first alone says that a stop was meant.

Before either acts, the numbers of the watching step are looked at.

**Invariants**

- `INV-T1 frozen-first`: while a run is frozen, no other finite run is admitted on that machine by measured room. So nobody starves behind the net, and INV-S1's bound counts a frozen run as in line.
- `INV-T2 frozen-ends`: a frozen run is thawed or stopped within 5 min.
- `INV-T3 proved-stays`: a stopped run's passed tests are not lost, except the one being written.
- `INV-T4 only-its-own-inputs`: a kept result is used only for the inputs it was made with.
- `INV-T5 one-holder`: of two runs that would go on from the same notes, one does; the other runs everything.
- `INV-R1` stays, with one more cause: a run is stopped or frozen for memory, never to give another its place. INV-S2, INV-F1 to F3, INV-I1 to I4, INV-D1 to D4 are untouched, and so are the promises, but for the one stop of a run promised for its size, which keeps its promise: T2 only takes work
  back when memory is short, and T1 changes a figure in the measured room, not the line.

- Model: `take-back.kdl` (asked, waiting at nothing, frozen, stopped, its machine gone and back, another machine going on); its twelve variants, each without one rule, must fail
  (`take-back-unprotected.sh`). Asking and stopping are built and off (below, each with a model of its own); freezing is not built.

**Built, and off: ask only** (`take-back "ask"`, `take-back-repos`; `TakeBack.cs`, `RoomFile.cs`). Three things the direction above did not say:

- *The file is the only record of the asking.* Whoever watches gives back what it finds asked, so a watcher that takes over ends what another began.
- *A wait has an end of its own:* 10 min, kept by the run's own tman, since the next watcher may be an older one that knows nothing of the file. Then the run is not asked again for 10 min.
- *A run that waits looks stalled.* The time counts neither as a stall nor toward `max-time`. Its history still learns the longer duration; that is a known error, on the side of caution.
  So is this: a run that gives no answer works on while its `max-time` stands still, up to 10 of every 20 min. The stall clock stands still too, it does not begin again: a hung run is still ended.
- *What it held stays its own.* The run's record says what it held and how long it was without (`roomHeldMb`, `roomWaitedSeconds`). Measured admission charges it at least that much, and the cores it booked,
  until it holds as much again, 10 min at most, and leaves the wait out of its age. Its projected end moves on by the wait too, for reservations read it. Without this a run past 1.5 times its median came back to a room that was offered to the line.

The room comes back in the look that finds the shortage over, before the line is let in, so nobody passes the run that gave way. Model: `take-back-ask.kdl`, four variants that must fail.

**Built, and off: stop** (`take-back "stop"`; `StopOrder.cs`). It asks as above. A run that still holds most of its room after 2 min is stopped, before another is asked. What the text above did not say:

- *Only where the line stays shut.* `pressure` and `floor` must be `on`: with gates that only observe, the stopped run comes back at once into the same shortage.
- *Only while jobs wait on memory,* or, since §23, while it is almost full. The floor closes on a forecast, a minute of growth, and the forecast mostly does not come true: on the 32-core machine it shut 67 times in a day,
  and in none of 91 closings over 43 h did use reach the limit within 2.5 min (23.6 of 26.8 GB at most; some of that because it shut). So a shut floor asks, which costs a wait, and starts nothing;
  a stop, which costs work, needs the shortage itself. A run that was asked early has had its 2 min by then and is stopped at once.
- *Twice at most*, so that a run ends some day. In one that comes back nothing is counted from before: it is asked again before it is stopped again.
- *Still following.* The tests may be over and the command at its next step. A run in which nothing follows the file any more is not stopped.
- *It keeps its project's slot* (`max-parallel`) in line, as every run does. Given back and taken again after the room, it could wait for the slot of a run that waits for that room.
- *What the command left up goes too:* the containers labelled with the run or with one nested in it, before it is back in line, for they hold memory and would meet the next start's own.
- *Nothing of it lives on.* A process that left the command's tree keeps its memory, and the name of the run's scope, so the second start would be refused. The run's own cgroup is emptied
  before the run is back in line. If that fails, the run ends with a reason of tman's own. Without a cgroup of its own tman sees only the tree; a caller's scope is the caller's to empty.
  One gap is known, from the code and not tried: a run with a scope of its own nested in one without `limit-mem`. Its tman dies with the outer tree, and a process that left the nested tree
  lives on in that scope and keeps its memory while the outer run waits. The second start is not held up by it, for the nested run then has a new id.
- *Its old place counts its running time.* `InLine` runs from the first `QueuedUtc`, so a run stopped after 20 min is past `backfill-until` at once and the line drains for it. Meant so: it has been set back once.
- *Only a run whose tman can take it back.* The record says so (`canGoOnLater`); one supervised by an older tman is only asked.
- *A run promised for its size is not stopped yet*, nor asked. The rule above for it (last, once) comes when promises by size are on anywhere.
- *`stops.jsonl`* has the line before the stop. If it cannot be written, nothing is stopped.
- `queuedSeconds` of a run that was stopped counts from its first joining, so it holds the time of its first start as well.

Model: `take-back-stop.kdl`, eight variants that must fail.

**A large waiter, 25 December.** A run predicted at 11.8 GB (40% of the 32-core machine) waited 54 min. It had no promise, for only `--reserve` makes one and §15's PM1 is not built.
From its 15th minute the line let 2 later runs past it, both under 70 s; `start-now` let 21 past, 41 GB booked in all. Meanwhile 8 to 19 GB were kept for growth, and use rose by 2.1 GB within 10 min in the
median and 5.5 GB at most (the machine's total once a minute, starts and ends included, so an estimate). By that measure it had room at half of the looks, the first 12 min after it joined. Three rules follow:

- *(a) Large runs are promised without asking.* This is PM1, with its share at a third or 35%, by the run's own history.
- *(b) `start-now` never delays a promised start; only the user can.* S6 says so and is only recorded where the machine has no window key. It also refuses nothing while the protected waiter has no
  projected start, and this one had none. A promise has a moment of its own, so (a) closes that gap. It must not be closed by refusing everyone behind a waiter that nothing will ever start (S6, *Never refused*).
- *(c) Who passed whom is kept.* The note of a pass must still be on the record after the waiter takes its admission over (`Arbiter.Adopt`), or no report can say why a run waited.

**How others do it.** Borg lets a reservation fall towards real use plus a margin after 300 s, runs about a fifth of its work in the room this gives back, and when a machine runs out ends tasks from the lowest priority up
([paper](https://research.google.com/pubs/archive/43438.pdf), §5.5, §6.2). Kubernetes ranks by use over request and by priority, and waits before it calls pressure over, against swinging
([docs](https://kubernetes.io/docs/concepts/scheduling-eviction/node-pressure-eviction/)). Meta pushes memory out in small steps, less as pressure rises
([article](https://engineering.fb.com/2022/06/20/data-infrastructure/transparent-memory-offloading-more-memory-at-a-fraction-of-the-cost-and-power/)). Bazel keeps results by the hash of an action's inputs
([docs](https://bazel.build/remote/caching)).

## 21. What a piece needs, and one pool of machines (proposed 25 December 2026)

Section 20 takes work back. This section says what a piece of work may ask for, and how our machines and GitHub's hosted ones become one pool. The user
approved the direction on 25 December. Nothing in it is built yet unless it says so.

**Who does what.** testwalk cuts the suite, knows what each piece needs, records its result. tman decides which piece starts when and where, and takes room back.
There is no second scheduler: a machine's tman is the only one that admits work there.

### 21.1 Needs

| Need | Kind | How it is met |
|---|---|---|
| cores, memory, disk | an amount | measured per piece, admitted by real use (T1, T2) |
| system (Linux, Windows, macOS), toolchain and version, browser, Docker, GPU | a fact about the machine | matched: a machine takes only what it can run |
| a port | an amount of one | the piece gets a free one; it never names a number |
| something there is one of | a class with one place (§6.1) | taken with the booking, all or none (§9), never waited for while holding |
| a service: Postgres, SQL Server, MySQL, Redis, SMTP | an amount of connections | §21.2 |

- `INV-N1 told-at-once`: a need that no machine in the pool can ever meet is an error when the run is submitted, with the need named. It never waits.
  A need that a known machine meets, but which is off at the moment, waits and says for which machine.
- `INV-N2 all-or-none`: a piece takes everything it needs in one step or nothing. That is what ended the gridlock of runs that held a booking while they waited for a database (§9, §8).

### 21.2 Services

*Not built, measured first (25 December 2026).* The project with the most database tests already shares one server per engine and machine, gives each test its own database, starts the servers on demand and allows 500 connections.
The Postgres servers' logs on four machines name no refused connection, and at most three of its runs were on one machine at once. MySQL and SQL Server were judged by the runs' own logs only, and one machine was not looked at.
So counting connections would gain nothing today. What follows is the rule for the day a server does run out.

testwalk already has Postgres and Keycloak this way: one container per host on loopback, a database per run cloned from a template, logins made on the host. That is kept and widened.

- *Life.* Off, starting, healthy, idle, stopping. The first piece that needs it starts it. Nothing is given an address before the health check passes.
  It stays warm for 10 min after its last piece (a first figure, to be measured), then stops. After a crash the next look finds it by its label and either takes it over or removes it.
- *Shared, but not mixed.* Each piece gets a database (Redis: a key prefix or a numbered database; SMTP: a mailbox) of its own, cloned from the template its migrations made once.
- *Connections are an amount.* A server with 100 connections, 10 kept for administration, and pieces that say 8 each, takes 11 pieces. The next one waits like one that lacks memory.
  A piece's login is limited to the number it said, so one that says too little fails itself and not its neighbours.
- *Its room counts.* The service books its own measured memory as soon as it starts; a piece that would start it needs that room too.
- *Whose it is.* Only containers this system made, known by its label. Never a project's own database, another container on the machine, or a client's or production database.
- *How a piece gets it.* Address and a throwaway login in its environment. The login ends with the piece.

**A stop and a freeze.** A piece with a service is **stopped, not frozen**. Frozen, it would keep its connections, and its open transaction would keep locks and old rows for everybody on that server for as
long as it lies there (P3). Stopping costs one piece. A piece that goes on, or runs again, gets a **fresh** database: what a stopped one left half written is never read.
The model (`service`, `piece`, `connections`) must show: no connection held by a stopped piece, no service stopped under a running piece, no database used twice, and the variant that freezes instead must fail.

### 21.3 GitHub's machines as part of the pool

*Not built, replayed first (25 December 2026, 4:00 AM to 6:50 PM, 2,755 runs).* A test, build or lint run of the public repository goes to GitHub after 5 minutes in our line. Hours waited by all runs:

| Rule | no hosted machines | half of the possible runs were public when they queued | all of them were |
|---|---|---|---|
| as today | 611 | 359 | 229 |
| whole runs on any machine, on fewer cores where needed | 247 | 182 | 145 |

Fewer cores on our own machines bring about as much as GitHub's machines could at best. After them the hosted machines add less than the factor of two this replay can be trusted for, so they come after that step has been measured in service.
Eight lanes do about as well as twenty. Assumed, not measured: 4 or 8 minutes of setup, cores 1.3 times slower, 3.5 of 4 cores usable. The replay starts with an empty line and is a third under the recorded waiting (931 h).
It describes tman 0.28.8 only: for 0.29.0 the same replay shows two to four times the waiting that was recorded, so these hours rank the rules for that day and promise nothing for a later version.
Only a commit that is already public when its run queues may go there. Unfinished work is never pushed for it.

- *Which work.* Public repositories only. Contents are read-only, there are no secrets, and a fork's run gains nothing by it.
- *How it takes pieces.* A job per lane of pieces, started with the list it is to run. Its results come back as the run's own artifacts, in the same form as ours, with commit and toolchain. A piece whose
  result does not come back has not run.
- *Network.* A piece there never reaches into our network: no tunnel, no open port, no login of ours. A database it needs is a service container on that runner. What can only be tested against something of ours stays here.
- *When.* Work goes there when our own wait is expected to be longer than the hosted start plus the fresh machine's setup. A cap on lanes at once keeps the other repositories' checks moving.
- *What exists.* BeagleTerm's merge batches are moving there already: Windows gave its verdict in 13 min against a median of 54, and the Linux integration tests took 12 min for the whole job, where the wait on our own machine alone was a
  median of 9 (one hosted round each). That path stays as it is; the pool adds the other suites and the shared report.
- *Known traps.* A cache saved on our runners does not unpack there. Tests that depended on the temp folder's length or on the account's shell profile failed there and were fixed.

### 21.4 Going down and up under way

A run named a file in `TMAN_ROOM_FILE` reads there what it may use now: `{"cores": 4, "memMb": 2048, "now": false}`, replaced whole by rename. testwalk follows it between two pieces, or at once with `now`, down to no piece at all, and up again.
This is T2's first step for suites whose runner understands it. For them it is better than a freeze: the memory is really given back, no test's own timer runs on, and what had reported stands.
tman must give room again or stop the run. A run left at nothing holds next to nothing, so it is not `frozen` in the sense of INV-T1: it counts as in line, at the
age it had, and a later run passes it as it would any waiter of that age (INV-S2). One that holds a counted slot or a service is not left waiting but stopped.

### 21.5 Swap for frozen runs

The 32-core machine already compresses what it swaps (zswap with zstd): on 25 December 907 MB of pages lay in 192 MB of RAM. A zram device would compress the same pages a second time, so it is not added.
What limits a freeze is the 8 GB swap file itself, because every compressed page also needs a place there. If the net shows that it runs full, a second swap file is added and removed at run time. Until then a run that would not fit is stopped, with its results kept.

---

## 22. Two versions on one machine

**Rule.** An update or a changed setting needs no drain, no idle moment, no paused queue, and ends no run. What is under way ends with the tman and the settings it
began with, what starts afterwards has the new ones, and both live with each other until the last of the old is gone.

**Now.** A tman is one process per run. Nothing central is replaced: at a swap the file at tman's path changes, and every process already started keeps the program it was
started from. So for as long as the longest run of the old tman, two versions read and write one store.

### 22.1 What they share, and what becomes of it at a swap

| Shared | Who writes it | At a swap |
|---|---|---|
| **A running run's record** | its own tman, whole, at every heartbeat | stays its own tman's. The other counts its cores, memory and slots as booked, and may ask it to end |
| **A waiting run's record, its place in line** | its own tman and whichever tman passes for the line, under the queue's gate | the place is `queuedAt` with the head starts, and is in the record. The run keeps its place whoever passes |
| **A reservation** | the pass, on the record of the run that has it | in the record (`reservedAt`): either version's pass keeps later runs behind it |
| **A hold** | any tman that hands over, releases or sweeps it; no process need be there | stays booked. Whoever releases it does so by the record |
| **The gate, the election, bucket and record locks** | the operating system, by file | names and meaning are the same in both; one pass at a time, of either version |
| **What a waiter starts its pass from** | the installer | its own program while that is at its path, else itself in process (`Arbiter.DefaultPassHost`): never what was put there since |
| **`tman.kdl` and `tman.d`** | the user | read again at each decision. A setting a tman does not know is ignored with a warning; a value it cannot read leaves its waiters on the last config that it could |
| **That last good config** | each pass, a file per queue **and version** (`LiveQueue.LastGoodPath`) | a waiter falls back to the latest copy that its own tman can read, whoever kept it |
| **Side files of a run** (`kill`, `starting`, `releasing`, hold use, room, stop and restart requests) | either | small texts; a word the reader does not know is skipped |
| **Host load, the machine's gate, the other surface's store** | the Linux and the Windows tman of one machine | the same rule: each reads the other's records as an other version's. The two sides may be swapped apart |

### 22.2 The compatibility rule

- **V1. How far back.** A tman shares a store with the two newest published releases, in both directions. CI runs every change beside them (`cross-version` in `ci.yml`) and is
  red before the merge when they do not get on.
- **V2. What a record change needs.** A new field may be added at any time if a tman that does not know it books, orders and ends the run as well as before, and if the run
  survives that the field is lost. From 0.30 a tman writes the fields it does not know back as it read them (`RunRecord.Unknown`); 0.28 and 0.29 drop them, and every version drops what is new
  inside a field it knows (`Waiting`, `Caps`). So what must not get lost is a field of the record itself, and only once those two are out of V1's reach. A **running** run's record is
  saved by its own tman from memory, at every heartbeat and in every version: what another tman has to tell it always goes into a side file.
- **V3. What must not be read by an older tman** gets a schema of its own, only for as long as it must not (`JointWaitingSchema`): an older one leaves such a record alone. It must be one that both releases of V1 leave
  alone or know, and a run may only be in it while it books nothing.
- **V4. A field, a file name or a lock is never given another meaning.** The new meaning gets a new name.
- **V5. A waiter's pass is made by the program the waiter is.** Nothing says that another one at its path can.

**Invariants.** **INV-V1** (never-overbooked): what is admitted stays within the budget whichever version made the passes. **INV-V2** (a-reservation-keeps-its-place). **INV-V3** (a-swap-ends-no-run).
**INV-V4** (a-waiter-can-always-pass): no waiter depends on what is at tman's path. **INV-V5** (a-newer-tmans-field-stays). **INV-V6** (an-older-waiter-keeps-a-config-it-reads).

**Verified by.** `swap.kdl`, with six variants that must fail; three of them are what 0.29 did (V5, V2 and the kept config). `tests/CrossVersion/swap.py` swaps this build and a release at one path, 20 times, with
runs, waiters, a hold and a reservation under way, and counts from times that the jobs write themselves.

**Falls short.**
- *A rule only the newer tman has* does not hold while an older tman's waiter passes: 0.29 does not know `promise-share`, so a run that reserves by its size may be passed in such a
  pass. It is the older rule, not a broken one; it ends with the last old waiter.
- *A waiter of 0.28 or 0.29* still starts its passes from its path. A new tman there makes them; a broken file there keeps it waiting until a tman is back.

### 22.3 The swap itself

`tman swap <file> --at <path>` (`Swap.cs`), which the installers use, asks nobody to be idle:

1. The new program is copied beside the old one and must say its version. Until here nothing has changed.
2. The old one is copied aside, and the new one renamed over it, so at no moment is there no tman. The Windows side of the machine is replaced in the same swap when it is given.
3. The new one is asked for what the old one answered a moment before: the live runs, the queues, the config's errors. Then it carries one small run through the store, unless the old one cannot either.
4. When it does not know what the old one knew, every side is put back, and the exit is 1. When it does, the copy becomes `tman.previous`, the way back.

**INV-V7** (what-stays-was-checked, undone-on-every-side). **Verified by** `swap-command.kdl` and `SwapTests`.

### 22.4 When a stop cannot be avoided

- *A change that breaks V2 to V4 on purpose.* The release raises `Swap.OldestShared`. `tman swap` asks the newer of the two programs for it, and only when the other is older **and** runs are
  under way does it refuse (exit 75, nothing changed) and ask for them to end. No release has needed it.
- *Windows does not replace a program that runs.* It is renamed aside and the new one renamed in, so for the moment between the two a new `tman` is not found. Runs under way do not notice.
- *The npm, PyPI and PowerShell Gallery packages* are put in place by their package managers, not by `tman swap`: nothing is checked or put back there. The rules above hold for them all the same.

---

## 23. One design: real use decides, runs can be taken back, one line for all machines (28 December 2026)

Sections 3 to 22 grew one rule at a time, each judged against the rules of its day. This section says what they add up to. Where it differs from them it is the one that counts;
what it does not name stays. It is judged as a whole, against a scheduler that knows every size and length and may move and stop work for nothing.

### 23.1 The rules

1. **Room is what is free now, less a reserve.** The reserve is the growth that can come before anything can be taken back: one look of the watcher where runs can be paused, 2 minutes where they can only be stopped, the
   whole growth where neither works. Runs that have just started count together at three quarters of what they may still take, the largest of them and every hold whole, until they have shown what they take (`StartingShare`): so many may start in one minute that they
   could take a third more than is kept for them, and what comes of that is ended by the pause;
   and the memory floor carries a growth on for 30 s, not 60 (`AheadWhereRunsAreHeld`). A booking is that expectation and the ceiling of a run, no longer a claim on room.
   (Replaces the sum of growth still to come in §7; T1.) *Where* means the machine, not the run: CI jobs and the user's own runs are never taken back, and are covered by the same reserve, for something else is. (`growth-reserve`,
   beside a margin of 10%; 15% until 30 December, when five hours on the 29 GB machine never had less than 5.3 GB available.) It is room for a start now and for no forecast: both projections of a waiting head's start keep every growth whole (INV-S2, §21), for by then it has come. Where the whole growth is less, that is kept.
   The longest waiter there is no memory for may take half the margin, one a pass and nobody else (`Room.Lend`): the margin is for what nobody
   foresaw, and kept whole against the head of the line it left that one waiting beside memory in no use. More than half is never lent, however many
   start one after the other, for each is judged by what is free then. Nor to a run without a history, or one that books less than such runs
   needed (`Measured.NeedIsKnown`): what it takes is itself what nobody foresaw. It waits for room that is free without the margin.
2. **Every run is safe to start, because it can be taken back.** Three steps, by how much memory is in use: over the *high mark* the run that has worked least and still grows is paused; over the *stop line*, or after
   5 minutes paused, it is stopped, keeps what it proved, and is back at its old place with a larger booking; over the stop line with nobody paused or growing, one run is stopped all the same. The last clause is new:
   without it a machine full of runs that no longer grow stays over its memory. (Built: `TakeBack.StopOne`, at 96% of the memory in use, one run at a time and 30 s apart, first one that stands still, if it frees enough; only a run that
   goes on where it was, and as every stop only with `take-back "stop"` or `"pause"`.) While a run is paused the machine takes nothing new (INV-T1).
3. **One line for the fleet.** A run has a place by the time it joined, and keeps it wherever it goes. The line gives the order and nothing else: whether a run starts on a machine is decided by that machine's own tman, from
   its own state. Of the machines with room it gets the one where it ends first.
4. **One machine at a time is kept free for a large run.** A run that has waited past its time has the machine on which it can start first kept for it: what is expected to end before that may still start there. Everything
   else runs on the others. A machine is kept only if the run fits there once all that ends has ended.
   While it waits there it still starts on another machine that has the room for it first, before any younger run, and the kept one is free with that.
   It moves for room only, never for a place in another line.
5. **A run that has outgrown every machine ends with that reason.** It is not put back in line, where it would wait for ever and keep a machine free for nothing.
   (On one machine nobody waits for ever: a run larger than its queue starts there alone, and one stopped twice stays. So tman ends none for it, which would end runs that could finish; it is the fleet line's to ask
   whether any machine is large enough.)
6. **Public work may go to GitHub's machines** when it has waited longer than a start there takes (§21.3 has the limits; they stay).
7. **Who only waits holds nothing.** An agent whose run is in line or running holds no agent slot; its run has room of its own.
   tman says no more for it than it does: `list --json` names the process that waits for a run (`runnerPid`), its agent's session, whether anybody waits at all (`detached`) and the run's state. Whether the agent
   does anything beside that wait only its terminal's keeper can see, so the judgement is BeagleTerm's.

*Tried and left out.* After a stop, keeping the larger reserve and judging newcomers at their whole need: for 15 minutes it changes nothing that can be told from chance, for 60 it nearly doubles the waiting.

*Tried and left out: the whole growth of what is never taken back.* Keeping it for CI jobs and holds beside the reserve is no safer (0 to 5 looks over a machine's memory, with it and without) and costs most of the gain: 67 h of waiting against 29 as
recorded, 114 to 169 against 43 to 44 with sizes wrong, about 5,000 against 466 to 587 at twice the work.

*Tried and left out: two lower limits of the reserve.* The largest single growth (a limit of T1, §21, which this replaces): 4 to 12% more waiting, 44 to 77% more at twice the work. A CI job whole for its first 10 minutes: 1.8 to 6 times
the waiting. Neither is safer: a machine is over its memory in 0 to 2 looks without them, and in 0 to 33 with them.

*Not built yet: judging a newcomer at 0.6 of its expected peak,* as the replay does. tman judges it at the whole. Replayed: 35 h against 29 as recorded, 53 to 59 against 43 to 44 with sizes wrong, about 1,000 against 466 to 587 at twice the work.

*Tried and left out: turns between agents.* Each further waiting run of one agent stands as if it had joined 30 to 180 s after that agent's last, and a machine is kept only for the first of them. The case: 28 December, one agent joins 25 runs of
4 cores and 4 GB within 20 minutes. Replayed with four such floods, turns change nothing that can be told from chance, also at twice the load. What helps is the rest of the design: of the runs that join in the two hours after a flood began, one in ten waits
over 3.1 min under today's rules and over 0.1 min under these; at twice the load 180 to 196 and 3.3 to 3.5.

### 23.2 Who does what

| Part | Where | What changes |
|---|---|---|
| Room, pause, stop | tman, on each machine | rules 1, 2 and 5; `LineView.Decide` is the one place that decides |
| The line of the fleet | fleet-run, on the hub | rules 3, 4 and 6: order, and to which machine a run is offered |
| Results that survive a stop | testwalk, and the pytest runner of dev-setup | a run started again goes on from its notes (T3) |
| Agent slots | BeagleTerm | rule 7 |
| Why is there idle room? | fleet-run, asked by the automatic review | 23.4 |

**The line needs no new service that a start depends on.** An offer is what fleet-run does today when it moves a run: it joins one machine's line, is admitted there or not, and leaves it before it joins the next. New is that the
run brings its joining time along, so that its age counts everywhere, and that offers are made in one order. (`tman run --line-since`. It
takes the place of that time, but behind the run this machine is kept for already: that one was told when it starts, by a line the newcomer was not in. Behind it in the line's own order, priority included, and
also when another queue or the machine's other side keeps the room; where that cannot be read it comes last. Not for `--exclusive`: its patience is with this queue, which did not empty for it.) If the hub does not answer, a run joins the line of one machine and waits there as it did before: worse placed, never
stuck. The hub keeps no room, and forgets nothing that matters: what it had offered is read from the machines. That is the answer to §17.1, which rejected a line that every admission depended on, under bookings that left nothing to gain.

**What a pause acts on.** The groups the run's processes really sit in, not only the one tman made for it. Every booked run has a group of its own already, from the machine's `limits`. fleet-run puts its command in a second one beside it, and a nested run
with limits of its own has one too. A pause freezes them all or none: half a run frozen would wait on the other half. A run with a process in a group it shares with anything else is not paused but stopped. An unbooked run is never taken back.

**What a pause may not leave behind.** Whatever is frozen is named in the run's mark before it is frozen, and that mark is the only list of it. So nobody deletes a mark without letting go first: not the run's own tman, not a sweep, not the
clean-up, and the watcher does the same at each look for the marks of runs that are over (an older tman ended them and knows no marks). Whether a run is one to hold is asked of its record on disk and its process twice: before the freeze, and
again after it, since it may have ended or been asked to end in between. A run that is asked to end while it is frozen goes on, to save its work. After 5 minutes it is stopped only where a stop would be allowed anyway, else it goes on.
*Not closed:* the watcher dies in the milliseconds between the freeze and its second look, and the run has ended just then. What had left that run's tree stays frozen, and no mark names it.

### 23.3 What must hold

| Concern | Why it holds | Model |
|---|---|---|
| Starvation | Places go by age and are kept over a move and a stop; past its time a run has a machine kept; a run no machine can hold ends (rule 5) | `fleet-line.kdl`, `take-back.kdl` |
| Fairness between projects and agents | Shares and head starts (§4) act on the place in line, which is now one line | those of §4 |
| Inversion | A run that others wait for inside a booking is not paused or stopped (`OuterId`); one that holds a counted slot is stopped, never paused | `take-back.kdl` |
| Backfill | Judged on the kept machine only, by expected ends (§6) | `backfill.kdl` |
| Deadlock | One offer at a time, so nobody waits in two lines; a pause ends within 5 min whatever happens | `fleet-line.kdl` |
| Promised start | A promise names a machine and is kept there; INV-R1 stays: nothing is stopped to give another its place | `promise` models of §15, `fleet-line.kdl` |
| One run on one machine | A machine starts a run only from its own line, and the owner has left it before it joins another | `fleet-line.kdl` |

### 23.4 One check from idle room to its cause

`fleet-run why` answers one question: something waits that could run and a machine has idle room, so what stands between them? It follows the chain and stops at the first link that holds: a machine (memory in use, cores in use,
disk, closed under pressure, kept for a large run), then the line (no offer made, pinned, no machine has the tools), then the backlog (no plan, a limit on agents, slots held by agents that wait), then the accounts (signed out,
limit reached). Each answer names its owner and what removes it. What it may remove by itself is listed there; the rest becomes a notice. The automatic review asks this instead of a question per part.

### 23.5 What the replay says

25 December 9:00 AM to 28 December 12:00 PM Central, 4,400 runs on four Linux machines, the largest with 29 GB. Machines give the cores they really had to give, and are closed when they were. "Sizes wrong" makes two runs in five need 1.5 or
2.5 times what is known of them; "twice the work" adds every run once more within half an hour. Three plays each, the range given.

| | Waiting, h | p90, min | Runs under 3 min: start within 1 min | Large runs: longest wait, min |
|---|---|---|---|---|
| Recorded | 290 | 10.6 | 68% | |
| Today's rules, replayed | 139 | 4.3 | 71% | 53 |
| **This design** | **29** | **0.1** | **95%** | **10** |
| the same, runs stay on their machine | 73 | 1.7 | 89% | 44 |
| the same, nothing is taken back | 37 | 0.3 | 92% | 19 |
| Ideal | 3 | 0.1 | 100% | 0.1 |
| *Sizes wrong:* today's rules | 142 to 163 | 5.0 to 5.4 | 69 to 70% | 39 to 60 |
| *Sizes wrong:* this design | 43 to 45 | 0.8 to 1.1 | 89 to 91% | 15 to 16 |
| *Twice the work:* today's rules | 9,390 to 9,730 | 194 to 203 | 25 to 27% | 461 to 519 |
| *Twice the work:* this design | 430 to 590 | 10 to 14 | 65 to 69% | 49 to 81 |
| *Twice the work:* with GitHub's machines | 210 to 260 | 3.6 to 5.0 | 73 to 76% | 27 to 57 |

**One reserve and a smaller budget cancel each other out.** The live tries of 28 December on the 29 GB machine changed two things at once: one reserve for all growth in place of every run's own, and a budget of 27 GB, later 26, in place
of 33. The last of them was no better than the old rules. Replayed afterwards on that machine's measured use and the recorded memory curves of its runs (835 runs; the reserve is 15% of the budget; hours waited):

| | 14 h, night and morning | 7 h, evening | Memory over 95% full, min |
|---|---|---|---|
| Every run's whole growth kept, 33 GB | 4.9 | 12.8 | 1.6 and 1.1 |
| One reserve, 33 GB (more than tman allows, see below) | 1.2 | 2.8 | 5.4 and 4.8 |
| One reserve, 28.2 GB, the most tman allows there | 3.2 | 9.4 | 4.2 and 5.3 |
| One reserve, 27.5 GB | 4.1 | 12.2 | 1.7 and 5.3 |
| One reserve, 27 GB | 4.4 | 12.5 | 1.0 and 5.8 |
| One reserve, 26 GB | 5.5 | 15.9 | 1.0 and 5.3 |

So the smaller budget ate the gain, which probably explains that try. Change one of the two at a time. This replay plays no pause, and it leaves out CI's place in the line, counted slots and the booking limit: the evening really waited 30 h
where it says 12.8. The comparison counts, not the hours. A budget above the memory limit of the pressure judge (95% of the machine) changes nothing for starts by real use where one reserve is set: `Measured.RoomOf` then takes the smaller of the two, which this replay does not.
A smaller budget does not make the evening safer: from 25 to 28.2 GB its memory is over 95% full for 4.9 to 5.8 min. Mostly two or three runs of 7 to 9 GB peak together there, whose growth one reserve does not cover.

*Tried and left out: a turn for the overdue run.* Past `backfill-until` a large run had the room kept for it, 30 min at a time: what gives way started only where both fit. Its model held, but it lengthens the wait it was meant to
cap. Eight plays each with shuffled arrivals on the 29 GB machine, without and with it, the means:

| | 33 GB | 30 GB |
|---|---|---|
| Small runs, hours waited | 55, 62 | 232, 307 |
| Large runs, hours waited | 124, 130 | 427, 479 |
| Longest wait of a large run, min | 62, 84 | 112, 184 |
| CI, hours waited | 32, 31 | 185, 164 |

*Tried and left out: lending a short run the room a large one needs only later.* For runs of up to 1.5 GB and 3 minutes, known from three earlier ones and back before the peaks: none of the 835 could borrow. Up to 3 GB and 5 minutes: 5, and
the waiting stayed the same.

**With 61 GB in the largest machine** (ordered; the design does not wait for it):

| | Today's rules | This design |
|---|---|---|
| As recorded | 53 h, p90 1.8 min | 19 h, p90 0.1 min |
| Sizes wrong | 50 to 54 h | 19 h |
| Twice the work | 380 to 410 h, p90 6 to 7 min | 54 to 66 h, p90 0.1 min |

**The ceiling.** The work of these three days took 11% of the cores. At 29 GB for 32 cores the largest machine runs out of memory long before cores: at twice the work it is memory that makes runs wait, and no order of the line changes that.
With 61 GB the cores become the limit, at about twice the work of today.

**What each part brings.** One line for all machines most, then the reserve, then the net, which also is what keeps the machine within its memory: without it 227 looks of 5 s found a machine over its memory, with it none.
Keeping the results of a stopped run halves the work lost (3.6 to 1.9 CPU-hours at most) and hardly changes the waiting. GitHub's machines bring nothing at the present load. With sizes wrong a machine was over its memory in 2 to 5 looks, each time because work from outside the line started at that moment.

*What it does not show.* Today's rules replay to half of the recorded waiting, so only effects of a factor of two or more count, and none of these hours is a promise. A run's cores are its mean, its memory comes in over the first fifth,
bringing a checkout to another machine takes 8 s, and the closings are those that happened under today's rules. What the machines' other sides do is taken from tman's samples. The figures in service decide.

## 24. Cores follow what runs lose (1 January 2027)

Too much memory in use ends work. Too much work for the cores only makes it slower, so there is no limit to keep, only an amount past which a start
costs the runs there more than it gives. That amount moves with the work, and the machine can measure it.

- **The measure** is the share of its time a run had threads ready and none running (`cpu.pressure` of its groups, `full`): the median over the runs, each
  counted once (`LostTime`). Runs at a CPU limit of their own in half their periods are left out. The first measure, `some` weighted by cores, let two
  browsers with far more threads than cores speak for a machine: 60% lost, where the other runs stood still for 3 to 15% (1 January, 7:40 PM).
- **The target** (`CoreTarget`) starts at the machine's cores. Under 7% lost and with somebody waiting it grows by a sixteenth every 15 seconds, up to 1.5
  times the cores. Over 20%, which makes a run take 1.25 times as long, and by three runs or more, it falls at once to 85% of the expected use, or of itself where more work than it allows runs already, never under
  75% of the cores, and rests for two minutes. In 30 minutes on four machines the median run lost 1 to 4% at 50 to 85% busy and 5 to 15% at 85 to 95%.
- **Yielding work (§25) is not in the expected use it goes by.** Counted there, tours filled the target and raised it to 48 of 32 cores while other runs were
  expected to use 26, and ten runs that came in two minutes found the difference free (2 January, 5:10 AM); the median run then stood still 30%.
- **Under three runs there is no verdict,** and the median is one run's own trouble. Nothing grows then, and after a minute the target goes back to the
  machine's cores step by step, from above and from below. On that day the two smallest machines never had three, so this changes nothing there; what
  would is a run held against its own usual level, which is not built.
- **Compared with the expected use,** never with the cores in use: those cannot pass the machine's, so a higher target would limit nothing.
- **For starts by the measured room only.** What fits the bookings starts as ever, under a low target too, so a target that stays low shuts nobody
  out for good: once the work that runs has ended, the next run starts by the bookings. Where the watcher's last word is old, nothing starts past the bookings at all.
- **What must hold:** it never makes a start wait that had room before, unless runs are slowed (`CoreTarget.Free`); a target nobody has filled does not grow;
  it does not go to and fro. What a start makes of the target is the model `core-target.kdl`, driven against the real program.
- **Not built,** and in no model: short runs that start one at a time under overload. Less CPU weight for background runs is §25.

With `"coreTarget": "on"` the judgement on thread switching keeps nothing out any more. Memory is judged as before. What a target above the cores adds is there only for work that can be made to give way again: an agent's run of a repository in `take-back-repos`, no service and none that takes a counted slot. Every other run starts by the cores the machine has. A waiter ahead is judged by the room there is for it, not by that of the run behind it.

## 25. Runs that yield take no cores from the others (2 January 2027)

A build machine had 22.7 of its 32 cores busy, 75 runs waiting and started none: the line was kept clear for a run of 8 cores, for 27 minutes, and most of the
running work was of priority -3, meant for time nobody else uses. Such work can run at a small CPU weight. Then the kernel gives the others their cores the moment
they want them, and there is nothing to wait for.

**The rule:** what a yielding run uses is not in use for a run that does not yield. Its memory is.

- **Who passes it on** is the process that waits and then starts the command. It says so in the record as it joins (`RunRecord.TellsItYields`), and nothing yields without
  that: after an update the new program admits runs whose own process is still the older one and would start them at the ordinary weight. The other way round, an
  older program that admits says nothing, so the run does not yield.
- **Who yields** is decided once, at admission (`RunRecord.Yields`), and told to the command as `TMAN_CPU_YIELDS=1`: priority below 0, label `cpu-weight=follows`, no
  service, no hold, no counted slot, not exclusive, not nested, on Linux where `measured` is `on`. The label is the promise of whoever starts the work that the weight is set. Without
  it nothing changes. A later `tman prio` changes no weight, so it does not change this either.
- **For a run that does not yield,** yielding runs book no cores (`Admission.ChargeFor`), and what they use and may still take is added back to the measured room
  (`Measured.Room.For`). The cores free of late rest on the watcher's busy readings; it writes the yielding runs' share with each, and a reading without one gives nothing back.
- **For a yielding run** they count as any run. Together they may be expected to use 1.5 times the machine's cores (`CoreTarget.DefaultMost`). The bound limits their starts
  only; what a core target adds is there for them too. They start on the cores free now: that these stayed free for 75 seconds (A9) protects the others, who lose
  nothing to a yielding run. Waiting for it left a machine of 6 cores half idle for a minute after each run that ended.
- **In the line** a yielding run is not held back to keep cores for a run ahead that takes them from it anyway. Memory is kept as ever.
- **It never keeps the line clear for itself,** neither cores nor memory, against a run that does not yield: not past `backfill-until`, not with a reservation, not in a
  class of runs, not before another queue (`Yielding.LetsPass`). Among runs that yield the line is as any line. A reservation goes to a run that does not yield first.
- **What the runs lose (§24)** is measured without them: they are meant to stand still.
- **Starved:** one that stood still for over 80% of its time for 5 minutes counts at its expected use (`CoreTarget.Of`) for everybody, until it is under 80% again.
  So the line lets it finish at some time. The watcher keeps the word, with a line in `pressure.jsonl` (`"gate":"yielding"`) per change.

What starts and waits by this is the model `yielding.kdl`, driven against the real program.

**Where the promise does not hold.** A run that does not yield can still wait for, or be slowed by, cores that only yielding runs use:

- **A weight acts only between siblings in the cgroup tree.** tman does not set it and cannot see it. In the scopes fleet-run makes it holds; against work in a CI slice, a
  container or a session of its own it says nothing, and there the yielding run takes its share like any other.
- While a yielding run is starved, as above.
- Room kept for the other surface of a machine, or for another queue, is kept as before, and the yielding runs of another queue are load like any other.
- With `coreTarget` off, the switching gate can shut because of yielding work, and it keeps everybody out.
- Memory goes by the line's order. A yielding run further forward still takes memory that is free when its turn comes, and one waiting behind it has to wait for more.
- Another queue's line cannot tell for whom room is kept, so a yielding run there keeps none, also not from yielding runs.
- A run that lacks nothing but cores by its booking and starts on measured room needs to know what was free of late. In the first 75 seconds of a watch nobody does.

## Appendix A. Evidence index

| Claim | Source |
|---|---|
| 104 / 378 min longest big wait (0.27), 61 / 137 (0.28), 16 shakes | tman PR #76 body |
| 20 runs behind a 10 GB run with 28 cores idle | tman PR #76 body; `Admission.PredictedEnd` doc comment |
| 28 runs behind one of 7.9 GB with 4.8 GB free | `Admission.KeepsTheHeadsStart` doc comment |
| sim charged holds 1.54× measured; 340 h → 174 h against 150 recorded | tman PR #78 body |
| CPU-bound runner plays 38 h against 65 recorded | tman PR #78 body |
| change factor: 55 GB-h booked for 25 peaked; cores used÷booked p90 1.78 → 1.14 | CHANGELOG 0.27.0; tman PR #77 body |
| 6,050 core-hours booked, 925 used (2026-12-04 to 15); estimates 5–6 min early over 1,893 waits | dev-setup `docs/fleet-scheduler.md` |
| finish-first saves 31 of 108 hours waited (replay) | dev-setup `test_fleet_run.py`, finish-first tests |
| promises kept 490/491; small h 28 → 43; idle GB-h 193 → 393; CI h 3.7 → 13.7 | early FleetSim plays (2026-12-20), before the PR #78 calibration |
| 22 cores booked on a 6-core surface by holds at the starvation bound | `Admission.Admits` comment; dev-setup `job-started.sh` header |
| a small run at position 2 with 16.8 cores and 6.7 GB free, the queue draining for an E2E run | fleet-run trace, 2026-12-20 |
| a user's terminal waited 5 h 23 min behind five agent slots | BeagleTerm branch `fix/user-spawns-start-at-once` commit message |
| the gridlock: test runs held a queue booking while waiting for a Postgres slot | dev-setup `docs/fleet-scheduler.md` ("One job, several queues") |

## Appendix B. Glossary

- **Drainer:** a waiter past `backfill-until`, or a reservation's holder (until it is past `B` it
  drains from joining).
- **Cutoff (`C`):** a drainer's projected start at the moment it began draining, plus the slip budget.
  After it, only fits-beside passes.
- **`T_pre`:** the latest actual end of the finite runs admitted ahead of a drainer before its cutoff.
- **Undrainable:** a hold or a service; the queue cannot wait for it to end.
- **Projected start:** when a waiter would start if every admitted run ended at its projected end
  (§1.6), holds and services standing for ever (unless S3 applies). A projection, not a promise.
- **Promise:** a moment by which a big or declared run starts, kept by refusing, from the moment it is
  made, whatever would cross it and take its room.
- **Intent id / attempt:** the identity of one logical submission, kept across moves; an attempt is
  one try at running it, numbered, and a retry after an end is a new attempt.
