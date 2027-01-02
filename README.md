# tman — lets your AI coding agents share one machine

**Your agents share one machine. tman makes them take turns.** A single NativeAOT binary that every test and build run goes through: it refuses a second copy of a run that is already going, queues what does not fit yet, and leaves a record of each run. Behind that stands a backstop: it ends the rare run that hangs or leaks, and reaps the orphans an agent leaves behind.

[![release](https://img.shields.io/github/v/release/standardbeagle/tman?color=58d68d&label=release)](https://github.com/standardbeagle/tman/releases/latest)
[![license](https://img.shields.io/badge/license-MIT-58d68d)](LICENSE)
[![docs](https://img.shields.io/badge/docs-dev.standardbeagle.com%2Ftman-58d68d)](https://dev.standardbeagle.com/tman/)

Works with **[Claude Code](https://dev.standardbeagle.com/tman/setup/claude-code/)**,
**[Codex CLI](https://dev.standardbeagle.com/tman/setup/codex-cli/)**,
**[Gemini CLI](https://dev.standardbeagle.com/tman/setup/gemini-cli/)**,
**[Cursor](https://dev.standardbeagle.com/tman/setup/cursor/)**,
**[Antigravity](https://dev.standardbeagle.com/tman/setup/antigravity/)**,
**[Kimi](https://dev.standardbeagle.com/tman/setup/kimi/)**,
**[opencode](https://dev.standardbeagle.com/tman/setup/opencode/)**,
**[Copilot CLI](https://dev.standardbeagle.com/tman/setup/copilot-cli/)**, and
**[anything else that shells out](https://dev.standardbeagle.com/tman/setup/other-agents/)**.

![demo](assets/demo.gif)

**Contents** — [Why](#why) · [Install](#install) · [Quick start](#quick-start) ·
[Commands](#commands) · [Run flags](#run-flags) · [Buckets](#buckets) ·
[.tman.kdl](#tmankdl) · [Run logs](#run-logs) · [AI agent setup](#ai-agent-setup) · [Housekeeping](#housekeeping) ·
[Reports for another program](#reports-for-another-program) · [Exit codes](#exit-codes) · [Scope](#scope)

## Why

Coding agents run tests and builds all the time, from several sessions at once. Usually nothing has hung: four sessions have simply started `npm test` on the same machine, they fight over the same cores, and nobody can say afterwards what ran. With `tman`, a named run has no second copy beside it, a run that does not fit waits in line, and every run leaves a record. For the rarer run that does hang or leak, it keeps a backstop.

**On every run**

- **dedup locks** — `--name test` refuses a second copy in the same project, and an alias run is named after its alias; `--replace` kills the old run and waits for it to hand the name back
- **resource gating** — `--max-parallel 2` queues excess runs instead of stampeding cores
- **one line for the whole machine** — declare a [named queue](#named-queues) once and runs from every project wait in it until the cores and memory they need are free
- **run records** — command, directory, exit code, peak memory, start and end of each run; `tman list --all` and `tman status --json` read them back
- **failure logs** — every supervised run leaves `.tman/<alias>.log`, and a failed one leaves `.tman/<alias>.fail.log` with the failure lines extracted; both are cleared at the start of the next run
- **per-project scoping** — locks and slots bucket by name (or command) *and* directory, so one repo's runs never block another's
- **folder aliases** — `.tman.kdl` per project, with repo-root shims so `./test` is supervised transparently
- **orphan reaping** — every `tman` command kills children whose runner died and prunes expired records; a lock whose runner died is taken over in place by the next run of that name

**The backstop, for the run that misbehaves**

- **wall-time + stall kills** — `--max-time 10m`, `--stall 30m` (silent *and* idle across the whole process tree = hung, so quiet-but-busy work like `go test` keeps running)
- **resource culling** — opt-in `--max-mem 2g` kills the whole process tree, measured across the tree on Linux, macOS and Windows, so a runner that forks its workers cannot hide behind an idle root
- **CPU limits, not CPU kills** — opt-in `--max-cpu 95` holds the tree to 95% of the machine with a kernel quota (a cgroup on Linux, a Job Object rate cap on Windows): a build that uses its cores is throttled and finishes. `--max-cpu-action kill` culls instead
- **kernel-enforced limits** — opt-in `--limit-cpus 4` runs the tree on four CPUs (an affinity mask, so `nproc` and every runner's worker pool see four), and `--limit-mem 8g` is a ceiling the kernel holds rather than one tman samples; Linux and Windows

Size these as backstops, not as budgets: a limit tight enough to fire often mostly kills runs that were working.

**~3.8 MB native binary**, zero runtime deps, cross-platform (linux/mac/windows, x64/arm64)

## Install

**Linux and macOS**
```sh
curl -fsSL https://raw.githubusercontent.com/standardbeagle/tman/main/install.sh | sh
```

**Windows** (PowerShell)
```powershell
irm https://raw.githubusercontent.com/standardbeagle/tman/main/install.ps1 | iex
```

**from source** — requires the [.NET 10 SDK](https://dot.net), and on Linux and macOS a C compiler (`cc`) for the
signal counter in `native/`:
```sh
git clone https://github.com/standardbeagle/tman
cd tman
dotnet publish -c Release -r linux-x64   # or win-x64, osx-arm64, linux-arm64
t=$(echo bin/Release/net10.0/*/publish/tman) && $t swap $t --at ~/.local/bin/tman   # a `cp` over a tman that runs is refused
```

**Updating** needs no idle machine: run the installer again, or put a file in place yourself. Runs end with the tman they began with, the next
one has the new one, and both share one store meanwhile. Once in place the new tman is checked against the live store, and the old one put back when it fails:
```sh
tman swap ./tman-new                     # over this tman; --at <path> names another
tman swap ~/.local/bin/tman.previous     # the way back
```
A tman before 0.30 has no `swap`. Let the new one do it: `./tman-new swap ./tman-new --at ~/.local/bin/tman`.

Prebuilt binaries are attached to every [GitHub release](https://github.com/standardbeagle/tman/releases) for linux-x64, linux-arm64, win-x64, osx-arm64, and osx-x64.

## Quick start

```sh
# adopt in a project (auto-detects npm / pytest / go / make)
cd your-project
tman init --shims --gitignore
./test        # one at a time in this project, recorded, with a stall backstop

# any command; the name makes a second copy refuse to start
tman run --name test -- npm test

# what runs now, and what ran before
tman list
tman list --all

# limits for a suite that has misbehaved
tman run --max-time 10m --max-mem 2g -- npm test
```

## Commands

| command | what it does |
| --- | --- |
| `tman run [flags] -- <cmd> [args]` | run a process under supervision |
| `tman run --alias <name> [args]` / `tman <alias>` | run a `.tman.kdl` alias |
| `tman list [--all] [--json] [--label K=V]...` | list live runs — running, and queued for a slot (pid `-`) — or all records; PROJECT is the run's project root, the scope `kill all` works within. `--label K=V` keeps only runs carrying every pair given. `--json` prints one document for another program — see [Reports for another program](#reports-for-another-program) |
| `tman kill <id\|name\|all> [--now] [--if-exists] [--reason <text>]` | end run(s), queued ones included: a running command is asked first and killed after its `--stop-grace`, `--now` kills at once. `all` means *your* runs: the same project root (nearest `.tman.kdl` above the cwd, else the cwd) and, when both sides have one, the same agent session (`CLAUDE_CODE_SESSION_ID`); other projects' and sessions' runs are left alone and counted, so one agent cannot stop its siblings' runs. A run named by id or name is killed wherever it is, with its owner printed when that is outside your scope. `kill all --everywhere` lifts the scope but needs a controlling terminal (`/dev/tty`); without one it refuses with exit 77 and names the command a person runs — a queued run ends without ever starting its child; the killed run ends `killed: killed via tman kill` (`killed via tman kill: <text>` with `--reason <text>`, which says who is stopping it and why), its record carries `KillRequested: true`, and its `tman` exits 75 — its own code, so a supervisor tells a deploy's or an operator's kill from the run failing or a Ctrl+C (130) without reading the reason's words. `kill` leaves the reason in `~/.tman/runs/<id>.kill` before killing, and the run's own runner writes the outcome from it, so the two never race to save the record. An unknown flag refuses the command with exit 127 rather than being skipped; exits 1 when part of a run's tree could not be killed, and 3 when a run named by id, prefix or name matched no live run (it already ended, or never existed — a typo'd id no longer reads as killed); `--if-exists` makes that exit 0 for a caller that only wants the run gone. `all` matching nothing exits 0 |
| `tman restart <id\|name>...` | stop a `--service` run's command as `tman kill` does and start it again in the same run, whatever its `--restart`; returns once it is up again. Exit 1 when it was not restarted, 3 when no live run matches |
| `tman clean` | run the housekeeping sweep now and report what it did |
| `tman status [id\|name\|id-prefix] [--json]` | summary counts and the host's unattributed load, or one run's detail |
| `tman init [--shims] [--gitignore]` | scaffold `.tman.kdl` + shims (aliases it cannot detect are left commented out, so `./test` fails loudly instead of faking a pass); shims are named after the aliases in the config on disk, so re-running it in a project that already has one shims that file's aliases; `--gitignore` ignores `.tman/` and the shims, and skips an alias whose name is already a directory, so `/test` never hides a `test/` tree |
| `tman hold [--cores N] [--mem M] [--slots N] [--pid <pid>] [--queue <name>] [--label K=V]... [--wait [--queue-timeout T] [--json]]` | book the cost of work another program started into a machine queue, for as long as it lives, so a client such as an agent runner reserves admission without tman knowing what the work is. Without `--pid`, the hold lasts until it is killed (Ctrl+C). With `--wait` it returns once admitted, printing the hold's id, and the hold lives on with no tman process until its owner (`--pid`, else the calling process) exits or it is released — see [Holds](#holds). The queue defaults to the machine's `default`. Labels work as on `tman run` |
| `tman hold transfer <hold-id>... --to <pid> [--from <pid>]` | hand an admitted `--wait` hold to another owner process without giving its booking back, so no waiter can take it in between; `--from <pid> --to <pid>` moves every hold that pid owns — see [Holds](#holds) |
| `tman swap <file> [--at <path>] [--windows <file.exe> --windows-at <path.exe>]` | put another tman in place while runs go on, on the Windows side of the same machine too; it is checked against the live store, and the old one is put back when the check fails (exit 1). See [Install](#install) |
| `tman release <hold-id>... [--force] [--reason <text>]` | give a hold's booking back: it ends `released` (exit status 0), not killed. Refuses a run (`tman kill` ends those), and a hold that still pays for work: runs nested under it or that are its work, running, starting, or on the physical-host peer, or a peer whose store does not answer. `--force` releases it anyway and names the work left running unbooked |
| `tman watch --json [--queue <name>] [--label K=V]...` | the run store as an NDJSON stream of changes — admissions, waits, exits, holds, budget — until Ctrl+C; see [Reports for another program](#reports-for-another-program) |
| `tman queue [<name>] [--json] [--label K=V]... [--cores N] [--mem M] [--slots N] [--probe-labels K=V,...]` | each machine queue as admission sees it: budget, admitted runs and what they book, unattributed host load, what is free, the line in order, and whether a run costing `--cores`/`--mem` (default: the queue's `cores-default`/`mem-default`) arriving now would be admitted at once — the queue's own rule, not a copy. `--label` narrows the entries, never the totals. `--probe-labels` gives that arriving run its labels, for an answer that turns on them (work that gives way for memory). `--json`: see [Reports for another program](#reports-for-another-program). An alias named `queue` is reached with `tman run --alias queue` |
| `tman probe --pid <pid> [--start-ticks <ticks>]` | is a pid you recorded earlier still that process? Exit 0 mine, 1 gone, 3 not mine (the OS reused the pid); the verdict is also printed. `--start-ticks` is Linux only, read from field 22 of `/proc/<pid>/stat` when you record the pid; without it a live pid counts as yours. Read-only: it never signals or kills, and does not run the housekeeping sweep |
| `tman help [<command>\|<alias>]`, `tman <command> --help` | the overview, one command's usage, flags and exit codes, or what an alias runs and where (`-h` works too). Help changes nothing — it creates no files and runs no sweep — and every command refuses an argument it does not take with exit 127, rather than skipping it and doing its job. `tman <alias> --help` is not tman's: an alias passes every arg to its command, so that asks the alias's own tool |
| `tman hook pretooluse` | [Claude Code hook](#claude-code-hook): routes bare test/build commands through tman, and never blocks |

## Run flags

| flag | default | what it does |
| --- | --- | --- |
| `--name N` | — | dedup lock; refuses if a live run has the same name **in this directory** |
| `--replace` | off | with `--name`: kill the existing run, then wait for its runner to release the name (up to `--queue-timeout`); refuses to start if it is still held |
| `--max-time T` | — | wall-clock limit → kill, exit 124 |
| `--stall T` | 30m | no output **and** no cpu/io/kernel-io-wait activity for T → kill, exit 125 |
| `--stop-grace T` | 10s | what the command gets to save and leave when it is stopped: SIGTERM to its process tree, T, then the kill. For `tman kill`, `--replace`, max-time, stall, and SIGTERM or SIGHUP to tman itself; `0`, or `tman kill --now`, kills at once, and so does memory over its limit. Whoever stops tman must give it longer than T before SIGKILL. On Windows it is a Ctrl+Break to the command's own process group, and only for `--service` or a T given here: what starts in such a group no longer hears Ctrl+C |
| `--max-mem M` | — | ceiling on the process tree's memory, shared pages counted once (MB or `2g`) → cull, exit 126 |
| `--max-cpu P` | — | hold the process tree to P% of the machine's online CPUs with a kernel quota, so it is throttled and finishes — see [CPU limits](#cpu-limits). Where no quota can be set it says so on stderr and the run goes on without it; it is never culled on a limit |
| `--max-cpu-action A` | `limit` | `kill`: no quota; process-tree CPU above P% for 3 consecutive 1s ticks → cull, exit 126. A tree held to fewer CPUs (a cgroup quota, `DOTNET_PROCESSOR_COUNT`) is still judged against the machine |
| `--limit-cpus N` | — | run the whole tree on N CPUs, enforced by the kernel — see [Kernel-enforced limits](#kernel-enforced-limits) |
| `--limit-mem M` | — | memory ceiling (MB or `2g`) the kernel enforces on the whole tree; crossing it ends the tree → exit 126 |
| `--max-parallel N` | 2 | queue until one of the bucket's N slots can be held; a run that has to wait says so once on stderr (with the queue timeout) and once more, `slot acquired after Xs`, when it gets through. While it waits it is a `queued` run: `tman list` shows it, `tman kill` ends it (exit 75), and Ctrl+C ends it as `killed: cancelled while queued` with exit 130 — none of which starts its child |
| `--queue-timeout T` | 5m | give up waiting — for a bucket slot, or for a [named queue](#named-queues)'s admission; the run is recorded `killed: queue timeout …` with `QueueTimedOut: true` and how long it waited (`QueuedSeconds`), and exits 75 — tman stopped it, as with `tman kill`, so a supervisor re-runs it rather than charging the work |
| `--queue Q` | — | wait in the machine-wide [named queue](#named-queues) Q, admitted by measured cost; with no queue named anywhere, the machine's `default` queue if one is declared |
| `--line-since TIME` (also of `tman hold`) | now | the run began to wait then in another machine's line (`2026-12-28T19:05:00Z`): its age counts in this queue too. It stands behind the run this machine is kept free for already, whatever its priority, and no more than a day counts. Not with `--exclusive` |
| `--no-queue` | off | join no queue, even one the alias, `defaults`, or the machine's `default` names |
| `--exclusive` | off | run alone in its queue: wait for admitted runs to finish — not for `tman hold` bookings, service runs or load outside the queue — then hold the queue until it exits; holds are still admitted beside it. Past the starvation bound it stops waiting and starts beside the runs still admitted, naming them on stderr — but never beside another exclusive run |
| `--reserve` | off | drain the queue for this run now, not after the starvation bound: no later run is admitted ahead of it unless its history says it ends before this run could start. One reservation per queue; it lapses after 30 min. See [Reservations](#reservations) |
| `--service` | off | a long-lived run (a dev server, a watcher): it books its cost in the queue like a `tman hold`, so it never holds back an exclusive or a starving run, which cannot wait for it to end |
| `--restart R` | never | with `--service`, when tman starts it again: `always`, or `on-failure` (an exit other than 0, a signal, max-time, stall, a memory kill). See [Services that are started again](#services-that-are-started-again) |
| `--recycle-after T`, `--recycle-mem M`, `--recycle-growth P%`, `--recycle-stall T`, `--health CMD` | — | with `--service`, stop it and start it anew in the same run when it is old, holds too much memory, grows, stands still or fails its health command. With `--health-every T` (30s), `--health-fails N` (3), `--recycle-window 02:00-05:00` and `--recycle-wait T` (1h). See [Services that are recycled](#services-that-are-recycled) |
| `--label K=V` | — | file the run under scope `K=V`; repeatable. `TMAN_LABELS="k=v,k=v"` in the environment does the same for every tman a shell starts, so a supervisor sets it once in an agent's environment and every run in that turn carries its task, step and attempt without the commands changing; a flag wins a key both name. The run hands the merged set to its children as `TMAN_LABELS`, so a nested run carries its parent's scope. A key is letters, digits, `_`, `-` or `.`; a value is non-empty and holds no comma. A label tman cannot read refuses the run with exit 127. `tman list` and `tman queue` filter by labels |

Cap precedence: CLI flags > alias block > `defaults` block > built-ins.

A cap whose value cannot be read refuses the run with exit 127 and names it — `bad --max-cpu
"abc"` for a flag, `bad max-time "bogus"` with the file and block for `.tman.kdl` — nothing is
clamped, defaulted, or dropped. Durations take `ms`/`s`/`m`/`h`, `max-mem` megabytes or a `k`/`m`/`g`
size, `max-cpu` a non-negative number, `max-cpu-action` `limit` or `kill`, `max-parallel` a non-negative integer, `limit-mem` a size
above zero, and `limit-cpus` a whole number of at least 1. Flags and the
config share one parser, so each accepts exactly what the other does.

### Kernel-enforced limits

`max-mem` (and `max-cpu` with `max-cpu-action kill`) are samples: tman reads the tree once a second and culls it when a sample
is over. A sum over `max-mem` is checked before anything is killed, since it holds memory two processes share twice, and a process
just forked shares all of its parent's: on Linux against the kernel's figure for the run's own cgroup, which settles it at once, or else each process's
proportional share, elsewhere by the sum again. Shares and sum must be over at two samples in a row, so a run without a cgroup of
its own that is over at every other sample only is not culled. A run spared by its shares is looked at again after five samples, or
once its sum has grown by a tenth. A runner that allocates 30 GB between two samples has already pushed the machine into
swap by the time tman looks. `limit-cpus` and `limit-mem` are held by the kernel instead, so there
is nothing to outrun.

| | Linux | Windows | macOS |
| --- | --- | --- | --- |
| `limit-cpus N` | affinity mask, set on the forking thread so the child inherits it before it runs | Job Object affinity | refused, exit 127 |
| `limit-mem M` | a memory cgroup: a systemd user scope by default, or a leaf in the delegated cgroup the machine config names | Job Object job memory limit | refused, exit 127 |
| `max-cpu P` | a CPU quota on the same scope or leaf (`CPUQuota`, `cpu.max`), or the cgroup the run is already in | Job Object CPU rate hard cap | not held: said once on stderr, the run goes on (only `max-cpu-action kill` culls) |

- **`limit-cpus` narrows what the tree sees, not just what it gets.** `nproc`, .NET's
  `ProcessorCount`, Go's `GOMAXPROCS` and pytest-xdist's `-n auto` all count N, so a runner starts
  N workers instead of one per core and then fighting over N. tman picks the N CPUs the fewest live
  runs already hold, so two runs of `limit-cpus 4` on a 16-CPU machine get eight CPUs between them,
  not the same four; `tman status` shows which. Asking for more CPUs than tman may use gives every
  one of them. A nested run picks from its parent's set and can never widen it.
- **`limit-mem` ends the whole tree.** On Linux the kernel's OOM kill takes every process in the
  scope, and tman reads the scope's result to report the run `culled` with exit 126 rather than
  as the child's bare SIGKILL (137). On Windows the job refuses the allocation that would cross the
  limit, and tman ends the tree on the job's notice. Swap does not count as room: a tree that could
  swap past its ceiling would still take that memory from the machine.
- **Linux needs a delegated cgroup.** An unprivileged process can set `memory.max` only on a
  cgroup handed to it, so `limit-mem` takes one from whoever hands one out:
  - **By default, the systemd user manager.** The command runs through `systemd-run --user
    --scope` with `MemoryMax`, `MemorySwapMax=0` and `OOMPolicy=kill`. Without a user manager with
    the memory controller delegated, the run is refused with exit 127 before it queues, naming what
    is missing. `loginctl enable-linger` starts a manager for a user with no login session, such as
    a CI account.
  - **Or a cgroup you name**, for a container that owns its cgroup or a host where an admin
    delegated one, in `~/.tman/tman.kdl`:

    ```kdl
    cgroup "/sys/fs/cgroup/tman"
    ```

    Each run gets its own `tman-<id>` cgroup there, with `memory.max`, `memory.swap.max 0` and
    `memory.oom.group 1`. The command joins it before it runs — a shell writes its pid into the
    cgroup and execs the command — so the pid tman watches is the command's own and nothing it
    starts can start outside. Afterwards anything left in it is killed and the cgroup removed. The
    kernel moves a process between cgroups only for a writer of `cgroup.procs` in the nearest
    cgroup holding both, so **tman itself must run inside the delegated subtree**, as a container's
    processes do; a cgroup delegated to you is no use to a tman in a login session or WSL's
    `/non-systemd`. tman checks this, and the cgroup's memory controller and write access, before
    the run queues, and refuses with exit 127 naming the one that fails.

    In a container, the cgroup tree must be writable: Docker mounts it read-only unless the
    container is `--privileged`, or has `--cap-add SYS_ADMIN` (with AppArmor not blocking mounts)
    and remounts it. A cgroup that holds processes cannot hand controllers to its children, so
    move the container's processes out of the root first:

    ```sh
    # docker run --cgroupns=private --cap-add SYS_ADMIN --security-opt apparmor=unconfined ...
    mount -o remount,rw /sys/fs/cgroup
    mkdir /sys/fs/cgroup/init
    for p in $(cat /sys/fs/cgroup/cgroup.procs); do echo $p > /sys/fs/cgroup/init/cgroup.procs; done
    echo +memory > /sys/fs/cgroup/cgroup.subtree_control
    mkdir /sys/fs/cgroup/tman
    ```

  A run nested inside a run with `limit-mem` stays in its parent's cgroup rather than making its
  own, which would move it out from under the parent's limit; it says so on stderr.
- **<a id="cpu-limits"></a>`max-cpu` is a limit.** The quota is set when the run starts, not after a
  breach: the kernel throttles the tree to P% of the machine's online CPUs (P% × CPUs of quota per
  period), the work runs slower and finishes. `max-cpu 98` on a 16-CPU machine is `CPUQuota=1568%`.
  - **Linux** puts the tree in the cgroup limit-mem uses — one systemd user scope (`systemd-run
    --user --scope -p CPUQuota=…`, collected when it ends) or one `tman-<id>` leaf with `cpu.max` in the
    machine config's `cgroup` — so a run with both limits has one cgroup holding both. It needs the
    `cpu` controller delegated (systemd delegates `cpu memory pids` to the user manager by default).
  - **A run inside a quota already** (fleet-run's `CPUQuota` scope, a container, an outer tman) stays
    where it is when that quota is at or below max-cpu: it is held, and tman reports it held by
    `enclosing`. When max-cpu is tighter, the run gets its own scope — and since a scope leaves the
    cgroup it was started in, it carries the tightest CPU quota and `memory.max` it leaves, so a nested
    run is never less bounded than its outer one. A run nested in a tman run with `limit-mem` never
    leaves its parent's scope (a scope cannot be made inside another), so a tighter max-cpu there is not
    held: tman says so once and the run goes on.
  - **Windows** sets a hard CPU rate cap on the run's Job Object (hundredths of a percent of the machine).
    If Windows refuses it, the run goes on without it and says so.
  - **Where no quota can be set** — macOS, which has no unprivileged CPU quota for a process tree, or a
    Linux with no user manager or no delegated `cpu` controller — tman says so once on stderr and the run
    goes on without it. It never culls on a limit: a limit is a promise to throttle, and a build culled at
    exit 126 for using the cores it was given is a broken build (beagle-ab2, 2026-12-22, a nested run in
    fleet-run's memory scope). `max-cpu-action kill` is the way to ask for a cull. It does not throttle by
    stopping and continuing the tree (SIGSTOP/SIGCONT): a tman that died between the two would leave
    the whole tree stopped, with nothing to wake it.
  - **A throttled run is reported, so slow reads as held, not stuck.** `tman list` shows its state as
    `throttled` while the kernel is throttling it; `tman status` has a `cpu limit` line (cores, what holds
    it, throttled periods and time); `tman list --json` has `cpuLimit` — `{cores, by, throttledPeriods,
    throttledSeconds, throttledNow}` from the cgroup's `cpu.stat` (`by` is `scope`, `cgroup`, `enclosing`
    or `job`; a job counts no periods, and an `enclosing` cgroup's counts may include other processes).
  - **`stall` does not fire on a throttled tree.** A quota is never zero, so a busy tree's CPU time keeps
    rising every second, and a throttle in the run's own cgroup counts as activity besides.
- **Windows has a window.** .NET cannot create a process suspended, so the child runs for the
  instant between its creation and tman putting it in the job. A process it started in that
  instant would be outside the job; a runtime or interpreter is still loading then, which is why
  this holds in practice, but it is not a guarantee.
- **macOS refuses both**: an unprivileged process there has neither CPU affinity nor a memory
  ceiling for a process tree. Use `max-mem` and `max-cpu` there.

> **`--stall` is a hang backstop, not a runtime budget.** It answers "is this process dead?",
> not "is this taking too long?" — use `--max-time` for the latter. A cold `go build ./...`,
> `npm run typecheck` or `dotnet test` can legitimately run for many minutes while printing
> nothing, so a stall sized like an expected runtime kills healthy work. Set it well above the
> longest quiet stretch you ever expect.
>
> The built-in is `30m`, and `tman init` scaffolds the same value from the same constant. It was
> `60s` through 0.2.0, which was a runtime budget wearing a backstop's name: across 959 supervised
> runs that guard fired 32 times and caught **no actual hang**, killing work like
> `go build ./...` at 60s that succeeded 14 other times, once taking 75s.
>
> **If your `.tman.kdl` has no `stall` line, you get `30m` — including configs written against
> 0.2.0 and earlier.** That is deliberate. Omitting `stall` never meant "60s"; it meant you had no
> opinion, and the built-in supplied a bad one. Widening a backstop cannot make a passing run fail
> — it can only stop kills — and the only run it keeps alive longer is one that is silent *and*
> idle, which stays visible in `tman list`, endable with `tman kill`, and holds at most one of its
> bucket's `max-parallel` slots. If you do want a tight bound, that is `--max-time`, or write
> `stall` explicitly and it wins.

> **Platform note.** Every sample covers the whole process tree — the root and every descendant
> still parented under it — on all three platforms: `/proc` on Linux, libproc on macOS, a Toolhelp
> snapshot on Windows. `--stall`, `--max-mem` and `--max-cpu` therefore see a forked worker
> wherever it runs. What differs is the activity signal. Only Linux reads process states, so the
> `D` (kernel io wait) clause below is Linux's alone. The io counter is `rchar`/`wchar` on Linux,
> disk bytes on macOS, and all io transfer bytes on Windows. A descendant that has left the tree,
> reparented to init or launchd or orphaned on Windows, is no longer counted on any of them.

> **A run ends when its root process exits.** Output still in the pipe is drained for up to 2s.
> After that, a process the run left behind that still holds its stdout or stderr — `server &`,
> or a daemon that kept the pipe — is killed on Linux, which finds it by the pipe itself in
> `/proc/*/fd`. On macOS and Windows tman says on stderr that the output is still held and stops
> waiting. Either way the run finishes with the root's exit code and releases its slot. Before
> this a leftover kept the run open indefinitely, past `--max-time`, holding the slot. Leftovers
> that let go of the output, such as compiler servers and build daemons that outlive
> `dotnet build` by design, are left running.

#### Which waits `--stall` protects

A silent run counts as active if its tree used at least 1% of one core, or moved at least 16 bytes a second of
the io counter, over a minute (over half of `--stall` where that is shorter); if one of its processes ended; or,
on Linux, if any process in it sits in state `D` (uninterruptible sleep — the kernel is servicing an io request).
The floors are there because an idle runtime is not still: a hung .NET test host and its runner use about 0.2% of
a core and move about 3 bytes a second on their timers alone, and without a floor that kept a hung suite alive
until `--max-time`. So:

| The run is… | Protected? | Why |
| --- | --- | --- |
| burning CPU silently (`go build`, a compile) | yes | cpu jiffies advance, by 1% of a core or more |
| reading/writing files silently | yes | `rchar`/`wchar` advance |
| blocked on disk or NFS io | yes — see the caveat below | state `D` |
| streaming over a socket, 16 bytes a second or more | yes | socket bytes move `rchar`/`wchar` |
| **waiting on a peer that has sent nothing yet** | **no** | zero bytes, zero CPU, and it parks in `S` — indistinguishable from `sleep 3600` |
| genuinely idle or hung | no — killed, as intended | same signals, correctly absent |

**The `D` row is level-triggered, and that has a cost.** CPU and io count only by how much they *rise*; `D` counts whenever it is merely *present*. A process wedged permanently in `D` — a
dead NFS server, a failing disk — therefore looks alive to `--stall` on every tick forever. That is
a real hang that `--stall` will never kill, and `--max-time` is the only thing that bounds it. If
you touch network filesystems, do not run with `--stall` as your sole backstop.

The last two rows are the same signal, which is why the honest answer is a *wide* `--stall`: at the
`30m` default a slow API, a long DB query, a lock wait or a long-poll has to be silent for half an
hour before it trips. **If an alias legitimately waits on a network peer, do not tighten `--stall`
to bound it — that is `--max-time`'s job.** `--stall` asks "is this dead?"; `--max-time` asks "has
this taken too long?", and only the second can bound a wait that looks identical to a hang.

Two Linux-only caveats. State `D` is read from `/proc`, so on macOS and Windows the disk/NFS row
falls back to output-only detection like everything else. And WSL2 under-reports socket bytes in
`/proc/<pid>/io` by roughly 5000x (6MB received moved `rchar` by 1187 bytes), so the streaming-socket
row mostly does not hold there: a silent run that only receives has to be seen by the CPU it uses. File io accounting is exact on WSL2.

### Buckets

Dedup locks and parallel slots are scoped per **bucket**, not machine-wide. A bucket is
`<name>@<dir>` for a named run and `<command>@<dir>` for an unnamed one, where `<dir>` is the
`.tman.kdl` directory governing the run (or the cwd when there is none):

```
/repo-a  tman test          -> bucket  test@/repo-a
/repo-b  tman test          -> bucket  test@/repo-b   # independent: does not queue behind repo-a
/repo-a  tman run -- vite   -> bucket  vite@/repo-a   # independent of test@/repo-a
```

So `max-parallel 2` means *two of this thing here*, and a long test run in one checkout never
starves a build in another.

A run is admitted by **holding** one of its bucket's slot files open exclusively — not by counting
the live runs in the bucket. Only one runner can hold a given slot file, so runs launched at the
same instant queue as configured; counting could not offer that, because every racer reads the
count before any of them has a record to be counted. A slot is given up when the handle closes,
which includes the runner dying and the kernel closing it. A run that is already inside a
supervised tree (`TMAN_RUN_ID` set) is the same work as its parent and claims no slot of its own.

#### Nesting needs a live parent that books

`TMAN_RUN_ID` is checked against the live records before a run skips anything:

| what the id names | the run |
|---|---|
| a live run or hold admitted with cores or memory (up a chain of nested runs, the first that is not), its record saved `Running` or only just admitted | nested: no queue, no slot, no booking, no run-ceiling, no log of its own |
| a live run with no queue whose memory scope this run is in (`/proc/self/cgroup` has `tman-<its id>` on its path; `TMAN_MEM_SCOPE` alone proves nothing) | nested: the scope holds the whole tree to that run's ceiling, and a nested run never leaves it |
| a live run with no queue whose memory scope this run is not in (no limit or ceiling, no systemd user session, Windows) | nested: no queue, no slot, no booking, as `--no-queue` would give it; its own limits and the run-ceiling still hold it |
| a live run in a queue that books no cores or memory there (a slot alone) | books as its own, saying `parent-unbounded`; its record's `outerId` names that run, so a container it labels still goes with the outer run |
| a live hold with no cores or memory (an agent hold, which books a slot) | books its own cores and memory under the run-ceiling; its record's `outerId` names the hold. Its same work found by labels is treated the same way |
| a parent whose record shows no admission yet | books as its own, saying `parent-not-admitted` |
| no live record: a made-up id, or an ended run | books as its own, saying `unknown-parent`. An id this store issued whose record is not there yet is waited for up to 2 s: an unqueued parent saves its record only once its child has started |
| `peer:<id>`: a record in the physical-host peer surface's store (`physical-host { peer "…" }`), such as a Windows CI step under its job's WSL hold | judged by the same rules from the peer's record, read within 2 s and asked 3 times when it does not answer. A WSL peer whose `\\wsl.localhost` share gives no answer (Windows refuses it to a scheduled task that runs whether or not its user is logged on) is read inside the distro with `wsl.exe`, within 3 s and only while that distro is running; a peer that still cannot be asked, a record of a schema this tman does not read, or a non-hex id, is `unknown-parent`, and the note says which |

A run that books as its own under a live parent never books again a slot that the parent, or any run the parent is part of
(up through `parentId` and `outerId`), already holds, in its own queue or an also-queue; a slot none of them holds it is
refused (`nested-needs-slot`) while any of them holds one.

A CI job or an agent that wants its steps nested exports its hold's own id (the `id` of the hold's `added` line), never a
name of its own making.

#### Wrappers

A wrapper that wants its real work to queue for a booking of its own starts it un-nested, with
`TMAN_RUN_ID` removed. The two records are then one piece of work that nothing links, and a reader
counting runs or failures counts it twice. The wrapper names itself in `TMAN_WRAPPER_RUN`:

```sh
env -u TMAN_RUN_ID TMAN_WRAPPER_RUN="$TMAN_RUN_ID" tman run --queue default --alias test-run -- ...
```

The inner run records it as `wrapperId` (`tman list --json`, `tman status`). It changes nothing about
admission or booking. It is read only when `TMAN_RUN_ID` is unset, and tman removes it from every
run's child, so a run further down never names a wrapper that is not its own. A tman older than 0.23
ignores it.

### Named queues

A bucket never sees another checkout, which is the point — until several projects compete for the
same machine. Three Rust and two C++ checkouts each building with every core is the case a
**named queue** is for. It is declared once for the machine in `~/.tman/tman.kdl` (beside the run
store, so `TMAN_HOME` moves it too), and it budgets the host in **cores and memory** rather than
counting slots:

```kdl
queue "compile" {
    cores 6          // or a fraction of the host: cores "80%"
    mem "36g"        // or a fraction of the host: mem "80%"
    queue-timeout "8h"   // optional; 8h by default
}
```

A run is admitted when the cost it is **expected** to bear fits beside what is already admitted, so
a 5 GB / 3-core full suite and a 120 MB single test are not the same claim on the machine. Expected
cost is a high percentile of the run's bucket's recent memory (`PeakMemMb`, or what the kernel says a run could not give back where that is more: files in a `/tmp` in memory are in no process) and of each run's mean cores (`CpuSeconds` over
its own wall time, its `PeakCores` when it has neither); with no history
yet, the queue's `cores-default`/`mem-default`. An alias's declared `cores`/`mem` (or the project's,
in `defaults`) is a **floor** under that estimate: tman measures a run's own process tree, and work
the run hands to a long-lived server outside it — a `dotnet build`'s reused MSBuild nodes and shared
`VBCSCompiler` — never shows in its history, so a build that averages 0.3 cores in its tree while
the host runs flat out is booked at what its alias declares (`cores 6`). A run larger than the whole budget still starts, alone. On exit its
admission is released; a runner that died is reaped by the ordinary sweep.

The slot-counting form (`max-parallel`) is **replaced, not kept**: a machine queue that still writes
it is refused, naming the file, the queue, and the `cores`/`mem` form to write, because no single
`~/.tman/tman.kdl` works on both sides of that change (0.7.0). Coming from a tman older than that,
rewrite the machine config's queues before you install; from 0.7.0 on there is nothing to rewrite.

Any project then joins it by name, with `tman run --queue compile -- cargo build` or from an alias:

```kdl
alias "build" {
    command "cargo"
    args "build"
    queue "compile"
    exclusive true    // a perf audit: run alone, holding the queue until it exits
}
```

An exclusive run starts once no ordinary run is admitted, the same rule a starving waiter follows:
`tman hold` bookings, service runs and load outside the queue do not hold it back, since none ends
because the queue waits. While it runs, ordinary runs wait and holds are still admitted — a hold's
own work runs as ordinary tman runs, which wait. An ordinary run may still never end (a dev server
nobody declared a service), so past the starvation bound an exclusive run stops waiting: it starts
beside the runs still admitted, says on stderr which ones, and new ordinary runs still wait for it.
It never starts beside another admitted exclusive run, starving or not: that run is finite and
holds the queue on purpose, so one exclusive run at a time runs in a queue.
While it only waits it does not head the line: it waits for ordinary runs to drain, not for room,
so a `tman hold` is admitted past it, and an ordinary run that fits is admitted past it until it
reaches the starvation bound — from then on ordinary arrivals wait, so the host drains for it.

A project can also put every run in a queue at once, from its `defaults`:

```kdl
defaults {
    queue "compile"
}
```

That reaches the runs no alias names: the PATH shims' `tman run -- go test ./...`, the Claude Code
hook's rewrite, and a bare `tman run`. An alias's own `queue` wins over it, and `--queue` wins over
both. A long-lived run — a dev server, a watcher — never ends, so the queue must not wait for it.
Declare it a **service** with `service true` (the `tman <alias>` and `./<alias>` shim doors take no
tman flags), or `tman run --service` for a bare command: it is admitted and books its cost like a
`tman hold`, so the queue still sees what it uses, but an exclusive or starving run never waits for
it to end. To book nothing at all, opt out with `no-queue true` / `tman run --no-queue`. An alias
cannot set `no-queue` with `queue`, `exclusive` or `service`, nor `service` with `exclusive`, and the
same pairs of flags are refused.

```kdl
alias "dev" {
    command "vite"
    service true
}
```

**When nothing names a queue, a run joins the machine's `default` queue** if `~/.tman/tman.kdl`
declares one. That is what gives parallel agent worktrees one shared limit: a per-directory
`max-parallel` is counted per directory, so every worktree gets its own copy, and the machine-wide
queue is the only limit they all share. A machine that declares no `default` queue is unchanged.

- **Arrival order, with gaps filled.** A run saves itself as `queued` in the queue's line before its
  first claim, and claims a place only while nobody who joined earlier is still waiting. A small run
  may start ahead of a larger waiting one when its cost fits the gap and it is not predicted to outlast
  the wait (see [Reservations](#reservations)); a run waiting past a bound is admitted next whatever its
  size (a `--reserve` run holds back later arrivals from the moment it joins), so nothing starves: it starts as soon as no ordinary run is
  admitted, even if `tman hold` bookings, service runs or load outside the queue leave it no room.
  A run keeps its place only ahead of waiters it could delay, so a hold is admitted past an exclusive
  or starving waiter, which starts beside holds anyway, as long as the hold leaves the queue's bookings
  within its budget; one that would take them past it (or comes while they are past it) keeps its place
  like any later run. A hold keeps no place behind a waiter that nothing will ever let start, nor
  behind a waiting hold that load outside the queue keeps out for now, and a hold
  taken inside an admitted run (its `TMAN_RUN_ID`, which a CI job's later steps carry) keeps no place in
  line at all, since that run may be what a waiter ahead waits for (one whose `TMAN_RUN_ID` names no
  admitted run, a stale environment, keeps its place like any hold).
  A waiting hold drains nothing for finite runs (its peers' owners may queue theirs behind it), but past
  `backfill-until` it drains for later holds: one passes it only when its history says it ends before the
  waiting hold could start, or it fits beside it then. Once a CI job's hold (labels `kind=ci`
  and `job`) starves, it starts past the booked cores, one such hold at a time, when everything admitted is a
  service or a hold that never ends and its memory fits both the budget and what is really free.
  None ends because the queue waits — a hold ends with its owner's work, which may be queued behind it. `tman list` shows each waiter's place as
  `queued #1`, `queued #2`, and `tman status` shows it as `queue: compile (position 2)`. A waiter
  whose tman died holds no place.
- **A waiter whose caller is gone leaves the line.** `tman run` ends a queued run, as `cancelled while
  queued: its caller is gone (nobody reads its stderr)`, when its stdout or stderr is a pipe or socket
  whose reader has closed: ssh closes a session's pipes when its client goes, and so does any
  supervisor that reads a run's output. It is checked on every wake, so within one 10 s re-check. A
  file, /dev/null or a terminal says nothing, and reparenting is not a sign (`setsid -f tman run …` is
  a supported way to outlive a shell). A `tman hold` keeps its own owner rule. On beagle-ab
  (2026-12-07) a run left by a killed fleet-run held the head for 1h16m.
- **A booking is cut to what the queue can hold.** A run's cost is cut to its queue's `cores` and `mem`:
  above them it is admitted only alone anyway (the lone-run rule), so the cut changes no admission, but
  every reader of the booking (the free room `tman queue` reports, a placer, a reservation's ETA, backfill) sees what the
  queue can really give. `tman hold` books what it is told.
- **Load outside the queue counts.** Booked costs miss work that left a run's tree (a `dotnet` build
  server reparented to init) and work tman never started (an agent CLI, a headless browser), so
  beside admitted work the queue also books the host's **unattributed load**: busy cores from
  `/proc/stat` less each admitted run's measured tree cores (its booked cores until it has a
  sample), and `MemTotal − MemAvailable` less the admitted runs' booked memory. The host is read
  only when an admission is attempted — the window is the span since the last reading any tman on
  the machine took, averaged with that reading, and a 250 ms window is measured on the spot when
  none is under 30 s old.
- **With nothing admitted, the head waits for outside load too.** It starts only when its cost fits
  beside the host's outside load (beyond the user's reserve) — or once it has waited the queue's
  starvation bound (5 min, the same bound that admits a starving run beside holds), so load that never
  ends cannot hold the queue forever. A head used to start whatever the host was doing, so on a host
  saturated by work tman did not start (a CI runner, a site build) the first waiter was always
  admitted and took the cores that work needed. A run that costs more than the budget is judged as
  the whole budget, as the lone-run rule always did, and outside load under 1 core and 1 GB is an
  idle host's background, counted as none — otherwise such a run would always wait out the bound. A
  waiter held back by outside load alone says so once, `tman: waiting for outside load: 6.2 cores,
  3.1GB not tman's; nothing is admitted to 'default', and the run starts beside it anyway once it
  has waited 5m00s in line`, adds it to each minute's `still queued` line, and carries it as
  `waitingForOutside` in `tman list --json`, `tman queue --json` and `tman hold --wait --json`. An
  exclusive run is unchanged: it waits for finite runs, not for outside load. `TMAN_HOST_LOAD=off`
  in the environment turns host measurement off — outside load then counts as none, as on a
  platform tman cannot measure, and nothing is published for a peer.
  `tman status` prints the host's unattributed load as `unattributed: 4.2 cores, 3.1GB`. Only Linux is measured today; on
  macOS and Windows it reads `not measured on this platform` and counts as none.
- **Bucket first, then queue.** A run held up in its own project's bucket does not sit on a queue
  admission other projects are waiting for.
- **Waiting is on an admission event.** A waiter watches one file per queue — the queue's admission
  event — and wakes when an admission is granted, an admission is released, a waiter leaves the line,
  or a kill request is left for a run in that queue. A live run's or a hold's periodic heartbeat save
  is not such an event (the waiter's own liveness is its pid, not the heartbeat), so a busy queue
  costs no wakeups, and the wait is not a poll. It re-checks on its own every 10 s, which is what
  notices a dead runner and the starvation bound. It says where it stands when it joins and once a
  minute after that, and when it is admitted it says so in a fixed form a supervisor can parse,
  `tman: admitted to 'compile' after 3m05s` (the wait as `42s`, `3m05s`, `1h02m` or `2d03h`); a run
  admitted at once writes neither line. It gives up after the queue's `queue-timeout`;
  `--queue-timeout` on the command line overrides it.
  A run that gave up and is asked for again within 5 minutes (the same name or program, from the same
  directory, in the same queue) finds its old place: it has been waiting since its first try. It never
  passes a run the machine is already kept free for. A hold or an `--exclusive` run keeps no place.
- **Editing `tman.kdl` reaches runs already waiting.** A waiter re-reads the machine config before
  every attempt (parsing it only when its bytes changed) and watches it, so raising a queue's
  `cores`, `mem` or `slots` admits a waiter that now fits within moments — not at the next release or
  the 10 s re-check — and lowering one is judged by the next attempt. The user reserve and physical
  host follow the file the same way. The run's `queue-timeout` and its booked cost do not: both were
  fixed when it joined, and a shorter timeout saved mid-wait would end runs that had waited in good
  faith. A file that does not parse or cannot be read, or that no longer declares the queue, leaves
  the waiter on the last definition it read that did; it says so on stderr once and keeps waiting
  (a fresh run naming a removed queue is still refused). Each budget change is said on stderr, and
  `tman hold --wait --json` prints a `waiting` line with the new `budget`.
- **Cancellable.** Ctrl+C (exit 130) or `tman kill` (exit 75) ends a waiter as `killed`, its child never
  started, and the next in line moves up. A kill or a `queue-timeout` runs out within about a second,
  both because a kill touches the queue's event file and because the waiter never parks past the
  queue-timeout left to it.
- **`tman hold`.** A program that starts heavy work of its own can book that cost without tman
  knowing what it is: `tman hold --cores 3 --mem 4g --pid $pid` reserves an admission in the queue
  until that pid exits. See [Holds](#holds).
- A queue nobody declared is refused with exit 127, naming the machine config. Nested runs join no
  queue, like they claim no bucket slot. The queue is read only when a run joins one.

### Reservations

A queue fills gaps: a small run starts ahead of a larger waiting one when it fits, so on a busy host a
large run can sit behind a stream of smaller ones that always fit, until it has waited 15 minutes. From then on
the queue drains for it. That time is the machine's to set, in `~/.tman/tman.kdl`:

```kdl
scheduler {
    backfill-until "15m"   // the default; never less than the starvation bound, 5m
    slip-budget "5m"       // the default; "off" sets no cutoff
    pass-cutoff "off"      // the default: a cutoff only records; "on": later runs keep to it
}
```

`tman run --reserve` (or `tman hold --reserve`) makes a large run drain its queue at once:

- **The reserver holds the queue's reservation from the moment it joins.** No later run is admitted
  ahead of it, whether it fits or not, unless it is predicted to end first (below). Runs already
  admitted finish, and the reserver starts as soon as it fits. Runs that joined earlier keep their place.
  An exclusive run does not start ahead of an earlier reservation.
- **Holds and outside load are not waited out forever.** Past the starvation bound the reserver starts
  once only holds, services and outside load remain, exactly as a starving run does.
- **One per queue.** A later reserver waits in arrival order behind the holder and takes the
  reservation when the holder is admitted, cancelled, killed, or its runner (a hold's owner) dies.
  Nothing has to release it: the reservation is read from the waiters' records on every attempt.
- **Bounded.** A reservation lapses 30 minutes after it began. The run then waits as a plain waiter: it no longer
  holds the queue, and past `backfill-until` it drains as any waiter of its age does. It says so:
  `tman: reservation in 'default' lapsed after 30m00s without starting; waiting in normal order ...`.
  Until 0.28 a lapsed reserver drained nothing, ever, so a big run that asked for priority ended below a plain
  waiter of the same age (docs/design/scheduling.md §3, S1).
  A reserver that cannot fit, or waits on an admitted run that never ends, cannot hold a machine idle.

**Backfill by predicted duration.** When a large run waits, a smaller later run that fits the gap starts
ahead of it only if its history says it ends before the large run could start anyway: the newcomer's
p90 duration against the time the admitted runs free enough room, each projected to end at its median
duration from admission (`tman predict` shows both). An admitted run with no history, or past its p90, is
expected to take its age again (at least 2 minutes), and a CI job's hold to last as long as that job has (its
p90; for a job on the other surface, `on=peer`, from the wall time of its past holds alone, since its use is
measured there: its `predicted` object says `wallOnly: true`, with `cores` and `memMb` null, and `tman queue` shows
its wall time); other holds and services never end. Past a draining waiter — a reservation or a run past
`backfill-until` — a run with no history, or behind a hold or service, waits. Past a plain
waiter with no reservation and no history on either side, the gap is filled as before.

Each such pass is judged on predictions, so many of them in a row can still move the large run's start. When
it begins to drain it therefore gets a **cutoff**: its projected start plus `slip-budget`, set once (`cutoffSeconds` in `tman queue --json`,
in seconds in line). With `pass-cutoff "on"` a later run passes from then on only if it leaves the room the waiting run needs; `measured.jsonl` gets
`cutoff-held` when only that keeps a run waiting, and `cutoff-let-go` with `heldSeconds` when it no longer does. By default the cutoff holds nothing back: `measured.jsonl` gets `pass-would-wait` when a run starts that would end after it, or that
would have waited if a CI job's hold drained for runs too, and `drainer-started` with how late the waiting run then starts.

Every start that goes before an earlier waiter is recorded as `passed` in `measured.jsonl`, with that waiter (`behind`), how many were passed
(`behindCount`) and the rule that allowed it (`why`). Not recorded: a hold for work that already runs, a pass in a second queue the run also books,
and going before a waiter that its class or another queue's slot holds back.

**Large runs without asking.** `scheduler { promise-share "0.33" }` gives a run the reservation as it joins, without `--reserve`, when it
needs more than that share of its queue's memory or cores: by the history of this work or this command, and by what it books. The share is
the machine's own to choose: on a queue of 4 cores a run of 2 is already half of it, on one of 32 almost none is large by its cores. A run with
no such history, a hold, a service, an exclusive run and one that waits for a slot do not get it. It is a reservation as any other (one per queue,
30 minutes), and `tman queue --json` says `reservedBySize`. Several in a row hold a smaller run back no longer than `backfill-until` in all: it waits
only behind those that joined before it, and one past `backfill-until` drains the queue without a reservation too. An exclusive run waits
behind them for 5 minutes at most. Off unless the machine sets it; from 0.2 to under 1.

A blocked waiter says whose reservation it is behind, and the holder says what it waits on:

```
tman: queued behind reservation by suite [agent-7] (9f2c41d0a1b2c3d4) (draining, ~12 min)
tman: holding the reservation in 'default': draining, no later run starts ahead unless it ends first; waiting on 2 admitted run(s): build (a1...), test (b2...); ~12 min (lapses after 30m00s)
```

A reservation does not pass an earlier run the queue already drains for. A holder that would fit but waits for such a
run names it, and its estimate is then that run's (`reservation.behind` in the JSON).

`tman list` shows the holder as `reserving #N` and prints a line per queue that drains for a reservation; `tman queue`
names the reservation, the runs it waits on and its ETA; `tman queue --json` carries `draining`, `drainingFor`
(the first waiter in line that holds later runs back, whatever `--label` leaves out: `id`, `name`, `reason`: `reservation`, `past-backfill-until` or, for an exclusive run, `past-starvation-bound`, `inLineSeconds`) and `reservation` (`holderId`, `waitingOn`, `eta`, `etaSeconds`, `lapsesAt`) per queue, and `tman list --json`
and `tman hold --wait --json` carry `reserve`, `reservedAt` and `reservation` on each run.

### Count budgets (slots)

A queue may also cap **how many** bookings it admits, whatever they cost: an agent uses a fraction of
a core, but four of them on an 8-core hub each start builds of their own. `slots N` in the queue's
block is that count:

```kdl
queue "agents" {
    slots 4          // at most four slot-taking admissions at once
}
queue "default" {
    cores "80%"
    mem "80%"
    slots 6          // may be combined with cores and memory: all three must fit
}
```

### One run in several queues: all or none

`tman run --also-queue pg` (and `tman hold --also-queue pg`; repeatable, `pg=2` for two slots, at most four) books slots in other queues
besides the run's own, for as long as it runs: a resource that is counted but is not cores or memory, such as a pool of databases or a
card. The queue is declared like any other (`queue "pg" { slots 2 }`) and must count slots.

- **All or none.** The run is admitted in every queue it names in one step, or it waits holding nothing in any of them. A run that waits for
  a slot of `pg` owns no cores or memory meanwhile, and is not the head of its own line: the runs behind it that fit go ahead.
- **How.** A pass for a queue takes the gates of the queues involved in one fixed order (their names, sorted), each with a bounded
  wait, and gives back every gate if one is not got in time; the admission is one save of the run's record. Slots are counted from the
  records of admitted runs, so a crash leaves the whole admission or none of it, and a run whose runner is gone gives every slot back as it
  gives back its own queue's booking. A waiter wakes on events of all its queues and, because a pass that could not take its gates marks
  nothing done, the next wake finds it still owed (at the latest within the ten-second backstop).
- **Nested runs.** A run started inside another (or the work a hold booked) shares what its parent holds: it takes the parent's slots of the
  named queue. A slot the parent does not hold it books itself, and says so in one line naming the parent and what it keeps while the nested
  run waits. It cannot wait for ever on the parent once every holder of such a slot was admitted in all its queues at once (a holder
  never waits for cores or memory while it holds one); that argument does not cover a holder that took the slot by another means, a lock
  file for instance, which is why such a mix should be short. A parent that itself holds a slot is the exception: its nested run is
  refused a slot the parent lacks, at once (`nested-needs-slot`, exit 77), because two such parents holding slots A and B, each with a
  child waiting for the other's, would wait for ever (docs/design/scheduling.md §8, D5). Have the parent book the slot too. The same
  refusal meets the work of a slots-only hold, or the child of an unbooked run, that needs a slot its parent lacks.
- **Reports.** `tman ls` says which other queues a run books and which it waits for; `--json` carries `alsoQueues` and `waitingForQueue`;
  `tman queue pg` lists the runs that hold its slots (for their slots only, no cores) and the runs waiting for them.
- **An older tman on the same store.** While a run waits in several queues its record is saved as a schema an older tman leaves
  alone: it neither admits it on its own queue alone, counts, reaps nor lists it. When admitted it is saved as every record is, and the other
  queues it books are carried in the reserved label `tman.also-queues` (`<run id>:pg=1;...`), which an older tman keeps when it rewrites a
  record; the value names the run it was written for, so a label copied onto another run counts for nothing. The name is refused from
  `--label`, dropped from an inherited `TMAN_LABELS`, and not passed on to children.

A booking takes one slot of a queue that counts them unless it says otherwise (`tman run --slots N`,
`tman hold --slots N`; `--slots 0` takes none), and none of a queue that does not. A queue that
declares only `slots` leaves cores and memory to the host and books nothing of them by default
(`cores-default`/`mem-default` set a default cost). A queue without `slots` admits exactly as before.
The slot count binds everyone: a lone booking larger than the budget is admitted beside nothing, as a
lone run is for cores, but neither an exclusive run nor a starving one passes it — they skip waiting
for holds and outside load, and a slot cap that starvation could pass would be no cap. In a slot
queue a hold keeps arrival order behind a slot-taking waiter, starving or exclusive included, since
admitting the hold would take that waiter's slot.

### User reserve

`user-reserve` in `~/.tman/tman.kdl` keeps part of the machine for the person at it, that no queue
may book:

```kdl
user-reserve {
    cores 2        // absolute, or "25%" of the host
    mem "6g"
}
```

Every queue's budget is then the smaller of what it declares and the host less the reserve. The
host's unattributed load — the user's own processes, among others — eats into the reserve first;
only what is beyond it is booked beside the queue's admissions. A machine with no `user-reserve` (and
no `physical-host`) keeps every declared budget exactly, even one larger than the host. `tman queue
--json` reports the reserve as `host.userReserve` and each queue's `budget` (what admission uses)
beside its `declaredBudget`. In a virtual machine of less than twice the reserve, the user's memory is
booked in full: nothing is left out for it there.

### Run ceiling

`limits` in `~/.tman/tman.kdl` holds every run that was admitted with a booking to a multiple of it, whoever
started it (a script, an agent, a bare `ssh host tman run`). It is off unless the block is there:

```kdl
limits { mode "record"; mem-max 2.5; mem-headroom "4g"; loose-ram 0.5; loose-factor 3; loose-headroom "10g"; cpu 1.5 }
```

In `record` mode a run is held only to the loose stop and its record says what `enforce` would have done
(`tman show`: `limits`); in `enforce` mode it is held to `max(mem-max x booking, booking + mem-headroom)` with a
and, with `cpu`, a CPU quota. There is no soft `memory.high` by default: below the max it
throttles a run that cannot swap to a crawl instead of ending it, which keeps its booking and holds up everyone behind it. A run it ends reports what it used, booked and was held to, and counts as at least that
much, so the next booking of that work rises by itself. Holds, services, nested runs and runs with their own
`limit-mem` are left alone. Where the scope cannot be made (no user systemd session) the run goes on without the
limit and says so.

`run-ceiling` in `~/.tman/tman.kdl` is the most memory and CPU any one run on the machine may take,
whatever its project's `.tman.kdl` or flags ask for. It is for a machine whose job is not building — an
agent hub, a laptop — where one agent's full suite can take the memory every other session lives in:

```kdl
run-ceiling {
    mem "2g"              // required: limit-mem for every run
    cores 2               // optional: limit-cpus 2 and a max-cpu quota of 2 cores
    service-mem "3g"      // optional: for a long-lived run instead (default: mem)
    service-cores 2       // optional (default: cores)
    override-env "FLEET_HUB_OK"   // optional: VAR=1 lifts the ceiling for one run, logged
    advice "this is the agent hub: run builds and suites on a runner (fleet-run -- '<command>')"
}
```

The ceiling is held with the same kernel limits as a project's own [`limit-mem`, `limit-cpus` and
`max-cpu`](#kernel-enforced-limits): the run's tree is in a memory cgroup it cannot swap past, pinned to
that many CPUs (so `nproc` and every worker pool see them), and throttled to that many cores. A run's
own tighter limit stands; the ceiling lowers only what is higher or absent, and `tman status` /
`--json` name what it lowered (`ceiling`). A run that outgrows it is ended by the kernel, and the
reason on stderr and in the record names the ceiling and the `advice`:

```
tman: pid 41213 ended: tree memory reached limit-mem 2.0GB; the kernel ended the tree: this machine's
run-ceiling (~/.tman/tman.kdl) holds every run to it; FLEET_HUB_OK=1 lifts it for a run that must be
here. this is the agent hub: run builds and suites on a runner (fleet-run -- '<command>')
```

A long-lived run gets the `service-*` figures: one declared a service (`--service`, an alias's
`service true`), or one whose command line is recognisably a dev server or watcher — `npm`/`pnpm`/
`yarn`/`bun` running a `dev`, `start`, `serve`, `preview` or `watch` script (or `dev:*` and the like),
`next dev`, `vite`, `astro dev`, `ng serve`, `webpack serve`, `dotnet watch`, `nodemon`, `uvicorn`,
`flask run`, `hugo server`. Anything else is a step. A nested run (one a supervised run starts) is
inside its parent's limits already and is not lowered again. `tman hold` starts nothing and is not
affected.

The override is the escape hatch for a run that genuinely belongs on the machine: started with the
variable `override-env` names set to `1`, it is held to nothing but its own caps, says so on stderr,
and is appended to `~/.tman/ceiling-overrides.jsonl` (time, command, args, cwd, agent session).

### Drop-in config files (`tman.d`)

tman also reads every `~/.tman/tman.d/*.kdl` (under `TMAN_HOME`, beside the machine config), in file-name order, after
`tman.kdl`, as more of the same config. A tool that owns one part of the machine's setup writes its own file there instead of
editing the one the person at the machine edits: the CI runner's hooks keep their `class "ci"` in `tman.d/ci.kdl`. Only files
ending in `.kdl` are read (not `.kdl~` or a dotfile), and a drop-in works with no `tman.kdl` at all.

A top-level declaration made in two files (`queue "compile"`, or a block such as `scheduler`) is **applied from neither**: which
copy won would be an accident of file names. A queue so declared is undeclared, and its runs refuse to start. A limit is different:
a `class`, `user-reserve` or `run-ceiling` in two files **binds at its strictest**, since a limit applied from neither is no limit.
Every copy of a class applies, each a ceiling of its own; the reserve takes the larger of each field and the run ceiling the lower.
Either way it is a config error naming both files, said on stderr
(`tman: config error: queue "compile" is declared in ~/.tman/tman.kdl and in ~/.tman/tman.d/ci.kdl; neither copy is applied until one
of them is removed`), on the first lines of `tman queue`, and in `tman queue --json`'s `configErrors`. Everything else in both files
still applies. Two copies in one file are refused, as they always were. A waiter re-reads the drop-ins as it re-reads `tman.kdl`, at
its next attempt (an edit of a drop-in wakes no waiter at once: the 10 s re-check sees it).

### Classes of runs: a memory ceiling

A CI runner's jobs run inside a systemd slice with a `MemoryMax` of its own, while their holds are admitted against the whole
host's budget: tman could admit more CI holds than the slice can hold (on build3, booked CI-hold memory is 6.0 GB at the median,
10.5 GB at p90, 21 GB at p99 and 27.8 GB at most; 91 of 3,767 holds, 2.4%, booked over 16 GB). A **class** gives such work a ceiling
of its own:

```kdl
// ~/.tman/tman.d/ci.kdl
class "ci" {
    match-label "kind" "ci"      // one or more: a member carries every pair
    mem-ceiling "24576M"         // a size (24576M, 24g) or a share of the host ("40%"), as a queue's mem
}
```

A run or hold belongs to the class when its labels match every `match-label` pair. **No member is admitted that would take what the
class is charged past its ceiling** (the one exception is work a member books, below): a member that would waits, even when
the host has room, and says so —
`class 'ci' is at its memory ceiling: 20.0GB of 24.0GB held, and this needs 6.0GB; it waits whatever room the host has` on the
waiter's stderr, as `waitingOn` in `tman queue --json`, `waitingForClass` in `tman list --json`, and under `tman list`.

- **The charge.** A member is charged what admission charges it everywhere else (`charged` in `tman queue --json`): the larger of its
  booking and what its tree uses now, so a run that outgrew its booking holds the class at what it really takes. A hold has no tree
  of its own (its work runs outside it), so it is charged together with its work: the larger of its booking and what the runs it
  books take (below). A member that books no memory and that nothing books is charged only what it is measured using, which for a
  hold is nothing; give a class's holds a `--mem`. A waiter needs its booking. Both are cut to the ceiling: a member larger than the whole ceiling starts alone, charged as all of it (the queue's
  lone-run rule). Growth after admission can take the charge past the ceiling; nothing more of the class is admitted until it is back
  under. A hold of work already running (`--running`) is admitted as the queue admits it, and counts.
- **Non-members are unaffected**, and are never held behind a member its class keeps out: such a member is ahead of nobody outside
  the class. It does not drain the queue past `backfill-until`, does not hold the queue's reservation, and keeps no place ahead of a
  non-member, a member that also books another queue (`--also-queue`) included. Within the class, a member that has waited past
  `backfill-until` keeps its room: a later member, in any queue, waits when taking its need would leave that member none, so a large
  member is not passed for ever by small ones.
- **Work a member books is never held.** A nested run of an admitted member (`TMAN_RUN_ID`), a run of the same task, step and run as an
  admitted hold, and a run carrying every label of an admitted member hold (a CI job's own `tman run`, which inherits its hold's
  labels) wait for nothing the class has: their booker waits on them. They are charged with their booker, as above. A hold is never
  another run's work, retries of the same job included: each is charged its booking. Labels are the caller's word: a process of the
  same user that sets a hold's labels skips the class's wait, and is charged within the hold's booking until the hold's work takes more
  than that (never the host's room).
- **Every door.** The ceiling holds a member on the light lane, under `tman start-now`, under measured admission and under CPU-capped
  admission too.
- **Members are counted in every queue.** A pass whose line holds a member judges it under one more lock, so two queues' passes cannot
  each admit a member into the same room; a pass with no member in line does not wait for it. A member's end wakes every queue.
- Membership is by labels, and `TMAN_LABELS` hands a run's labels to everything it starts (all but `size.learned`, which speaks only
  for the run it labels): the job's own `tman run`s are members too, and the hold's work (above).

`tman queue` says per class `class "ci": ceiling 24.0GB; held 20.0GB; 1 waiting on the ceiling`, and `tman queue --json` carries
`classes`: `[{"name": "ci", "ceilingMb": 24576, "heldMb": 20480, "waiting": 1, "source": "~/.tman/tman.d/ci.kdl"}]` (`waiting`: members the class holds now; a hold of running work is never one; `source`: the file that declared it, which tells two copies apart).
docs/design/scheduling.md §6 has the rules beside backfill and reservations; the models are `tests/Statewalk/models/class-ceiling.kdl` (what a class guarantees), `class-ceiling-passes.kdl` (how the passes keep it), `class-ceiling-charge.kdl` and `class-ceiling-tree.kdl` (what it charges), `class-ceiling-children.kdl` (booked work, as deadlock freedom) and `class-ceiling-config.kdl` (a class in two files).

### A struggling machine

A machine that waits on its own memory, or switches between threads more than it works, gets slower with every job
added. While any tman runs on a machine, one of them judges it every 5 seconds, and nothing new is started into trouble:

```kdl
scheduler {
    pressure "observe"   // off | observe (the default) | on
    floor "observe"
}
```

`observe` changes nothing and logs to `~/.tman/pressure.jsonl` each time it would have closed, and each run that
would have waited. `on` holds admission.

| Switch | Closes when | Opens after |
| --- | --- | --- |
| `pressure`, memory | Linux: jobs waited on memory over 10% of 30 s, while the machine was reclaiming. Windows: page reads over 5 times their usual 99th percentile | a minute under a third of that |
| `pressure`, CPU | over 2 threads queued per CPU, **and** over 3 times the usual switches per busy CPU-second, **while** over 90% of the CPUs are busy | a minute under a third of that queue, or under twice the usual switches, or with under 70% of the CPUs busy |
| `floor` | memory in use, plus a minute of every run's growth, half a minute with `growth-reserve` (no further than the largest of its booking, its predicted peak and what it has needed already, until it is near that), passes 95% of memory (or memory less `user-reserve`, where there is at least twice as much memory) | 30 s under 95% of that limit |

What is usual is learned on each machine, and takes an hour of samples; until then the two comparisons with it close
nothing. High CPU use, full swap and large bookings are never reasons. A job stalled at its own limit is its own affair.

**Opening is gradual:** one job, then two, then four, 30 seconds apart; trouble that returns starts this again. Closed for
the CPU, one small job (1 core, 1 GB) is tried every 10 minutes. Nothing is paused or ended, a hold of work already
running is always admitted, and the time a line was held does not count toward a waiter's starvation bound. If the
watching tman dies another takes over, and a judgement older than 30 seconds closes nothing.

While memory is short, `pressure.jsonl` also gets a `take-back` line, `would ask` or `would stop`, naming the agent's test run whose room would be taken
back, with what it holds and the CPU time that would be at stake; another follows each 30 seconds until those named would cover it. Nothing is asked or stopped: the
record is there to judge the idea by (docs/design/scheduling.md §20). `take-back "off"` in the same block ends it.

`take-back "ask"` with `take-back-repos "mine"` goes one step further, for test runs labelled `by=agent` and `repo=mine` only. Such a run finds a file named in
`TMAN_ROOM_FILE`. While memory is short tman writes `{"cores":0,"memMb":0,"now":false}` there; a test runner that follows the file (testwalk does) ends the tests it is in, holds nothing,
and goes on when the file no longer says so: once the shortage is over, after 10 minutes at the latest, and then not again for 10 minutes. That time counts neither as a stall nor
toward `max-time`. A runner says that it follows the file in `<id>.follows` beside it (`{"pid":1,"startTicks":2}`); one that does not is never asked. Nothing is paused or ended. The log then has `asked`,
`no answer` and `room back`.

`take-back "stop"` asks in the same way, and a run that still holds most of its room after 2 minutes is stopped, if `pressure` and `floor` are `on` and jobs here are waiting on memory; a floor that has closed only asks. The run does not end: its tman removes the containers
labelled with it, takes its old place in line again with 1.25 times the memory it had needed, and starts the same command with `TMAN_RESTART` set, so that a runner that kept its results goes on from
them. `max-time` counts all its starts together, without the waits, and no `queue-timeout` ends it.
Once more than 96% of the memory is in use nobody is asked first: one such run is stopped at once, and another after 30 seconds if that was not enough. A run is stopped twice at most, and never while nothing in it follows the file.
`~/.tman/stops.jsonl` has a line before each stop (`stopping`) and one with what came of it (`back in line`, `ended first`, `not stopped`).

`take-back "pause"` does both, and before them it holds a run still (Linux, the kernel's `cgroup.freeze`): while memory is short, the run that still grows and has worked least, one at a look, a merge batch last. That ends its
growth and gives nothing back. It goes on when memory is enough again, after 5 minutes at the latest; one that can be stopped is stopped then instead. While a run stands still this machine starts nothing by measured room and asks nobody.
Only runs labelled `by=agent` of the listed repositories are held: builds and lints, and test runs whose runner follows the room file, since a pause can make a test fail by its own time limit. Never one that shares
a cgroup with anything else, has `docker` or `ssh` in it, holds a lock others wait for in tman's store, has a counted slot (itself or a run inside it), is waited for by its owner, or is being ended. One that could not be held is tried
again after a minute. The time a run stood still is not learned as its length. `pressure.jsonl` has `paused`, `not paused` with the reason, and `goes on`.

On a WSL and Windows pair (below), CPU trouble closes both sides, a Windows memory shortage closes both, and a WSL
shortage only WSL. `tman queue` and `tman list` say why nothing starts; `tman queue --json` has it as `host.pressure`.

### Measured admission

A booking is what a run *might* use, held for its whole life. On build3 (2026-12-19) 25 GB of 26 was booked while 9 GB was in
use, and ten runs waited on an idle machine. `measured` judges a waiter by the room the machine really has instead:

```kdl
scheduler {
    measured "observe"     // off (the default) | observe | on
    measured-margin 0.1    // the share of the budget kept free beyond the prediction (0.02 to 0.5)
    growth-reserve "off"   // off (the default), or a share of the budget (0.05) for the growth of all running work together, below
    young-charge "on"      // on (the default) | observe | off: what a run nothing predicts may still add, below
    young-charge-after 5m  // how long it runs before what it has shown counts (at least 1m)
    young-charge-k 2.5     // how many times the most it has needed so far it may still reach (1 to 10)
}
```

With `take-back` on and `take-back-repos` set, the gates (`pressure`, `floor`) keep only agents' runs of those repositories waiting, and of
these the kinds `test`, `ci`, `build` and `lint`: what can be asked, held still or stopped. Everything else, CI jobs' holds first of all, starts by the bookings as if the gates were off, also past a run they keep
out. With `growth-reserve` as well, those runs start only into memory that is there, whatever the bookings say, and the measured room is never taken for more than the machine has.

`growth-reserve 0.05` works only on Linux, with `take-back "pause"`, `take-back-repos`, `pressure "on"`, `floor "on"` and samples. Without it the room is what is free less all that every running job may still take, though they
seldom take it at once. A machine that holds a job still when memory gets short needs less for a start now: one reserve for all of them, and a margin of 10% at least, so that nothing is started only to be held. Jobs in their
first minute count at three quarters of what they may still take, the largest of them and CI's in full, and the floor carries a growth on for half a minute instead of a whole one. It only ever adds room: where the whole growth is less, that is kept. The run that has waited longest without memory for it may take half of that margin, if at least three earlier runs like it show that it needs no more than it books, and nobody else. And only for a start now: every expected or promised start is reckoned with the whole growth, for that comes in time. The
watcher says in `pressure.json` that this machine holds jobs; where no watcher says so, the whole growth is kept, whatever the file has.

```
free memory = budget − memory in use − Σ what admitted work may still add − margin × budget
free cores  = budget − busy cores − Σ cores of runs too new to show
```

A run starts when its memory is free in full and at least nine tenths of its cores are: lacking the rest it ends a little later, while waiting for it would keep the whole line waiting.

Memory in use and busy cores are the host's, less the user's own load inside their `user-reserve`: the budget leaves the reserve out
already, so load within it is not the queue's (`reserveMb`, `reserveCores`). Load past the reserve is charged, as the bookings charge it.

What an admitted run **may still add**: a run younger than a minute, or with no sample yet, its whole booking; a warm run, a
minute of its present growth (carried no further than the floor carries it), or the rest of its predicted peak if that is more. The rest of the peak comes from the run's
history: every run now records the most memory it needed in each tenth of its life (`memNeedCurve`), and a prediction carries,
for each tenth, the p90 of what runs of the same work still needed from there to the end (`restPeakMb`), so a build whose peak is
behind it is not charged for it again. Without a curve it is the whole predicted peak until the run has gone 1.5 × its median
duration; with no memory prediction at all, its booking until it has run `young-charge-after` (5 minutes), then `young-charge-k` (2.5)
times the most it has needed so far, if that is less (a nested run, and a run with no sampler, keep their booking). A run whose name is new each time is never predicted: on build3 (2026-12-21)
two such runs booked 3 GB, used 200 MB and held 5 GB of the room for their whole lives. 5 minutes and 2.5 are fitted from the
runners' recorded need curves: of the runs still going at 5 minutes, under 1% later needed more than 2.5 times what they had by
then. Each run it charged logs a `young-charge` line to `measured.jsonl` when it ends (`needAtChargeMb`, `k`, `chargedMb`,
`finalNeedMb`, `outgrown`), so how often a run outgrows it is measured; `observe` logs those lines and charges the booking. A hold of running work is in use already: after ten minutes it may grow by a
quarter of the memory it booked over what it was measured to use (a new hold, all of it). For cores it is half in its first minute, as for a run, and nothing from then on, whether its work
runs yet or not: the machine's busy cores show the rest, also of a job in a container, which its hold does not see. A hold is measured by its
owner's process tree, which does not show a job's containers; whoever booked it can report their memory in `~/.tman/hold-use/<hold id>.json`
(`{"at": "<time>", "memNowMb": 2100}`, written to another name and renamed into place at least once a minute, removed after the job).
A report older than two minutes, or of more than the machine has, is left out, and what the containers no longer hold counts as still to come. Work booked here
that runs on the other surface (`on=peer`) is charged its whole booking: neither side measures it. A waiter is judged at its prediction where it has one, not at a
flag or floor booked over it.

It never outranks trouble: with no fresh judgement of the machine (the watcher of [A struggling machine](#a-struggling-machine)),
while it is struggling for memory or CPU, or while the memory floor is not open, it admits nothing the bookings would not; and
where the host is not measured (macOS, a Windows surface) it admits nothing either. Line order, reservations, backfill and the
slot budget hold as before: a run that fits by measure is passed through the same rule (`Admission.Admits`) as one that fits by
its booking. A run it admits is booked as any other, so `tman queue`'s `free`, a reservation's ETA and every placer read the
same bookings as before.

`observe` changes nothing: each waiter the bookings keep waiting that it would have started is logged once to
`~/.tman/measured.jsonl` (`would-start`), and when that waiter is admitted the line says how much sooner it would have been
(`admitted`, `soonerSeconds`). `on` admits it (`started`). Every line carries the room it was judged by, busy and still-to-come
cores included, and while runs wait each queue also logs a `sample` line once a minute (`waiting`, the room), so the stretches in
which nothing is admitted leave a record too. `tman queue` adds a `measured` line; `tman queue --json` carries
`measured` per queue (`mode`, `freeCores`, `freeMemMb`, `inUseMb`, `busyCores`, `toComeMb`, `toComeCores`, `startingCores`, `marginMb`, `margin`,
`closed`), `probe.bookedAdmitsNow` and `probe.measuredAdmitsNow` beside `admitsNow` (which follows the mode), `measuredSince` on
each waiter, and `predictedEndAt`, `toComeMb` and `restPeakMb` on each admitted run.

**Overrides.** `tman start-now <id|name|--label K=V> [--reason R]` starts a waiting run at the next pass, past the line and
the bookings, if the measured room fits it — whatever the `measured` switch says, and in `observe` on the room itself, never
less what a would-start was logged as taking; past the booked cores it has to fit what the last 75 seconds left free; the pressure watcher, the floor, slot budgets and an admitted exclusive run
(which holds the queue until it exits) still stand, an `--exclusive` run asked to start still waits for the admitted runs to end, and it is logged (`start-now`, with who asked). When it
delays a waiter that is owed its start (a CI hold, a run past `backfill-until` or the reservation's holder), that is logged as
`start-now-would-refuse`, with the waiter and both projected starts. Where the user's window has installed its public key
(`~/.tman/window-keys`: one base64 ECDSA P-256 key a line, writable by its owner only) it is refused instead (exit 5, the waiter named, the run
keeps its place; `start-now-refused`), unless the window signed the request: `tman start-now <full id> --grant -` reads that grant from
stdin, for one run on one machine, once, within a minute and a half (`start-now-over`). tman never prints or stores a grant. `tman queue --json` says
`host.name` and `host.takesWindowGrants`, and `startNowGranted`, `startNowRefused` and `passedByUser` on each waiter. `tman prio <id|name|--label K=V> <n>` sets a waiting run's
priority, -9 to 9: each step places it 5 minutes earlier (or later) in line, aging as the `priority` block does, never a lane; a
run started with the label `prio=N` has that priority until then. `tman queue --json` carries `priority`, `startNowAt`,
`startNowBy`, `waitingOn` (null unless the machine's state, a ceiling or a gate keeps it) and `waitReason` (always a sentence, for people: what it is
short of and who holds the most of it, or which run ahead the queue is kept free for) on each waiter, with `predictedStartAt` (when the admitted runs' predicted ends free room for it and
for every waiter ahead of it; an estimate for an ETA) and `predictedWallSeconds` (its median predicted duration). `expectedStartAt`,
on each waiter and on `probe`, is for comparing machines: the first moment the run fits the measured room once the
waiters ahead of it have started in their turn, each run taken to last its p90 and a waiter with no history 5 minutes; null when nothing can be said,
and `expectedStartUnknown` then says why (the hold, service or idle run without a known end, a closed or slowed machine, a machine
whose own memory does not hold it, or load outside tman). Every absolute time in `tman queue --json`
(`expectedStartAt`, `predictedStartAt`, `predictedEndAt`) has a twin in seconds from now (`expectedStartInSeconds`, ...), and the
document carries `now`, this machine's clock: a placer comparing machines compares the seconds, never two clocks
(docs/design/scheduling.md §11, N5).

`scheduler { fair-turns "on" }` (off by default) lets agents take turns: a run labelled `by=agent` stands 2 minutes further back in line for each other run of its `session` label (without one, of its `agent` label) in the
queue when it joins, 10 minutes at most. It changes the order only: with room for all nobody waits for it, and a run is passed only by those that join within that time after it. Holds, CI and the
user's own runs are never moved.

`scheduler { short-first "10m" }` (off by default, an hour at most) puts a run that is over soon that much further forward in line: one like which at least three earlier runs took 3 minutes or less
(their median). A longer run is passed only by short ones that join within that time after it, never by a stream of them. Holds are never moved. Set it no higher than the `head-start` of
`priority`, or short runs pass CI jobs that came first.

`scheduler { hold-cores "on" }` (off by default, Linux) holds what runs inside a hold to about the hold's cores while the machine is short of them. A run nested in a
hold books nothing, so 30 threads can work in a hold of 2 cores. With it, each run started directly in a hold that books cores gets a scope of its own; from 1.5 threads
queued or running per CPU on it is held to 1.5 times the hold's cores, 2 at least, for a minute at least, until fewer than 1 per CPU are left. CI's holds are left out.

**The light lane.** Tiny control work does not wait for a booking: a waiter whose program the machine config names, or whose
own history (at least 3 runs of the same key) peaked at 256 MB or less, averaged 0.25 cores or less and took 30 s or less at the
p90, starts at the next pass past the line and the bookings, booked at no more than that size, at most 4 at once per queue. A service
(`--service`) takes it when it books no more than 256 MB and 0.25 cores and no earlier run is known to have needed more memory, in 8 seats of its own:

```kdl
scheduler { light "beaglectl" "notify-send" }   // program file names; history qualifies other work by itself
```

BeagleTerm runs every operation's command under `tman run`, so a notice posted from a timer waited in the hub's two-core queue
behind builds (2026-12-19). Holds, exclusive and reserving runs, runs that take slots or wait in a second queue never take the
lane, nor does a pooled prediction (other work). A program the config names waits for no `max-parallel` slot either. The pressure watcher, the memory floor and an admitted exclusive run still hold it. Each light start is
logged to `~/.tman/measured.jsonl` (`light`, with `why`: `config`, `history` or `service`) and the record carries `onLightLane`.

**CPU-capped admission.** A run whose memory fits, but which waits only on cores, starts at the cores that are free — the fewer of
what it asked for and what the bookings leave (with `measured "on"`, or what the measured room leaves, if more) — and is held to them
by a CPU quota: the same systemd scope, delegated cgroup or Windows Job Object that holds `max-cpu` (see
[Kernel-enforced limits](#kernel-enforced-limits)). Overrunning memory kills a run; overrunning cores only slows it, so a run that
would fit on fewer cores need not wait for all of them. On one runner (2026-12-20) a filtered `dotnet test` predicted at 5.3 cores
waited behind 6.9 cores of bookings in a 6-core queue, with 3.3 cores busy and 7.9 GB free, and its caller gave up on it 73 times;
about 2 cores would have run it.

- It never starts under the floor: half its predicted cores, and at least one core (`Admission.CapFloor`). Replayed over two runners' records, a floor of one core alone or of a quarter of the prediction admitted more runs capped (670-735 against 528 on the busier runner) and made CI jobs wait longer (p90 +34-50%), where half held CI where it was. Under that it waits as before.
- Its memory and slots are booked in full; its cores are booked at the grant, so the queue's `free` and every placer read the grant.
- It is judged by the same rule as any run of that size (`Admission.Admits`): line order, a reservation, `backfill-until`, a
  starving waiter and an admitted exclusive run hold it as before, and a waiter ahead that drains the queue is passed only when it is
  projected to start no later beside it, or the capped run to end first on its **stretched** duration.
- Its predicted duration is stretched wherever an end is projected: a reservation's ETA, backfill, `predictedEndAt`, `expectedStartAt`, the measured
  room's memory curve. The stretch follows the work's CPU curve, learned from its uncapped runs (mean cores in each tenth of a run's
  life, the p90 over runs): the mean over its tenths of max(1, cores ÷ grant). A test phase near one core runs at its own speed under a
  cap of two, and a build phase at eight runs four times as long. Without a curve the stretch is the p90 peak cores ÷ grant, else
  predicted ÷ granted. Planning errs late (`Admission.Stretch`).
- A capped run that others wait behind is raised first (`Admission.Uncaps`). That is one holding a counted slot a waiter wants, or any
  capped run while a waiter drains the queue (holds the reservation, waited past `backfill-until`, or is starving). When cores free
  up, the pass raises it toward its prediction before admitting anything new, and its runner widens the quota within 5 seconds. A
  grant never goes down. `admittedCores` is then the raised grant, `cappedAtCores` the one it started at, from which its end stays
  projected. `measured.jsonl` logs `uncapped`.
- Holds, exclusive runs, services, runs joined to another queue and light runs are never capped, nor is any run on macOS, which
  cannot hold a tree to a quota. Where a quota cannot be set at start (no systemd user session, no delegated cgroup), the run is
  started anyway and is only slower than the bookings say; tman never culls it for going over its grant.
- The record says so: `admittedCores` is the grant, `cappedAtCores` the grant it started at and `cappedFromCores` what it was predicted at (`tman show`: "held to them;
  predicted N"); the run says "admitted at N of its predicted M cores" as it starts; `measured.jsonl` logs `capped`; the history
  reads a capped run that used its whole grant at its prediction, so capping never lowers the next prediction to the grant.
  `tman queue --json`'s probe carries `cappedAdmitsAtCores`.
- Its `max-time` and `stall` limits are as many times longer as its grant is smaller (predicted ÷ granted cores; `limitStretch` in `--json`), so no
  run is ended for the speed its grant gave it. They stay that long when the grant is raised, and when the run is stopped and starts again. A
  `tman run` inside it reads the same from `TMAN_LIMIT_STRETCH`.
- Its child reads the cores it is held to from `TMAN_CPU_LIMIT_CORES`: a wrapper that starts a scope of its own inside the run holds the work to them
  there, or it would leave the quota behind. A grant raised later is not told.
- A run whose result depends on its speed (a measurement, a test with tight times) says `--label cores=whole` and waits for all its cores.
  `cpu-capped-not "mine" "owner/other"` in the machine config says it for every run with one of these `repo` labels. The queue in `tman queue --json` has
  `capsCpu` (runs may be capped here) and `neverCapped` (that list).

```kdl
scheduler { cpu-capped "off" }   // on | observe (logs would-cap, admits nothing) | off
// scheduler { cpu-capped "on"; cpu-capped-not "mine" }   // never for the runs of this repository
```

Unset, it is `on` where `measured "on"` and `observe` elsewhere: a machine that admits on its measured room is one whose record the
replay reproduces, and elsewhere the cap is watched before it acts.

The margin can be set by an automated tuner without touching the machine config: `~/.tman/tuning.json`,
`{"measuredMargin": 0.12}`, wins over `measured-margin` when it is inside the bounds and is ignored otherwise. `"measured": "on"`
there (or `"observe"`, `"off"`) is one machine's switch, over the shared machine config's: fleet-run's `trust <host> on`.
`"switching": "observe"` there keeps the judgement that a machine switches between threads more than it works from holding runs back; it is only logged.
Every run reads that itself, so it also holds while an older tman watches the machine; and after `tman swap` the older one leaves the watch to the new.

`"coreTarget": "on"` there (Linux, with `real-use`) lets the cores up to which work starts follow how long the median run stands still for want of a CPU, read
from the kernel's `cpu.pressure`. Under 7% of its time and with somebody waiting, the target grows by a sixteenth of the machine's cores every 15 seconds, to one and a half times
the cores at most; over 20%, by three runs or more, it falls at once to 85% of the expected use, and does not grow for two minutes. With fewer than three runs to judge by for
a minute it goes back to the machine's cores. A run at a CPU limit of its own does not count. What a target above
the cores adds is only for an agent's run of a repository in `take-back-repos` that takes no counted slot; every other run starts by the machine's own cores. Memory is
judged as before. `"observe"` only moves and logs it (`"gate":"cores"` in `pressure.jsonl`).

**Runs that yield.** A run of priority below 0 with the label `cpu-weight=follows` yields its cores (Linux, with `measured "on"`): its command finds `TMAN_CPU_YIELDS=1` and runs
its work at a small CPU weight, and in return tman counts the cores it uses as free for every run that does not yield. Its memory counts as any run's. Set the label only on a command that does
set the weight, in a cgroup beside those of the other runs; tman takes its word for it. All yielding runs together are expected to use one and a half times the machine's cores at most. Whether a run
yields is decided when it starts; `tman prio` does not change it later. No hold, service, exclusive run or run with a counted slot yields, nor does a run started inside another. However long
a yielding run waits, the line is not kept clear for it before a run that does not yield. One that stood still for over 80% of its time for five
minutes counts as any run until it gets on again. `tman queue` says which runs yield.

`tman predict --errors [--since 7d] [--json]` says how far predictions were from what runs used: peak over predicted memory and
duration over predicted duration (p50, p90, the share that outgrew the prediction), overall, by source, and the keys furthest off. With `--projection` it also judges the projections backfill relied on: a run
admitted past a draining waiter records the end it was projected to reach (or that it passed beside, taken never to end), the waiter
records the start it was projected to have when it was first passed, and the report gives how late each was (p50, p90, share late,
worst). This is the evidence the slip budget is set from (`docs/design/scheduling.md` §13 E4, §6 H4).

### One machine, two surfaces (WSL and Windows)

A WSL distro and the Windows install beside it are two tman stores on one set of hardware, and each
would otherwise budget all of it. `physical-host` names the machine they share and how to read the
other surface's store:

```kdl
// in WSL's ~/.tman/tman.kdl
physical-host "beagle-ab" {
    cores 16                          // the machine (default: what this surface sees)
    mem "64g"
    share "50%"                       // this surface's part when the peer cannot be read
    peer "/mnt/c/Users/me/.tman"      // the Windows tman home, as WSL reads it
}
// in Windows' ~/.tman/tman.kdl
physical-host "beagle-ab" {
    cores 16
    mem "64g"
    share "50%"
    peer "\\\\wsl.localhost\\Ubuntu-24.04\\home\\me\\.tman"
}
```

At every admission a surface reads the peer's run store and books against the machine less the user
reserve less what the peer has admitted (a peer run that is not a hold and has not saved for ten
minutes is an orphan and books nothing). On Windows the WSL VM's resident memory (`vmmem`,
`VmmemWSL`) stands for the WSL surface's memory when it is larger than what WSL booked: it is the WSL
surface's load, never the user's. A surface never gets more than it sees itself, so WSL's
`.wslconfig memory=` bounds it. When the peer cannot be read within 2 s — the path is missing, a
stopped distro behind `\\wsl.localhost`, records of another schema — the surface takes its `share` of
the machine less the reserve, never the whole of it. `tman queue --json` reports it under
`host.physical` (`peer.reachable`, `peer.booked`, `peer.vmMemMb`, `peer.error`, and `surface`, what
this surface may book).

**The peer's unbooked load counts too.** Bookings are only what the peer's tman admitted: a WSL
distro's `/proc/stat` sees its own VM and nothing else, so the Windows side's own work — a GitHub
Actions runner, a browser, `vmmemWSL`'s neighbours — was invisible to it. Each surface on a
`physical-host` machine therefore publishes what it measured, at every admission attempt, in
`host-load.json` in its own store: the time, its OS, the host's busy cores and memory in use, and
what its live admitted runs account for (measured cores, else booked; booked memory). Windows
measures the cheap way — `GetSystemTimes` over the same shared sample window Linux uses, and
`GlobalMemoryStatusEx`. The reader charges the peer's **unattributed** load — host use less its
bookings, and, reading a Windows peer from WSL, less this distro's own use (busy cores, and memory
not free, page cache included), which is the VM and already in the Windows figures — beyond the
peer's part of the user reserve (`1 − share` of it; this surface's own outside load eats `share` of
it, so the reserve is spent once, not once per side). On Windows the larger of that and the VM's
resident memory stands for the WSL side's memory, as before.

A reading older than 2 minutes, from a clock more than 2 minutes ahead, or absent, is **unknown and
charged nothing**: it says what the peer was doing, not what it is doing, and charging it would
hold this surface back for load that may have ended an hour ago with nothing to correct it until
the peer measures again. The peer's bookings and the reserve still apply. A surface publishes only
when it admits — no thread measures in the background — so a side where no tman is admitting has
no fresh reading and its own load goes uncharged until it does. The one exception is work judged by
`machine-memory "on"` (below): without a fresh Windows figure it waits. Windows still books only its
admitted runs and the WSL VM for its own admission; it publishes its host load for WSL, and does not
yet charge its own unattributed load. `tman queue --json` adds `peer.outside` (what is charged, or
null) and `peer.loadAt`.

**Work booked for the other side is that side's own.** A hold labelled `on=peer` (`--label on=peer`) books
this surface's queue for work that runs on the PEER: the WSL side's hold for a Windows GitHub Actions job,
whose NetworkService worker Windows' tman cannot own, or an E2E run's reservation. The surface that books it
counts it among its admissions and takes it off what it charges as the peer's unattributed load (the work is
in the peer's host figures); the peer reads it from the store (or from `forPeerCores` / `forPeerMemMb` in the
reading the booking side wrote into its store) and takes it off its OWN budget, as its own booking. Before
0.16 the peer skipped it, so a Windows surface — which measures none of its own load for admission — judged
its budget as if the CI job or the E2E run did not exist. `tman queue --json` reports it as `peer.here`.

**A surface that cannot read its peer says so.** Each reading carries `seesPeer`: whether that surface read
the other's bookings for the pass. A surface whose peer says `seesPeer: false` keeps to its `share`, because
the blind side admits up to its own share whatever this side booked; two sides judging the machine by two
different pictures would otherwise oversubscribe it. A surface writes its reading into the peer's store only
when that store exists: it never creates the path (a WSL distro whose `/mnt/c` is not mounted has an empty
`/mnt/c`, and a created `Users/<me>/.tman` there hid the missing mount).

**Alone means alone on the machine.** A run larger than a surface's budget is admitted alone, so a suite
bigger than the budget can start at all. On a `physical-host` machine that holds only while the other surface
is idle too: while the peer has work booked (its own admissions, or work it booked to run here, `on=peer`) a
run must fit the budget that is left, and the starvation bound does not let it past the peer's work either; it
starts when it fits or when both sides are idle. Work there that never ends (a service, or a standing container's hold, `kind=container`)
is not waited for: the run then starts past the budget, but its memory must fit what that work leaves. An unreadable peer does not count as busy, because this
surface already keeps to its `share`.

By default the two sides coordinate by reading, not by a shared lock: two surfaces admitting in the same instant can each
miss the other's newest admission, so the machine can be oversubscribed by one admission per surface until the next
attempt. `machine-memory "on"` closes that.

**One account of the machine's memory and cores.** A Windows job booked in WSL (`on=peer`) takes Windows' memory, not the VM's. With
`machine-memory` it is judged by Windows' memory only:

```kdl
// in ~/.tman/tman.kdl on both sides
scheduler {
    machine-memory "on"          // "off", "observe" (the default with a physical-host peer) or "on"
    machine-memory-vm "size"     // the VM counts at its full configured size (the default); "use": by its bookings and what it holds
}
```

- A start must fit the machine less the user's reserve, the VM and what both sides have admitted. A run past its booking counts with what it
  holds plus the growth its history predicts. Cores are one sum in the same way.
- What is free now decides last: Windows' free physical memory must cover the booking, the reserve and what admitted work may still take.
- Both sides admit under one lock, `machine.gate` in the Windows store, held open for one pass (Windows and WSL refuse each other's open of
  a file on the Windows drive). The first waiter that ending work will let start keeps its room there: later work on either side leaves it.
- A Windows job never books more than the machine less the reserve and the VM, so one sized for a larger machine still starts, alone.
- With no fresh Windows figure, no reachable store or no lock (also a `machine.gate` this side may not write), such a job waits and says
  so. Work inside the VM goes on by its queue.
- `"use"` is for a machine whose VM is so large that nothing would be left beside it. `"observe"` starts what tman started before and
  records on the run where the account would have decided otherwise. `tman queue --json` shows the account as `machine`; its `alone` says
  why the other side doesn't keep to it (switched off, or a tman too old), when both could still start into the same room.

Before you switch it to `"on"`:

1. Upgrade tman on both sides, the WSL side first. An older tman takes no lock and doesn't read the other side's kept room.
2. Have something run `tman queue` every minute on both sides (a scheduled task on Windows, a timer in WSL). A figure older than 2 minutes
   counts as unknown, and an idle side measures nothing else: Windows then does not know how large the VM is, or WSL what is free. A task that writes `host-load.json` itself must keep the fields tman wrote and add `TotalMb`,
   `FreeMb` and `VmMb`.
3. Leave it at `"observe"` for a while and look at what the runs recorded.

### Holds

A hold books a queue's cost for work tman did not start. `tman hold` without `--wait` keeps the hold
for as long as it runs — until `--pid` exits, Ctrl+C, `tman kill` or `tman release`. With `--wait` it
returns as soon as the hold is admitted and prints its id (with `--json`, NDJSON: an `added` line at
once, a `waiting` line each time its place in line or the budget it waits on moves — with
`"budget": {"cores", "memMb", "slots"}`, the queue's budget as that attempt judged it — then `admitted`, or `ended` if the wait
ends unadmitted — at its `--queue-timeout`, on a kill or release, or when its owner exits):

```sh
id=$(tman hold --queue agents --pid $agent_pid --label kind=agent --wait)   # blocks until admitted
...
tman release "$id"                                                          # or: the agent exits
```

On a machine that keeps one memory account for Windows and WSL (`machine-memory "on"`), a hold that asks for more memory than the
machine could give even when idle is refused at once (`endReason` `too-large`, exit 75) and says how much there is. A run is booked at
that most instead, and starts alone once that much is free. Memory Windows itself holds beyond the user's reserve is not counted here:
work that fits the most but not what Windows leaves waits, and its wait reason says how much is free.

A `--wait` hold needs no tman process: its record names its **owner** — the `--pid` process, else
the process that ran tman — by pid and start time (start ticks on Linux, the start time elsewhere,
as `tman probe` compares), and every tman command's sweep gives the booking back once that process
is gone, so a reused pid never keeps it. `tman kill <id>` ends it at once, and `tman release <id>` does
once no work runs under it (or with `--force`); both touch nothing else, and the owner is never signalled. Holds are named by id, since every hold is named
`hold`.

A hold whose work has used no CPU for two hours (under 2% of a core in every sample) is charged its memory and no cores, so the
next in line can have them, until a sample shows CPU again. The same goes for a run, `--service` or not: a web server nobody has
asked for anything keeps its memory and slots, not its cores. An idle run's cores go only to runs that end, never to a hold or a service:
those would still be there when it works again, and a queue over its budget with nothing in it to wait for admits nobody. Past the starvation
bound a run that ends does not wait for an idle run to end either, if its memory and slots fit beside it: like holds and services, it may never do
so. Runs give up cores only
on Linux, where the host's measured load still charges what a run started outside its own process tree. `tman queue` says so on its line, and `tman queue --json` says since
when in `idleSince`. The two hours are measured, never assumed: a run older than the tman that first samples it waits them out, unless the
kernel's CPU count for its own scope and its own tman's readings both show that it did nothing. tman must be able to see the work for that: a hold labelled `on=peer`, one with no owner pid and one without a fresh sample keep their whole
booking. Every tman command, waiting run and `tman watch` takes the samples. On Windows and macOS a hold's work that runs outside its owner's process
tree is not seen, so give such a hold no owner pid.

A hold for a virtual machine, labelled `kind=vm` and `vm=<name>`, is read on Linux from the QEMU process started with that `-name`, not from its owner. Measured
admission then expects only the memory the machine has not taken yet. While no such process is found, or a first look finds more than one, the hold keeps its whole booking.
It still needs an owner pid: a hold without one is not read at all.

`activeAt` on each admitted entry of `tman queue --json` is when tman last saw its work do anything, however lately: for a run, output, CPU
or io past what an idle runtime's timers use, which is what `--stall` judges by; for a hold, the last sample that showed CPU, or the first
sample. It is null when tman cannot tell: a run whose own tman stopped writing or cannot read its process tree, a hold without a fresh
sample, a peer's work. A run that has never shown any activity is null too, so null does not mean that all is well. It is a reading for whoever looks for hung work, and tman decides nothing by it.

A CI job's hold (labels `kind=ci` and `agent=ci:<runner>:<repo>:<workflow>/<job>`) is taken by measured admission at what that job's
past holds used (p90 peak × 1.25), not at its booking. A caller that sized the hold from its own history already says so with the label
**`size.learned=1`** (the CI hooks' hold-size.py sets it; a hold left at the hook's default carries no label): tman then takes the booking
as given and does not size it again from the job's history, so two learners do not stack. The job's past durations still project when
the hold ends, and what the hold used is still recorded in the job's history, so a hold that later loses the label is sized from it.

A `--wait` hold can change owner without being given back. A supervisor replaced by a successor
while the work it booked keeps running — a daemon's live upgrade that hands its terminals to the
new daemon — moves the booking instead of releasing it and booking again, which left a moment in
which the next waiter in the queue took the slot:

```sh
tman hold transfer "$id" --from $old_pid --to $new_pid   # compare-and-swap on the current owner
tman hold transfer --from $old_pid --to $new_pid --label kind=agent   # every agent hold old_pid owns
```

The hold keeps its admission, cost, slot, labels and id; only its owner (pid and start) changes, and
`owner.transferredFrom` / `owner.transferredAt` in `tman list --json` say from whom and when. The
old owner's exit no longer ends it — the sweep re-reads a hold under the same lock a transfer
writes it under before it ends one whose owner is gone, so a sweep that read the record before the
transfer cannot end it afterwards. The target must be a running process; a hold already held for it succeeds,
so a donor and its successor can both ask. A waiting hold and a hold a tman process keeps (no
`--wait`) are refused, as is a hold `--from` does not own.

## .tman.kdl

Resolved from the current directory upward, like `.git`. An alias (`tman test`, `tman run --alias
test`) runs in the directory holding that `.tman.kdl`, so its args can be written relative to the
config and the record's cwd is the config's directory. A bare `tman run -- cmd` runs where you
are standing.

```kdl
defaults {
    stall "30m"       // hang backstop, not a runtime budget — see --stall above
    max-parallel 2
    retain "24h"      // how long finished run records are kept
    retain-success "1h"   // a passing run's full record; its summary line stays
    retain-summary "7d"   // a finished run's summary line
    // opt-in ceilings — a build is supposed to saturate cores and can want several GB
    // max-mem 8192      // MB the process tree holds, shared pages counted once (Linux)
    // max-cpu 95        // percent of the machine the tree is held to (a kernel quota; throttles)
    // max-cpu-action "kill"  // cull above max-cpu instead of holding the tree to it
}

alias "test" {
    command "npm"
    args "run" "test"
}

alias "e2e" {
    command "pytest"
    args "tests/e2e" "--tb=short"
    max-time "30m"
    max-mem 4096
}
```

The parser reads a subset of KDL: nodes with string and number arguments, `//` and `/* */`
comments, and `/-` slashdash, which comments out the next node or value. Properties
(`max-parallel=4`) are refused with a message naming the `max-parallel 4` form to write instead.

The file is read whole or refused with exit 127. A node tman would otherwise skip is an error
naming it: an unknown or misspelt setting (`max_time`), a setting given twice or with no value, a
second `defaults` block or alias of the same name, a block cut off before its `}`, or a `/*`
comment that never closes. Each of those used to load, leaving out a bound the file declared.

## Run logs

Every run governed by a `.tman.kdl` writes its combined stdout and stderr to `.tman/<alias>.log`
next to that config, and a run that does **not pass** also writes `.tman/<alias>.fail.log` — a
digest carrying the outcome, the command, and every failure line in the log with the lines that
followed it, plus the tail. tman prints the digest path on stderr when it writes one.

```
$ ./test
...
tman: failures logged to /home/you/project/.tman/test.fail.log

$ cat .tman/test.fail.log
tman failure digest — test
  outcome:  exit 1
  command:  /usr/bin/python3 -m pytest -q
  cwd:      /home/you/project
  started:  2026-08-23 16:30:40Z  (2.1s)
  full log: /home/you/project/.tman/test.log

── 3 failure line(s) ──
     7: E   AssertionError: widget count wrong
     8: E   assert 1 == 2
     9:
    10: test_smoke.py:2: AssertionError
    11: =========================== short test summary info ============================
    12: FAILED test_smoke.py::test_fails - AssertionError: widget count wrong
```

The point is the clearing. **Both files are truncated at the start of every run, and the digest is
deleted when a run passes**, so what is on disk always describes the last run of that alias. A
digest that outlived the failure it reported would be worse than none, because it reads exactly
like a real one — the presence of `.tman/*.fail.log` *is* the signal that something is broken now.

That is what makes it useful to an agent: it can answer "which test failed" by reading a path it
can name, without re-running the suite, and long after the console output it came from is gone.

Failure lines are matched by **shape, not by runner** — `FAILED …`, `--- FAIL:`, `[FAIL]`,
`Failed!`, `panic:`, `not ok`, `: error …`, `×`, `●`, and friends. A runner whose output nothing
matches degrades to "no failure lines matched" plus the tail, never to an empty file that reads
like a clean run.

| | |
| --- | --- |
| location | `.tman/` beside the governing `.tman.kdl`; `tman init --gitignore` ignores it |
| three files per **alias**, not per run | `<alias>.log`, `<alias>.fail.log`, and `<alias>.lock`, so the path is nameable without looking a run id up first. The `.lock` is what keeps two runs from writing one log: a named run is already alone by its name lock, but `max-parallel 2` admits two unnamed `tman run -- npm test` at once, so each run claims the lock while it writes. The second claimant gets no log and says so — `tman: .tman/npm.log is held by a concurrent run; this run's output is not captured`. The lock file is never removed: it sits outside the store, where the store's lock sweep does not look |
| nested runs | a run inside a supervised tree (`TMAN_RUN_ID` set) opens no log, as it claims no slot: its parent is already capturing the same output, and a second file under another name is the one an agent reads by mistake |
| no `.tman.kdl` | no log — an unconfigured `tman run` has no project to write into, and `.tman/` dirs scattered through arbitrary cwds is not a side effect a supervisor should have |
| size | the full log is capped at 64 MB, after which the most recent 512 KB is kept and the cut is marked |
| killed runs | get a digest too: the outcome line names the kill reason, and the tail is the last output before the silence |
| a log write that fails | a full disk or a vanished mount stops capture with one line on stderr; the run goes on, and its digest is still written, with a `capture: failed` line saying the full log is incomplete |

## AI agent setup

Which mechanism you get depends on one property of your agent: whether its pre-tool hook can
**replace** a shell command, or only allow and deny it. There is a guide per agent, each with the
exact config, a runnable adapter where one is needed, and a smoke test:

| agent | integration | hook event | guide |
| --- | --- | --- | --- |
| Claude Code | rewrites | `PreToolUse` | [setup/claude-code](https://dev.standardbeagle.com/tman/setup/claude-code/) |
| Codex CLI | rewrites | `PreToolUse` | [setup/codex-cli](https://dev.standardbeagle.com/tman/setup/codex-cli/) |
| Gemini CLI | rewrites | `BeforeTool` | [setup/gemini-cli](https://dev.standardbeagle.com/tman/setup/gemini-cli/) |
| opencode | rewrites | `tool.execute.before` | [setup/opencode](https://dev.standardbeagle.com/tman/setup/opencode/) |
| Cursor | gates | `beforeShellExecution` | [setup/cursor](https://dev.standardbeagle.com/tman/setup/cursor/) |
| Antigravity | gates | `PreToolUse` | [setup/antigravity](https://dev.standardbeagle.com/tman/setup/antigravity/) |
| Kimi Code CLI | gates | `PreToolUse` | [setup/kimi](https://dev.standardbeagle.com/tman/setup/kimi/) |
| GitHub Copilot CLI | gates | `preToolUse` | [setup/copilot-cli](https://dev.standardbeagle.com/tman/setup/copilot-cli/) |
| Aider, Amp, Windsurf, Zed, CI | shims only | — | [setup/other-agents](https://dev.standardbeagle.com/tman/setup/other-agents/) |

Per-command caps — what `--stall` should be for a cold Rust build, why a dev server must never get
a `--max-time` — are in the [tuning guides](https://dev.standardbeagle.com/tman/tuning/), one page
per test, lint, and build tool.

### Claude Code hook

Shims only catch commands that go through a shell lookup, on a machine where `tman init --shims`
ran. An agent calling a Bash tool with `npm test` walks straight past them. `tman hook pretooluse`
is the same policy applied one level up — it reads the tool call on stdin and re-issues bare test
and build commands through `tman`:

```json
{
  "hooks": {
    "PreToolUse": [
      { "matcher": "Bash", "hooks": [{ "type": "command", "command": "tman hook pretooluse" }] }
    ]
  }
}
```

| the agent runs | what happens |
| --- | --- |
| `go test ./...` in a project with `.tman.kdl` | rewritten to `/path/to/tman run -- go test ./...`, and the rewrite is announced |
| `go test ./...` with no `.tman.kdl` | runs unchanged; the agent is told it was unsupervised |
| `tman test`, or anything inside a supervised tree (`TMAN_RUN_ID` set) | untouched — no double supervision |
| `cd app && npm test`, `CI=1 npm test` | runs unchanged, with a note; this hook does not parse shell and will not prefix a string it did not parse |
| `git status`, `npm run dev`, anything else | untouched |
| any of the above, when tman cannot prove which binary it is running as | runs unchanged, with a note naming the path it refused to use |

It supervises exactly what was asked for (`tman run -- <command>`), never the project's alias of
the same name — an alias can point somewhere else, and silently running something other than the
command in the transcript is worse than running it unsupervised.

The rewrite names the **running binary by absolute path**, not `tman`, because the Bash tool
resolves a program name against its own `PATH` — which frequently does not include `~/.local/bin`
or the node bin directory tman installs into.

That path has to be *proven* to be tman before it is emitted: fully qualified, named as tman ships
(`tman` or `tman.exe`), and present on disk. Nothing else counts as proof. Launched as
`dotnet tman.dll` rather than as the `tman` executable, the running process is the shared dotnet
host, and rewriting to it would hand the agent `dotnet run -- go test ./...` — which, in a
directory holding a `.csproj`, builds and launches an unrelated application. So whenever the hook
cannot prove what it is about to name — no path, a bare or relative one, a path that is gone, or
one belonging to some other host — it warns, names the path it rejected, and leaves the command
exactly as written.

**It cannot block you.** A missing binary, a malformed request, an unreadable project: every
failure path leaves the command exactly as written. Exit code 2 is the only one Claude Code treats
as a block, and this hook never returns it — so `tman` being uninstalled costs supervision, never
the build.

## Sizing and charging a run

A run is admitted at a cost, its booking. This section says how the booking is chosen and how a run
that outgrows it is charged. Every part below is shipped. The direction (2026-12-06, operator) was: "memory preallocation needs
to be predictive based on history, same with total cpu, etc., adjusted by code changes".

**Live charge (shipped).** An admitted run is charged the larger of its booking and what its tree uses
now, cores and memory each (`Admission.ChargeOf`). The run's latest sample sets `currentMemMb` and
`currentCores`. Before, a run past its memory booking showed its overage as *unattributed* load, which
the user's reserve absorbed first. On build3, a run booked at 8G held 12.9G, and 17 runs queued behind
room nobody was charged for. `tman queue --json` gives each admitted run `charged` and `overBooking`
(null within its booking), and `tman queue` marks it "over its booking". Fixtures outside the run's
tree, such as a test database in docker, are not in its tree, so they still read as unattributed.

**Held at memory.high (shipped).** Some runs sit in a cgroup of their own that is not tman's: a
wrapper's `systemd-run --scope -p MemoryHigh=…`, as fleet-run makes, or tman's own `--max-mem`
scope. For those, every tick reads memory.events and memory.pressure. Such a run is held when the
`high` count rose since the last tick, or when `full avg10` is at least `TMAN_MEM_PRESSURE_FULL`
(10%). A held run:
- lists as `throttled`, not `running`;
- shows `throttled` and `memThrottled` in `tman queue --json`, and `memThrottledNow` and
  `memHighEvents` in `tman list --json`;
- is charged what it holds.

Reclaim stalls every task in such a cgroup. On build3, one held run did 395 CPU-seconds in 8,187 s
of wall time and still listed as running.

**Where each part lives.** tman owns the history, the prediction, the live charge and admission,
because it measures every run and decides admission. The caller owns what only it knows about the
work: fleet-run passes the repository, the command shape and the features of the code change, as
labels on the run. Placement across machines stays the caller's (fleet-run asks each runner).

**History (shipped, 0.11).** Each finished run appends one line to its key's file in
`<store>/history/` (`History.Record`):
- its peak memory, mean and peak cores, core-seconds and wall time;
- whether it was held at its memory.high or culled (its peak is then a floor);
- its change features (`chg.tests`, `chg.docs`);
- when it finished.

Only runs that exited or were culled are recorded: a killed run stopped short, a nested run is its
parent's work, and a run that ended before its first sample (1s) measured nothing. A key's file keeps
its last 32 lines. The sweep (at most once an hour) removes a key unused for 30 days and keeps at most
2,000 keys, oldest first out. Run records are not the history: they are pruned after `retain` (24h).

**The key (shipped).** The caller names it in labels: `repo`, `size.family` (the run's name with its
trailing number cut, so `rel043` is `rel`) and `size.shape` (the command reduced to the work it runs,
as fleet-run reads it through `bash -c`, `cd … &&`, `env` and the like). tman adds the host class, this
machine's CPU count, because the same suite costs different core-seconds on 8 and 32 cores. A run
without `size.shape` is keyed by its bucket. The key is never the bucket key when the caller names
one: a fleet-run worktree's path, and so its bucket, differs per run name.

**Prediction (shipped).** Each figure comes from the key's last runs, once there are at least 3
(`History.Predict`):
- memory: the p90 peak × 1.1 headroom, rounded up to 256 MB. Under 10
  runs the p90 is the highest peak. The latest run's peak is a floor under the p90, so a run that has just
  grown is never booked under what it last needed;
- cores: the p90 of each run's mean cores, capped at the highest peak;
- duration and core-seconds: the p90, for ETA and placement, not admission.

With fewer than 3 runs of the key, the figures come from the same command under any run name (agents
name each run their own way, and `./test` is the same suite whoever runs it), then from the repository's
runs on this host class that run the same program (the shape's first word, up to 128 of them): a pool
across commands sized `echo hi` by the repository's test suites.

At every step a run that filters its tests learns only from runs that did, and any other run only from runs not
known to filter theirs. A filtered run is one whose `size.focus` label says `filtered` (fleet-run sets `filtered` or
`full` on test and e2e runs), else one whose command line carries a test filter: `--filter`, `-k`, `-g`/`--grep`,
`--testNamePattern`, `-run`, `--tests`, or an xUnit name expression (`FullyQualifiedName~`), a `bash -c` script's text
included. The two are one command and one shape: pooled together, a focused run that peaked at 674 MB was predicted
5.2 GB, the repository's full suites. A history entry keeps `focused`; an entry filed before 0.28 has none. Of its own
command (its key, its shape, its work), a filtered run with fewer than 3 runs known to filter also learns from those of
unknown focus, which there are most likely the same command filtered: beagle-term's `tman testf` builds before it filters,
peaks at 3.3 GB with ~5.6 cores busy, and booked fleet-run's 1 core and 1G while they were left out. The stem and the pool
stay strict, so a one-file pytest is not sized by the repository's other python3 work.

A change that makes work need less memory is seen late: the peaks from before it size the work until newer runs have pushed
them out. A project can say so with a label on those runs, `size.since=<a word of its own>`, set in the same commit as the
change, for instance `tman run --label size.since=smaller-pages -- ./test`. Once 5 runs with that word have ended well, only
runs with it size the next one; until then all count, as without it. A run that then needs more raises the figure for the next.
A checkout from before the change has no word, and learns from runs without one while there are 3 of them. The runs counted are those of the key, and for
a new name or clone those of the same command, as above: a name that has older runs needs five of its own. A named run without labels is
counted under its name in every checkout of its repository, so tasks that each have a checkout share
their five; what such runs needed in this checkout, or for this very command, is not booked under.

- Set it on the command that changed, not in `TMAN_LABELS` for everything, and not on a command that does very different
  work from run to run: five small ones would say little about the next.
- It changes what is predicted. A figure asked for by a flag or in `.tman.kdl` still stands where the prediction is lower; only
  `sizes "on"` can book less than a flag asks.
- Older versions of tman take the label and ignore it. They file their runs without it, so on a machine that has both, those
  count as runs from before the change.

A run without labels, keyed by its bucket, falls back the same way on what it runs rather than on what it is
called: the runs of its repository on this host class with the same command and argument shape (`work`), then the
repository's runs of the same program (`pooled`, floored by this command's own few peaks). The repository is read
from the scope directory's git files, without a git process: the origin URL (a linked worktree's, from the common
directory), else the origin of the repository whose objects a clone borrows (`objects/info/alternates`, as a
`--shared` clone with its remote removed has), else the git directory's path, plus the scope's path inside the work
tree. The argument shape keeps the program, flags, subcommand words and paths before the first flag, and turns every
value into `*`: `dotnet test tests/X.Test --filter FullyQualifiedName~Y` is `dotnet test tests/X.Test --filter *`, and
`build-and-test.sh <filter>` is `build-and-test.sh *` while a bare `build-and-test.sh` is a shape of its own. A harness
that gives each attempt its own name and clone (worktrack's hardset arms) made every bucket key new, so none reached 3
runs and each booked the queue default (1 core, 1G) while using up to 6.8 cores. `tman predict --label …` has no run,
so it has no such fallback.

A shape can still hold text from the command line (`login hunter2`, `mysql -pSECRET`), and matching needs only equality. So the
history line keeps the program's name and a hash of the shape, keyed by `~/.tman/history.key` (made on first use, readable by its
owner only). Deleting the key costs the matches with the lines filed under it.

With fewer than 3 runs at every level but 2 of the command's own, its memory is their highest peak × 1.25 (`few`), and its cores are
their highest mean × 1.25. Where one of the runs was slowed by its CPU cap for more than 20% of its time, or its cores were not measured, `few` reports
0 cores, and those stay the floor's or the default's. Two and not one: replayed over two runners' histories, a single past run books twice as many of the
next ones under what they need as the default did.

With fewer still, admission falls back on the bucket's run records as before, then on the
queue's default. `--cores` and `--mem` (and an alias's
`cores`/`mem`) are floors: the booking is the larger of the floor and the prediction.

Every prediction says where it came from. `tman predict --label …` prints it, for a placer that wants
to know before it chooses a machine. `tman queue` adds a line under each run that has one, and
`tman queue --json` and `tman list --json` give each run a `predicted` object (null without one). A
queued run says it on stderr too:

```text
tman: predicted from history: 3.5G: p90 peak 3.2G of 12 runs of this work × 1.1; 3.5 cores (p90 mean); ~6m; change × 1.0
```

**Change factor (shipped).** fleet-run computes the change's features and passes them as labels:
`chg.files`, `chg.lines`, `chg.tests` (test projects or test packages touched), `chg.testfiles`,
`chg.newtests` and `chg.docs` (`1` when only documentation changed). The factor is `chg.tests` over
the median `chg.tests` of the runs learned from, bounded to 0.5-2, and 1 when either is unknown. It is
reported (`predicted.factor`, and "N test projects vs median M" in the prediction's reason) and scales nothing. It
used to scale memory (until 0.27), cores and duration (until 0.28). A run's mean cores is its CPU-seconds over its
wall time, and a change that touches more test projects runs more tests one after another, so both grow and the mean
stays: on one runner a test gate was booked 4.7 cores at 4 test projects and 7.1 at 6 for a 3.5-core p90 mean, while
its test phase measured 0.77. Replayed over two runners' histories (10038 runs, 566 with a factor other than 1),
dropping it from cores took those 566 runs' p90 of used over booked cores from 1.78 to 1.14, and dropping it from
duration predicted their duration better (median |ln(used / predicted)| 1.16 → 0.94; for the 60 gate runs with a
factor, 1.22 → 0.82). A docs-only change still scales core-seconds and duration by 0.3. The other features are
recorded for a later fit.

### What a run needed

A run's resident peak is a poor size: it counts file cache, which fills whatever memory there is, and a crowded
machine makes any run look slower. So each run is also sampled once a second for what it needed, and for whether it
had room to show it. `tman list --json` reports this as `needs`, and it is kept in the run's history sample:

| Field | Meaning |
| --- | --- |
| `memNeedMb` | most memory the kernel could not drop: private, shared, swapped out, unreclaimable kernel. Windows: commit |
| `activeCacheMb` | median file cache in active use; `null` without a cgroup, and on a kernel with multi-generation LRU, which keeps no such list |
| `memPeakMb` | the kernel's own peak for the run's cgroup, cache included |
| `memGrowthMbPerMin` | the fastest `memNeedMb` grew, smoothed over 15 s |
| `memLimitMb` | the tightest memory limit on the run's own cgroup |
| `memStallSeconds`, `cpuStallSeconds` | time some task waited on memory, or for a CPU (Linux PSI) |
| `cpuThrottledPct` | share of CPU quota periods the run's own cgroup was held back in |
| `conditionsFrom` | `cgroup`: the stall is the run's own. `host`: the run has no cgroup, so it is the whole machine's |
| `memClean` | stalled on memory under 1% of its time, and never over 95% of its limit |
| `cpuClean` | waited for a CPU under 10% of its time, and held back by a quota in at most 5% of periods |

A figure that cannot be measured is `null`, and so is the verdict that needs it: Windows has no stall figure, and macOS
has none of these. **Nothing acts on them yet.** Switch them off with

```kdl
scheduler {
    samples "off"    // off | observe (the default) | on (the same as observe)
}
```

in `~/.tman/tman.kdl`. tman 0.17.0 and older refuse a file with a block they do not know, so upgrade every tman that
reads the file first. Later versions ignore such a block and say so.

## Sizes

`scheduler { sizes "observe" }` works out what each run should book in memory from what the same command needed
before, under any run name. `observe` (the default) books what was asked and keeps the size beside it in the run's
summary (`AskedMemMb`, `SizedMemMb`), so it can be held against what the run then needed. `on` books the size. `off`
does neither. It needs `samples`.

- Nothing changes before 5 memory-clean runs. From then on a run books the highest need among the kept runs × 1.25, and
  never more than was asked.
- One run that comes within 5% of its size gives the cut back: the next runs book what was asked, until 5 clean ones have
  shown what the work needs when nothing holds it.
- With `on`, `--mem` and tman's own prediction are where the size starts. A `mem` in `.tman.kdl` is never cut: it covers
  what a run uses outside its own processes, such as a database in a container, which its history does not show.
- `sizes-kinds "test" "build"` beside `sizes "on"` books the size only for runs whose `kind` label is one of those; every
  other run is booked what it asked and observed, as under `observe`. It is for turning sizing on for the kinds whose
  history has been clean, one kind at a time. A tman older than this ignores the line (with a warning) and would size
  every run, so write it only where every tman reading the file knows it.

Cores are not sized.

## Housekeeping

There is no daemon and no cron entry. Every `tman` command — including `tman list` — performs the
same sweep before it does anything else:

- kills orphans (a live child whose runner died, e.g. after a machine suspend); a record whose
  child had already gone is marked `killed: child exit status unknown`, never as a clean exit. A
  run whose runner is still alive is left alone: the runner is the one writer of its record
- moves finished records out of `~/.tman/runs` into `~/.tman/runs/done`, with a one-line summary
  of each appended to `runs/done/index.jsonl`; a run's own end moves its record as it is saved. What
  repeats while a run waits (admission, reaping, booking) reads `runs/*.json` alone, so history no
  longer costs every queued run memory; `tman list --all` and `tman status` read the index. A
  record in both places (a move a crash cut short) is read once, the live copy winning. Each sweep
  moves at most 500 records or spends 2 s, so the first commands after an upgrade carry the old
  store over in batches; an older tman still running writes finished records where it always did,
  and the next sweep moves them. See [docs/storage-and-retention.md](docs/storage-and-retention.md)
- deletes kill requests (`<id>.kill`, see `tman kill` below) once they pass the same window, or
  when their run's record is archived
- deletes finished records older than `retain` (default 24h), along with unreadable or
  off-schema record files that nothing else would ever revisit
- removes the docker containers a finished run's fixtures labelled `tman.run=<id>`, as
  `docker rm -f -v` — see [Test fixtures in containers](#test-fixtures-in-containers). It asks
  docker only when an ended run is waiting on it, or once an hour otherwise, so `tman list` does not
  pay for a `docker ps`
- deletes lock files (`*.lock`) last claimed before the same window that nobody holds and no
  live run uses (Linux and macOS)
- at most every 15 minutes, runs the retention pass (`tman storage` shows its policy and what it
  last freed): a passing run's archived record goes after `retain-success` (1h) leaving its summary
  line, which stays for `retain-summary` (7d); the archive is capped at 64 MB, the summary index and
  the prediction history at 16 MB each, `ceiling-overrides.jsonl` at 1 MB; temp files a killed writer
  left (`*.tmp`) go after an hour, and so do kill requests for runs that are gone. Rewrites are staged
  and skipped when the volume has less than 64 MB (or 1%) free; deletes are not

A passing run's log in `.tman/` is cut to its last 256 KB when it ends; a failing one is kept whole
beside its digest until a pass of the same alias supersedes it, and cut to its tail after 7 days.
A project's `.tman/*.log` is capped at 256 MB (passing logs go first, then the oldest failing ones,
keeping their digests), and an alias untouched for 30 days loses its log, digest and lock.

A lock is claimed by holding its file open exclusively, so the kernel releases it when its runner
dies and the next run of that bucket takes the same file over in place. Removing one races a run
that opened the name a moment earlier: it would take the lock as the sweep dropped it and hold a
file with no name, while the next run created a fresh one. So every claim holds a store-wide guard,
`~/.tman/runs/lockfiles.gc`, shared across its open and its lock, and the sweep removes lock files
only while it holds that guard exclusively, only ones it can lock itself, and skips its round when a
claim is in progress. A claim waits for a sweep that holds the guard, which is bounded to 250 ms a
round. Windows leaves its lock files in place: there a file another process has open cannot be
deleted, and an open during a delete is refused. `~/.tman/runs` there keeps one `.lock` per bucket it
has seen, about 4 KB each, so a CI host whose workspace path changes every build can
`rm ~/.tman/runs/*.lock` while no runs are live.

`tman clean` runs that sweep on demand and prints the counts; it asks docker now rather than
waiting for the hour. Records are canonical on disk: absolute resolved command paths, absolute cwd,
one nested `Caps` object, and a schema version, so a record written by a different tman version is
discarded rather than half-read.

## A run's own temp directory

The child of `tman run` (and of an alias) gets `TMPDIR`, `TMP` and `TEMP` pointing at
`<inherited temp root>/tman-XXXXXX/t`, so whatever the run's tree leaves in temp goes with the run:
a test's `mkdtemp` dirs nobody removed, a killed Chromium's profiles. tman removes the directory
once the child has exited and its output has drained, whether the run passed, failed or was killed.
An `owner` file beside `t` names the supervising tman by pid and start time, and every tman command's
sweep removes a `tman-*` directory whose owner is gone, which covers a tman killed outright.

The root is the inherited `TMPDIR`, so a run inside another tool's private temp (fleet-run's
`/tmp/fr.XXXXXX/t`, a worktrack run's, an outer tman run's) nests inside it. `TMAN_PRIVATE_TMPDIR=0`
hands the child the caller's temp unchanged. Windows keeps the caller's `TEMP`: a file another
process still holds open cannot be deleted there.

## Test fixtures in containers

A test that starts a database or a broker in docker leaves it to dockerd, outside the process tree
tman supervises, so it outlives the run: a test Postgres up for the afternoon, holding its port.
Label the container with the run that started it and tman removes it once that run is over. Every
supervised child has its run's id in `TMAN_RUN_ID`:

```sh
docker run -d --label tman.run="$TMAN_RUN_ID" --name testpg postgres:17
```

```yaml
# compose.yaml
services:
  db:
    image: postgres:17
    labels:
      tman.run: "${TMAN_RUN_ID:-}"
```

```csharp
// Testcontainers for .NET
new ContainerBuilder()
    .WithImage("postgres:17")
    .WithLabel("tman.run", Environment.GetEnvironmentVariable("TMAN_RUN_ID") ?? "")
    .Build();
```

Outside tman the variable is unset and the label is empty, and **a container with an empty or no
`tman.run` label is never tman's** — the same fixture works under tman and without it.

**When it goes.** A container labelled `tman.run=<id>` is removed, with its anonymous volumes
(`docker rm -f -v`), once run `<id>` has ended and so has every run above it:

- **At the run's end.** Once its outcome is recorded, the run's own `tman` removes its containers
  and says so on stderr — `tman: removed 1 container labelled tman.run=<id>: testpg` — and the
  names go in the record (`tman status <id>`).
- **In the sweep,** for a run whose `tman` died before it could (a suspend, a SIGKILL): every
  command's housekeeping finds the ended run and removes what it labelled.
- **Nested runs.** A `tman` inside a supervised tree hands its children its own id, so a fixture
  started inside a nested run is labelled with the nested run. It belongs to the outermost run still
  going: it stays up when the nested run ends — `tman: 1 container labelled tman.run=<inner> stays
  up until outer run <outer> ends: testpg` — and goes when that outer run does. An `npm test` under
  `tman test` that runs `tman run -- docker compose up` keeps its database for the rest of the test
  run, not just the compose step.
- **After a docker outage.** A run that ends while docker is failing, or inside the backoff below,
  has its removal deferred, not dropped, and says so on stderr — `tman: docker cleanup deferred
  (backoff until 14:05:12); containers labelled tman.run=<id> are removed by the first tman command
  after it` — and `tman status <id>` shows `removal pending` until it is done. The run's record,
  left unswept, is the pending removal: the first `tman` command after the backoff, whatever it is
  (`run`, `list`, `status`), removes the containers. With docker down, tman cannot count them, so
  the line names the label; when docker answered but would not remove one, it names the containers.
  There is no daemon: the removal waits for that next command.
- **No record left.** A container whose run's record is gone (pruned before docker could be
  reached, or the store wiped) is removed by the hourly look once it is an hour old, if the id is
  this store's own.

**Whose it is.** Every tman on a host shares one docker daemon but not one run store: another
user's, a Windows tman beside the one in WSL, a test's throwaway `TMAN_HOME`. A run id is 16 hex
characters whose last six name the store that issued it, so a store only ever removes containers
of its own runs. An id from a tman before 0.7.14 (12 characters) is removed only while its record
still exists.

**When docker is not there.** tman runs whatever `docker` resolves to on `PATH` (on Windows, a
`.exe`, `.cmd` or `.bat` — Docker Desktop's CLI, or a wrapper into WSL); with none, cleanup is
skipped without a word. Set `TMAN_DOCKER` to use another CLI (`podman`, a full path), or to `off`
to turn cleanup off. A docker that does not answer within 5 seconds, or refuses a removal, is left
alone for a while: 1 minute while any ended run's containers are still owed, so an outage keeps a
fixture up a minute past its run, and 10 minutes when nothing is owed, so a dead daemon is not
asked on every command. Nothing here changes a run's outcome or its exit code. A container that goes
on its own while tman looks — Testcontainers disposing it, a `--rm` container exiting — is neither:
tman asks docker again, and a container docker no longer holds, or is already removing, has gone.

## Services that are started again

`tman run --service --restart always -- <cmd>` (in an alias: `service true` and `restart "always"`) starts the command again when it ends. It stays one run: the same
id, record and booking, so the queue does not give its room away between two starts.

- The next start comes after 5 s, then 10 s, 20 s and so on, at most 5 min. A command that ran for 10 min starts the waits over.
- Three ends nobody asked for within 10 min are a crash loop. The run ends with `endReason` `crash-loop`, gives its booking back, and exits with the command's last code, or 1
  if that was 0. Under `always` an exit with 0 counts too.
- `tman kill` and Ctrl+C end the service for good, also while it waits for its next start. SIGTERM or SIGHUP to tman itself end the run as well.
- `tman restart <id>` stops the command with its grace and starts it again at once. It is no crash, and those before it are forgotten.
- `max-time` is of one start, not of all together. Every start after the first has `TMAN_RESTART=1`.
- Before the next start tman ends what the ended command left running, and removes containers labelled with the run. When something cannot be ended or, on macOS and Windows, still holds the output, the run ends instead. Where the run has a memory
  scope of its own (Linux: `limit-mem`, or a queue that limits runs to their booking) that is every process of it. Elsewhere it is what still holds the
  command's output; a process that let go of it can stay.

### Services that are recycled

A service that leaks or gets stuck can be stopped and started anew before it does harm, whatever its `--restart` says: it gets its stop grace, and the run, its id and its
booking stay. Each of these is off until it is set, on the command line or without the dashes in an alias's block:

- `--recycle-after 24h`: it has run that long.
- `--recycle-growth 50%`: the least memory it held over 10 minutes is that much, and at least 32 MB, over the least of its first 10 minutes (counted from 5 minutes after
  its start). Ups and downs do not count, only what never comes back down.
- `--recycle-mem 1g`: its process tree holds more than that. Set it above what the service needs when it is well.
- `--recycle-stall 10m`: no output and no work for that long. It replaces `--stall` for the run.
- `--health "curl -fs localhost:8080/up"`: the command, run in a shell in the service's directory, failed 3 times in a row (`--health-fails`). It is asked every 30 s
  (`--health-every`), first that long after the start, and fails when it exits with anything but 0 or takes longer than the time between two, at most 30 s.

Memory, stall and health act at once. Age and growth wait for a minute without output or work, at most an hour (`--recycle-wait`). With `--recycle-window 02:00-05:00`, in the
machine's own time, they also wait for that window, and go in its last minute at the latest.

A service that logs each request its health command makes is never quiet for a minute: age and growth then wait the whole `--recycle-wait`, and `--recycle-stall` does not
see it stand still.

A recycling is no crash. But one for memory, stall or health within 10 minutes of the start counts as one, with the waits and the crash loop above, even under
`--restart never`. Three starts in a row in which the health command did not pass once are a crash loop too, however long they took. When the start after a recycling
fails, or ends with a failure in its first minute, it is tried again like a crash, whatever the rule. Three recyclings for memory or growth within 24 hours are reported as `leak`.
`tman restart` starts all these counts over.

### What the terminal is told

Started by a person in a terminal, a run says there what tman itself is doing. A terminal that does not know the sequences ignores them, and nothing of it is in the
run's output or log. A run whose stderr is not a terminal says nothing, nor does a nested one,
one in the background, one with `TERM=dumb` or one on Windows.

- Its [status](https://superlogical.com/rex/docs/build/program-status) (OSC 7501): `working` while it is queued, with its place and the reason it waits; nothing once the
  command starts, which may report for itself; `error` when it gave up waiting or a service ended in a crash loop. A command that fails is no error of tman.
- For `--service`, [how to bring it back](https://superlogical.com/rex/docs/build/program-resume) (OSC 7577), where the terminal gives an `OSC7577_TOKEN`: tman's own
  command line and directory, so the service comes back with its queue, its limits and its rules. Whether that is done is up to the terminal, which keeps the command line: put no
  secret in it. The report is withdrawn when the service is stopped, interrupted or ends by itself, and stays after SIGTERM, SIGHUP or a lost terminal.
  A command line over 64 arguments or 8 KB, or with a line break in it, is not reported.

The command of a service never gets the token. When something else starts the service again, set `TMAN_NO_RESUME=1` for the tman run, or there would be two copies.
A service that is started while the run of the same name is still in its stop grace waits for that run to end, instead of being refused.
Variables of the environment are in no report: what the service needs belongs into its command line or `.tman.kdl`.

## Reports for another program

`tman list --json` prints the run store as one document a supervisor reads instead of tman's
record files, whose shape is tman's own and changes with it. The document carries `"schema": 1`;
a field may be added under the same number, and a field removed, renamed or changed in meaning
bumps it. Times are UTC ISO 8601; a field with nothing to say is `null`, never omitted.

```json
{
  "schema": 1,
  "runs": [
    {
      "id": "0b2e5ee52c4f3a91", "name": "test", "alias": "test", "parentId": null,
      "wrapperId": null, "withinRun": null, "cwd": "/home/me/proj", "projectRoot": "/home/me/proj", "agentSession": null,
      "command": "/usr/bin/dotnet", "args": ["test"], "pid": 41213, "runnerPid": 41200,
      "state": "exited", "endReason": "exit", "exitCode": 0, "tmanExit": 0,
      "killReason": null, "outcome": "passed", "outcomeCause": null, "cancelledBy": null,
      "killRequested": false, "culledBy": null, "ceiling": null,
      "queuedAt": "2026-10-26T14:02:11.52Z", "admittedAt": "2026-10-26T14:02:11.58Z",
      "startedAt": "2026-10-26T14:02:11.60Z", "endedAt": "2026-10-26T14:05:40.11Z",
      "heartbeatAt": "2026-10-26T14:05:40.11Z", "queue": "default", "position": null,
      "queuedSeconds": 0.06, "admittedCores": 3.1, "admittedMemMb": 2400,
      "exclusive": false, "hold": false, "service": false,
      "peakMemMb": 2311, "peakCores": 7.9, "currentCores": 2.2, "cpuSeconds": 655.3,
      "cpuLimit": { "cores": 15.68, "by": "scope", "throttledPeriods": 212,
                    "throttledSeconds": 4.81, "throttledNow": false },
      "labels": { "attempt": "2", "step": "implement", "task": "01M4Y2GB4N" }
    }
  ]
}
```

- `state` is `queued` (no child yet; `pid` 0), `running`, or `exited` (over, for any reason).
- `features`, beside `runs` (and in `tman queue --json`), has a word for each part a caller may build on; an older tman has no such list.
  `stop-grace`: `--stop-grace`, `kill --now`, and the two fields below.
  `restart`: `--restart`, `tman restart`, and `supervised`.
  `recycle`: `--recycle-…`, `--health`, and in `supervised` `recycles`, `lastRecycle` and `leak`.
  `terminal-messages`: [what the terminal is told](#what-the-terminal-is-told), and `TMAN_NO_RESUME`.
- `stopGraceSeconds` is what the command gets before a kill. `stop` is `null` until it is asked to end, then `askedAt`, `killsAt`, `reason` and
  `outcome`: `null` while it has time, `ended` when it left by itself, `killed` when it had to be ended.
- `supervised` is `null` unless the run was started with `--service`. `state`: `running`, `stopping`, `recycling` (from the stop until the next start), `waiting-to-restart` (the run's `state` stays `running`
  and its `pid` is 0), and at the end `stopped` (`tman kill`, Ctrl+C), `crash-looping`, or `ended` (its rule asks for no restart, or tman itself was told to end or died);
  `null` while it waits in its queue. `restart` is the rule, `restarts` the starts after the first that were no recycling, `restartAt` when the next one is due, `crashes` those of the last
  10 minutes. `lastExit`: `at`, `exitCode`, `reason` and `output`, the last lines the command said (8 lines, 1,200 characters), exactly as it said them:
  a secret in them is still in them. `startedAt` stays the first start; `restartedAt` is the latest.
  `recycles` counts the recyclings; `lastRecycle` has `at`, `reason` (`age`, `memory`, `growth`, `stall`, `health`), `memBeforeMb`, and `memAfterMb`, what the next
  start held after a minute (`null` until then). `leak` is `null` until there were three for memory or growth in a day: `at`, `reason`, `mbPerHour`. It keeps its `at`, so
  a reader can tell it once.
- `endReason`, `null` while the run is live: `exit` (the child exited; `exitCode` is its code),
  `max-time`, `stall`, `mem` (max-mem or limit-mem, named in `culledBy`), `cpu` (max-cpu culled it),
  `queue-timeout`, `too-large` (a hold refused because it asks for more memory than the machine could
  ever give, see [Holds](#holds)), `cancelled` (ended while still queued, before anything was started for it:
  `tman kill` or `--replace` on a waiter, Ctrl+C, its caller or its runner gone — nothing ran, so a
  reader counting failures leaves it out; tman before 0.23 reported it as `killed`), `killed`
  (`tman kill` or `--replace` when `killRequested`; otherwise Ctrl+C or an exit status nobody read,
  named in `killReason`), `reaped` (its runner died and the orphan was
  killed), `start-failed`, `crash-loop` (a service that kept ending, see `supervised`). `culled` is a cap kill recorded by a tman that did not name the cap.
- `outcome`, `null` while the run is live, is what the end means for the machine that ran it — as
  opposed to what it means for the work. A run that executed and delivered a verdict is a success for
  the fleet: failing tests, a lint finding or a build error in the code are its result, not a fault.
  `passed` (exit 0, or a hold released); `failed-verdict` (the work's code failed: any other exit of
  1-127 a program made on its own, a crash (`crashed`), or testwalk's 1 and 4); `infra-failed` (the fleet's fault: a queue
  timeout, a hold too large for the machine, a cap, a lost or reaped run, a program that could not start,
  or testwalk's 2, 3, 5, 6 and 7; an exit code alone never proves one, since the program can return any); `cancelled` (ended on
  purpose; `cancelledBy` says whose: `owner`, `system` — its caller or runner gone while it waited — or
  `relocated` — fleet-run moved or re-queued it, and the work goes on elsewhere); `unknown` (an exit
  nobody read, or a `SIGKILL` nobody owns to: `killed-sigkill`). `outcomeCause` is a short word for
  why (`tests-failed`, `queue-timeout`, `limit-mem`, `caller-gone`, `exit-1` …). Fleet health counts
  only `infra-failed` and `cancelled` by `system`. testwalk's codes apply when the run's program is
  testwalk (its command, or the command of the alias it ran). The rule is `Outcome.cs`, its contract
  `tests/Tman.Tests/outcome-vectors.json`, which BeagleTerm's fleet stats and dev-setup's fleet-run
  share to classify records an older tman wrote. The same three fields are in the record file and
  `tman status --json` (`Outcome`, `OutcomeCause`, `CancelledBy`), and `tman status <id>` shows them.
- **What the caller declares refines the outcome; tman never guesses it from timing.** A run labelled
  `queue-timeout=retry` (`--label queue-timeout=retry`) is one its caller books again if it times out
  waiting: that timeout is `cancelled` / `retrying` by `relocated`, and only the attempt the caller does
  not retry (no label) counts as `queue-timeout`. A program may write one word to the file
  `$TMAN_EXIT_HINT_FILE` names before it exits: `busy` before an exit 75 says the exit is a busy exit by
  design (`cancelled` / `busy` by `owner`), not the program's verdict. tman reads the hint only for an exit the
  program made, records it as `exitHint`, and removes the file. tman writes to that file itself when the
  run is a nested tman run ended by one of its own limits: `<cause>-<its id>` (`limit-cpu-…`,
  `limit-mem-…`, `limit-max-time-…`, `limit-stall-…`). The outer run takes the cause, on the exit that
  limit gives (126, 124, 125), only from a run nested in it that ended that way within 10s of the outer
  run's own end; a stale one (a tolerated `|| true` limit, then a later failing step) is dropped and
  said. An outer run ended that way passes the cause on to its own outer run, so a run three deep still
  names it at the top. A hold released with a reason starting
  `no-room:` (`tman release --reason "no-room: …"`, the CI hook giving up after its whole wait) is
  `infra-failed` / `no-room`, not `passed`.
- `parentId` is the run whose tree started this one with `TMAN_RUN_ID` set: nested, the same work,
  booked by the parent (only a live parent that books; see [Nesting needs a live parent that books](#nesting-needs-a-live-parent-that-books)).
  `notNested` is why a run that named a parent is not nested (what tman also said on stderr), else `null`.
  `outerId` is the live run a run's `TMAN_RUN_ID` named that does not book it (a hold or run that books a slot alone): its work, booked by the run itself. Containers the run labels stay up until that outer run ends, as for `parentId`. `wrapperId` is the run that wraps this one without nesting it — see
  [Wrappers](#wrappers) — and `null` otherwise. `withinRun`, on a hold, is the run whose work took it
  (the `TMAN_RUN_ID` it was taken under: a CI job's later steps carry the job's hold): while that run is
  admitted (or is the peer's, `peer:<id>`) such a hold keeps no place in line, since that run may be what
  a waiter ahead waits for. `null` otherwise.
- `cpuLimit` is what holds the run to max-cpu — see [CPU limits](#cpu-limits) — or `null` when nothing
  does (no max-cpu, `max-cpu-action kill`, or a machine where no quota can be set).
- `tmanExit` is what that run's `tman` exited with; `exitCode` is the child's own, `null` when it
  did not exit by itself.
- `queuedAt` is when the run joined its named queue, or, while it waits for a bucket slot, when
  that wait began; `startedAt` is `null` for a run that never had a child.
- `admittedSlots` is the slots it takes of a queue that counts them (`null` for none). For a hold,
  `owner` is `{"pid", "startTicks", "startedAt"}` (`startTicks` on Linux only, `null` elsewhere) —
  the process it lasts for — and `null` for a run or a hold that lasts until released; `detached` is
  a hold `--wait` left, which no tman process keeps; `released` is a hold ended by `tman release`,
  whose `endReason` is `released`.

`tman queue --json` is the same kind of document for the machine's queues — what a scheduler asks
before it starts the next thing:

```json
{
  "schema": 1,
  "host": { "cores": 16, "memMb": 64000 },
  "queues": [
    {
      "name": "default",
      "budget": { "cores": 12.8, "memMb": 51200 }, "defaultCost": { "cores": 1, "memMb": 1024 },
      "timeoutSeconds": 28800, "starvationBoundSeconds": 300,
      "booked": { "cores": 5.1, "memMb": 6400 }, "unattributed": { "cores": 0.4, "memMb": 1200 },
      "free": { "cores": 7.3, "memMb": 43600 }, "exclusiveHeld": false,
      "admittedCount": 2, "waitingCount": 1,
      "probe": { "cores": 3, "memMb": 4096, "admitsNow": false },
      "admitted": [
        { "id": "855991438c99e2b7", "name": "hold", "alias": null, "command": "hold --pid=4081974",
          "pid": 2677057, "runnerPid": 2677057, "cores": 3, "memMb": 4096, "currentCores": null,
          "peakMemMb": 0, "admittedAt": "2026-10-26T14:00:02.1Z", "queuedSeconds": 0.02,
          "exclusive": false, "hold": true, "service": false, "labels": { "task": "01M4Y2GB4N" } }
      ],
      "waiting": [
        { "id": "0b2e5ee52c4f3a91", "name": "test", "alias": "test", "command": "/usr/bin/dotnet test",
          "pid": 0, "runnerPid": 41200, "position": 1, "queuedAt": "2026-10-26T14:02:11.5Z",
          "waitedSeconds": 41.7, "cores": 3.1, "memMb": 2400, "exclusive": false, "hold": false,
          "service": false, "starving": false, "labels": {} }
      ]
    }
  ]
}
```

Added under the same schema: `configErrors` (strings: declarations made in two config files, applied from neither, see
[Drop-in config files](#drop-in-config-files-tmand)) and `classes` (`[{name, ceilingMb, heldMb, waiting}]`, see
[Classes of runs](#classes-of-runs-a-memory-ceiling)); `waitingForClass` on each run in `tman list --json`. Also under it: `host.userReserve` (`{cores, memMb}` or `null`) and `host.physical`
(`null`, or `{name, cores, memMb, share, peerStore, peer: {reachable, booked, vmMemMb, error} | null,
surface}` — see [One machine, two surfaces](#one-machine-two-surfaces-wsl-and-windows)); each queue's
`declaredBudget`; `slots` in `budget`, `declaredBudget`, `defaultCost`, `booked`, `free` and `probe`
(`null` in `budget`, `declaredBudget` and `free` for a queue that counts none); and on every admitted
and waiting entry `slots`, `queuedAt`, `admittedAt` (`null` while waiting), `position` (`null` once
admitted), `detached`, `owner` and `agentSession`. `budget` is what admission judges by — the
declared budget cut by the user reserve and the peer surface — and equals `declaredBudget` on a
machine that declares neither. `--slots N` asks the verdict for that many slots.

`tman watch --json` streams the same records as they change, one line each, until Ctrl+C or the
reader goes away (exit 0):

```json
{"schema":1,"rev":7,"at":"2026-12-01T10:02:11.5Z","event":"hold-admitted","id":"855991438c99e2b7","queue":"agents","position":null,"run":{ ...as in tman list --json... }}
{"schema":1,"rev":8,"at":"2026-12-01T10:02:11.6Z","event":"budget","queue":"agents","budget":{"cores":16,"memMb":64000,"slots":4},"booked":{"cores":0,"memMb":0,"slots":3},"free":{"cores":16,"memMb":64000,"slots":1},"admittedCount":3}
```

`rev` rises by one per line for the life of the watch. Events: `waiting` (joined a line, or its place
moved), `admitted`, `exited`, `killed` (a kill, cancel or queue timeout; `run.endReason` says which),
`hold-added`, `hold-waiting`, `hold-admitted`, `hold-released` (a hold ending for any reason),
`removed` (a live record's file went without an ending seen), `budget` (a queue's effective budget or
booked total moved), and `ready`, which follows the lines describing what was live when the watch
began. It scans the store every 2 s, woken sooner by a filesystem watcher (a wake-up, not the source
of truth: a missed event costs one interval) but at most four times a second, parses only files that changed, keeps one fingerprint
per record file, and reaps dead runners every 5 s as every tman command does. `--queue` and `--label`
narrow the records; `--queue` also narrows the budget lines. A watch ends when its stdin pipe reaches
EOF or its parent exits, so one a supervisor starts with a stdin pipe it never writes ends when that
supervisor dies, however it dies; give a watch `</dev/null` (not a pipe) to keep it on an inherited
pipe that may close.

`probe.admitsNow` is the queue's own verdict on an ordinary run of `probe`'s cost joining the line
now, behind every waiter: it can slip into a gap the first waiter does not fit, never into one an
exclusive run holds. `unattributed` is `null` where the host's load cannot be measured (anywhere but
Linux). `--label` narrows `admitted` and `waiting`; `booked`, `free`, the counts and the verdict
always count every admission. A machine with no queues declared reports `"queues": []`.


| code | meaning |
| --- | --- |
| 0–n | child's own exit code |
| 74 | the run store (`~/.tman`, or `TMAN_HOME`) cannot be written; the message says how to fix it |
| 124 | timed out (`--max-time`) |
| 125 | stalled (`--stall`) |
| 126 | culled (`--max-mem` / `--max-cpu` with `kill` / `--limit-mem`) |
| 127 | command / config not found; a program that cannot be started is recorded as `startfailed` with the reason, and gets a digest |
| 75 | stopped by tman, not by the work: killed on request (`tman kill`, or `--replace` by another run; the record says `KillRequested` and the request's reason), or ended by its queue-timeout before its child started (the record says `QueueTimedOut` and `QueuedSeconds`), or a hold refused as larger than the machine (`TooLarge`) |
| 130 | killed (dedup refusal, Ctrl+C, exit status unknown) |

tman never reports 0 for a run it did not see finish. A Ctrl+C interrupts the run as a whole, so a
child that traps the signal and exits 0 on its way out is still reported as 130. That holds however
late .NET runs tman's handler: the SIGINT is counted in signal context, before the child's exit can
be seen, and the run's outcome is read from that count.

## Scope

tman is built for one machine at a time — a developer's laptop, or a department-sized CI host with
a handful of runners. At that size it does what it says: a rogue test runner does not sit in a loop
on your battery, and a test server — a process, or a container its fixture labelled — does not
hold a port for the rest of the afternoon.

It is not a fleet scheduler. There is no cross-machine coordination, no central store, and nothing
here is tuned for dozens of simultaneous runs or for hosts that accumulate work indefinitely. If
you are running an agent farm or a build fleet, you want a job scheduler, and tman under it is
fine — but it will not be the thing keeping that fleet in order.

## Testing tman

```sh
./test                      # the unit tier: the xUnit suite (tman run --alias test -> testwalk), ~6 min
./test --tier models        # the statewalk models: the four models-* tiers (named only; CI runs each as its own job on every PR and push to main)
./test --tier admission     # what starts past the bookings, on replayed fleet numbers: the two admission-* tiers, ~50 min (named only; CI runs each as its own job)
./test --tier races         # the race models: the three races-* tiers (named only; CI runs each as its own job too)
./test --tier tlc           # TLC on each model (named only: it runs in a container, so it needs docker)
./test --tier unit,models   # several tiers
./test all                  # the full suite: every tier but admission's (./test --tier admission)
./test --select <test id>   # the tests whose id contains it, in whichever tier holds them
tman unit                   # the xUnit suite alone, as plain `dotnet test` (what the ci workflow runs)
```

`./test` runs [testwalk](https://github.com/standardbeagle/testwalk) on [testwalk.kdl](testwalk.kdl), under tman.
It needs `testwalk` and `statewalk` on PATH (both .NET tools, installed on the fleet runners). The unit tier
runs the xUnit tests failure-first (new, recently failed and changed-code tests before the rest) and runs a
failed test again alone, labelling it a flake when it passes; the result is one JSON line on stdout, its
`result` `pass` or why not. The models tiers' builds (the Release tman, the statewalk driver) and their generated
scenarios belong to those tiers and run only when it does, so `./test` and `--tier unit` build nothing but the
unit tests.

The `models-*` tiers (`.github/workflows/models.yml` runs each as a job on a GitHub-hosted runner) hold tman to small models of a run's lifecycle (queued, admitted, ended, killed), holds,
`--also-queue`, named singletons and deadlines, with the bookings each queue must show: statewalk checks each
model and drives the Release tman built from the checkout through every transition, pair and refusal, each
scenario on a fresh `TMAN_HOME`. See [tests/Statewalk/README.md](tests/Statewalk/README.md).

CI runs the long parts once, before a merge. A push to a pull request builds, publishes and tests on Linux and Windows, without the test classes marked
`[Trait("Tier", "long")]` on Linux (mark a class that takes 10 seconds or more), and has TLC check the models. The label `merge-ready` runs all of it on the
pull request's head: every test, the models, the races and the admission tiers. When all of that passed, the head has the status `merge-checks` and can be merged.
A push takes the label off.

## Docs + demo

- **Full docs** — https://dev.standardbeagle.com/tman/docs/
- **AI agent setup** — https://dev.standardbeagle.com/tman/setup/ (Claude Code, Codex, Gemini CLI, Cursor, Antigravity, Kimi, opencode, Copilot CLI)
- **Per-tool tuning** — https://dev.standardbeagle.com/tman/tuning/ (Vitest, Jest, pytest, go test, dotnet test, cargo, Playwright, RSpec, Gradle, ESLint, Ruff, Biome, golangci-lint, tsc, Vite)
- **Release history** — [CHANGELOG.md](CHANGELOG.md)

Regenerate the demo gif with `vhs assets/demo.tape`.

## License

[MIT](LICENSE)
