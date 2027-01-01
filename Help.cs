using System.Text;

namespace Tman;

/// <summary>
/// Every help text tman prints, from one table: the top-level `tman --help` is assembled from the
/// same entries `tman &lt;command&gt; --help` prints, so the two cannot describe a command differently.
/// Help is answered before anything else runs — no store directory, no sweep, no config written —
/// so asking a command how it works can never be the thing that does it.
/// </summary>
public static class Help
{
    /// <param name="Synopsis">The command's line in the top-level list; may wrap with indented lines.</param>
    /// <param name="Body">Everything `tman &lt;command&gt; --help` adds after the usage lines.</param>
    public sealed record Command(string Name, string[] Usage, string Synopsis, string Body, string[]? AlsoCalled = null);

    /// <summary>The flags `tman run` takes, in the top-level help and in `tman run --help` alike.</summary>
    public const string RunFlags = """
        run flags:
          --name N            dedup lock name (per directory; fail if already running)
          --replace           kill the run holding the name, then wait for its runner to release
                              the name (up to --queue-timeout; refuses to start if still held)
          --max-time T        wall-clock limit (30s, 10m, 2h)
          --stall T           kill if no output or cpu/io/io-wait activity for T
          --stop-grace T      what the command gets to save and leave when it is stopped (tman kill,
                              --replace, max-time, stall, SIGTERM or SIGHUP to tman): SIGTERM, T
                              (default 10s), then the kill; 0 kills at once. Over its memory it is
                              always killed at once. Windows: Ctrl+Break, and only for --service or
                              a T given here
          --max-mem M         kill above process-tree memory (4096, 2g)
          --max-cpu P         hold the tree to P% of the machine's CPUs with a kernel quota (Linux: a
                              cgroup, as limit-mem's; Windows: a Job Object CPU rate cap): it is
                              throttled and finishes, never killed. Where no quota can be set (macOS,
                              no user systemd, nested in a tman memory scope) tman says so and the run
                              goes on without it
          --max-cpu-action A  limit (the default) or kill: cull a tree above max-cpu for 3s, exit 126
          --limit-cpus N      run the tree on N CPUs, enforced by the kernel (affinity; nproc sees N)
          --limit-mem M       hard memory ceiling for the tree, enforced by the kernel; crossing it
                              ends the tree (Linux: a systemd user scope, or the delegated cgroup
                              ~/.tman/tman.kdl names; Windows: a Job Object)
          --max-parallel N    queue until one of this bucket's N slot files can be held
                              (bucket: name-or-command @ dir)
          --queue-timeout T   give up queueing after T
          --queue Q           wait in machine queue Q, shared by every project on this machine
                              and declared in ~/.tman/tman.kdl; admitted by measured cost (cores
                              and memory) rather than slot count. Without it, the alias's queue,
                              else the .tman.kdl defaults' queue, else the machine's "default"
          --line-since TIME   the run began to wait then, in another machine's line
                              (2026-12-28T19:05:00Z): it takes that place in this one, behind
                              the run this machine is kept free for already; a day at most
          --no-queue          join no queue, whatever .tman.kdl says (a dev server, a watch);
                              an alias whose block sets `no-queue true` does the same without a flag
          --exclusive         run alone in the queue: wait for admitted work, then hold the queue
                              until this run exits (a perf audit); past the starvation bound it
                              starts beside what is still admitted and names it, but never
                              beside another exclusive run
          --reserve           a large run that must not be starved: drain the queue for it now,
                              not after the starvation bound. No later run starts ahead of it
                              unless its history says it ends before this run could start; one
                              reservation per queue (later reservers wait in line behind it); it
                              lapses after 30m, and the run then waits in normal order (draining
                              past backfill-until, as any waiter does)
          --service           a run that never ends (a dev server, a watch): booked in the queue
                              like a hold, so no exclusive or starving run waits for it to end;
                              an alias whose block sets `service true` does the same
          --restart R         with --service, when tman starts it again after it ended: always,
                              on-failure (an exit other than 0, a signal, max-time, stall, memory)
                              or never (the default). The same run goes on, and keeps its booking:
                              after 5s, 10s, 20s ... at most 5m; a command that ran 10m starts the
                              waits over. Three such ends within 10m are a crash loop, which ends
                              the run. TMAN_RESTART=1 is set for every start after the first.
                              `restart "always"` in an alias's block does the same
          --recycle-after T   with --service, whatever its --restart: stop it and start it anew in the
          --recycle-mem M     same run once it has run for T; once its tree holds more than M; once the
          --recycle-growth P%  least it holds in 10m is P% over what it was at first; once it was silent
          --recycle-stall T   and idle for T (instead of --stall); or once CMD, asked every 30s in a
          --health CMD        shell, failed 3 times in a row (--health-every T, --health-fails N).
                              Not a crash, but one within 10m of its start counts as one, except for
                              its age. Age and growth wait up to 1h (--recycle-wait T) for a minute
                              without work or output, inside --recycle-window 02:00-05:00 if given
                              (local time). The same words, without dashes, in an alias's block
                              In a terminal that can resume programs, a service is reported with this
                              command line; TMAN_NO_RESUME=1 when something else starts it again
          --cores N           the run's expected cores: a floor under what the queue has measured
                      for this command (an alias's `cores`), so a first run books its cost
          --mem M             the run's expected memory, a floor the same way (4096, 2g)
          --slots N           slots the run takes of a queue that counts them (`slots N` in its
                              block); default 1 in such a queue, 0 elsewhere
          --also-queue Q[=N]  also take N slots (default 1) of queue Q, which must count slots
                              (repeatable, at most 4): the run is admitted in its own queue and
                              in every one of these at once, or waits holding none of them
          --label K=V         file the run under scope K=V (repeatable); TMAN_LABELS="k=v,k=v" in
                              the environment does the same for every tman a shell starts, a flag
                              winning a key both name. The run hands the merged set to its
                              children as TMAN_LABELS; `tman list` and `tman queue` filter by it
        """;

    const string Sweep = """
        every command sweeps: orphans (dead runner, live child) are killed, and finished records
        past the retention window are pruned. Set the window with `retain` in .tman.kdl defaults
        (24h by default). Lock files nobody holds and no live run uses are removed after the same
        window (not on Windows); a bucket whose holder died is taken over in place.

        docker containers labelled tman.run=<id> are removed (`docker rm -f -v`) once run <id> and
        every run above it have ended: by the run's own tman at its end, or by the sweep for a run
        whose tman died. A nested run's containers stay up until its outermost live run ends. An
        empty or missing label is never tman's. Label a fixture with
        `--label tman.run="$TMAN_RUN_ID"`. docker is asked only when an ended run is waiting on it,
        or hourly; TMAN_DOCKER names another CLI, or `off` turns this off. A run ending while docker
        fails says its cleanup is deferred; the first tman command after the backoff (1 minute while
        anything is owed, 10 otherwise) removes the containers, and `tman status <id>` shows it pending.
        """;

    public static readonly IReadOnlyList<Command> Commands =
    [
        new("run",
            ["tman run [flags] -- <cmd> [args...]", "tman run [flags] --alias <name> [args...]"],
            "run a process (or a .tman.kdl alias) under supervision",
            $"""
            Runs <cmd> under supervision: its caps are enforced across the whole process tree, its
            output is logged to .tman/<alias>.log beside the governing .tman.kdl (with a
            .tman/<alias>.fail.log digest when it does not pass), and it is recorded so `tman list`,
            `tman kill` and the sweep can find it. Everything after `--` is the command, untouched.
            With --alias, the alias's command and args run in its .tman.kdl's directory, followed by
            any further args.

            {RunFlags}

            caps: flags > alias block > .tman.kdl defaults > built-ins (stall 30m, max-parallel 2,
            queue-timeout 5m). A cap value tman cannot read refuses the run.

            exit: the child's own code, or 124 max-time, 125 stall, 126 max-mem/max-cpu kill/limit-mem, 127 cannot
            start / bad flag or config, 75 stopped by tman (`tman kill`, `--replace`, queue timeout),
            130 interrupted or name already running, 74 the run store cannot be written.
            """),
        new("<alias>",
            ["tman <alias> [args...]"],
            "shorthand for tman run --alias <alias>",
            """
            Runs a .tman.kdl alias. Every arg goes to the alias's command, `--help` included; to read
            what an alias runs, use `tman help <alias>`.
            """),
        new("list",
            ["tman list [--all] [--json] [--label K=V]..."],
            "list live (or all) runs",
            """
            Lists live runs: running ones, and ones queued for a slot (pid `-`; a waiter in a named
            queue shows its place as `queued #N`). PROJECT is the run's project root — the scope
            `tman kill all` works within.

              --all               every record still within retention, finished runs included
              --json              one JSON document for another program: {"schema": 1, "runs": [...]},
                                  each run's id, name, alias, cwd, pid, labels, state (queued,
                                  running, exited), endReason (exit, max-time, stall, mem, cpu,
                                  queue-timeout, too-large, cancelled, killed, reaped,
                                  start-failed),
                                  exitCode, tmanExit, queuedAt/admittedAt/startedAt/endedAt,
                                  peakMemMb and cpu; parentId (the run that nested it) and
                                  wrapperId (the run that wraps it un-nested: TMAN_WRAPPER_RUN).
                                  cancelled = ended while queued, before anything started;
                                  outcome (passed, failed-verdict, infra-failed, cancelled,
                                  unknown), outcomeCause and cancelledBy: what the end means
                                  for the fleet — a failing test is a verdict, not a fault
              --label K=V         only runs carrying label K=V (repeatable; every pair must match)
            """,
            ["ls"]),
        new("kill",
            ["tman kill <id|name|id-prefix|all>... [--now] [--if-exists] [--reason <text>]", "tman kill <id> --queued [--reason <text>]", "tman kill all --everywhere"],
            "kill run(s)",
            """
            Ends each matching live run, queued runs included — a queued run ends without ever starting
            its child. A running command is asked first (SIGTERM) and killed after its --stop-grace. The run's own tman records it `killed: killed via tman
            kill` (`killed via tman kill: <text>` with --reason), marks the record killRequested, and
            exits 75 — its own code, so a supervisor tells the kill from the run failing or a
            Ctrl+C (130). An id prefix needs at least 4 characters.

            `all` means your own runs: the same project root (the directory holding the nearest
            .tman.kdl above the cwd, else the cwd) and, when both sides have one, the same agent
            session (CLAUDE_CODE_SESSION_ID). Other projects' and sessions' runs are left alone and
            counted. A run named by id or name is killed wherever it is, and its owner is printed
            when that is outside your scope.

              --now               without the grace: the process tree is killed at once
              --everywhere        with `all`: every live run on the machine. Needs a controlling
                                  terminal (/dev/tty); without one it refuses with exit 77
              --queued            only if the run still waits in its machine queue. Decided under the
                                  queue's gate, so exit 0 means it never started and never will, and
                                  the same work may be started elsewhere
              --if-exists         a named run that is not live (already ended, or never was) is not an
                                  error: exit 0 rather than 3. For a caller that only wants it gone
              --reason <text>     why, in the killed runs' records: who is stopping them and for what

            exit: 0, or 1 when part of a run's tree could not be killed (with --queued: or the queue was
            busy, and nothing was done); 3 when a run named by id, prefix or name matched no live run
            ("no matching live runs"; the others named are still killed), or for `--queued` on a run that
            no longer waits; 127 for an unknown flag; 77 for `--everywhere` without a terminal. `all`
            matching nothing is exit 0: it names no run.
            """),
        new("clean",
            ["tman clean"],
            "reap orphans, remove finished runs' containers, prune old records",
            """
            Runs the housekeeping sweep now and prints what it did. Every command already sweeps
            before it acts; this is the same sweep, on demand, with the counts. It asks docker for
            labelled containers now, rather than waiting for the sweep's hourly look.
            """),
        new("storage",
            ["tman storage [--json]"],
            "what the store keeps: size per kind, the retention policy, the last prune",
            """
            Prints each kind of data tman keeps under ~/.tman (live and archived run records, run
            summaries, prediction history, locks, kill requests, temp files, the ceiling-override
            log) and this project's run logs: how many files, how many bytes, the cap, and how long
            each is kept. Then the last retention pass: when, and what it freed.

            Retention keeps a failure's record for `retain` (24h) and a success's for
            `retain-success` (1h), after which its summary line stays for `retain-summary` (7d).
            A passing run's log is cut to its last 256 KB; a failing one is kept until a pass of
            the same alias supersedes it. Set the windows in .tman.kdl defaults.

              --json              the same as one JSON document
            """),
        new("status",
            ["tman status [<id|name|id-prefix>] [--json]"],
            "summary or run detail",
            """
            With no run named: how many runs are live, how many records are in each state, and
            the host load no admitted run accounts for (unattributed).
            With a run named: the live run, or else the most recent record, that matches it.

              --json              the run's record as JSON

            exit: 0, or 127 when no record matches.
            """),
        new("init",
            ["tman init [--shims] [--gitignore]"],
            "scaffold .tman.kdl (+ shim scripts)",
            """
            Writes .tman.kdl in the current directory when there is none — never over one — with
            aliases for the test commands it detects (package.json scripts, pytest, go, make). One
            it cannot detect is left commented out, so `tman test` fails until it is filled in.

              --shims             a ./<alias> script for each alias in the .tman.kdl on disk, which
                                  runs it through tman; an existing different file is left alone
              --gitignore         ignore .tman/ and the shims in .gitignore
            """),
        new("hold",
            ["tman hold [--cores N] [--mem M] [--slots N] [--pid <pid>] [--running] [--reserve] [--queue <name>] [--label K=V]...",
             "tman hold --wait [--queue-timeout T] [--json] ...the same flags",
             "tman hold transfer <hold-id>... --to <pid> [--from <pid>]",
             "tman hold transfer --from <pid> --to <pid> [--label K=V]..."],
            "reserve a queue admission for work tman did not start",
            """
            Books the cost of a process tree another program started into a machine queue, for as
            long as that tree lives. A client that launches heavy work of its own — an agent runner,
            a build daemon — runs `tman hold --cores 3 --mem 4g --pid $pid` and the machine admits it
            beside everything else without tman needing to know what it is. Without --pid, the hold
            lasts until it is killed (Ctrl+C). The queue defaults to the machine's "default".

            With --wait, tman returns as soon as the hold is admitted and prints its id; the hold
            then needs no tman process. It lasts until its owner exits — the --pid process, else the
            process that ran tman (identified by pid and start time, so a reused pid is not it) — or
            until `tman release <id>` / `tman kill <id>`. While it waits, Ctrl+C or the owner
            exiting ends the wait.

              --cores N           cores the held work is expected to use (default: the queue's
                                  cores-default; 0 in a queue that only counts slots)
              --mem M             memory the held work is expected to use (4096, 4g; default likewise)
              --slots N           slots it takes of a queue that counts them (default 1 there, else 0)
              --also-queue Q[=N]  also takes N slots of queue Q, all or none (see `tman run --help`)
              --pid P             release when pid P exits; without it, hold until killed
              --running           the held work is already running (a CI job, a build a terminal
                                  started): admit the hold at once, past the cores and memory
                                  budget, so the load is booked under its name instead of counting
                                  as outside load that holds back the runs ahead of the hold; the
                                  slot budget still binds
              --reserve           drain the queue for the hold while it waits, as `tman run --reserve`
                                  does (not with --running, which waits for nothing)
              --line-since TIME   the hold began to wait then, in another machine's line, as
                                  `tman run --line-since`; not with --running
              --queue Q           the machine queue to hold in (default: "default")
              --label K=V         file the hold under scope K=V, as `tman run --label` does
              --wait              return once admitted, printing the hold's id; the hold stays
              --queue-timeout T   give up waiting after T (default: the queue's queue-timeout)
              --json              with --wait: NDJSON on stdout — an "added" line at once, a
                                  "waiting" line whenever the hold's place in line, the budget
                                  it waits on (with "budget":{cores,memMb,slots}) or the queue's
                                  reservation ("run":{"reservation":{holderId,...,etaSeconds}})
                                  changes, then
                                  "admitted" (or "ended" when the wait ends unadmitted), each
                                  {"schema":1,"event":...,"id":...,"queue":...,"position":...,"run":{...}}

            `tman hold transfer` hands an admitted --wait hold to another owner process without
            giving its booking back: its admission, cost and slot stay as they are, so no waiter can
            take it in between, and the old owner's exit no longer ends it. A supervisor replaced by
            a successor (a daemon's live upgrade) moves its holds to the successor's pid this way.
            Name the holds by id, or move every hold --from owns (narrowed by --label). With ids,
            --from makes it a compare-and-swap: a hold held for any other pid is left alone. A hold
            already held for --to is a success, so donor and successor may both ask. The --to
            process must be running. A waiting hold, and one a tman process keeps (no --wait),
            cannot be moved. Exit 0 when every hold moved (or was already held for --to), else 1.

            exit: 0 when admitted (--wait) or when the held pid exited, 75 when stopped by tman
            (`tman kill`, queue timeout), 130 when cancelled or refused.
            """),
        new("restart",
            ["tman restart <id|name|id-prefix>..."],
            "stop service(s) and start them again",
            """
            Asks the command of a run started with --service to end, as `tman kill` does, and starts it
            again in the same run, whatever its --restart says: the same id, record and booking. It is no
            crash, and the waits and the count of crashes start over. One that waits for its next start is
            started now. Returns once the command is up again. A stop given meanwhile wins.

            exit: 0; 1 when a run was not restarted (not a service, still queued, being stopped, or it did
            not come up); 3 when no live run matches.
            """),
        new("swap",
            ["tman swap <file> [--at <path>] [--windows <file.exe> --windows-at <path.exe>]", "tman swap --oldest-shared"],
            "put another tman in place while runs go on",
            """
            Puts the tman in <file> at <path> (this tman's own when left out), and the Windows one of the
            same machine beside it, without a drain: runs end with the tman they began with, and what
            starts next has the new one. The new program is copied beside the old and renamed over it,
            then asked for this store's live runs, its queues and one small run. When it does not know
            what the old one knew, every side is put back and the exit is 1.

              --at <path>            the installed program to replace
              --windows <file.exe>   the Windows program for the same machine, from WSL
              --windows-at <path>    where the Windows one is installed
              --oldest-shared        print the oldest tman this one shares a store with, and do nothing

            Going back is the same command with the old file, which is kept beside the new one as
            tman.previous. Only versions that cannot share a store need the runs to end first: that is
            said, with nothing changed, and the exit is 75.
            """),
        new("release",
            ["tman release <hold-id>... [--force] [--reason <text>]",
             "tman release <hold-id> [--cpu-seconds S] [--peak-mem M] [--reason <text>]"],
            "give a hold's booking back",
            """
            Ends a hold, recording it released (endReason "released", exit status 0) rather than
            killed. A hold --wait left is ended at once; one a tman process keeps is asked to end
            and does within a second (its process is killed after 5s if not). Refuses anything that is not a hold:
            a run is ended with `tman kill`. Holds are named by id or id prefix, never by name.

            A hold books for work tman does not run, and the owner tman samples may not be that work
            (a Windows CI job held from WSL). The owner that measured the work says what it used:

              --cpu-seconds S     CPU seconds the work used; recorded as the hold's cpuSeconds
              --peak-mem M        its peak memory (2048, 2g, 512m); recorded as peakMemMb

            Either marks the record usageReported, written in the same write that ends the hold. One
            hold at a time, and only an admitted one: a hold still in line ran nothing.

            A hold pays for the runs nested under it (TMAN_RUN_ID, or its same work), so it is not
            released while one runs, starts, or runs under it on the physical-host peer; nor when
            the peer's store does not answer. --force releases it anyway and names the runs left
            under it, which keep running with nothing booking them.

            exit: 0, or 1 when a target is not a live hold or the release was refused.
            """),
        new("watch",
            ["tman watch --json [--queue <name>] [--label K=V]..."],
            "NDJSON stream of admissions, exits, holds and budget changes",
            """
            Prints one JSON line per change in the run store until Ctrl+C, the reader goes away, its
            stdin pipe closes, or its parent exits (all exit 0). A supervisor that starts it with a
            stdin pipe it never writes has the watch end the moment the supervisor dies; to keep a
            watch on an inherited pipe that may close, give it </dev/null, which is not a pipe. Each line carries a monotonically increasing "rev", "at", "event", and for
            a record event its "id", "queue", "position" and the whole record under "run" (as
            `tman list --json` writes it). Events: waiting, admitted, exited, killed, hold-added,
            hold-waiting, hold-admitted, hold-released, removed, budget (a queue's effective budget
            or booked total moved), and ready, after the lines describing what was live at start.

            It scans the store every 2s, woken sooner by a filesystem watcher, reading only the
            files that changed, and reaps dead runners every 5s as every tman command does.

              --queue Q           only that queue's records and budget
              --label K=V         only records carrying label K=V (repeatable)
            """),
        new("queue",
            ["tman queue [<name>] [--json] [--label K=V]... [--cores N] [--mem M] [--slots N] [--probe-labels K=V,...]"],
            "machine queues: budget, admitted, waiting, room",
            """
            Each machine queue as admission sees it: its budget, the admitted runs and what they
            book, the host load no admitted run accounts for (unattributed), what is free, who
            waits and in what order, and whether a run of a given cost arriving now would be
            admitted at once — the queue's own rule, asked about a run that has not arrived.
            Free is the budget less what is booked, the unattributed load counting only while
            something is admitted; it is negative when the queue is oversubscribed.

              <name>              only that queue; one the machine config does not declare is refused
              --json              one JSON document for another program: {"schema": 1, "host": ...,
                                  "queues": [...]}
              --label K=V         list only entries carrying label K=V (repeatable); the totals
                                  always count every admission
              --cores N           the cost to ask the verdict for (default: the queue's cores-default)
              --mem M             likewise, memory (default: the queue's mem-default)
              --slots N           likewise, slots (default: 1 in a queue that counts slots, else 0)
              --probe-labels K=V,...  the labels of the run asked about, where the answer turns on them
                                  (repo, by and kind say whether it gives way for memory)

            The budget is the one admission uses: the declared budget cut to what this machine may
            book once ~/.tman/tman.kdl's user-reserve and physical-host are taken off (host.userReserve,
            host.physical, and each queue's declaredBudget say how).

            exit: 0, or 127 for an undeclared queue or a bad flag.
            """),
        new("predict",
            ["tman predict [--label K=V]... [--json]", "tman predict --errors [--projection] [--since 7d] [--json]"],
            "what a run with these labels is predicted to use here",
            """
            Reads the history tman keeps of finished runs (<store>/history/, the last 32 runs per key)
            and says what a run carrying these labels would book on this machine, and why. The key is
            the labels repo, size.family and size.shape plus this machine's CPU count; chg.tests and
            chg.docs describe the change and scale the figures. A key with under 3 runs falls back on
            the repository's pooled runs; with under 3 of those there is no prediction.

              --label K=V         a label the run would carry (repeatable)
              --json              {"schema":1,"key":...,"predicted":{cores,memMb,wallSeconds,
                                  cpuSeconds,runs,factor,source,key,why} or null}
              --errors            how far the predictions of runs filed in the last --since (7d) were
                                  from what they used: peak/predicted and duration/predicted ratios,
                                  overall, by source, and the keys furthest off
              --projection        with --errors: how late the runs that passed a draining waiter ended
                                  against the end they were admitted on, and how late those waiters
                                  started against the start projected when first passed
            """),
        new("prio",
            ["tman prio <id|name|--label K=V>... <n> [--json]"],
            "move a waiting run up or down the line",
            """
            Sets a waiting run's priority, -9 to 9: each step places it 5 minutes earlier (or later) in line
            than it joined. It is aging, not a lane: a run that has waited longer is still ahead. A run
            started with the label prio=N has that priority until this changes it. --label K=V changes every
            waiting run carrying the label (a project: --label repo=<name>).

            exit: 0, or 3 when no waiting run matched.
            """),
        new("start-now",
            ["tman start-now <id|name|--label K=V>... [--reason R] [--json]", "tman start-now <full id> --grant - [--json]"],
            "start a waiting run now, on the room the machine really has",
            """
            Overrides the line and the bookings for one waiting run: it starts at the next admission pass if
            the room the machine really has fits it (memory in use, what admitted work may still add, a
            margin; README "Measured admission"), whatever the measured switch says. The pressure watcher,
            the memory floor and slot budgets still stand: in trouble it waits, and tman queue says why.
            Logged to measured.jsonl as start-now, with who asked and --reason.

            Where the user's window has installed its key (~/.tman/window-keys), a run that would delay a protected
            waiter (a CI hold, a run past backfill-until, the reservation's holder) is refused and keeps its place;
            the refusal names that waiter. Only the window's own grant, read from stdin with --grant -, starts it
            all the same. A --reason decides nothing. Without a key the delay is only logged (start-now-would-refuse).

            exit: 0, 3 when no waiting run matched, or 5 when it was refused.
            """),
        new("probe",
            ["tman probe --pid <pid> [--start-ticks <ticks>]"],
            """
            is a recorded pid still that process? exit 0
            mine, 1 gone, 3 not mine (pid reused); read-only
            """,
            """
            For a caller that recorded a pid of its own. Prints and exits with the verdict: 0 mine,
            1 gone, 3 not mine (the OS reused the pid), 127 bad arguments. Never signals or kills,
            and does not sweep.

              --pid N             the pid to ask about
              --start-ticks T     Linux only: field 22 of /proc/<pid>/stat when the pid was
                                  recorded; without it a live pid counts as yours
            """),
        new("hook",
            ["tman hook pretooluse"],
            """
            Claude Code PreToolUse hook: reads the tool call
            on stdin, re-issues bare test/build commands
            through tman, never blocks
            """,
            """
            Reads a Claude Code PreToolUse request on stdin and answers on stdout, re-issuing a bare
            test or build command through tman. It never blocks the command: anything it cannot
            decide is let through unchanged, and it always exits 0.
            """),
        new("help",
            ["tman help [<command>|<alias>]", "tman <command> --help"],
            "this help, a command's, or what an alias runs",
            """
            `-h` works wherever `--help` does. Help changes nothing: it creates no files and runs
            no sweep.
            """),
    ];

    /// <summary>The built-in command <paramref name="name"/> names, under any of its names.</summary>
    public static Command? Find(string name) =>
        Commands.FirstOrDefault(c => !c.Name.StartsWith('<') && (c.Name == name || (c.AlsoCalled?.Contains(name) ?? false)));

    static bool IsHelpFlag(string a) => a is "--help" or "-h";

    /// <summary>
    /// The help <paramref name="argv"/> asks for: "" for the top-level text, a command or alias
    /// name for its own, or null when it asks for none. `--help` counts only before a `--`: after
    /// it, it belongs to the supervised command. An alias's args are all its command's, so
    /// `tman &lt;alias&gt; --help` is never read here.
    /// </summary>
    public static string? Requested(string[] argv)
    {
        if (argv.Length == 0) return "";
        if (IsHelpFlag(argv[0])) return "";
        if (argv[0] == "help") return argv.Length == 1 ? "" : IsHelpFlag(argv[1]) ? "help" : argv[1];
        if (Find(argv[0]) is not { } command) return null;
        return argv.Skip(1).TakeWhile(a => a != "--").Any(IsHelpFlag) ? command.Name : null;
    }

    /// <summary>The top-level help: every command's synopsis, the run flags, and the sweep.</summary>
    public static string Overview()
    {
        var sb = new StringBuilder();
        sb.AppendLine("tman - AOT process/test runner manager");
        sb.AppendLine();
        sb.AppendLine("usage:");
        foreach (var c in Commands)
        {
            var names = c.AlsoCalled is null ? c.Usage[0] : c.Usage[0].Replace(c.Name, string.Join('|', [c.Name, .. c.AlsoCalled]));
            var synopsis = c.Synopsis.ReplaceLineEndings("\n").Split('\n');
            if (names.Length <= 38)
                sb.AppendLine($"  {names,-38}  {synopsis[0]}");
            else
                sb.AppendLine($"  {names}").AppendLine($"  {"",-38}  {synopsis[0]}");
            foreach (var more in synopsis.Skip(1)) sb.AppendLine($"  {"",-38}  {more}");
        }
        sb.AppendLine();
        sb.AppendLine(RunFlags);
        sb.AppendLine();
        sb.AppendLine(Sweep);
        sb.AppendLine();
        sb.Append("tman <command> --help, or tman help <command>, describes one command.");
        return sb.ToString();
    }

    /// <summary>One command's help: its usage lines, then what it does and takes.</summary>
    public static string For(Command c)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < c.Usage.Length; i++) sb.AppendLine((i == 0 ? "usage: " : "       ") + c.Usage[i]);
        if (c.AlsoCalled is not null) sb.AppendLine($"(also: tman {string.Join(", tman ", c.AlsoCalled)})");
        sb.AppendLine();
        sb.Append(c.Body.TrimEnd());
        return sb.ToString();
    }

    /// <summary>What an alias runs, as its .tman.kdl defines it — the help an alias can have.</summary>
    public static string ForAlias(AliasDef alias, TmanConfig config)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"usage: tman {alias.Name} [args...]");
        sb.AppendLine();
        sb.AppendLine($"alias \"{alias.Name}\" from {config.FilePath}");
        sb.AppendLine($"  runs:   {Canon.CommandLine(alias.Command, alias.Args, full: true)} [args...]");
        sb.AppendLine($"  in:     {config.Dir}");
        sb.AppendLine($"  caps:   {Program.DescribeCaps(Config.EffectiveCaps(alias, new Caps(), config))}");
        if (alias.NoQueue) sb.AppendLine("  queue:  none (no-queue true)");
        else if ((alias.Queue ?? config.DefaultQueue ?? Config.MachineDefaultQueue()) is { } queue)
            sb.AppendLine($"  queue:  {queue}" + (alias.Service ? " (service true)" : ""));
        sb.Append("Every arg, --help included, goes to the command.");
        return sb.ToString();
    }
}
