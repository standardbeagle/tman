# Model-based state tests (statewalk)

Small models of tman's lifecycles, checked and driven by [statewalk](https://github.com/standardbeagle/statewalk)
(a private .NET tool for now). Each model names the states a client can tell apart through `tman list --json`
and `tman queue --json`, the actions between them, the refusals, and the bookings each queue must show.
statewalk proves the model sound (its own search, and TLC as a second opinion), generates a scenario per
transition, per pair of transitions and per reachable world with refusals to probe, and runs them against
the tman built from this checkout, comparing state and bookings after every step.

They run as the `models` tier of the repository's [testwalk.kdl](../../testwalk.kdl), named only (it takes ~23
min, so `./test` leaves it out; `.github/workflows/models.yml` runs it on every pull request and push to main),
and TLC as the `tlc` tier, named only too:

```
./test --tier models              # every model: check, then every generated scenario against the Release tman
./test --tier tlc                 # TLC on every model (docker; the container is --rm, --network none, labelled)
./test --tier models --select models/hold.kdl   # one model: its gen, check and scenarios (a test id contains it)
```

The `models` tier of testwalk.kdl builds tman (Release) and the driver into `.statewalk/` (its own `build`
nodes, run only when the tier runs, so the unit tier never pays for them) and its `statewalk gen` nodes
regenerate the scenarios into `.statewalk/features/<model>/` on every run (one test each, `gen <model>`);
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
| `run.kdl` | a run in a 1-slot queue: queued, running, exited ok / failed, killed while running, cancelled while queued; the waiter is admitted when the slot frees; `booked.slots` always equals the admitted runs; kill on a finished run is refused (exit 3) |
| `also-queue.kdl` | `--also-queue`: a joint run books its cores in q and its slot in pg once each; one waiting for pg books nothing anywhere; a plain run that fits goes past it |
| `hold.kdl` | `tman hold --wait`: held, waiting, released (exit 0; 75 for a waiter), killed (held) or cancelled (waiting), owner gone; release or kill of an ended hold is refused |
| `singleton.kdl` | `--name`: a second start is refused while the name is held; `--replace` kills the holder |
| `deadline.kdl` | `--max-time` and `--stall` on real 4s timeouts (tman has no clock a CLI client can move) |
| `race-*.kdl` | several tman processes racing for one record or lock: see "Race models" below |
| `admission.kdl` | admission past the bookings, replayed from build3's own traces: see "The admission model" below |

### Race models

The models above follow one run's lifecycle as one client sees it. The `race-*` models are about tman
processes racing for the same record or lock: each instance is a process (a runner, a sweep, an admission
pass, a second `--replace`), each action one atomic step of it, and the invariants the safety properties
the protection exists for. `check` and TLC explore every interleaving; the driver then forces each generated
one through real tman processes, by holding them at pause points. They are the `races` tier of testwalk.kdl (~25 min, named only:
`./test --tier races`; `.github/workflows/models.yml` runs it beside the models), and their TLC runs in the
`tlc` tier with the others.

| model | the race | the protection it holds tman to |
|---|---|---|
| `race-outcome.kdl` | a sweep that read a run before its runner wrote "killed" and exited saved its stale copy as "child exit status unknown": exit 130 for a kill (the beagle-ab run.kdl failures) | a record is changed by anyone but its live runner only under the record lock, after reading it again, never once finished (`Store.ChangeIfStill`) |
| `race-admit.kdl` | an admission pass that read a waiter saved the admission over the waiter's own end, written without the gate the pass held | the pass writes a waiter only while it is still waiting, read again under the record lock, which the waiter's ungated end takes too (`Store.SaveIfStill`) |
| `race-replace.kdl` | `--replace` against a holder with the name and no record yet killed nothing, and waited for a name nobody was told to give back | the replace kills whatever live run holds the name as it shows up (`Program.AwaitNameLock`) |
| `race-lock-claim.kdl` | the lock sweep unlinking a lock between a claim's open and flock: two runs holding one name | claims hold the sweep's guard shared across both steps; the sweep unlinks only under it exclusively. check and TLC only: the window is inside one FileStream constructor |

Each was checked with its protection taken out, and fails where the code failed: `race-outcome` on
`start → killHeld → read s1 → runnerWrites → resume s1`, `race-admit` on `start r1 → enqueue r2 → exitOk r1 →
read p1 → kill r2 → writeLeft p1`, `race-replace` on `claim a → replaceEarly b → proceed a → giveUp b`, and
`race-lock-claim` on `openFirst c1 → sweep → openFresh c2 → lockUnnamed c1 → lockFresh c2`. The unit tests in
`StaleCopyTests` force the first two the same way in process.

#### Pause points

`Seams.cs`, compiled only under `TMAN_STATEWALK_SEAMS`, which only the models tier's build defines
(`-p:TmanStatewalkSeams=true`; `tman.csproj` puts its objects in `obj/statewalk-seams/`). A plain build, a
release and the unit tests' build carry no seam, not even a check that one is off: `SeamsCompiledOutTests`
reads the test build's assembly for the seam names, and CI's smoke step reads the published binary for them.
The driver gives each scenario a directory in `TMAN_SEAMS_DIR`; creating `<point>.arm` there makes the first
process to reach the point take the arm, write `<point>.<pid>.hit` and wait for `<point>.<pid>.go` (two minutes
at most); `<point>.off` switches a point off.

| point | where | holds |
|---|---|---|
| `reap.loaded` | `Reaper.ReapOrphans`, after the store is read | a sweep with its copy of every record (`tman list` here) |
| `runner.final` | `Runner.Supervise`, outcome decided, before its save | a runner that has not yet written the outcome |
| `arbiter.admit` | `Arbiter.PassHeld`, admission decided, before its write | a pass holding the queue's gate (`tman _arbitrate q` here) |
| `run.named` | `Program.GatedRun`, name lock taken, before any record | a named run that holds the name and has no record |
| `arbiter.request` (off) | `Arbiter.Request` | every waiter's own passes, so the driver's pass is the only one (fixture `q-slots-1-driver-passes`) |

### The admission model

`admission.kdl` holds measured admission, `tman start-now`, `tman prio` and the guard (the pressure watcher and the memory
floor) to one another, on numbers replayed from a real host. It is the `admission` tier of testwalk.kdl (named only:
`./test --tier admission`; `.github/workflows/models.yml` runs it as a job of its own), and its TLC runs in the `tlc` tier.
The tier runs its transitions and refusals; its 1,300 pairs are generated but not run (`statewalk run ... pairs.feature`
runs them, for hours).

statewalk's guards read states only, so the model is written by `admission.py`, which first evaluates every pass guard in
every world a pass reads against an oracle of `Arbiter.PassHeld` and refuses to write a model in which a world enables no
outcome, two, or another than the oracle's. Edit `admission.py`, then `python3 tests/Statewalk/models/admission.py >
tests/Statewalk/models/admission.kdl`.

| machine | stands for | driven by |
|---|---|---|
| `Mode` | the measured switch and margin | `tuning.json` (`measured`, `measuredMargin`), over a machine config that says `observe` and a margin that would break every room |
| `Guard` | Calm, Short (memory, enforced), Full (the floor, enforced), Noticed (judged, not enforced), Unwatched (no fresh judgement), Reopening (one job) | `pressure.json`, written as the watcher writes it, with the replayed host's own judgements' figures |
| `Room` | what the host has in use: Busy fits no waiter, One fits one, Two fits two | the seam `host.usage` |
| `Line` | the order of w1 and w2 | `tman prio --label sw=w2 3` |
| `Waiter` w1, w2 | two runs of one real work, booked and predicted alike | `tman run --queue q`, `tman start-now`, its command's exit |
| `Working` hr | a hold of work already running | `tman hold --running` |
| `Arbiter` q | one admission pass, one action per outcome | `tman _arbitrate q` (the waiters' own passes are switched off) |

**Replayed data.** `tests/Statewalk/replay/admission.json` is numbers only, derived by `derive-admission.py` from traces
copied read-only off the runners (`~/.tman/measured.jsonl`, `pressure.jsonl`, `history/`, `tman queue default --json`) on
2026-12-19: the queue's budget and margin; for each room a real moment of measured admission (memory in use, memory still
to come); the waiters' work (a real history key's peaks and cores, which the driver files in the store so tman predicts
from them); the holder, which stands for the work admitted at those moments (it books what kept the waiters out by
bookings, and is charged the least of the moments' still-to-come; the rest of each moment's to-come is reported as in use,
so tman's free room at each moment is the moment's own); a real container hold's booking; and the guard's judgements.
Durations are set to an hour, since a charge that decays as a run ages would move a room's band mid-scenario and the CLI
cannot move tman's clock (`MeasuredTests` holds the decay). Only build3's moments span all three rooms; the others' are kept
for their judgements, with the range they did span (`why`). The driver checks the premises as it goes: tman must predict
the holder and the waiters as the replay did, and every admitted run's charge must stay what the replay assumed; a premise
that breaks is a driver fault (the tier is unreadable), never a verdict. Nothing loads a real machine: every number is
recorded.

Not modelled: exclusive runs, reservations, the starvation bound and backfill (unit tests), and cores (the replay's are
checked never to decide).

#### `host.usage`

The admission model's seam (`Seams.ReplayHostUsage`, compiled only under `TMAN_STATEWALK_SEAMS`, like the pause points):
`host.usage` in `TMAN_SEAMS_DIR` holds `<busy cores> <memory in use, MB>`, and `Admission.MeasureHost` answers with it.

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

Exclusive runs, reservations, starvation, backfill and
history-based costs are not modelled: they are about ordering and arithmetic over many runs, which stay
unit tests.
