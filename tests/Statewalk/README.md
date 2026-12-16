# Model-based state tests (statewalk)

Small models of tman's lifecycles, checked and driven by [statewalk](https://github.com/standardbeagle/statewalk)
(a private .NET tool for now). Each model names the states a client can tell apart through `tman list --json`
and `tman queue --json`, the actions between them, the refusals, and the bookings each queue must show.
statewalk proves the model sound (its own search, and TLC as a second opinion), generates a scenario per
transition, per pair of transitions and per reachable world with refusals to probe, and runs them against
the tman built from this checkout, comparing state and bookings after every step.

```
tests/Statewalk/run.sh            # every model; output in .statewalk/<model>/ (run.txt, junit.xml, coverage.json)
tests/Statewalk/run.sh --tlc run  # one model, with TLC (docker; the container is --rm, --network none, labelled)
```

Exit 0 pass, 1 a failure, 3 a driver or tool fault, 4 not run (no statewalk, no dotnet, not a POSIX host).
Without statewalk it exits 4, so it is not part of `./test` or CI.

| model | what it holds tman to |
|---|---|
| `run.kdl` | a run in a 1-slot queue: queued, running, exited ok / failed, killed (queued or running); the waiter is admitted when the slot frees; `booked.slots` always equals the admitted runs; kill on a finished run is refused |
| `also-queue.kdl` | `--also-queue`: a joint run books its cores in q and its slot in pg once each; one waiting for pg books nothing anywhere; a plain run that fits goes past it |
| `hold.kdl` | `tman hold --wait`: held, waiting, released (exit 0; 75 for a waiter), killed, owner gone; release or kill of an ended hold is refused |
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

The `cancelled` end reason (a run withdrawn while queued) will split `kill` from Queued in `run.kdl`:
Queued -> Cancelled beside Queued -> Killed. Exclusive runs, reservations, starvation, backfill and
history-based costs are not modelled: they are about ordering and arithmetic over many runs, which stay
unit tests.
