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
names, when it is set. A selection must name the model, not `run <model>`: that would leave out the `gen` node
whose scenarios the run reads, and the tier clears them first. A model or scenario that does not load fails the
tier; a driver fault (statewalk exit 3, a scenario `error`) ends only its own node or scenario: the rest run,
what it kept from running is listed `NOT RUN`, and with no product failure the tier is `unreadable`, never a
pass or a fail. The driver finds the tman under test through `TMAN_BIN`, which the tier's `env` node sets
relative to the repository root; the driver resolves it to an absolute path before any scenario changes its
working directory.

| model | what it holds tman to |
|---|---|
| `run.kdl` | a run in a 1-slot queue: queued, running, exited ok / failed, killed while running, cancelled while queued; the waiter is admitted when the slot frees; `booked.slots` always equals the admitted runs; kill on a finished run is refused (exit 3) |
| `also-queue.kdl` | `--also-queue`: a joint run books its cores in q and its slot in pg once each; one waiting for pg books nothing anywhere; a plain run that fits goes past it |
| `hold.kdl` | `tman hold --wait`: held, waiting, released (exit 0; 75 for a waiter), killed (held) or cancelled (waiting), owner gone; release or kill of an ended hold is refused |
| `singleton.kdl` | `--name`: a second start is refused while the name is held; `--replace` kills the holder |
| `deadline.kdl` | `--max-time` and `--stall` on real 4s timeouts (tman has no clock a CLI client can move) |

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
