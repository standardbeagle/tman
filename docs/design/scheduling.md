# Scheduling design: tman, fleet-run, BeagleTerm, testwalk

Status: proposed, 2026-12-20. Audience: the maintainer deciding what to build next.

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
| **Memory** | No. Too little memory means reclaim, swap thrash, and then the kernel or `limits` killing the job. | Admission must never knowingly overcommit memory. Measured admission still keeps a margin (`measured-margin`, 0.1 by default), and the floor and the pressure gate keep watch. |
| **Slots** (`slots N`, `--also-queue pg`) | No. A slot is a counted thing: a database, a device. | Counted exactly. Starvation never passes a slot cap (`Admission.Admits`, the final branch). |
| **Agent slots** (the daemon's 5) | No. An agent slot is the hub's attention and memory. | A cap for agent-launched work only. |

### 1.3 Job classes used throughout

The classes are disjoint. Each job falls in the first class that matches.

| Class | Definition (where it is decided) |
|---|---|
| **user** | A terminal or run the user started from the window, or a tman run given `prio`/`start-now` by the user. |
| **light** | Program named by `scheduler { light … }`, or own history of 3 or more runs with peak ≤ 256 MB, ≤ 0.25 cores and p90 ≤ 30 s (`LightLane`). |
| **CI** | Labelled `kind=ci` (a runner job's hold or its runs). |
| **promised** | Books at least 35% of the machine's cores or memory, or its project declares promises (0.29, `Promises`). |
| **big** | 5 GB or more, or 8 cores or more, booked. This is the replay's class (FleetSim `Score`), used for reporting. |
| **short** | Predicted median ≤ 3 min and not CI. Also a replay class. |
| **small** | Everything else that is finite. |
| **hold / service** | Books work tman did not start (`tman hold`), or never ends (`--service`). It is undrainable (`Admission.Undrainable`). |
| **exclusive** | Runs alone in its queue (`exclusive true`). |
| **nested** | Started inside a tman run, or inside a hold's work. It books nothing and runs on its parent's booking (`NestedAsk`). |

### 1.4 The constants that bound everything

These are the numbers the bounds below are made of. Changing any of them changes a bound, so a change
cites this table.

| Constant | Value | Where |
|---|---|---|
| Arbiter pass cadence / waiter backstop | 5 s / 10 s | `Arbiter.PassEvery`, `Admission.IdleBackstop` |
| Starvation bound `S0` | 5 min of line time (time the pressure gate held the line does not count) | `Admission.StarvationBound`, `Admission.InLine` |
| `backfill-until` `B` | 15 min by default, never under `S0` | `Admission.BackfillUntil` |
| Reservation lapse `R` | 30 min | `Admission.MaxReservationWait` |
| Queue timeout | 8 h | queue `queue-timeout` |
| Priority step / range | 5 min / ±9, which is ±45 min of line time | `Admission.PriorityStep`, `MaxPriority` |
| CI head start | 10 min where configured (`priority { kind "ci"; head-start "10m" }`, on the two busiest runners; at most 2 h) | `QueuePriority` |
| Light lane | 4 seats per queue, each at most 256 MB / 0.25 cores | `LightLane` |
| Unknown end | "its age again", at least 2 min | `Admission.PredictedEnd`, `Again` |
| Cap floor (CPU-capped admission) | half the predicted cores, and at least 1 | `Admission.CapFloor` (capped branch) |
| Measured margin | 0.10 of the budget (0.02 to 0.5) | `Measured.DefaultMargin` |
| Pressure reopen | 1, then 2, then 4 jobs, 30 s apart | README "A struggling machine" |
| Promise threshold / window | 35% of a machine / start within 20 min (sim default) | FleetSim `Setting.Big`, `Within` (0.29) |

### 1.5 Principles

Every policy below applies one of these.

- **P1. Aging, never lanes.** A precedence is a bounded shift of a job's line time (`Admission.LineTime`):
  the CI head start, `prio`, and the fair-share adjustment proposed in §4. A job that has waited
  longer than the largest shift is ahead of every newcomer, so precedence alone cannot starve
  anyone. Only three things bypass the line, and each is bounded on its own terms: the light lane
  (4 tiny seats), the user's `start-now`, and a hold of work that is already running.
- **P2. Local admission is authoritative.** See §1.1.
- **P3. Never hold while waiting.** A principal that holds a booking does not wait for another
  booking, slot or lock. If it must, the wait is bounded and everything is released on timeout. This
  is the one rule that rules out deadlock (§8). It was learned the hard way: a test runner gridlocked
  the 32-core runner by holding a queue booking while it waited for a Postgres slot.
- **P4. Compress cores, never memory.** Overcommit and cap cores; book memory at a prediction that
  errs high, with a margin.
- **P5. Projections err late, and nothing is unprojectable.** Every projected end is the long end
  (p90, the stretched duration of a capped run). A job with no estimate gets a pessimistic one
  (its age again), not "unknown", because "unknown" froze the line (§3).
- **P6. Overcommit is expected; waiting is the signal.** Bookings over budget or a run over its
  booking are recorded for the predictions and alarm nobody. Action is taken on waits, sustained
  slowdown, or a severe spike (§14).
- **P7. Offline is normal.** Every fleet action survives a machine sleeping, a network moving, or
  either end restarting. A timeout never loses work silently (§11).

---
## 2. Prior work this replaces or keeps

- dev-setup `docs/fleet-scheduler.md` ("One scheduler for the fleet", a proposal) was scored by four
  reviewers over four versions. Its median rose from 6.0 to 6.7, short of the target. Kept from it:
  the owner table, the fixed Windows/WSL memory split, "no lock across a call between sides", and its
  firm-job delay allowance, which becomes the slip budget of §3. Dropped: the Monte Carlo line
  simulation (50 to 200 draws for every admission). Its result can be had from the p90 projections
  tman already makes, plus a slip budget charged with the delay that really happened. The gate
  between sides and freezing stay out of scope until their open problems close (§10).
- The replay notes of the 0.28 work (FleetSim, tman PR #78) list six sim scenarios. All six are in §18.

---

## 3. Starvation and aging

**Owner:** tman, per machine. fleet-run only moves a waiter that tman reports starved.

**Now.**
- *Line order.* A waiter's place is its line time (`Admission.LineTime`): the time it joined, less
  the CI head start, less `prio` × 5 min. `Admission.Position` and every reader order by it. P1
  holds: no shift exceeds 45 min plus the CI head start.
- *Backfill.* A later run may pass an earlier waiter that cannot fit. Against a plain waiter it
  passes unless both histories say it would still be running when the waiter could start
  (`BackfillEndsFirst`, `onlyWhenItFits`).
- *Draining.* From `backfill-until` (15 min) a waiter **drains** the queue (`Admission.Drains`), and
  so does a reservation's holder from the moment it joins. A drainer is passed only by a run
  predicted to end first (`BackfillEndsFirst`), or by one taken to run for ever that still leaves the
  drainer's projected start no later (`KeepsTheHeadsStart`, 0.27).
- *Starvation bound.* Past 5 min of line time a waiter starts as soon as no finite run is admitted,
  even beside holds, services and outside load, one admission past the budget
  (`Admits`, the `starving && onlyUndrainable` branch). Time the pressure gate held the line does
  not count (`InLine`).
- *Unknown ends* (0.28, PR #76). An admitted run with no history, or past its p90, is projected to
  take its age again, at least 2 min (`PredictedEnd`). A CI job's hold ends as that job has. Before
  this, one such run made every start unprojectable, and nothing passed.
- *Reservations* lapse after 30 min (`LapsedReserver`).

**Falls short.**
1. *No total bound once a waiter drains.* Each pass is judged on projections. Every error that
   lengthens the drainer's wait goes uncounted: a passer over its p90 (one in ten by definition), an
   admitted run over its median, a hold admitted past, outside load that grows. A stream of passers,
   each harmless on paper, adds up. The replay notes say so directly: "Per-pass bounds alone starve
   big jobs (100 × 3 min)." Recorded: the longest big-job wait in the fleet replay was 104 min on the
   recorded week under 0.27, and 378 min at 1.5× load. 0.28 cut those to 61 and 137 (PR #76, 16 shaken
   plays). Shorter, but still unbounded.
2. *A lapsed reservation drains nothing, ever.* `Drains` excludes a lapsed reserver even past
   `backfill-until` ("waits as a plain waiter that drains nothing — starving or not", README
   Reservations). A big run that asked for priority ends up below a plain waiter of the same age.
3. *A head behind a never-ending hold.* `StartEta` projects holds and services never to end, so a head
   whose missing memory is held by a container or agent hold has no projected start that "fits".
   `KeepsTheHeadsStart` then refuses every passer, while the starvation rule would start the head
   beside the hold the moment the finite runs end. The projection does not model the rule. The
   replay notes record this as the priority inversion actually seen (§5).
4. *The queue timeout is the only hard bound, and it drops the job.* After 8 h a waiter ends as
   `queue-timeout`. The outcome is right (`infra-failed`), but nothing warns before it. The
   state review's `waited-past` and fleet.py's 15/45 min alerts are fleet-wide and generic.
5. *Pressure time is excluded without limit.* A machine whose gate stays closed for hours accrues no
   line time, by design. It needs its own alarm, or the waiter stays at the head for nothing.

**Policy.**
- **S1. Everyone drains by `B`.** A finite waiter drains from `backfill-until` at the latest. A
  lapsed reservation stops draining early, but it drains again at `B` like any other waiter. (A hold
  still drains nothing: its owner's work may be queued behind it.)
- **S2. A slip budget per drainer.** When a waiter starts to drain, tman stamps its projected start
  `P0` on its record. From then on, a later run may pass only if (a) the existing per-pass rule
  allows it, and (b) the drainer's *realised* slip, `max(0, now − P0)` while it still waits, is below
  `slip-budget` (default 5 min). Once the budget is spent, nothing finite passes that drainer. Only
  three things still get past it: the light lane, the user's `start-now`, and a hold of work that is
  already running. This is EASY backfill's assumption ("passers end when predicted") with its error
  charged to a budget, the firm-job allowance of the earlier proposal measured instead of simulated.
- **S3. Project the rule, not just the resources.** A drainer past the starvation bound whose
  blockers, once the finite runs end, are only holds, services and outside load is projected to start
  at the last finite end (`fits` = true). That is when `Admits` would start it. Passers can then be
  judged against it, and the head is no longer unprojectable for want of a hold's end.
- **S4. Every class has a bounded wait and an alarm before it.** The bound is stated as a function of
  what was running when the waiter drained, since a 40-min suite ahead of you is a real wait:

  | Class | Target (p90 of wait) | Hard bound | Alarm |
  |---|---|---|---|
  | user (window terminal) | 0 | not queued by the agent cap; a tman run of the user's uses `start-now` | — |
  | light | next pass (≤ 5 s) | lane full: the 4th seat frees within 30 s (p90) | guard closed > 5 min |
  | short | ≤ 2 min at 1× load | as small | 3× target |
  | small | ≤ 10 min | `B` + D + slip budget | 2 × `B` |
  | CI | ≤ 5 min | small's bound less the head start | 10 min (runner watch: 600 s) |
  | big | ≤ 20 min | `B` (or 0 with `--reserve`) + D + slip budget | 45 min (fleet.py "severe") |
  | promised | starts by its promised moment | promised moment + slip budget | promise missed (§15) |

  D is the longest remaining run time, at the moment the waiter drained, of the finite runs it waits
  on. It is bounded per run by `--max-time`, `limits`, or the run's own end.
- **S5. A queue timeout is reached only through an alarm.** At half the queue timeout, tman marks the
  waiter `overdue` in `tman queue --json`, and fleet-run's state review raises it, naming the reason
  from the wait note (§14).

**Invariants.**
- `INV-S1 drains-by-B`: a finite waiter with line time ≥ `B` is a drainer.
- `INV-S2 slip-bounded`: no admission made after a waiter began to drain leaves that waiter's
  realised slip above the slip budget, except a light-lane, user start-now, or running-hold admission.
- `INV-S3 starving-starts`: a waiter past `S0` with no finite run admitted is admitted at the next
  pass, unless a slot cap, an admitted exclusive run, the peer surface's work, or the guard holds it.
  This holds in `Admits` today.
- `INV-S4 aging-bounded`: for any two finite waiters a, b, if a joined more than 45 min + head start
  before b, then a is ahead of b.

**Verified by.**
- Model: extend `tests/Statewalk/models/backfill.kdl` with a `Slip` machine (Within, Spent), a passer
  that overruns its p90, and a lapsed reserver. Add invariants `slip-bounded` and `drains-by-B`. Add a
  `head-behind-hold` world for S3: one admitted finite run, one hold, a head that fits only once the
  finite run ends.
- Sim: **stream-of-shorts** (100 runs of 3 min, one every 30 s, behind a 10 GB head on a 32-core
  runner). Pass if the head's wait is ≤ D + slip budget + `B`, and short-run p90 ≤ 2 min.
  **never-ending-hold** (a container hold holding the head's missing memory, plus the recorded short
  stream). Pass if the head's start ≤ last finite end + 1 min, and passers run meanwhile. The recorded
  week at 1× and 1.5× load, 16 shakes: longest big wait must not exceed 0.28's 61/137 min, and CI p90
  must not rise more than 25% (the rollback rule PR #76 already states).

---

## 4. Fairness across projects, agents and the user

**Owner:** tman decides order on each machine. fleet-run decides how much of the fleet a project may
hold at once. The daemon decides the agent-launch cap. The user sits outside all three: see the
user's precedence below.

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
  "a project over 60% of a side's cores or memory starts nothing more" was never built.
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
- **F1. Dominant-resource share, per owner, per machine.** For each owner (the `repo` label, then the
  `agent` label inside it), tman keeps a decayed sum of what that owner's admitted runs *used*: core
  seconds and MB-seconds, with a 1-hour half-life, each divided by the machine's budget. The owner's
  dominant share is the larger of the two (DRF). The data is already on the records (`CpuSeconds`,
  memory curves), and each machine judges its own contention, which is where the contention is.
- **F2. Fairness is aging too (P1).** An owner's deviation from an equal share among the owners
  currently waiting or running shifts its waiters' line time by at most ±15 min:
  `Δ = clamp(k × (share − fair), −15 min, +15 min)`, with k chosen so that a 2× fair share is
  +15 min. It is applied in `LineTime` beside the head start and `prio`. The aging bound of `INV-S4`
  becomes 45 + 15 min + head start. Nobody starves for it, and a lone project is never held back,
  since with one owner the fair share is 100%.
- **F3. A fleet-wide share cap in fleet-run.** No project may hold more than 60% of the fleet's
  booked cores or memory while another project's runs wait. Over that, fleet-run places its new runs
  last: it does not refuse them, it chooses the runner where they hurt least. This is the earlier
  proposal's 60% rule, moved to the layer that sees the whole fleet.
- **F4. `prio` belongs to the user; aging belongs to tman.** `tman prio` and `start-now` record who
  asked (they already log it). The daemon offers them only on the user's click. fleet-run's
  `keep_place` stops raising `prio`: a waiter already ages in tman, and a moved waiter keeps its
  original join time (§11). An agent may still set `prio` ≤ 0 on its own runs (yielding is always
  allowed). A positive `prio` from a non-user caller is logged and refused once the identity plumbing
  exists (§14).
- **F5. The user's precedence is capacity, not order.** The user never competes in the line. The user
  gets (a) the `user-reserve` on each machine, which no queue may book, (b) window terminals that
  never wait for the agent cap, and (c) `start-now`, the one way past the line for a run. Nothing an
  agent does can take those away.

**Invariants.**
- `INV-F1 fair-shift-bounded`: |Δ| ≤ 15 min for every waiter. With one owner, Δ = 0.
- `INV-F2 no-agent-promotes`: no waiter's priority is above 0 unless the user set it.
- `INV-F3 user-reserve-unbooked`: Σ booked ≤ budget − user reserve, except through the lone-run rule
  or a running hold, as today.

**Verified by.**
- Model: a new `fairness.kdl`, with two owners, one flooding, the other arriving late, and a
  `Share` machine (Under, Fair, Over). Invariants: the late owner's first run is ahead of the
  flooder's later runs within one step, and `fair-shift-bounded`.
- Sim: **one-project-flood** (one project submits 200 short runs at once on the recorded week).
  Pass if the other projects' p90 wait rises no more than 20% against the week without the flood,
  and the flooder's own total wait is no more than FCFS gave it plus the shift bound.
  **mixed-dimensions** (the CPU-bound and memory-bound runners played together). Pass if neither
  dimension's heavy owner holds a dominant share above 2× fair for more than 30 min while others wait.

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
- **I2. CI ages; it does not jump.** Drop the `--running` re-book. A CI hold gets the 10-min head start
  (P1) and, as a hold, never waits for its own work. If CI must start within N minutes, the runner's
  project declares promises (§15) and gets a promised start, which is admitted by the same rule as
  everything else and counted in the budget.
- **I3. Exclusive runs carry a time limit.** `exclusive true` requires `--max-time` (default 2 h), so
  the inversion it causes is bounded by a number on its record.
- **I4. The projection models the starvation rule** (§3 S3), so a head behind a hold is projectable
  and passers fill the gap safely.

**Invariants.**
- `INV-I1 no-self-wait`: no waiter is the descendant, or the same work, of an admitted hold.
- `INV-I2 ci-in-budget`: a CI hold is admitted only by `Admits` (or as a running hold of work that
  already exists, which books it in full).
- `INV-I3 exclusive-bounded`: every admitted exclusive run has a finite `MaxTime`.

**Verified by.**
- Model: extend `hold.kdl` with "the owner starts work": the work must run without a second
  admission (`no-self-wait`). Add an exclusive run with a time limit to `admission_lane.kdl`.
- Sim: **never-ending-hold** (§3). **ci-burst**: 20 CI holds in 2 minutes on the 12-core runner
  beside the recorded week. Pass if no booking exceeds the budget through the CI path, and CI p90
  ≤ 10 min with the head start alone.

---

## 6. Head-of-line blocking and backfill correctness

**Owner:** tman.

**Now.** `Arbiter.Pass` walks the line in order and admits every waiter that `Admits` allows. What may
pass an earlier waiter:

| Earlier waiter | A later run may pass if … | Code |
|---|---|---|
| plain, before `B` | it fits now, and not both histories say it would still run when the earlier one could start | `BackfillEndsFirst(onlyWhenItFits)` |
| drainer (past `B`, or a reservation) | its p90 ends before the drainer's projected start, **or** the drainer's projected start (booked and measured) is no later with the passer running for ever | `BackfillEndsFirst`, `KeepsTheHeadsStart` |
| exclusive, before `S0` | any finite run that fits | `Admits`, exclusive branch |
| any | a light run (4 seats), a hold of running work, a `start-now` | `LightLane`, `HeldRunning`, `Arbiter.Pass` |

Earlier passers count as staying for ever (`PassedIt`), so two passers cannot each spend the same gap.
This is the strongest guarantee tman gives, and statewalk checks it: `backfill.kdl`
`no-passer-keeps-the-head-out`, `nor-do-several-together`,
`nobody-passes-a-head-without-a-projected-start`.

In the classic terms: before `B`, tman does *aggressive* backfill. After `B` it does EASY backfill
with one reservation (the head's) and a "fits beside" extension. Conservative backfill, a
reservation for every waiter, is not used. It would hold far more capacity idle, and the line is
short-lived.

**Falls short.**
1. *The bound is per pass, not in total* (§3, falls short 1).
2. *A head with a reservation and nothing in its way still idles the machine.* A drainer whose start
   is unprojectable (behind a hold, §5) refuses every passer. One recorded case: a small run, 2 cores
   and 0.8 GB, sat at position 2 on a runner with 16.8 free cores and 6.7 GB free memory for over
   3 minutes, because the queue was "draining for" an E2E run (fleet-run trace, 2026-12-20).
3. *Measured and booked projections can disagree.* A passer must move neither
   (`KeepsTheHeadsStart`), which is safe. But `expectedStartAt` (measured) and `predictedStartAt`
   (booked) are both reported, and a reader cannot tell which one the line will honour.
4. *CPU-capped runs stretch.* A capped run's end is its prediction × predicted ÷ granted cores
   (capped admission branch). It is projected correctly, but a stream of capped passers is slow by
   construction, and each one spends slip.

**Policy.**
- **H1. Keep EASY plus "fits beside".** Keep the per-pass rule exactly. Add the total slip budget
  (§3 S2). That is the whole delay bound for passes: *the sum of the delays every pass after the
  drain moment caused the head is at most `slip-budget`, measured, not projected.*
- **H2. A short-run pass is a pass, not a lane.** The proposed rule, "a run predicted under N minutes
  may pass a drainer", is admitted only as a case of H1: it spends the drainer's slip budget, and it
  never passes a promised run whose moment it would cross (§15). Without that, 100 runs × 3 min starve
  the head even though each one is "short".
- **H3. Name which projection a drainer is waiting on.** The wait note carries `projectedStartBy:
  booked | measured`, the earlier of the two, which is what `KeepsTheHeadsStart` protects.

**Invariants.** `INV-S2 slip-bounded`, and the three `backfill.kdl` invariants, kept.

**Verified by.**
- Model: `backfill.kdl` plus the `Slip` machine (§3). Add an overrunning passer: with the budget
  spent, the next passer must be refused.
- Sim: **stream-of-shorts** (§3), **short-run-pass** (the proposed rule, at N = 3 min, with and
  without the slip budget). Pass if, with the budget, the longest big wait stays within 0.28's figures
  while short p90 improves. Without the budget the sim is expected to show the starvation the replay
  notes predict.

---

## 7. Admission vs. overcommit

**Owner:** tman.

**Now.**
- *Booked admission:* a run's cost is its prediction (memory: p90 peak × 1.1, or the latest peak if
  higher; cores: p90 of mean cores; `History.MemHeadroom`). Fallbacks, in order: key, shape, work,
  stem (0.28), pooled, few (highest of 2 runs × 1.25), queue default.
- *Measured admission* (`Measured`, 0.24): free memory = budget − in use − what admitted work may still
  add (`restPeakMb` from each run's memory curve) − margin. Free cores = budget − busy cores − cores
  of runs too new to show. On (`measured "on"`) on two runners, observe elsewhere.
- *CPU-capped admission* (branch `feat/cpu-capped-admission`): a run whose memory fits but whose cores
  do not starts at the free cores, held there by a CPU quota, never under half its prediction or under
  1 core. Memory and slots are booked in full.
- *The guard:* the pressure watcher closes admission on memory stall or CPU thrash. The floor closes
  it when memory in use plus a minute of growth passes 95%. Reopening is gradual (1, 2, 4).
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
2. *Two surfaces on one machine can each admit in the same instant* and oversubscribe by one admission
   per surface (README "One machine, two surfaces"). Bounded and documented, but it is memory.
3. *The CPU-capped stretch is a guess.* Stretch = predicted ÷ granted cores assumes linear speed-up.
   A test phase near 1 core (PR #77: builds peak 9 to 16 cores, the test phase about 1) runs at its
   normal speed when capped. That errs late, which is safe (P5), but it spends slip budget it did not
   use.
4. *Bookings still far exceed use where measured admission only observes.* 6,050 core-hours booked
   against 925 used (2026-12-04 to 15). The ratio has improved since, but it is not re-measured.

**Policy.**
- **A1. Cores: compress.** Admit on measured cores (with the pressure guard), cap with quotas, and
  let CPU-capped admission start memory-fitting runs. CPU overcommit is acceptable until the
  pressure watcher says thrash (> 2 queued threads per CPU **and** > 3× the usual switches).
- **A2. Memory: admit on prediction plus margin, never on hope.** Measured admission stays guarded by
  the floor. The margin is tuned only by the state review, within [0.05, 0.30], at most 20% a step
  (`review_subjects/fleet.py`).
- **A3. A memory emergency has a victim policy, decided by tman** (§10). When the floor is breached
  *and* memory stall passes the pressure threshold, tman ends one run: the youngest finite run that
  is not a user run, not promised, not a hold, and furthest over its booking. It ends as
  `infra-failed: memory-shed`, and fleet-run retries it once elsewhere. That beats the kernel picking
  the largest process, which is usually the run that has done the most work.
- **A4. Stretch by measured core use.** A capped run's stretch uses the run's own history of mean
  cores, not its booking: stretch = max(1, p90 mean cores ÷ granted).
- **A5. Overcommit alarms only on its effects** (§14): waits, sustained slowdown, or a severe spike.

**Invariants.**
- `INV-A1 memory-never-capped`: a capped admission books its memory in full (cpu-cap.kdl
  `memory-in-full`, kept).
- `INV-A2 guard-wins`: while the guard is closed nothing new is admitted, except a running hold
  (admission models, kept).
- `INV-A3 one-shed-at-a-time`: tman ends at most one run per emergency, then waits for the next
  pressure reading.

**Verified by.**
- Models: `admission.kdl` and `cpu-cap.kdl`, kept. Add `memory-shed.kdl`: Floor (Open, Breached),
  Stall (Low, High), three runs with flags (user, promised, hold). Invariants: only an eligible run
  is shed, and at most one per reading.
- Sim: **peaks-together** (the recorded week with every run's peak aligned in its first minute: the
  sim's existing "over the host" index). Pass if over-host hours do not rise against measured
  admission off. **capped-stretch**: compare the projected and real ends of capped runs in the replay.
  Pass if the median projection error is under 25%.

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
| Nested run needing a slot its parent lacks | yes | **present**: the parent's booking stays while the child waits for the slot | argued absent: no slot holder ever waits for cores (README) | safe only if every slot is taken through tman; a `flock` taker breaks it |
| A hold whose owner's work queues behind it | yes | **present**: the hold books, its work waits in the same line | broken by the starvation rule: a starving waiter starts beside holds, and holds drain nothing (`Admits`) | live, but the work waits up to `S0` behind its own booking |
| fleet-run move | — | none: a move is `kill --queued`, then join elsewhere; it moves only on a confirmed cancel (`move.kdl` `moved-only-when-cancelled`) | — | safe |
| BeagleTerm leases (whole machine) | yes | a lease holder may then wait in that machine's tman queue | not modelled | **unknown**: bounded by the 2-min TTL only if the holder stops renewing |
| testwalk batch holds | yes | first hold waits; extras use `AdmitsNow` and a 10 s wait, so no blocking wait while holding (`SlotCapacity`) | — | safe on one machine |
| A `flock` taken inside a booking (the five gridlock) | yes | **present** | present across queue + lock | deadlocked a 32-core runner once; removed by moving to `--also-queue` |

**Falls short.**
1. P3 is a memory, not a check. The gridlock happened because a runner script held a booking while
   it waited on a lock. Nothing stops the next script from doing the same.
2. Leases compose with queues in an unmodelled way. A lease holder that then queues in tman for that
   machine holds the machine while it waits. The lease model covers the lease alone.
3. The hold-then-work wait (row 5) is live but slow. The work waits up to 5 min behind its own
   booking unless the labels match (§5 I1 removes it).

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
  and the state review as `held-while-waiting`.

**Invariants.**
- `INV-D1 no-hold-and-wait`: no principal is both admitted in queue Q and waiting in queue Q′
  (or on a lease) unless the wait is bounded and releases the admission on timeout.
- `INV-D2 gate-order`: every pass takes gates in sorted order (holds today).
- `INV-D3 progress`: from every reachable state in which some waiter fits an empty machine, some
  admission eventually happens (a liveness property, checked by TLC).

**Verified by.**
- Models: a new `gang.kdl` with two queues, two joint runs taking A+B and B+A, a nested run with a slot
  its parent lacks, and a lease. Invariants `no-hold-and-wait` and `progress` under TLC (statewalk's
  `check` covers safety, TLC liveness). `also-queue.kdl` is kept.
- Sim: **joint-runs** (AlsoQueues across two queues, the replay notes' scenario 5). Pass if no state
  persists in which a waiter fits and nothing is admitted for more than one pass interval.
  **stuck-hold** (a hold whose owner never exits and never uses CPU). Pass if the idle-hold rule
  frees its cores within 2 h and the detector flags it within 10 min.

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
- **G3. A real cross-machine gang, if one ever appears, is a promise on each machine.** The coordinator
  asks each machine for its earliest start (`expectedStartAt`), picks the latest of them as the gang's
  moment T, and asks each for a promise at T (§15). It holds nothing until T. At T it commits in a
  fixed order (by machine name) with a bounded wait. If any machine misses, it releases all and
  re-plans. This is reservation-then-commit, which breaks hold-and-wait. Build it only if the records
  show 5 or more such jobs a week (the earlier proposal's threshold).
- **G4. testwalk's drain is per worker.** A worker that voids 3 batches in 10 min drains its machine
  (as Phase 1 does), and its unreported tests go back to the front of the shared queue with that
  machine avoided. It never retries on the same machine in a loop.

**Invariants.**
- `INV-G1 no-partial-gang`: no coordinator holds an admission on machine m while waiting for one on
  m′ ≠ m, except inside the bounded commit window of G3.
- `INV-G2 voided-work-moves`: a test voided on worker w is next tried on a worker ≠ w, if one exists.

**Verified by.**
- Models: testwalk's `batches.kdl` is extended to two workers on two machines, with a machine that
  goes away (`voided-work-moves`, `given-up-drains`). `gang.kdl` (§8) checks G3's commit window.
- Sim: **suite-across-machines**: a 40-min suite split into 20-s batches over the recorded week, with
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
  a frozen job's own timers keep running, and a crash must not thaw it into a shortage.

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
- **R2. One exception: memory shedding** (§7 A3). It is decided by tman, ends one eligible run per
  emergency, and fleet-run retries the run once on another machine. It never ends a user run, a
  promised run or a hold.
- **R3. CPU pressure compresses, never kills.** On CPU thrash, tman may lower the CPU quota of runs
  admitted CPU-capped, back toward their floor. Since cores are compressible this is safe, and it
  reverses when the pressure clears. Freezing stays out until its two open problems are solved.
- **R4. `drain` for maintenance.** `tman drain [--until T]` stops admissions on the machine and
  publishes `draining: maintenance` in `tman queue --json`. fleet-run then places nothing there and
  moves its waiters away. Running runs finish. The machine reports `drained` when nothing finite is
  admitted. A promise whose moment falls inside a maintenance drain is moved to another machine, or
  marked missed with the cause `maintenance` (§15).

**Invariants.**
- `INV-R1 no-scheduling-kill`: no run ends with a tman-chosen cause other than `memory-shed`.
- `INV-R2 drain-admits-nothing`: while drained for maintenance, only running holds are admitted.

**Verified by.**
- Models: `memory-shed.kdl` (§7). A new `drain.kdl` with Machine (Open, Draining, Drained), runs
  in flight, waiters and a promise. Invariants `drain-admits-nothing`, `drained-only-when-empty`, and
  `promise-moved-or-missed-with-cause`.
- Sim: **maintenance-drain**: drain the 32-core runner for 2 h in the middle of the recorded week.
  Pass if no run is lost, its waiters start elsewhere within one reprobe interval (45 s), and every
  promise there is either moved or reported missed with the cause.

---

## 11. Distributed concerns

**Owner:** fleet-run for placement, moves, retries and the fleet view. tman for exactly-once admission
on its machine. The daemon for leases and durable delivery of user actions.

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

**Policy.**
- **N1. Placement proposes; admission disposes** (P2). Double placement is harmless by construction:
  both runs queue, and tman orders them. What must never happen is a double *start* (N3).
- **N2. Damp the herd.** Finish-first scores each runner with the run's own expected start *plus the
  runs this placer has already sent there in the last reprobe interval*. It breaks ties within 60 s
  at random, not by rank. The move check uses the target's `expectedStartAt` for this run's size,
  never 0.
- **N3. Exactly-once start.** A run is admitted on at most one machine. Every move is kill-then-confirm,
  as today. A run's identity is its `frun` id plus an *intent id* that the client mints once per
  logical submit and passes on retries. A runner refuses to start an intent it has already started
  or finished (idempotent submit), and answers with that run's record instead.
- **N4. A move keeps its line time.** tman accepts `--joined-at T` from fleet-run on a move, capped at
  now − 0 and never earlier than the run's first join. The run takes its age to the new runner, and
  `keep_place` is retired.
- **N5. Relative times on the wire.** `tman queue --json` adds `now` (the runner's clock) beside every
  absolute time, plus `expectedStartInSeconds`. Placers compare seconds, never two clocks. A reading
  whose `now` differs from the placer's clock by more than 2 min is marked skewed and placed last.
- **N6. Partitions re-place.** When the runner kills a queued run for lifeline silence, it records
  `cancelled: caller-gone`. A client that reconnects and finds that re-places the run with the same
  intent id and line time. A *started* run whose client is gone keeps running (offline is normal)
  and its outcome is collected on reconnect from the run's record.
- **N7. Backoff with jitter for everything that retries:** base 2 s, factor 2, cap 5 min, full
  jitter. That covers probes of a silent host, cancel confirmation, and re-placement after a
  partition.
- **N8. A returning machine ramps.** After a machine was unreachable for more than 10 min, its tman
  reopens admission gradually (1, 2, 4 per pass, the pressure gate's ramp), and fleet-run moves at
  most a quarter of the fleet's waiters to it per reprobe interval.

**Invariants.**
- `INV-N1 runs-once`: a run (intent id) is started on at most one machine (`move.kdl` and
  `silent-run.kdl` `never-on-two-hosts`, kept and extended to intent ids).
- `INV-N2 place-kept`: a moved run's line time on the new runner equals its line time on the old one.
- `INV-N3 no-lost-wait`: every queued run either starts, is cancelled by its owner, or is re-placed.
  None ends as an unreported `caller-gone`.

**Verified by.**
- Models: `move.kdl` with an intent id and a client crash between submit and acknowledgement
  (`runs-once`). A new `partition.kdl`: client, runner and link (Up, Down). A queued run during
  Down, a started run during Down. Invariants `no-lost-wait`, `runs-once`, and
  `started-run-survives-partition`.
- Sim: **burst-after-return**: take the 32-core runner offline for 2 h at a busy hour, then bring it
  back. Pass if its admissions in the first 5 min follow the ramp, no over-host spike occurs, and the
  waiters on other runners drain within 20 min. **herd**: 10 placers submit the same size at the same
  second. Pass if, with N2, no runner receives more than its fair share +1 when two runners have
  equal expected starts. **skew**: one runner's clock 5 min fast. Pass if its offers are compared on
  seconds and placement does not change.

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

- Across machines: fleet-run moves a waiter that another runner admits now, and lends an idle owner
  machine after 2 min (`lend.kdl` `owner-keeps-half`). The state review flags `waiting-with-room`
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
   on the recorded week. A guard that holds room for a moment 20 min away is conservative backfill,
   with conservative backfill's cost.
3. *No bin-packing.* Placement prefers the runner with the most free memory (`rank_hosts` step 3).
   That spreads small runs over every runner and fragments the large holes that big runs need.

**Policy.**
- **W1. Work-conserving except for named reasons.** Inside a machine, capacity may sit idle while a
  waiter fits only for one of these reasons, and the wait note names it: the guard is closed, a
  drainer's projected start would slip (within its slip budget), a promise's moment would be crossed,
  an exclusive run holds the queue, or a slot cap. Anything else is a defect.
- **W2. Pack small, spread big.** For a run that fits now on several runners, fleet-run picks the
  runner where it fits with the *least* room left over (best fit), keeping large holes for big runs.
  For a run that fits nowhere now, it picks by finish-first (N2). This is the classic best-fit rule for
  fragmentation. It is chosen only if the sim shows big-run waits fall with no rise in small-run p90.
- **W3. Promises guard late, not early.** A promise's guard applies only within the promised run's
  `lead` (its own p90 duration, at most 20 min) before the moment, not from when the promise is made.
  Before that the line works normally. This is how the promise rule of §15 differs from the guard
  played in the early FleetSim runs (§15).

**Invariants.**
- `INV-W1 idle-has-a-reason`: if a waiter fits the measured room and is not admitted at a pass, its
  wait note carries one of W1's reasons.

**Verified by.**
- Model: the admission models gain the reasons as observed fields, and `idle-has-a-reason` is checked
  in every world.
- Sim: the recorded week, comparing idle core-hours and GB-hours while waiting, per setting. FleetSim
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
  queue default. A filtered test run learns only from filtered runs (0.28). The replays: the stem level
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

**Policy.**
- **E1. Errors are charged where they land.** A duration error spends the slip budget (§3). A memory
  error is caught by the floor and the shedding rule (§7). Neither is allowed to become an unbounded
  wait or an OOM victim nobody chose.
- **E2. Censored data raises, never lowers.** A run that hit a quota, a limit, a cap or a cut counts as
  "at least this much" for that resource. It may raise a prediction and never lower one. This
  generalises the capped-run rule and the earlier proposal's clean-run rule.
- **E3. Calibrate the sim before trusting it for a rule.** A sim result is evidence only on machines
  whose played-against-recorded hours are within 20%. The 32-core runner is (174 against 150). The
  12-core runner is not, until busy cores are recorded (PR #79). Rules that act mainly on cores wait
  for that.
- **E4. Track the projection error the line uses.** Each admission logs the passer's projected end
  and each drainer's projected start, and each end logs the real time. `tman predict --errors` gains
  `--projection`, which reports the bias of the ends that backfill relied on.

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
- **O1. One reason vocabulary, decided by tman.** Every waiter has exactly one primary reason, from:
  `fits-next-pass`, `behind-line`, `draining-for <id>` (with slip spent), `promise-guard <id>`,
  `reservation <id>`, `exclusive <id>`, `memory`, `cores`, `slots <queue>`, `outside-load`,
  `guard <pressure|floor>`, `peer-busy`, `maintenance`. The daemon shows it as written.
- **O2. One ETA.** `expectedStartAt` is the honoured projection: the earlier of booked and measured,
  matching `KeepsTheHeadsStart`. `predictedStartAt` stays for one release as a deprecated alias. The
  daemon stops making its own estimate.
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
- **O4. Overrides belong to the user.** `start-now` and positive `prio` are the user's. tman records
  `by` on both. fleet-run passes the identity it got (BeagleTerm's window, or an agent's process
  token). tman honours a positive `prio` or a `start-now` only from the user, and an agent's own
  `prio ≤ 0`. Until the identity is plumbed, a non-user positive priority is logged as a finding in
  the state review.
- **O5. The launching agent hears first** (the over-use rule, kept). The user hears when the agent
  cannot resolve it, or for an SLO breach that no agent owns.

**Invariants.**
- `INV-O1 one-reason`: every waiter in `tman queue --json` has exactly one primary reason, and it is
  consistent with the pass (a waiter whose reason is `fits-next-pass` is admitted at the next pass,
  unless a newer event changed the room).
- `INV-O2 user-overrides`: no `start-now` or positive `prio` takes effect without `by = user`.

**Verified by.**
- Model: the admission models observe the reason. statewalk compares it with the oracle (`Arbiter`)
  at every step.
- Sim: the sim emits the reason for every second of every wait. The recorded week's breakdown of
  waited hours by reason is the report the maintainer reads first.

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
- Played results (early FleetSim runs of 2026-12-20, the recorded week, 8 shaken plays, before the hold calibration of PR #78,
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
2. *Guarding from the moment of the promise* holds room up to 20 min early (the table above).
3. *The bypasses are unaccounted.* `start-now`, the light lane and a hold of running work can each cross
   a promise. Nothing records which one broke it.
4. *Nothing says what a missed promise means:* who is told, whether it is made again, and how it counts.
5. *Promises can crowd.* Several promises on one machine, each 35% or more, cannot all be kept within
   20 min, and nothing caps how many are made.

**Policy.**
- **PR1. Eligibility.** A run is promised when it books ≥ 35% of the machine's cores or memory (by its
  prediction, not a flag), or its project declares `promise true`. Runs of 20 to 35% get the front of
  the line within their `lead` (a bounded head start, P1), not a promise. Both thresholds are settings.
- **PR2. The moment.** On join, tman computes `Earliest` beside what stands. The promise is
  `By = max(join + within, Earliest)` (within = 20 min). It never promises what its own projection
  says it cannot keep. The moment is stored on the record in the machine's clock, with
  `promisedInSeconds` on the wire (N5).
- **PR3. The guard starts at `By − lead`.** Before that the line runs normally, with the promised run
  as an ordinary drainer (S2). From `By − lead` (lead = the promised run's p90, capped at 20 min),
  `Keeps` decides every admission. This is W3.
- **PR4. An unprojectable promise never freezes.** If `Earliest(p)` is null only because undrainable
  work stands (holds, services), S3 applies: p is projected to start at the last finite end, beside the
  holds, as the starvation rule would start it. If it is null for any other reason (no finite run will
  ever free enough), the promise is withdrawn with the cause `infeasible`, the run becomes an ordinary
  drainer, and that is reported. Nothing else is refused for it.
- **PR5. One guard at a time, earliest moment first.** A machine guards the earliest promise. Later
  promises keep their moments, which already account for the earlier one (`Keeps` orders by moment).
  A project that declares promises is still subject to the fair-share shift (F2), so declaring
  everything earns nothing beyond the declared runs' own guarantee.
- **PR6. The bypasses, in order of precedence:** a hold of running work is always admitted (the load is
  already there); the user's `start-now` is honoured; a light run passes only if its p90 (≤ 30 s) ends
  before the moment. An agent's `start-now` never crosses a promise. Any bypass that does cross one is
  recorded as the cause when the promise is missed.
- **PR7. A missed promise** is a promised run that has not started by `By + grace` (grace = 2 min, one
  pass interval and a little more):
  - Recorded on the run: `promise {by, startedAt, lateSeconds, cause}`. The cause is one of
    `overran` (an admitted run passed its projected end), `held-running`, `user-start-now`, `guard`
    (pressure or floor), `peer-busy`, `maintenance`, `infeasible`, or `moved`.
  - Made again once: a new moment at the next `Earliest`, ahead of every later promise. A second miss
    is not followed by a third promise; the run stays a drainer with its slip budget spent.
  - Reported: the state review counts misses by cause. Alerts: a miss later than 15 min, or 2 misses
    on one machine in an hour. A single short miss is a finding, not an alert (P6).
  - Not a failure of the run. Its outcome is its own (the vocabulary rule).
- **PR8. Placement.** fleet-run sends a promised run to the machine with the earliest promised moment
  (PR2 from each probe). Once a machine has promised a run, fleet-run does not move it unless the
  promise is withdrawn or missed. A move cancels the promise (cause `moved`).

**How promises interact with the other concerns.**

| Concern | Interaction | Rule |
|---|---|---|
| 1 Starvation | a promise is the strongest drain; it must not starve others | guard only within lead (PR3); slip budget for the plain drain before it |
| 2 Fairness | declared projects could crowd the guard | fair-share shift still applies (PR5); one guard at a time |
| 3 Inversion | a promise behind a never-ending hold | S3/PR4: projected beside holds, never freezes |
| 4 HOL / backfill | the guard is conservative backfill for one job | `Keeps` is the pass rule inside the lead; EASY + slip outside it |
| 5 Admission | promised claims and standing runs use predictions | capped runs stand to their stretched end; measured room may admit past bookings but never past `Keeps` |
| 6 Deadlock | a promise holds nothing | none needed |
| 7 Gang | a cross-machine gang is promises at one moment | G3 |
| 8 Preemption | a promise never preempts | a maintenance drain moves or misses it (R4) |
| 9 Distributed | a promise is local; placement reads it | PR8; moment in the machine's clock, seconds on the wire |
| 10 Utilisation | guards idle capacity | PR3 limits the idle window to `lead` |
| 11 Prediction | p90 ends decide every pass in the guard | an overrun is a miss with cause `overran`; feeds the projection-error report (E4) |
| 12 Observability | the user sees the moment and misses | reason `promise-guard <id>`; `promisedAt`/`promisedInSeconds` per waiter |

**Invariants.**
- `INV-P1 kept-or-caused`: every promised run starts by `By + grace`, or carries a miss cause from PR7.
- `INV-P2 no-freeze`: while a promise exists, a newcomer that ends before the moment, or fits beside it
  at the moment, is never refused on the promise's account. A promise with no projected start is
  withdrawn, never left to refuse everything.
- `INV-P3 guard-late`: no admission is refused on a promise's account before `By − lead`.
- `INV-P4 agents-do-not-cross`: no admission by an agent's `start-now` crosses a promise.

**Verified by.**
- Model: a new `promise.kdl` with a promised run (Waiting, Guarded, Started, Missed), a standing
  finite run (Runs, Overran, Ended), a hold, a passer (Short, Long, Light) and the user's start-now.
  Invariants `kept-or-caused`, `no-freeze`, `guard-late`, `agents-do-not-cross`. The admission oracle
  (`admission.py`) gains the promise check.
- Sim (FleetSim, calibrated as in E3): the recorded week and 1.5× load, `big = 0.35, within = 20`, with
  PR3's late guard against the early guard. Pass if promises are kept ≥ 99%, small-run hours rise no
  more than 15% against no promises, and idle GB-hours rise no more than 25%. **promise-behind-hold**:
  pass if the machine keeps admitting passers that end in time. **two-promises**: two 40% runs joining
  a minute apart: pass if both moments are honoured or the second is moved forward to its real
  `Earliest` at join.

---

## 16. Gaps, ranked by harm

Harm is judged by what the user loses: hours waited, work killed, or the fleet's word broken. Each gap
has the smallest change that closes it.

| # | Gap | Harm | Smallest change | Owner |
|---|---|---|---|---|
| 1 | No total bound once a waiter drains: passes are judged on projections, and their errors accumulate | big runs wait 61 to 137 min in replays (longest), unbounded in principle; blocks 0.29 | **Slip budget** (S2): stamp `P0` when a waiter drains, refuse passes once `now − P0` > 5 min. One field on `RunRecord`, one test in `Admits` | tman |
| 2 | A head (or a 0.29 promise) whose start is unprojectable because a hold stands in its way refuses every passer | idle machine while runs wait; with promises, the whole machine | **Project the starvation rule** (S3/PR4): in `StartEta`, a starving head blocked only by undrainable work fits at the last finite end | tman |
| 3 | CI holds re-booked `--running` past the budget after 300 s | uncounted overcommit (22 cores booked on 6); memory risk on a busy runner | Remove the re-book in `job-started.sh`. Rely on the CI head start, and on promises if a project declares them | fleet-run |
| 4 | No memory victim policy | the kernel ends the biggest run, usually the one with the most work done | **Shed one** (A3): youngest eligible run furthest over its booking, `infra-failed: memory-shed`, one per pressure reading | tman |
| 5 | Finish-first herds placers onto one runner, and the move check ignores the target's queue | the 31 of 108 hours it saves can be lost to herding; flapping | N2: add the placer's own recent sends to the target's ETA, break ties at random, use the target's `expectedStartAt` in the move check | fleet-run |
| 6 | Queued runs lost on a partition; no idempotent submit | a run silently not done, or done twice | N3/N6: an intent id minted per submit; a runner refuses a second start of an intent; the client re-places a `caller-gone` cancel with the same intent | fleet-run, tman |
| 7 | A lapsed reservation never drains again | a big run that asked for priority waits behind a plain one | `Drains`: a lapsed reserver past `B` drains like any other waiter (one condition) | tman |
| 8 | Precedence is self-service: `prio 9` for anyone, and `keep_place` raises every waiter to 9 | priority stops meaning anything; aging counted twice | Retire `keep_place`; a move passes `--joined-at` (N4). Record `by` on prio and start-now (O4) | fleet-run, tman |
| 9 | No fair share between projects | one project's flood takes a runner | F2: decayed DRF share as a ±15-min line-time shift | tman |
| 10 | A hold's own work queues behind it unless labels match | work waits up to 5 min behind its own booking, double booked | I1: export the hold's `TMAN_RUN_ID` from the CI hook and from the daemon's agent holds | fleet-run, daemon |
| 11 | Three ETAs and lossy wait reasons | the user cannot tell why a run waits or when it starts | O1/O2: one reason vocabulary and one honoured ETA from tman; the daemon displays them | tman, daemon |
| 12 | No maintenance drain | runs lost when a runner is taken down | R4: `tman drain`, read by fleet-run's probe | tman, fleet-run |
| 13 | Absolute times compared across machines | a skewed clock misplaces runs | N5: `now` and seconds beside every time in `tman queue --json` | tman |
| 14 | Exclusive runs without a time limit | one run can hold a queue indefinitely | I3: require `--max-time` (default 2 h) for `exclusive` | tman |
| 15 | Leases plus queues: a lease holder that then queues is unmodelled hold-and-wait | a whole machine idle behind its own holder | D2: bound the wait with release, and model it in `gang.kdl` | daemon |
| 16 | Placement spreads small runs, fragmenting big holes | big runs wait for holes that exist only in sum | W2 best fit for runs that fit now, after a sim shows it helps | fleet-run |
| 17 | Projection bias is unmeasured per pass | slip is spent without anyone seeing why | E4: log projected and real ends; `tman predict --errors --projection` | tman |
| 18 | The user-start bypass is on an unmerged branch, and the window claim is unverified | the user's terminal can still wait behind agents on main | merge `fix/user-spawns-start-at-once`; the identity plumbing of O4 covers the claim later | daemon |

---

## 17. The changes in flight, judged against this design

| Change | Fits? | Verdict |
|---|---|---|
| **0.28** (PR #76): stem level, focused runs, unknown end = age again, CI hold ends as its job, `expectedStartAt`, sizes past use × 1.25, nested-ask warning | yes. The unknown-end rule is P5; the cold-start levels are §13; the nested warning serves P3 | **Ship**, with its rollback rule (revert the unknown-end commit if CI p90 wait rises > 25%). Add `now`/seconds to the new `expectedStartAt` (N5) before fleet-run depends on it |
| **Change factor off cores and duration** (PR #77) | yes: a feedback fault fixed (§13, E1) | **Ship** |
| **CPU-capped admission** (branch `feat/cpu-capped-admission`, no PR yet) | yes: compress cores (A1); judged by `Admits`; memory in full | **Ship with two changes:** stretch by measured mean cores (A4), and default it to `observe` on machines where the sim is not yet fitted (E3: its replay did not reproduce the 12-core runner, whose simulated waits were ten times the recorded). `on` where measured admission is on |
| **FleetSim** (PR #78) and **busy cores** (PR #79) | yes: the verification infrastructure of §18 and the calibration of E3 | **Ship first.** Every other rule's evidence depends on them |
| **Proposed short-run pass** (a run predicted under N min may pass a drainer) | only as a case of the slip budget (H2) | **Change, then wait** for gap 1. As a standalone per-pass rule it is the "100 × 3 min" starvation the replay notes warn about |
| **0.29 promises** (`Promises.cs`, FleetSim settings) | yes in purpose; three defects | **Change, then ship after gaps 1 and 2:** guard from `By − lead` only (PR3), withdraw rather than freeze when unprojectable (PR4), record miss causes (PR7). Do not adopt `ciowed`: it cost everyone and broke promises in the played weeks |
| **finish-first placement** (dev-setup, uncommitted on `feat/finish-first`) | yes: placement proposes (N1), and the replay says it saves 31 of 108 hours | **Change, then ship:** herd damping and the target's ETA in the move check (N2), seconds not clock times (N5). Keep line time on a move (N4) in the same change, which retires `keep_place` |
| **User spawns start at once** (BeagleTerm branch) | yes: F5 | **Ship** |
| **testwalk Phase 2** (shared batch queue) | yes, if it follows G1 | **Write it down first**, with `no-partial-gang` and `voided-work-moves` as its model invariants |
| Freezing, the cross-side gate (earlier proposal) | not yet | **Wait.** Their open problems stand (§2) |

**Order of work:** (1) PR #78 and PR #79. (2) One tman PR with the slip budget, S3 and the lapsed-reserver
fix: the 0.29 prerequisite, gaps 1, 2 and 7. (3) Ship 0.28 and PR #77. (4) CPU-capped admission, with
its changes. (5) 0.29 promises, with PR3, PR4 and PR7. (6) finish-first, with N2, N4 and N5. (7) fleet-run
intent ids and partition re-placement (gap 6) and removing the CI re-book (gap 3). (8) Memory shedding,
fair share, maintenance drain, one reason vocabulary. Each step ships with its model and sim scenario
from §18.

---

## 18. Verification plan

### 18.1 What each tool can prove

| Tool | Proves | Cannot prove |
|---|---|---|
| statewalk `check` + TLC | safety invariants over every interleaving of a small model; TLC adds liveness (`progress`) | anything about time or numbers beyond the model's abstraction |
| statewalk `run` (driver) | that the real tman / fleet-run follows the model, step by step, through the CLI | timing-dependent behaviour the CLI cannot drive (no clock control) |
| `BackfillTests`, `CpuCapTests`, unit tests | the arithmetic of projections and passes | interaction over hours |
| FleetSim (`tman-replay sim`) | waits, promises kept, idle capacity and over-host time over recorded weeks, under any setting, with shaken and scaled load | slowdown under contention; outside CPU load (until PR #79's data); partitions and clocks (it is one process) |
| `tman-replay predict` | prediction error by source | the scheduling consequences of that error |
| fleet-run's pytest + models | placement, moves, lifelines, silent hosts | fleet-wide waits (FleetSim does that) |

### 18.2 Models to add or extend

| Model | Repository | New invariants | Concern |
|---|---|---|---|
| `backfill.kdl` + `Slip`, lapsed reserver, head behind hold | tman | `slip-bounded`, `drains-by-B`, `head-behind-hold-projectable` | 1, 4 |
| `fairness.kdl` (new) | tman | `fair-shift-bounded`, `late-owner-served-within-a-step` | 2 |
| `hold.kdl` + owner starts work | tman | `no-self-wait` | 3, 6 |
| `admission_lane.kdl` + exclusive with a time limit | tman | `exclusive-bounded` | 3 |
| `memory-shed.kdl` (new) | tman | `shed-only-eligible`, `one-shed-at-a-time` | 5, 8 |
| `gang.kdl` (new): joint runs A+B/B+A, nested slot, lease | tman (lease half in BeagleTerm) | `no-hold-and-wait`, `progress` (TLC liveness), `no-partial-gang` | 6, 7 |
| `drain.kdl` (new) | tman | `drain-admits-nothing`, `drained-only-when-empty`, `promise-moved-or-missed-with-cause` | 8 |
| `move.kdl` + intent id, client crash | dev-setup | `runs-once` (by intent), `place-kept` | 9 |
| `partition.kdl` (new) | dev-setup | `no-lost-wait`, `started-run-survives-partition` | 9 |
| `sizes.kdl` + Censored | tman | `censored-raises` | 11 |
| admission models + observed reason | tman | `one-reason`, `idle-has-a-reason` | 10, 12 |
| `promise.kdl` (new) | tman | `kept-or-caused`, `no-freeze`, `guard-late`, `agents-do-not-cross` | 13 |
| `batches.kdl` + two workers, machine lost | testwalk | `voided-work-moves`, `given-up-drains` | 7 |
| agent-slot queue (new) | BeagleTerm | `the-user-never-waits` (on the branch), `fifo-among-agents` | 2 |

Each model is checked with its protection removed as well, and must fail there, as the race models
already are (tests/Statewalk/README "Race models"). A model that passes without its protection proves
nothing.

### 18.3 Sim scenarios, including adversarial ones

Every scenario runs on the recorded week (2026-12-17 12:00 to 12-20 22:30) and on 12-18 to 12-20, at
1× and 1.5×, 16 shaken plays, and reports per class: n, p50, p90, max, hours; promises kept and late;
over-host hours; idle GB-hours and core-hours while someone waited; CI hours; unserved. Results count
only on machines whose played-against-recorded hours are within 20% (E3).

| Scenario | Construction | Pass criterion | Concern |
|---|---|---|---|
| **recorded** | the week as recorded | longest big ≤ 0.28's (61 / 137 min); CI p90 ≤ +25% | all |
| **stream-of-shorts** (adversarial) | 100 runs of 3 min, one every 30 s, behind a 10 GB head on the 32-core runner | head wait ≤ `B` + D + slip budget; short p90 ≤ 2 min | 1, 4 |
| **short-run-pass** | the proposed rule at N = 3 min, with and without the slip budget | with: longest big within 0.28's; short p90 better. Without: shows the starvation | 4 |
| **never-ending-hold** (adversarial) | a container hold holds the head's missing memory, plus the short stream | head starts ≤ last finite end + 1 min; passers run meanwhile | 1, 3 |
| **stuck-hold** (adversarial) | a hold whose owner never exits and never uses CPU | its cores freed within 2 h (idle-hold rule); flagged within 10 min (D4) | 6 |
| **ci-burst** | 20 CI holds in 2 min on the 12-core runner | no booking over budget via CI; CI p90 ≤ 10 min | 3 |
| **one-project-flood** (adversarial) | one project submits 200 short runs at once | others' p90 ≤ +20%; the flooder's wait ≤ FCFS + shift bound | 2 |
| **mixed-dimensions** | CPU-bound and memory-bound runners together | no owner's dominant share > 2× fair for > 30 min while others wait | 2 |
| **peaks-together** (adversarial) | every run at its peak from its first minute | over-host hours no worse than with measured admission off | 5 |
| **capped-stretch** | replay capped admissions | median error of projected capped ends < 25% | 5, 11 |
| **joint-runs** | AlsoQueues over two queues | no state where a waiter fits and nothing is admitted for > 1 pass | 6 |
| **suite-across-machines** | a 40-min suite as 20-s batches, 1 to 4 workers | finish time falls with workers; other classes' p90 ≤ +10% | 7 |
| **worker-lost** | a worker's machine goes offline mid-suite | every test reports once | 7, 9 |
| **maintenance-drain** | drain the 32-core runner for 2 h mid-week | no run lost; waiters start elsewhere within 45 s; promises moved or missed with cause | 8 |
| **burst-after-return** (adversarial) | the 32-core runner offline 2 h at a busy hour, then back | admissions follow the ramp; no over-host spike; others' waiters drain within 20 min | 9 |
| **herd** (adversarial) | 10 placers submit the same size in one second | no runner gets more than its share + 1 when expected starts tie | 9 |
| **partition** (adversarial; fleet-run tests, not FleetSim) | the link to a runner drops for 10 min with runs queued and running | queued runs re-placed with the same intent; running runs finish and report on reconnect | 9 |
| **skew** (adversarial; fleet-run tests) | one runner's clock 5 min fast | offers compared in seconds; placement unchanged | 9 |
| **pack-vs-spread** | W2 on and off | big waits fall; small p90 ≤ +10% | 10 |
| **promises** | `big = 0.35, within = 20`, late guard against early guard | kept ≥ 99%; small hours ≤ +15%; idle GB-h ≤ +25% | 13 |
| **promise-behind-hold** (adversarial) | a promise whose machine holds a never-ending hold | passers that end in time still start; the promise is projected or withdrawn, never frozen | 13 |
| **two-promises** | two 40% runs a minute apart | both honoured, or the second set to its real `Earliest` | 13 |

FleetSim needs four additions for this table: a hold that never ends (and its CPU), a machine going
offline and back, a placer count for herding, and a slip-budget setting. Partitions and clock skew stay
in fleet-run's tests and models, because FleetSim is one process with one clock.

### 18.4 Where they run

- Models: `.github/workflows/models.yml`, as today, on every pull request that touches a file a pass
  reads. TLC in the `tlc` tier.
- Sims: through fleet-run (never on the hub), on the pull request that changes a rule, with the result
  table in the pull request body, as PR #76 does. The rollback rule of each change is stated in its
  body.
- State docs: generated from the models (`tests/Statewalk/models/state-docs.sh` on the capped-admission
  branch), never drawn by hand. A drift fails the check.

---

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

- **Drainer:** a waiter later runs may pass only by the strict rule: a reservation's holder, or a
  waiter past `backfill-until`.
- **Slip:** how much later a drainer starts than it was projected to when it began draining.
- **Undrainable:** a hold or a service; the queue cannot wait for it to end.
- **Projected start:** when a waiter would start if every admitted run ended at its projected end
  (median, then p90, then its age again), holds and services standing for ever.
- **Promise:** a moment by which a big or declared run starts, kept by refusing whatever would cross it
  within its lead.
- **Intent id:** the identity of one logical submission, kept across retries and moves.
