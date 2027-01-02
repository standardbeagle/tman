# Changelog

All notable changes to this project are documented here.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project
adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html). While the version is
below 1.0, behavior changes land in minor releases.


## [Unreleased]

### Added

- **Two earlier runs say how many cores the next one needs.** A command with two runs of its own, and nothing like it to learn from, was booked its memory from them and the default's cores. `tman predict` now
  answers cores too: the higher mean of the two × 1.25. None, as before, where one of them was slowed by its CPU cap for more than 20% of its time or its cores were not measured.
- **Background work takes free cores at once.** A run that yields its cores no longer waits until they have stayed free for 75 seconds.
- **A small service starts also where the books are full.** One that books no more than 256 MB and 0.25 cores, and whose earlier runs needed no more memory, takes the light lane, in 8 seats of its own.
- **A run no longer waits for the last fraction of a core.** By measure it starts when nine tenths of the cores it needs are free; memory must be free in full as before.
- **Background work no longer keeps the cores from other runs.** A run of priority below 0 with the label `cpu-weight=follows` is told `TMAN_CPU_YIELDS=1`, to run at a small CPU weight, and what
  it uses counts as free for every run that does not yield. Linux, where `measured` is `on`. Its memory counts as before, and a run that hardly gets on for five minutes counts as any other again.
  A run that an older tman has waiting when this one is installed does not yield: nobody would tell its command.
- **An older tman no longer makes the rules after an update.** The run that watches the machine gives the watch up once another program is in place, and
  `"switching": "observe"` holds whoever watches.
- **Starts can follow what the runs lose to each other.** `"coreTarget": "on"` in `tuning.json` (Linux): while the median run hardly stands still for want of a CPU, more
  work of the repositories in `take-back-repos` starts than the cores count; when it does for over a fifth of its time, less. Off by default; `"observe"` only logs it.
- **Much switching between threads can be left to observe.** `"switching": "observe"` in `tuning.json`: it is judged and logged to `pressure.jsonl`, and keeps nothing out. For a machine whose runs switch
  a lot inside their own CPU limits. Memory keeps closing the gate. Default: as before.
- **A hold keeps its place in line too.** `tman hold --line-since TIME`, as `tman run` has it: a hold that waited in another machine's line first, or gave up its place there, counts its wait from then.
  With the same limits: not before the run this machine is kept free for already, and one day at most.
- **A run that gave up waiting finds its place again.** An agent whose tool call is stopped after two minutes gives up and asks again, and each try began at the end of the line. Asked for again
  within 5 minutes, from the same directory in the same queue, a run now waits since its first try. It passes no run the machine is already kept free for. Not for holds or `--exclusive` runs.
- **What runs inside a hold no longer takes the whole machine.** `scheduler { hold-cores "on" }`, off by default, Linux: while cores are short, each run started directly in a hold is held to 1.5 times
  the hold's cores, 2 at least. Such a run books nothing, so nothing limited it. While cores are free it takes what it finds. CI's holds are left out.
- **A project can say from which change on its work needs less memory.** Label `size.since=<word>` on the runs, set in the same commit as the change: once five runs with that word have ended well,
  only those with it size the next one. Before, the older peaks did until newer runs had pushed them out. A checkout without the change learns from runs without the word while there are enough, and a run name with older runs needs five of its own,
  counted in every checkout of the repository for a named run without labels.
- **Runs that are over soon can stand further forward in line.** `scheduler { short-first "10m" }`, off by default: a run whose earlier runs took 3 minutes or less joins the line that much ahead. On one runner such runs were
  two thirds of all, used 16% of the core time and waited 40 hours in a day. A longer run is passed only by those that join within that time after it.
- **A limit on how long later runs may go ahead of a waiting one.** `scheduler { pass-cutoff "on" }`, off by default: once a run that the queue drains for is past its cutoff, a later run starts
  before it only if it leaves the room that run needs. Each pass by a run that ends first was sound when it was judged, and many of them in a row moved the start by over an hour.
  `measured.jsonl` records whom only the cutoff keeps waiting, and for how long.
- **Agents take turns in the line.** `scheduler { fair-turns "on" }`, off by default: each run an agent already has in the queue places its next one 2 minutes further back, 10 at most, so ten runs
  started at once no longer keep another agent's first behind all ten. An order, not a wait. Never for holds, CI or runs without `by=agent` and an `agent` label.
- **With almost no memory left, a run is stopped at once to go on later,** without 2 minutes to give its room first. Over 96% in use, only with `take-back "stop"` or `"pause"`, and only a run that
  could be stopped before.
- **Where room is taken back only from listed repositories, the pressure gate and the memory floor keep only those waiting.** With `take-back` on and `take-back-repos`, everything else starts by
  the bookings as without the gates, also past a run they keep out. And with `growth-reserve` the floor no longer counts new runs at their whole prediction, which shut it with half the memory free.
- **A machine that holds runs still can keep less memory free for growth.** `growth-reserve 0.05`, off by default: one reserve for all running work instead of the sum of what each
  run may still take, for a start now; expected starts keep the whole. Runs in their first minute count at three quarters of what they may still take, the largest and holds in full, and the memory floor looks half a minute ahead, not a whole one. The margin beside it is 10% of the
  machine at least.
  Only with `take-back "pause"`, `take-back-repos`, `pressure "on"`, `floor "on"` and samples.
- **When memory is short, a run that still grows can be held still.** `take-back "pause"`, off by default, Linux only, for the repositories `take-back-repos` lists: it goes on when memory
  is enough again, after 5 minutes at the latest, and is not ended for it. An older tman's runs are never held. README has who is held and who is not.
- **`tman run --line-since <time>` keeps a run's place when it moves to another machine.** Its age counts in the new line as well. It stands behind the run the machine is
  kept free for already, so no promised start moves back, and at most a day counts. Not with `--exclusive`.
- **`tman swap <file> [--at <path>]` replaces tman while runs go on.** It puts the new program in place by a rename, with `--windows` the one on the Windows side of the same machine too,
  checks it against the live store, and puts the old one back when it does not know the runs or queues the old one knew. Only versions that cannot share a store need the runs to end,
  and that is said with nothing changed (exit 75). `install.sh` and `install.ps1` install through it, so an update needs no idle moment; on Windows a running `tman.exe` no longer stops an install.
- **`tman queue --json` says why there is no expected start.** Where `expectedStartAt` is null, on `probe` and on each waiter, `expectedStartUnknown` names what
  stands in the way: holds, services or idle runs without a known end, a closed or slowed machine, or load that is no run of tman's. The estimate is unchanged.
- **A command that is stopped is asked first.** SIGTERM to its process tree, `--stop-grace` (10 s) to save and leave, then the kill as before: for `tman kill`,
  `--replace`, max-time, stall, and SIGTERM or SIGHUP to tman itself. `tman kill --now` and `--stop-grace 0` kill at once, and so does memory over its limit.
  A program that takes no notice of SIGTERM now ends up to 10 s later than it did, and whoever stops tman must give it longer than the grace. On
  Windows it is a Ctrl+Break, for `--service` and for runs that name a grace. `list --json` has `stopGraceSeconds` and `stop`.
- **A service is started again when it ends.** `tman run --service --restart always|on-failure` (in an alias: `restart "always"`), off by default. The run goes on
  with its id, record and booking: after 5 s, 10 s, 20 s and so on up to 5 min; a command that ran for 10 min starts the waits over. Three ends nobody asked for within
  10 min are a crash loop: the run ends with `endReason` `crash-loop`, and never with exit 0. What the ended command left running is ended before the next start: every process of it where the run has a memory scope, elsewhere those that
  still hold its output (README).
  `tman restart <id>` stops a service and starts it again, whatever its rule. `list --json` has `supervised`: its state, restarts, crashes and last exit
  with the last lines it said. An alias named `restart` is now run with `tman run --alias restart`.
- **A service is recycled before it does harm.** `--recycle-after`, `--recycle-mem`, `--recycle-growth`, `--recycle-stall` and `--health`, each off by default and for
  `--service` only: tman stops it with its grace and starts it anew in the same run. Age and growth wait for a quiet moment, and for `--recycle-window` if one is set. It
  is no crash, except for memory, stall or health within 10 min of the start. `list --json` has `recycles`, `lastRecycle` and `leak` in `supervised`.
- **A run tells the terminal why it waits, and how a service comes back.** Only in a person's terminal, never in piped output: its status while it is queued or after a
  crash loop (OSC 7501), and for `--service` tman's own command line as what resumes it (OSC 7577). A service's command no longer gets `OSC7577_TOKEN`.
  `TMAN_NO_RESUME=1` turns the second off, for a caller that starts the service again itself.
- **`tman list --json` and `tman queue --json` say what this tman can do.** `features` has a word per part, so a caller need not compare versions.
- **A run that keeps its room when it is asked can be stopped, and goes on later.** `take-back "stop"`, off by default, and only where `pressure` and `floor` are
  `on`: a run that was asked and gave no answer in 2 minutes, while jobs wait on memory, twice at most. `~/.tman/stops.jsonl` has a line before each stop and one after. Its own tman stops the command, removes the containers labelled with the run, takes the
  run's old place in line again with 1.25 times the memory it had needed, and starts the same command with `TMAN_RESTART` set. `max-time` counts all
  its starts together, without the waits; no `queue-timeout` ends it. `list --json` has `stops` and `restartedAt`; `startedAt` stays its first start.
- **The memory of a job's containers can be reported for its hold.** They are not in the process tree a hold is measured by, so all of its booking stayed
  "still to come". Whoever booked it may write what they hold now to `~/.tman/hold-use/<hold id>.json`; a report older than two minutes is left out, and what
  the containers gave back counts as still to come again.
- **A waiting run says why it does not start.** `tman queue`, `waitReason` in its `--json`, and the `still queued` line after five minutes: what it is short
  of and how much is free, what the other side of the machine uses outside bookings, which run holds the most and when that should end, or which run the
  queue is kept free for. Before, only a wait for the machine's state or a ceiling had a reason, and a plain lack of room said nothing.
- **A booking above the cores there are right now is told so at once.** The budget follows what the other side of the machine uses, so it can fall below a
  booking, also while it waits. The run is not refused, since the budget comes back, but its first line and its reason say it, so its owner can book less.
- **A start that goes before an earlier waiter is recorded.** `measured.jsonl` gets `passed` with the waiter, how long it has waited and the rule that
  allowed it.
- **`tman queue --json` says when a run or a hold last did anything.** `activeAt` is null where tman cannot tell. It is a report: nothing is
  decided by it.
- **`tman queue` names the run its line drains for, and why.** `drainingFor` in `--json` gives its id, name, reason and time in line. `draining` is now
  true only while such a run really holds later ones back; it also counted runs that nothing on the machine could start.
- **A large run can reserve its queue without asking.** `scheduler { promise-share "0.33" }`: a run whose own history needs more than that share of the
  queue's memory or cores holds the reservation from the moment it joins, as `--reserve` gives it. Off by default.
- **A run can say that it takes no fewer cores.** `--label cores=whole`, or `scheduler { cpu-capped-not "mine" }` for a repository: such a run is never started at
  fewer cores than it asked for (`cpu-capped`), it waits for them. `tman queue --json` has `capsCpu` and `neverCapped`.
- **The time limits of a run started at fewer cores are as much longer.** `max-time` and `stall`, times predicted ÷ granted cores, for the runs inside
  it too. Before, a run could be ended for being as slow as its grant made it. `limitStretch` in `--json`.
- **A run's CPU quota is told to its child: `TMAN_CPU_LIMIT_CORES`**, as its memory ceiling is, for a wrapper that starts a scope of its own.
- **When memory is short, `pressure.jsonl` says whose room would be taken back.** A `take-back` line names an agent's test run, what it holds and the CPU time
  it has used. Nothing is asked, paused or stopped. `scheduler { take-back "off" }` ends it.
- **When memory is short, a test run can be asked for its room and gets it back.** `scheduler { take-back "ask"; take-back-repos "mine" }`: an agent's test run
  whose runner follows the file in `TMAN_ROOM_FILE` ends the tests it is in and waits, 10 minutes at most. Nothing is paused or ended. Off by default.

### Changed

- **An exit code alone is no longer a fault of the machine.** The program, or a script around it, can return 75, 124, 126 or 127: each is now its verdict (`exit-75` ...). `infra-failed` takes proof: a limit or
  stop of tman, the kernel's out-of-memory record, or a program that could not be started. A program that crashed (a crash signal, or a crash status on Windows) is a verdict with the cause `crashed`.
  137 that tman did not cause is `unknown` / `killed-sigkill`. The causes `tempfail` and `timeout` are gone.
- **A run no longer reads every process of the machine once a second (Linux).** Each `tman run` found its own processes by going through all of `/proc`, so
  a machine with many runs spent part of a core on it all the time, also with idle runs. It now walks down from the run's own process, where the kernel
  lists children; elsewhere it reads as before. What counts as part of a run is unchanged.
- **Measured admission also looks at the memory of the machine both surfaces share.** The room it measures inside WSL says nothing of Windows' memory. A
  start past the bookings now also has to fit what is free on the machine beyond the user's reserve, also where `machine-memory` only observes, and not
  known is not free. Starts the bookings allow are unchanged. `tman queue` asks the same, and now says yes to a run the bookings let in where only the
  measured room would not.
- **A start by measured admission leaves a waiting CI job its place from the first minute**, on every machine, with one side or two. It passes the job's hold only
  when it ends before the job is projected to start, or the job is projected to start no later beside it. A job the bookings can never let in keeps none.

### Fixed

- **A long line is no longer said to start all at once.** `expectedStartAt` took every waiter ahead as if it started now, so the last of 46 on 7 cores was told the start of the first, and what
  compares machines by that time sent more runs to that line. Those ahead now start in turn, each once it fits.
- **A waiting run's record says what it is short of, and how long it will wait.** `WaitReason` in its file under `runs/` is the sentence of its `still queued` line, saved with it each
  minute once it has waited 5 minutes; it stays on a run that gave up. `Caps.QueueTimeout` there is the queue's limit in force, where it named the 5 minutes a project's own
  bucket is waited for.
- **"Short of memory" says how much is taken when that is more than there is:** `none free of 24.6GB, 30.6GB taken`.
- **A run at the head of the line no longer keeps others waiting for room that is not there for it.** With a core target above the cores, an agent's run behind a hold or a service saw the larger room, took the
  one ahead for about to start and waited, while that one waited too. Each run is now judged by its own room, also where a run starts at fewer cores.
- **One run with many threads in a small CPU limit no longer keeps a machine closed.** Such a run switches between its threads all the time and slows only itself. `pressure` closed for it above 70%
  busy CPUs and opened under 50%: 38 minutes on a machine with 15 of 32 CPUs busy and 25 runs waiting. Now it closes above 90% and opens under 70%.
- **A command started in a folder that has been deleted says so.** It ended in a stack trace and a core dump. What needs the folder (`run`, `hold`, `init`, an
  alias) now ends with one line and exit 127; what only reports (`queue`, `list`, `storage`) works from there.
- **A machine closed for switching too much opens once that is over.** It stayed closed until the switches were under their usual level for a minute. Usual is
  a median, which ordinary load is above half of the time, so a busy machine stayed closed for minutes after the crowd had left. Under twice the usual is over now.
- **`tman queue` counts the VM's memory once and reads the live records once for its report.** On a machine shared with Windows one look opened 385 small files
  twice. With 34 runs waiting `tman queue --json` took 0.56 s where it took 0.80 s.
- **Agents take turns by their session.** `fair-turns` counted an agent's runs by the `agent` label. Where each run has a name of its own there, no run was ever an
  agent's second, and one agent held 14 of 46 places in a line. It goes by the `session` label now, and by `agent` without one.
- **A long line no longer costs its square.** Every place, charge and start estimate in a line asked the system anew about every run beside it. With 70 runs waiting,
  one `tman queue --json` opened ten small files 5,640 times and the machine config 1,464 times. A look now reads each once, and a watch looks at most four times a second:
  0.84 cores became 0.07 for a `tman watch` there, and 1.3 s became 0.6 s for `tman queue --json`.
- **`expectedStartAt` knows the machine's own memory.** On a machine that Windows and WSL share, a run that waits for Windows' memory was said to start now, for as long as it waited: on one runner 50 minutes with 22 runs in
  line, and what compares machines by that time sent it more. It is now expected when the bookings let it in, or `expectedStartUnknown` says that the machine's memory does not hold it.
- **Holds no longer keep cores from others that nobody uses.** With `measured`, a hold kept every core it had booked and not been seen to use for its first ten minutes, and one booked before its work began for as long as it
  lived. A job in a container is never seen in its hold, so its cores counted twice: on one runner such holds kept up to 20 cores while 8 of 32 were busy, and runs waited 20 minutes. A hold now keeps half of them in its
  first minute and none from then on, and a run in its first minute half of its booking, not all of it. Memory is kept as before.
- **`tman watch` no longer ends when a run ends while it looks.** Any file error was taken for a reader that had gone away, and the watch ended with exit 0. A record gone since the listing is a run that ended; an error other than a closed pipe is reported.
- **Cores that are free on average are free.** With `measured "on"`, a start past the booked cores had to fit what the busiest moment of the last 75 s left. Where many runs swing, that hid most of the free cores. It now has to fit their average, and what is free right now. `tman queue --json` says `busyLatelyCores` instead of `busiestCores`.
- **What a run writes to a `/tmp` in memory counts in what the next one books.** Predictions knew only what its processes held: one that showed 8.3 GB took 13.9 GB from the machine. Where the kernel's figure for
  the run is higher, that is used now, also for runs already recorded.
- **Only a run whose need is known may take of the safety margin.** The one that has waited longest without memory could take half of it, also without any history: one booked 6 GB, used 8.3 and left the machine 2.2 GB. Now three or more
  earlier runs like it must show that it needs no more than it books.
- **Many switches no longer close the `pressure` gate of a machine that is half idle.** Light work that talks to a database switches far more than usual without filling the CPUs. The gate now closes for it only while over 70% of them are busy, and opens after a minute with under half of them busy.
- **A run that waits for the memory WSL and Windows share is told so.** Where real use starts runs (`measured "on"`), such a start also has to fit what is free on the machine itself. `waitReason`
  did not know that, and said "there is room for it now", or only which cores were short, while cores stood idle. Who starts is unchanged.
- **A queue no longer says it is full because a run waits for a slot of another queue.** `tman queue` judged a run arriving now behind such a waiter, which an admission leaves out of the line, so
  a scheduler that asks before it sends work sent none to a machine with most of its cores and memory free. The answer and the expected start now go by the line an admission sees.
- **A run that waited long for a slot of its second queue gets it in turn.** With `--also-queue`, later runs of the same main queue that needed the same slot took it whenever the older one still lacked cores or memory.
  Past `backfill-until`, its time in wait for the slot included, only a run that ends before it could start goes first. Runs that need no such slot pass as before.
- **Work that grows fast as it starts no longer shuts the memory floor with half the memory free.** A run's growth was carried on for a whole minute. It now goes no further than the largest of its
  booking, its predicted peak and what it has needed already, until the run needs nine tenths of that. Real-use starts (`measured`) charge it the same way.
- **On a computer that WSL and Windows share, a short dip in the other side's load is no longer room for a start past the booked cores.** Such a start has to fit what the busiest moment of the last 75 seconds left;
  only this side's moments were remembered, and the other side's load counted as it was now.
- **A run started inside an admitted one that books nothing no longer waits behind a large run that lacks memory** (where `take-back-repos` keeps some runs out for memory). The large run waited for the memory of the outer run, and that one for its own work, so neither went on.
- **A run that waits for a slot of a second queue (`--also-queue`) keeps the time it has waited in its own.** It began anew each time the other queue filled up, so on a busy machine a large run might never have reached `backfill-until`, and later runs kept starting ahead of it.
- **A service no longer passes a waiting run on the length of its earlier runs.** One whose earlier runs were short counted as over before the
  waiter could start, took the room and kept it. It now passes the first waiter in line only where that one starts
  no later with the service beside it, and no longer enters the light lane by its history; a program named in `light` still does.
- **A run past its memory peak is no longer charged that peak to its end.** The filed curve of what a run needs could only rise: each new stretch
  started from the one before it. It falls now when the need does, so other runs may use the room. Curves filed before stay as they are.
- **What a run may still add to its memory ends at its booking.** The measured room kept the predicted peak for it, which lies above a booking
  sized from what the work needs, because it counts shared memory once per process.
- **A run in its first minute no longer has its cores counted twice in the measured room.** Its whole booking was added to the host's busy
  cores, which hold its use already: a build booked 6 cores and using 5 read as 11 taken. Now the rest of its booking is added, and
  `tman queue` and `measured.jsonl` say how much of the cores still to come is kept for such runs (`startingCores`).
- **A run in line outlasts an update of tman.** A waiting run started its admission passes from whatever lay at tman's path; a broken or refusing file there kept it
  waiting until its queue-timeout. It now passes by itself once its own program is no longer there.
- **An older and a newer tman no longer spoil each other's files.** Fields a tman does not know at the top of a waiting run's or a hold's record are written back as they were read, and
  the last readable machine config is kept per version, so a config only the newer one reads no longer leaves the older one's waiting runs without a queue definition.
- **The expected start of a waiting run no longer counts the runs behind it.** `expectedStartAt` in `tman queue --json` took every other waiter to start first, and
  one without a history never to end, so it was often much too late or missing. It now counts the waiters ahead, one without a history for 5 minutes.
  Who starts when is unchanged.
- **A shared lock this user may not write is not taken for a busy one.** Where the wait for it ended between two readings of the clock, the pass gave up as if
  the other side held the lock, named no reason and tried again later. The clock is read once a round now.
- **A run keeps the note of whom it passed.** The first save by the run itself took off its record which draining waiter it had started before, by which
  rule, and when that waiter was projected to start, so `tman predict --errors --projection` had nothing to report. No rule changes.
- **A tman started inside a run under `limit-cpus` no longer takes the machine for as small as that run.** It read its queue's budget from the CPUs it was
  itself held to, so on a machine with a `user-reserve` the budget could be 0 cores: a `tman hold --wait` or `tman run` there waited, and started nobody
  else either, until a tman outside such a run looked at the queue. The budget is now the machine's online CPUs, or what a container's
  cpuset gives, the same for every tman on it. An affinity mask set by hand (`taskset`, `start /affinity`) or a service's `AllowedCPUs` no longer
  narrows it: declare a smaller budget with the queue's `cores` or `user-reserve`. On Windows the machine's load and, under `limit-mem`, its memory
  were read too small there in the same way; on macOS `DOTNET_PROCESSOR_COUNT` no longer narrows the budget.
  A tman of an earlier version, a waiter already running included, keeps the small reading until it ends.
- **`max-mem` no longer kills a run for memory it does not hold.** The sum over a run's processes counts shared memory once per process, and a process just
  forked shares all of its parent's: a test run that held 5.3 GB at most was ended at 8 GB. A sum over the limit is now checked against the kernel's figure
  for the run's cgroup, or each process's proportional share at two samples in a row; on macOS and Windows the sum must be over twice in a row. A run
  spared this way says so once. No run is ended that was not before.
- **A waiter ahead of a reservation is no longer said to be behind it.** The waiting line and `reservation` in `--json` named the holder to every waiter,
  also to one that had joined before it and that it does not hold back.
- **A CI job's hold is no longer overtaken because of load nobody booked.** Such load kept a starving hold out although it fitted beside the bookings,
  and a run queued later was then started past the budget beside the same load. The hold now starts there, if its memory is really free.
- **A virtual machine's memory is no longer counted twice.** Its hold was read from the owner that waits for it, which has none of it, so all of the
  machine's memory counted as in use and again as still to come. A hold labelled `kind=vm` and `vm=<name>` is now read from the machine's own process.
- **`tman status` keeps the names of the containers tman removed when two commands clean up at once.** The second found none left and saved the run without them.
- **A sweep no longer cuts or deletes the log of a run that failed while the sweep was looking at it.** It decided on the files as they were before it had
  the log's lock, so a failure that landed in between was cut to its tail as a pass. It now looks again once it has the lock.
- **The end of a run's output reaches its log when nothing reads tman's own output.** With tman's output going to a paused pager or a stalled ssh session,
  the last lines a run wrote, usually its failure summary, were missing from the log and the digest, and the message blamed a process holding the
  output. The log is now written first and to the end, and tman says that its output was not being read. The lines tman itself says while a command
  runs and as it ends wait two seconds at most, so a stderr nobody reads no longer keeps a finished run off the record and its slot taken.
- **A failed run's digest is there by the time the run reads as failed.** The record said the run had ended before its `.fail.log` was written, so a
  `tman watch` reader that looked for the digest at once could find none, which reads as a pass. A record that could not be saved left no digest at all.
- **A command whose tman is killed just as it starts it is ended like any other orphan.** Until the run's record was saved nothing named the command, so it
  ran on where `tman list` and `tman kill` could not see it, its booking given back. The start is now noted beside the record, and the next tman command
  ends what the note names and says so; a queued run's record then reads as an orphan reaped, or as `child exit status unknown` where the command had
  already exited, no longer as cancelled while queued. A tman killed between the start and the note, or an older tman's sweep, still leaves it.
- **A sweep that read a run while it was queued ends the command it has started since.** With its tman killed in between, the sweep recorded the run as over
  and left the command running.
- **A `tman hold` stopped with SIGTERM or by a closed terminal gives its booking back at once (Linux, macOS).** The signal ended tman where it stood, so the
  booking stayed until a later command's sweep, which recorded a lost run. The hold now ends as it does on Ctrl+C, and its record says `terminated`, `its
  terminal closed` or `interrupted` (`cancelled while queued: terminated` for one still waiting), which reads as the owner's cancel. A release or kill already
  asked for still names the end. A `hold --wait` stopped just as it is admitted ends too, instead of detaching and exiting 0.
- **A hold released or killed while it is being admitted really ends.** A `tman release` or `tman kill` that met a `hold --wait` just as it was admitted
  exited 0 and left the hold booked until its owner exited. Both now look at the hold again until it has ended, and fail if it has not. Model
  `tests/Statewalk/models/race-hold-detach.kdl`.
- **`tman kill` lets a hold say how it ended.** It killed the hold's own process at once, so `hold --json` never printed its `ended` line and exited as
  killed by a signal. The hold is now asked first, as `tman release` does, and exits 75; its process is killed only if it has not ended after 5 s, or
  15 s for one still waiting in line. `tman kill` now returns once the hold has ended rather than at once.
- **A released hold no longer comes back when it is transferred at the same moment.** `tman release` and `tman kill` ended a `hold --wait` hold from the
  copy they had read when they looked for it. A `tman hold transfer` under way could then save the hold as live again, and one just completed was undone in
  the ended record. An end by the sweep and a release could replace each other, with the figures the release reported. All of them now take the
  hold's lock and read it again first; a release or kill that cannot, for 5 s, says so and exits 1. Model `tests/Statewalk/models/race-hold-end.kdl`.
- **Two runs of the same work that end together both count towards its next booking.** Each read the history file and replaced it, so the second dropped the
  first one's measurements; when that was the higher peak, the next run could be booked too small.
- **`--stall` stops a hung test host.** Any CPU or io at all counted as activity, and an idle .NET runtime uses a little of both on its timers,
  so a hung `dotnet test` ran until `--max-time`. A silent run now has to use 1% of a core or move 16 bytes a second, over a minute.
- **A run's `.tman/<alias>.log` is current while the run goes on.** It was written in blocks and could be many minutes behind, and cut mid-line,
  which is when a hung run's log is read.

## [0.29.0] - 2026-12-24

### Added

- **A CI job's hold starts beside work that never ends.** When only services and never-ending holds are left, a starving one starts past the
  booked cores, one at a time, and never past the memory budget or the memory really free. While it may not start yet and nothing running
  ends, it holds back no later run except work that never ends itself; a run queued behind that work can wait until the hold is 15 minutes old.
- **tman records when later runs go too long ahead of a waiting one.** The run next to be drained for gets a cutoff, its projected start plus
  `scheduler { slip-budget "5m" }`. `measured.jsonl` gets `pass-would-wait` when a later run starts that would end after it, or that a waiting CI
  job's hold would have held back, and `drainer-started` with how late the waiting run starts. Nothing is held back by either.
- **`start-now` records whom it delays.** `measured.jsonl` gets `start-now-would-refuse` when the run would delay a run past
  `backfill-until`, the reservation's holder or work the machine's `priority` block puts first (`kind "ci"`: a CI job's hold).
- **Only the user's window may start a run past such a waiter.** Once the window's public key is in `~/.tman/window-keys`, `start-now`
  refuses the run (exit 5) and names the waiter it would delay. The window's signed grant, read from stdin with `--grant -`, starts it all
  the same: one run, one machine, once, within a minute and a half. Without a key nothing is refused.

### Fixed

- **A busy thread pool no longer costs tman Docker's answer.** tman read Docker's output on the shared thread pool and waited two seconds for it, so
  with every pool thread taken it could report nothing although Docker had answered. The output now has threads of its own.
- **`--stall` no longer counts a check in which a process ended as silence.** The CPU and io totals of a run
  can fall when one of its processes ends, and only a rise was read as activity. With a `--stall` of about a second, a run could be killed at that moment.
- **A quiet moment no longer counts as free cores.** Measured admission started a run past the booked cores on what was free that second, between two busy
  phases of the runs already there, and the machine was overloaded a minute later. Such a start now has to fit what the busiest moment of the last 75
  seconds left, and none is made while the pressure gate says slowed; a `start-now` past the booked cores is held to the same. A run waiting over
  5 minutes beside holds goes at most a quarter past the core limit and keeps to the gate, until it has waited 15 minutes (`backfill-until`), so nothing waits for ever. `tman queue` shows the cores that lasted
  beside those free now, and says when one of the other two holds the first waiter. Design §7 A9, model `tests/Statewalk/models/recent-peak.kdl`.
- **A run that may start with fewer cores keeps that start too.** Where runs are capped (`cpu-capped "on"`), a later run was let past an earlier waiter
  if it did not delay that waiter's start at the cores it asked for. The waiter could have started sooner on fewer, and the later run could
  take that away. Both starts are kept now. Design §6, model `tests/Statewalk/models/fewest-cores.kdl`.
- **A run larger than what a container on the other surface leaves can start.** On a machine shared by Windows and WSL, a run past the budget starts
  only when the other surface has no work. The hold of a standing container (`kind=container`, or a service) counted as work, and it never
  ends, so with one of 0.25 cores booked a run of 6 cores on a 6-core budget waited for ever. Such work is no longer waited for. The run
  starts alone past the budget, but never past the memory the container leaves; one that does not fit that holds nobody up behind it. Work that ends (a CI job, a lease, a run) is waited for
  as before. Design §7 A7, model `tests/Statewalk/models/peer-never-ends.kdl`.
- **A waiter that the other surface keeps out says so.** `tman queue` showed "budget 3 cores; booked 0" and no reason, and a `start-now` said the use of
  the host was not measured, while two CI jobs of WSL held the other 3 cores. The reason now names that work, what it leaves and what the run
  needs, and `tman queue` prints each waiter's reason.
- **The memory floor on a machine of less than twice the user's reserve.** The reserve was taken off the machine's own memory, so a 3.9 GB
  distro on a machine that reserves 6 GB had a limit below zero and a floor that never opened: measured admission would admit nothing
  there, and every start was logged as "would have waited". The floor's limit is 95% of memory there now. The reserve still counts in what the queue may book.
- **A hold larger than the machine is refused, not left waiting.** On a machine that keeps one memory account for Windows and WSL, a hold
  that asked for more memory than the machine could give even when idle waited out its queue timeout beside an empty line. It now ends at once
  with `endReason` `too-large` and says what it needs and the most there is. A run is booked at that most, also when the most
  became known only while it waited. Design §3 S2a, model `tests/Statewalk/models/too-large.kdl`.
- **The user's programs in a virtual machine smaller than twice the user's reserve are charged.** Half the machine's reserve was taken to cover
  them there, though such a VM leaves nothing out for it: in a 3.9 GB distro on a machine that reserves 6 GB, 3 GB of them counted as nothing and
  the queue would have booked its whole budget beside them. Larger VMs are unchanged. Design §7 A7, model
  `tests/Statewalk/models/small-vm-reserve.kdl`.

## [0.28.8] - 2026-12-22

### Added

- **One account of a machine's memory and cores for Windows and its WSL VM.** `scheduler { machine-memory "off|observe|on" }`; `observe`, the
  default where a `physical-host` names a peer, decides nothing and records where it would. A Windows job booked in WSL (`on=peer`) was judged by the
  VM's memory: on build4 (32 GB, a 4 GB VM) one 2.8 GB job kept a second one waiting beside 20 GB free. With `on` it is judged by Windows' memory
  alone: the machine less the user's reserve, the VM, and what both sides have admitted, a run past its booking at what it holds plus its growth. What is
  free now decides last. Both sides admit under one lock, so two passes cannot take the same room, and later work on either side leaves
  the room an earlier waiter waits for. Cores are one sum too. With no fresh Windows figure such work waits and says so. `machine-memory-vm
  "size|use"` counts the VM at its configured size (default) or by its bookings and use. `tman queue --json` shows the account as
  `machine`. Design §7 A7, model `tests/Statewalk/models/machine-memory.kdl`.

## [0.28.7] - 2026-12-22

### Fixed

- **A run that has done nothing for two hours no longer keeps its cores booked.** The rule holds have had since 0.27 now covers every run, `--service` or
  not: under 2% of a core in every sample for two hours, and it is charged its memory, its slots and what it uses now, until a sample shows CPU
  again. On the hub an idle web server held one of the `default` queue's two cores for 69 hours, in which it used 25 CPU-seconds, while four runs waited
  (2026-12-22). The sweep samples the runs, so one started by an older tman is covered too. `tman queue` says which runs are idle, and
  `idleSince` in `--json` now covers runs. A server that already ran when tman was upgraded needs no two more hours where its past is measured: the
  kernel's CPU count for its scope and its own tman's readings must both show it did nothing (Linux, a run with its own scope). An idle run's cores go
  only to runs that end: a hold or a service started on them would leave the queue over its budget for good once the run works again. Linux only, since
  only there does the host's measured load charge what a run started outside its own process tree. Model: `tests/Statewalk/models/hold-idle.kdl`.
- **A starving run no longer waits for an idle run to end.** Past the starvation bound a run starts beside holds and services, one at a time past the
  budget, but it waited for every other admitted run, a server started without `--service` included. On the hub that server's core alone was not
  enough: eleven small holds and services booked the other one, so four one-core runs would have waited on. A starving run still waits when it needs the idle run's memory or slot, and a starving hold or service
  always does. An idle server that books a slot of this queue with `--also-queue` counts the same. Such a hold or service keeps no place in line meanwhile, so what fits starts past it. Model:
  `tests/Statewalk/models/starving-beside-idle-run.kdl`.
- **A starving run that fits the measured room starts on it, as one that is not starving does.** Past the bound only the bookings were asked.
- **An idle server's end, days away, is no longer a start time.** `predictedStartAt` and `expectedStartAt` gave a waiting run of `true` a start on
  25 December, and a run that ended sooner could pass a starving one by the same estimate. Both now leave out an idle run that is not waited for.
- **A reading from the future is not trusted.** After the clock was set back, samples and sweep marks kept their old times, so a server could stay idle and
  unsampled until the clock had caught up. One more than a minute ahead is now taken again.
- **Idle means under 2% of a core, as written.** A sample's cores were rounded to a tenth before they were compared, so a hold whose work used up to 5%
  counted as idle and lost its cores.
- **A long gap between two samples hides no work.** CPU used in it was averaged over the whole gap, so a minute of work in five hours read as idle. It now
  counts as if it had been used in ten minutes, as long as a sample is good for.
- **A waiting run and `tman watch` take the samples too.** Only tman commands did, so on a machine where nobody ran one, a waiter could sit beside idle work.
- **One hold that cannot be read, or whose reading cannot be stored, no longer costs others theirs.** Such holds came first in every sweep and could fill all
  its eight places; a failed write ended the sweep. A side file that cannot be read for a moment no longer starts its record again, and one left half
  written is removed.

## [0.28.6] - 2026-12-22

### Fixed

- **A Windows run started by a scheduled task nests under its hold in WSL again.** Windows refuses `\\wsl.localhost` to a task that runs
  whether or not its user is logged on, so tman could not read the hold that `peer:<id>` names, however often it asked, and the run booked
  its room a second time beside that hold (bt-e2e on build4, 2026-12-22). When the share gives no answer, tman now reads the record inside
  the distro the peer's path names, with `wsl.exe`: only while that distro is running, so it is never started for this, in no window, within
  3 seconds and 1 MB. When that gives no answer either, the run books as its own, and says why on stderr and in its record (`notNested`).

## [0.28.5] - 2026-12-22

### Fixed

- **A step inside a run that joined no queue joins none either, as before 0.28.4.** 0.28.4 queued it for itself where the outer run had
  no memory scope, which is every run on Windows. bt-e2e's run there joins no queue, because its room is reserved by a hold on the
  other surface, and its own frontend and backend waited behind that room until the run gave up (2026-12-22). `--no-queue` on the step
  would have avoided the wait, so queueing it protected nothing. The step keeps its own limits and the machine's run-ceiling, which it
  skipped before 0.28.4. A made-up or ended parent's id still nests nothing. Model: `tests/Statewalk/models/nesting.kdl`.
- **On Windows, a tman that is not elevated no longer takes an elevated run for dead.** Windows refuses to open such a process, and tman
  read the refusal as "someone else's process": any sweep (`tman ls` is one) marked the live run "child exit status unknown", and a waiting
  one "runner died while queued", which lost its place in line. The process is told by its creation time in the system's process table,
  which needs no handle. `tman kill` and `--replace` of an elevated run from a shell that is not leave the ending to the run's own tman, and say so.
- **A physical-host peer that does not answer is asked again** (3 times, a second apart) before a step naming `peer:<id>` books as its own,
  or stops with `parent-released`. A step of a run here that joined no queue, and named its reservation on the peer, never waits for that answer to skip the queue. Why a run that named a parent is not nested is kept in its record (`notNested` in `--json`).

## [0.28.4] - 2026-12-22

### Changed

- `TMAN_RUN_ID` nests a run only under a live parent that books cost. A slots-only hold's work (an agent hold: a slot, no
  cores or memory) books its own cores and memory under the run-ceiling, skipping only the hold's slot, and its record's
  `outerId` names the hold. A parent still queued, or an id no live record has, nests nothing: the run books as its own and
  says `parent-not-admitted` or `unknown-parent`. A parent with no queue nests its children only from inside its own memory
  scope, which holds the whole tree to its ceiling; with no scope (no limit, no systemd user session, Windows) its children
  book as their own (`parent-unbounded`), and wait for no `max-parallel` slot, which that parent may be holding. `peer:<id>` names a record of the physical-host peer surface (a Windows CI step under
  its job's hold in WSL): it is read from the peer's store and judged the same way, and a peer that cannot be asked nests
  nothing. Before, any value nested, a made-up one included, and skipped every
  queue, booking and the ceiling. A CI hook or agent that exported a name of its own (dev-setup's `ci-<runner>`) must
  export its hold's real id first. A slots-only hold's work that needs a slot its hold lacks is refused at once
  (`nested-needs-slot`), as a nested run is. A run that books as its own under a live parent never books again a
  slot the parent's tree holds (its main queue or an also-queue), and the tree is walked through `parentId` and
  `outerId`, so a nested run of a hold's work is refused a slot while the hold keeps another. A parent the arbiter has
  admitted but whose runner has not saved it `Running` yet is admitted. A memory scope counts only when
  `/proc/self/cgroup` shows this process in it: `TMAN_MEM_SCOPE` alone no longer nests, and only the memory hierarchy is read
  (the unified `0::` line or a v1 `memory` line, never `name=systemd`); a run that books as its own drops the variable, so it
  keeps its own `limit-mem` and the run-ceiling's. A peer record of a schema this tman does not read is named in the
  `unknown-parent` note. The walk reads each hop where its id lives, so a run under a peer-nested step nests too. A hold that
  `TMAN_RUN_ID` names decides over work labels that match another hold. An unqueued parent marks itself starting before its
  record exists (`runs/<id>.starting`), and its child waits for the record rather than book beside it; past 60 s it stops
  with `parent-unsaved` (exit 75), unless the mark's runner has died, whose mark the sweep removes. `tman release` refuses
  an admitted hold while runs nested under it, or its work, still run, start (a starting mark naming it), or run on the
  physical-host peer, and while that peer's store does not answer; a run about to nest under a hold being released stops
  with `parent-released` (exit 75), a run under `peer:<hold>` looking in the peer's store. Both marks are written whole and
  name their writer, so a release killed mid-scan stops no run on its own surface; across the physical-host peer, where its
  writer cannot be asked, its mark stops runs for up to 60 s from its write. Each release writes a mark of its own, so the
  sweep that removes a dead releaser's mark never removes a later release's. A peer store with no `runs/` directory has no work. `tman
  release --force` releases anyway and names the work it leaves unbooked. A memory
  scope is matched by its whole path, not its last segment. A tree deeper than the walk's 16 records refuses a slot wait
  rather than guess what the rest holds, and the walk's short waits for ended ancestors end together.

### Fixed

- A hold no longer passes a starving or exclusive run while it holds that run back. A hold kept no place behind any run past the starvation
  bound, nor behind an exclusive one, on the grounds that such a run starts beside holds whatever they book; but it starts only into a
  queue under its budget, and holds admitted on the measured room past the budget held it back without end: on beagle-ab (2026-12-21) a
  4-core build run waited 52 minutes, past the bound from its fifth, while later CI holds were admitted at once. A hold now keeps no place
  behind such a run only while it leaves the bookings within the budget (`Admission.StartsBesideHolds`); otherwise it is judged like any
  later run, and past `backfill-until` passes only by ending first or fitting beside it. Two waits that could never end are excluded: a
  waiter nothing will ever let start keeps no place against a later hold, and a hold taken by an admitted run's own work (`withinRun`,
  from `TMAN_RUN_ID`, which a CI job's later steps carry) keeps no place in line at all, since that run may be what the waiter waits for;
  only when that run is admitted or running here, or is the peer's (`peer:<id>`): a `TMAN_RUN_ID` that names no admitted run (a stale
  environment) keeps its place like any hold. The same holds in the other queues of a joint (`--also-queue`) hold.
  Why this cannot deadlock: docs/design/scheduling.md §8. Model: `tests/Statewalk/models/starving-beside-holds.kdl`, whose holds now end
  only once their work has run, so a rule that would close a cycle fails its deadlock check.
- A waiting hold is no longer passed without end by later holds. A waiting hold drains nothing for finite runs, since its admitted
  peers' owners may queue theirs behind it; but a later hold passed it too whenever the projection could not say it would still run
  when the waiting one could start, and with no wall prediction, or beside admitted holds nobody predicts, that was always: on
  beagle-ab (2026-12-21) a 4-core, 8 GB CI hold waited 45 minutes and was given back `no-room` while later holds were admitted at once.
  Past `backfill-until` a waiting hold now drains for later holds, as any waiter does: one passes it only by ending first or by fitting
  beside its projected start. It keeps no place where nothing can start it (its room kept by holds no history ends or by outside
  load, or larger than the budget while the peer is busy), and a hold an admitted run's work took keeps none in line. Model:
  `tests/Statewalk/models/hold-starvation-bound.kdl`.
- A CI job's hold on the other surface (`on=peer`) is predicted its job's wall time, so a short one can pass a waiting hold safely and a
  waiter behind it has a projected start. Its use is measured on the peer, so only its wall time is filed, under a key of its own
  (`bucket|ci:<job>|<class>|peer`), once per hold, and only for a hold that was released (one whose owner died or that was killed did not
  last its job). Its prediction says so: `wallOnly: true` with `cores` and `memMb` null in `--json`, and its wall time in
  `tman queue`, which showed "predicted 0 cores, 0 B"; before, it was never predicted at all.

## [0.28.3] - 2026-12-22

### Added

- **A memory ceiling for a class of runs: `class "ci" { match-label "kind" "ci"; mem-ceiling "24g" }`.** A CI runner's jobs run in a
  systemd slice with a `MemoryMax` of its own, while their holds were admitted against the whole host: tman could admit more CI holds
  than the slice can hold (build3: booked CI-hold memory p50 6.0 GB, p90 10.5 GB, p99 21 GB, max 27.8 GB; 91 of 3,767 holds over
  16 GB). A run or hold whose labels match every `match-label` pair is a member, and no member is admitted that would take what the
  class's members are charged (each its booking or its measured use, the larger, cut to the ceiling) past `mem-ceiling`, work a
  member books excepted: a member that would waits, even when the host has room, saying which class and ceiling (its stderr, `waitingOn` in `tman queue --json`, `waitingForClass`
  in `tman list --json`, a line under `tman list`). Non-members are unaffected, and a member its class holds is ahead of nobody outside
  it, joint (`--also-queue`) members included: it neither drains the queue nor holds its reservation. Inside the class, a member that
  has waited past `backfill-until` keeps its room against later members in every queue. Work a member books (a nested run at any depth, or a CI job's own `tman run`
  inheriting its hold's labels) is never held by the class, and is charged with its booker: a run's tree at the larger of its own
  measure and what its nested runs are charged, and a hold at the larger of its booking and what its work takes. A hold is never booked, retries of one job included. A
  member's end wakes every queue, and only a pass with a member in its line takes the class lock. `tman queue --json` reports
  `classes: [{name, ceilingMb, heldMb, waiting, source}]`, and `tman queue` a line per class. Models: `class-ceiling.kdl`,
  `class-ceiling-passes.kdl`, `class-ceiling-charge.kdl`, `class-ceiling-tree.kdl`, `class-ceiling-children.kdl` and `class-ceiling-config.kdl` under `tests/Statewalk/models/`, each with
  unprotected variants that must fail (docs/design/scheduling.md §6.1).
- **Drop-in config files: `~/.tman/tman.d/*.kdl`** are read after `tman.kdl`, in file-name order, so a tool can own its part of the
  machine's config (the CI hooks' `class "ci"`). A declaration made in two files is applied from neither, except a limit (`class`,
  `user-reserve`, `run-ceiling`), which binds at its strictest. Either way it is a config error naming both, on stderr, on `tman queue` and in `tman queue --json`'s `configErrors`; everything else in the files still applies.
- **`size.learned=1` on a CI hold: its caller learned its size.** Such a hold is taken at its booking, not at its job's p90 history,
  so two learners do not stack; its job's durations still project its end, and its use is still recorded in the job's history. It is
  not passed down through `TMAN_LABELS`: the runs a job starts are booked by their own history.

### Fixed

- **max-cpu never culls unless asked to.** max-cpu is a limit the kernel holds; where no quota can be set (macOS, no user manager, no
  delegated cpu controller, or a run nested in a tman run's memory scope, which it may not leave and in which a scope cannot be made)
  0.28.2 fell back to culling a tree that stayed above it. On beagle-ab2 (2026-12-22) a `.tman.kdl` alias with `defaults { max-cpu 98 }`,
  nested in fleet-run's scope, was culled at exit 126 for using the cores it had, at least 12 runs in an evening. Now tman says once
  that the limit cannot be held here and the run goes on (`CpuHold.Unheld`); only `--max-cpu-action kill` culls.
- **A nested run ended by a limit tells its outer run why.** A cull (126), max-time (124) or stall (125) in a nested tman run reached
  its outer run only as the exit, which its outcome read as `tool-missing`. The nested run now writes its cause (`limit-cpu`,
  `limit-mem`, `limit-max-time`, `limit-stall`, `limit-culled`) to the exit hint file its outer run gave it, and the outer run's
  outcome is `infra-failed` with that cause, on the matching exit only. Only the outer run's own hint file in this store is written.
  The word names the nested run (`limit-cpu-<id>`), and the outer run takes it only from a run nested in it that ended by that cause
  within 10s of its own end, so a stale one (a tolerated limit, then an unrelated exit 125) cannot turn a real failure into an infra
  fault. An outer run ended that way passes the cause on, so three deep the top run names it too. Model: `tests/Statewalk/models/max-cpu-hold.kdl`; new outcome vectors in `outcome-vectors.json`.

## [0.28.2] - 2026-12-22

### Added

- CPU-capped admission: a run whose memory fits, but which waits only on cores, starts at the cores that are free, held to them by a
  CPU quota (the scope, cgroup or Job Object that holds `max-cpu`), its memory booked in full. Never under half its predicted cores and at least one; judged by
  the same rule as any run of that size, so the line, a reservation, `backfill-until` and a starving waiter hold it as before, and a
  draining waiter ahead is passed only when its start is kept or the capped run ends first on its stretched duration. Every projected
  end (a reservation's ETA, backfill, `predictedEndAt`, `expectedStartAt`, the measured memory curve) stretches a capped run by the work's uncapped CPU
  curve, now recorded per tenth of each run's life (the record's `CpuCurve`, the history's `cpuCurve`): the mean of max(1, cores ÷ grant). Without a curve the stretch is the
  p90 peak ÷ grant. A capped run that holds a slot a waiter wants, or any while a waiter drains the queue, is raised toward its
  prediction from freed cores before anything new is admitted, and its runner widens the quota; a grant never goes down. The record
  carries `cappedFromCores` and `cappedAtCores`; `measured.jsonl` logs `capped` and `uncapped`; `tman queue --json`'s probe carries
  `cappedAdmitsAtCores`. Unset, `scheduler { cpu-capped }` is `on` where measured admission is on and `observe` elsewhere (`observe` logs
  `would-cap`); `"off"` turns it off. Design: docs/design/scheduling.md §5 I5, §7 A4, §17. Never on macOS, nor for holds, exclusive runs, services,
  joint or light runs. On one runner a filtered test run predicted at 5.3 cores re-queued 73 times behind bookings while 2.7 cores and
  7.9 GB stood idle. Replayed over two runners' records of 2026-12-20 (bookings only): on the one the replay reproduces (31 cores), 45
  runs started capped, waits fell from 138 to 121 hours, the small runs' p90 from 107 s to 91 s, the big runs' from 504 s to 482 s, CI's
  6.9 to 6.3 hours; the capped runs took 0.03 hours longer in all. With measured admission on, the measured room already admitted all but
  4 of them. On the other (9.4 cores), which the replay does not reproduce (its simulated waits are ten times the recorded), waits fell
  from 2257 to 1696 hours and CI's from 380 to 350.

### Changed

- **A nested run is refused a slot its parent lacks when the parent holds a slot itself** (`nested-needs-slot`, exit 77). It used to book
  the slot and wait for it while the parent kept its own: two parents holding slots A and B, each with a nested run waiting for the
  other's, would wait for ever. A parent holding no slot (a plain booking, a CI job's hold) still lets its nested run book and wait for
  one, which is safe because slot holders wait for nothing (docs/design/scheduling.md §8, D5; gap 10; model `nested-slot.kdl`).

- **The PyPI package is `tman-runner`.** The name `tman` on PyPI belongs to another project, so no release could publish there.
  Install with `uv tool install tman-runner` or `pipx install tman-runner`; the command is still `tman`. npm and the PowerShell
  Gallery keep their names.

- **A run nothing predicts is charged what it has shown, after 5 minutes.** Measured admission charged such a run its booking less its
  use as memory still to come for its whole life: on build3 (2026-12-21) two runs booked 3 GB each, used 200 MB, and held 5 GB of the
  room while 22 runs waited. Once it has run `young-charge-after` (5m) it is charged `young-charge-k` (2.5) times the most it has
  needed so far, never more than its booking, never less than a minute of its growth; a nested run, and a run with no sampler, keep
  their booking. Fitted from both runners' recorded need curves: of the runs still going at 5 minutes, 0.9% and 0% outgrew 2.5 times
  what they had needed by then. While measured admission is not off, each such run logs a `young-charge` line to `measured.jsonl` at
  its end, with `outgrown`, so the miss rate is measured live; records carry `memNeedAtChargeMb`. `young-charge "off"` restores the
  booking charge, `"observe"` logs only. docs/design/scheduling.md §13 E5a.

### Fixed

- **The test suite runs as no outer tman's run.** A suite started under fleet-run or `tman test` inherited that run's `TMAN_LABELS`,
  and every run a test started carried them. fleet-run gives a job `prio=1`, which moves a run five minutes up the line, so
  `NamedQueueRunTests.AFreeAdmission_GoesToTheEarliestWaiter_NotToTheRunThatAskedFirst` saw its run ahead of a waiter it had placed
  one minute earlier, and failed in every such full run on build3 while hosted CI, which starts the suite as no run, passed. The
  suite's module initializer now clears what an outer run hands down (`TMAN_RUN_ID`, `TMAN_WRAPPER_RUN`, `TMAN_LABELS`,
  `TMAN_EXIT_HINT_FILE`, `CLAUDE_CODE_SESSION_ID`), as it already cleared the memory scope; tman itself is unchanged.

## [0.28.1] - 2026-12-21

### Fixed

- **A filtered run learns from its own command's runs filed before 0.28.** 0.28's focus rule kept a filtered run's prediction to runs
  known to filter, and every run filed before 0.28 has no focus, so a filtered run of a known command started over: beagle-term's 16
  `tman testf` runs on beagle-ab (peak 3.3 GB, ~5.6 cores busy, since testf builds before it filters) stopped counting, and the next
  booked fleet-run's 1 core and 1G. Of its own key, shape or work, a filtered run with fewer than 3 known-filtered runs now also learns
  from runs of unknown focus. The stem and the pool stay strict, so a one-file pytest still gets no repository-wide floor.
- **A `tman run` stopped with SIGTERM or SIGHUP ends its own record.** fleet-run's lifeline ends a queued run with SIGTERM when its
  caller goes, agents' tools kill tman the same way, and a closed terminal sends SIGHUP. tman answered only SIGINT, so it died with
  the record open and the next sweep wrote "runner died while queued", a run the fleet lost (146 fleet-run and 182 direct runs on the
  hub in three days), or reaped a running run's child as an orphan. Now a queued run ends `cancelled while queued: terminated` (SIGHUP:
  `its terminal closed`) and a running one has its child's tree killed and records `terminated`; both are the owner's cancel
  (`outcome` cancelled, `cancelledBy` owner), and tman exits 130 as for Ctrl+C. SIGKILL and crashes still read "runner died".

### Added

- **`tman release --cpu-seconds S --peak-mem M`: a hold's owner reports what its work used.** A hold books for work tman does not
  run, and the owner tman samples may not be that work: a Windows CI job held from WSL runs on Windows, and on beagle-ab 284 such
  holds recorded 0.5 CPU-hours between them, so used-against-booked figures read high. The figures become the hold's `cpuSeconds` and
  `peakMemMb`, marked `usageReported`, in the write that ends it; one admitted hold at a time, bounded.

### Changed

- **A lapsed reservation drains as any waiter of its age does.** A reserver whose reservation lapsed (30 min) drained nothing, ever, past
  `backfill-until` (15 min) too, so a big run that asked for priority ended below a plain waiter of the same age. It no longer holds the
  queue, and past `backfill-until` it drains as any waiter does (docs/design/scheduling.md §3, S1; gap 8).
- **`tman predict --errors --projection` says how far the projections backfill relied on were off.** A run admitted past a
  draining waiter now records which waiter, by which rule and the end it was projected to reach (`passed` in its record); the
  waiter records the start it was projected to have when it was first passed (`projectedStartUtc`). Once both have run, the
  report gives how late each was. The cutoff's slip budget is set from these figures (`docs/design/scheduling.md` §13 E4).

## [0.28.0] - 2026-12-21

### Fixed

- **Measured admission leaves the user's reserve out of the room, as the bookings do.** A queue's budget already leaves the reserve
  out (`user-reserve`), but the measured room charged everything the host used, the user's own work included, against that budget:
  on the hub (8 cores, 6 reserved, a default queue of 2) the agents' 2.9 busy cores read as the queue's, and the room was -1.5 cores
  free while the queue's runs used 0.6. On a runner it understated free memory by up to the reserve (2 GB on build3, 8 GB on
  beagle-ab). The host load the reserve covers (unattributed load up to the reserve, as `Capacity.BeyondReserve` reckons it) is now left
  out of `inUseMb` and `busyCores`; `tman queue --json` and `measured.jsonl` carry it as `reserveMb` and `reserveCores`.

### Added

- **The caller declares what an end means, and the outcome believes it.** A run labelled `queue-timeout=retry` is one its caller
  books again if it times out waiting: that timeout is `cancelled` / `retrying` by `relocated`, not a `queue-timeout` fault. A program
  may write `busy` to the file `$TMAN_EXIT_HINT_FILE` names before an exit 75: the run is `cancelled` / `busy` by its owner, not
  `tempfail`, and its record carries `exitHint`. A hold released with a reason starting `no-room:` is `infra-failed` / `no-room`, not
  `passed`. Three days of fleet stats counted ~640 faults that were neither: the CI hook's retried 5-minute hold attempts and five's
  busy exits. Nothing is read from timing. Model `outcome-declared.kdl`, with an unprotected variant that reads timing and fails.
- **`measured.jsonl` records how busy the cores were.** Its lines carry `busyCores`, `toComeCores` and `budgetCores` beside the memory
  figures, and a queue with waiters logs a `sample` line once a minute. The fleet replay could not tell how busy beagle-ab's cores were
  while its runs waited (nothing is logged between admissions), and played its waits at 38 h against 65 h recorded.

### Changed

- The change factor (a change's test projects over the history's median) scales nothing: no longer a prediction's cores or duration. A
  run's mean cores is CPU-seconds over wall time, and more test projects make a run longer, not wider: one runner booked a test gate 4.7
  cores at 4 test projects and 7.1 at 6 for a 3.5-core p90 mean, its test phase measured at 0.77. Replayed over two runners' 10038
  runs, the 566 with a factor other than 1 went from a p90 of 1.78 to 1.14 used over booked cores, and their duration was predicted
  better without it (median |ln(used / predicted)| 1.16 → 0.94). The factor is still reported (`predicted.factor`). A docs-only change
  keeps its time factor. In the admission replay (`--rules …,cores,time`) the runs it touched booked 21% and 16% fewer core-hours on the
  two runners; with measured admission on, waits were unchanged on one (99 hours) and fell from 1685 to 1530 hours on the other. On
  bookings alone one runner's waits rose from 138 to 164 hours, all of it from the duration half (backfill and reservations
  projecting ends from the runs' own p90 rather than the scaled one): cores alone left them at 138.

- **`sizes "on"` books past use plus 25% at once.** A command with 5 memory-clean runs books their highest need × 1.25, never
  more than was asked. It took up to seven steps of 5 runs each before, down to × 1.15 plus a file-cache allowance. A run within 5%
  of its size still gives the cut back, now until 5 clean runs at the asked figure have shown the need, not for 7 days.

- `tman queue --json` says when a run would start here: `expectedStartAt` on `probe` (the size asked about) and on each waiter, so that a
  scheduler over several machines can send a run where it ends first.

- **A run that filters its tests is predicted from runs that did.** `dotnet test --filter X` and the full suite are one command and one
  shape, and a prediction pooled them: a focused run that peaked at 674 MB was predicted 5.2 GB, the p90 of the repository's full suites.
  A filtered run (label `size.focus=filtered`, else a test filter on its command line) now learns only from filtered runs, any other run
  only from runs not known to be filtered. History entries keep `focused`.

- A nested run (one started inside a tman run, or the work of a hold) that asks for more cores or memory than its parent holds is told so as
  it starts. It books nothing of its own and runs within its parent's booking, so it got less than it asked without a word.

- **A command new to a machine is predicted from its likeliest relatives first.** With too few runs of its own, a run fell from its shape
  to every run of the same program in its repository: `go vet ./internal/mocks` was booked from the pool of all go commands. It now takes
  the repository's runs of the same program and first word (`go vet`, `dotnet test`) when there are 3, before the whole pool (source `stem`).
  Replayed on build3 and beagle-ab, the 129 runs it serves were booked 33 GB-h for 23 used, against 37 before.

- **A run with no history no longer makes the line's start unprojectable.** A waiter whose start could not be projected was passed by
  nobody, and an admitted run with no history, or past its p90, made any start unprojectable: on build3, 20 runs waited behind a 10 GB
  run with 28 cores idle because a 4 GB run of no history stood in its way. Such a run is now expected to take its age again, at least
  2 minutes, and a CI job's hold to last as long as that job has (its p90, now kept with the job's memory). Other holds and services still
  never end. The queue report's `expectedStartAt` follows the same rule. Replayed over the last week, it cut the longest big-job wait in
  every case (by up to a third) at the cost, under 1.5x load, of up to 14% more CI wait.

- **Times on the wire are relative too.** `tman queue --json` carries `now` (this machine's clock) and, beside each absolute time
  (`expectedStartAt`, `predictedStartAt`, `predictedEndAt`), its seconds from now (`expectedStartInSeconds`, ...). A placer comparing two
  runners compared two clocks; it now compares seconds (docs/design/scheduling.md §11, N5; gap 15).

## [0.27.0] - 2026-12-20

### Changed

- A run past `backfill-until` no longer holds back a later run that fits beside it. Such a run passes when the waiter is projected, by the
  bookings and by the measured room alike, to start no later with it running for ever, beside the runs that passed before it; before, only a run that would end first passed. On one runner
  28 runs waited behind one of 7.9 GB with 4.8 GB free.
- The change factor (a change's test projects over the history's median) no longer scales a prediction's memory, only its duration and
  cores. Over 196 recorded runs with a factor above 1 it booked 55 GB-hours for work that peaked at 25.
- Measured admission expects a CI job's hold to use what that job's past holds used (p90 × 1.25, on any runner, after 3 of them), not its
  whole booking, and nothing more from a hold whose memory has not risen for an hour. No booking changes.
- A command with no prediction (under 3 runs of it, and no pool) but 2 runs of its own books its memory from them: their highest peak
  × 1.25 (source `few`), no longer the queue's default. Its cores are booked as before, and `predicted.cores` is 0. Replayed over
  two runners' histories (2026-12-07 to 20, 70 such runs): 172G booked instead of 210G, and 7 runs outgrew it instead of 9. With one
  past run the default stays: 15% of the next runs would have been booked under what they need, against 7%.
- A hold whose work has used no CPU for two hours is charged no cores, only its memory, until it uses CPU again; `tman queue --json`
  says since when (`idleSince`). Work tman cannot see (`on=peer`, no owner pid, no fresh sample) keeps its whole booking.
- Measured admission no longer expects a container's hold (`kind=container`) to grow to its whole booking for its first 10 minutes. Such a
  hold is made anew at each restart of the container, from what the container has used for days: on one runner, containers that used
  1.6 GB kept up to 5 GB more from the runs that waited.

## [0.26.1] - 2026-12-20

### Fixed

- `tman start-now` on an `--exclusive` run no longer starts it beside the runs already admitted. It passes the line, and still waits for them to end, as an exclusive run does.
- Runs that end at the same moment on a machine without a `history.key` agree on one (0.26.0). Each could make its own, and the lines filed under the one that lost matched nothing afterwards.

## [0.26.0] - 2026-12-20

### Added

- A run without size labels (keyed by its bucket) with too few runs of its own is predicted from its repository's runs of the
  same command and argument shape under any run name or clone (source `work`), then from the repository's runs of the same
  program (`pooled`). The repository is read from the scope directory's git files (origin URL, a borrowed object store's
  origin, or the git directory), and each history line now keeps its argument shape (`argShape`: the program, and a
  hash of the rest under a key made on the machine, `history.key`, so no argument text is filed) and, for a bucket key, its
  repository (`repo`). worktrack's hardset arms, each with its own run name and clone, never reached 3 runs of a key and booked
  the queue default (1 core, 1G) while using up to 6.8 cores. Replayed over four runners' histories (5,259 runs, 2026-12-17 to
  20), 1,076 runs that had no prediction get one (memory used/predicted p50 0.43, p90 0.87, 2.4% outgrew it).
- `tman-replay predict` (tests/Tman.Replay): replays machines' histories through the prediction, each run predicted from the runs
  that ended before it started, and reports use over prediction for memory, duration and cores.

## [0.25.1] - 2026-12-20

### Fixed

- No run starts beside an admitted exclusive run by `tman start-now` or by the light lane (0.25.0): both pass the line, and neither asked whether an exclusive run held the queue.
- A light run keeps the lane's booking and its mark once it starts. It went back to the size it asked for (1 core, 1 GB by default), and the lane's limit of 4 at once counted none of the runs already started.
- A run of a program the light lane names waits for no `max-parallel` slot. Two notices waiting in line held both slots of their bucket, so a third could not reach the queue and would have been dropped at the queue timeout (5 minutes).
- `tman start-now` with measured admission observing is judged on the room the machine really has. Waiters only logged as `would-start` took from that room, so a run asked to start now could wait for room nothing used.

## [0.25.0] - 2026-12-20

### Added

- The light lane: tiny control work starts at the next pass, past the line and the bookings, at most 4 at once per queue, booked at no more than 0.25 cores and 256 MB. A run is light when the machine config names its program (`scheduler { light "beaglectl" }`) or its own history (3+ runs of its key) peaked at 256 MB or less, averaged 0.25 cores or less and took 30 s or less at the p90. The pressure watcher and the memory floor still hold it; holds, exclusive, reserving, slot-taking and joint runs never take it. Logged as `light` in `measured.jsonl`; the record carries `onLightLane`. A BeagleTerm notice posted from a timer had waited minutes in the hub's queue behind builds.

## [0.24.1] - 2026-12-20

### Added

- `tman queue --json`: `predictedStartAt` (when the admitted runs' predicted ends free room for a waiter and every waiter ahead of it) and `predictedWallSeconds` on each waiter, for ETAs.

### Fixed

- Measured admission counts the cores a hold may still use (it counted none: on beagle-ab five quiet holds booked 15 cores, and
  measured admission started work into a load of 32 on 12 cores), and charges work booked here that runs on the peer surface
  (`on=peer`) its whole booking instead of nothing. Found by the fleet's first Opus state review.

## [0.24.0] - 2026-12-19

### Added

- Measured admission (`scheduler { measured "observe" | "on"; measured-margin 0.1 }`): a waiter the bookings keep waiting is
  judged by the memory and cores the machine really has free, less what admitted work may still add (its history's memory
  curve) and a margin, guarded by the pressure watcher and the memory floor. Observe logs what it would have started to
  `measured.jsonl`; `tman queue` reports the measured room. `~/.tman/tuning.json` lets a tuner set the margin within bounds.
- Each run records its memory curve (the most needed in each tenth of its life); predictions carry the rest-of-run peak.
- History entries keep the booking and the prediction they ran under; `tman predict --errors` reports the prediction error.
- `tman queue --json`: `predictedEndAt` on admitted runs, `measuredSince` on waiters.

## [0.23.0] - 2026-12-17

### Added

- **`sizes-kinds` in the `scheduler` block: `sizes "on"` for named kinds only.** `scheduler { sizes "on"; sizes-kinds "test"
  "build" "lint" }` books the learned size for runs whose `kind` label is named and leaves every other run booked at what it
  asked (still observed). `sizes` had one switch for the whole machine, so it could not be turned on where the history is
  clean (build3, 2026-12-14..17: `test`, `build` and `lint` never needed more than their size; `e2e` and unlabelled runs
  did) and kept observing elsewhere. A kind label is plain lower-case; anything else is refused.
- **`outcome`, `outcomeCause`, `cancelledBy`: what a finished run's end means for the fleet.** A failing test, a lint
  finding or a build error in the code is the work's verdict, delivered — a success for the machine that ran it — and a
  reader that counted every nonzero exit as a failure could not tell those from the fleet's own faults. `outcome` is
  `passed`, `failed-verdict`, `infra-failed` (queue timeout, a cap, a lost run, a tool missing, 75 `EX_TEMPFAIL`, 137, testwalk's
  unreadable/usage/missing/host-busy), `cancelled` (`cancelledBy` `owner`, `system` or `relocated`) or `unknown`, null while
  the run is live; testwalk's exit codes are read when the run's program is testwalk. In `tman list --json`, the record file
  and `tman status` (JSON and text). One pure rule (`RunOutcome.Classify`) over fields tman already reported, with its
  contract in `tests/Tman.Tests/outcome-vectors.json`, which BeagleTerm's fleet stats and dev-setup's fleet-run share for
  records an older tman wrote. Additive under `"schema": 1`; nothing about how a run ends or exits changes.
- **`endReason` `cancelled`: a run that ended while still queued, before anything was started for it.** A waiter withdrawn by
  `tman kill` or `--replace` (fleet-run moving it), interrupted, or whose caller or runner died while it waited ("runner died
  while queued") used to end `killed`, and a reader counting failures counted it as one. Nothing ran, so nothing failed. The
  exit status is unchanged (75 for a kill request, 130 otherwise), `killRequested` still says a kill request ended it, and a
  queue-timeout stays `queue-timeout`. Additive under `"schema": 1`; `tman watch` reports it as `killed`, as before.
- **`TMAN_WRAPPER_RUN` / `wrapperId`: a wrapper's un-nested inner run names the wrapper.** A wrapper that starts its work with
  `env -u TMAN_RUN_ID` (so it queues for its own booking) left two unlinked records of one piece of work, counted twice by
  anything that counts runs. `env -u TMAN_RUN_ID TMAN_WRAPPER_RUN="$TMAN_RUN_ID" tman run ...` records the wrapper's id as
  the inner run's `wrapperId` (`tman list --json`, `tman status`). Read only when `TMAN_RUN_ID` is unset, removed from every
  run's child, and nothing about admission or booking changes.
- **A hold's record carries what its owner's tree used: peak memory, peak cores and CPU seconds.** A hold books a size for a process it
  did not start (a container's main process, a CI job's worker) and had no child to measure, so every hold's record said peak 0 and cpu 0
  and nothing that learns from records could see them. A hold with an owner pid (`--pid`, `--wait`) is now measured by sampling that
  process's tree: a foreground hold in its own loop, a detached one by the sweep every tman command makes (at most 8 holds a sweep, each at
  most every 10 s, the sweep at most every 5 s). A detached hold's figures are kept beside its record (`runs/hold-usage.<id>.use`), never
  written into it while it lasts, since its record belongs to whoever releases or transfers it; `ls --json` / `queue --json` report them,
  and the save that ends the hold takes them into its finished record. `currentCores` / `currentMemMb` stay empty: a hold is still charged
  what it booked.

### Changed

- **A prediction books memory at the p90 peak × 1.1, not the highest peak × 1.25.** One outlier run sized every run of
  its work after it, and the 1.25 headroom went on top: over 14 days the fleet booked 4.9× the core-hours its runs used,
  and build3 ran out of memory (0.4G free of 25.7G) with 14 cores idle, so short runs queued for minutes. Under 10 runs
  the p90 is still the highest peak. The latest run's peak is a floor under the p90, so a run that has just grown is never
  booked under what it last needed; a pooled prediction keeps this command's own peaks as its floor. The change factor,
  the cores (p90 of mean cores) and `--cores`/`--mem` as floors are unchanged. The reason reads `p90 peak … × 1.1`, or
  `latest run's peak … (over the p90 peak …)` when the floor holds.
- **`tman kill <id|name>` exits 3 when the run named matched no live run.** It printed "no matching live runs" and exited 0,
  so a script could not tell "killed" from "nothing to kill" — a typo'd id, or a run that had already ended, read as done.
  Exit 3 is the code `kill --queued` already gives when nothing was taken out of line; 1 still means part of a run's tree
  could not be killed, and wins when both happen. Every other target named is still killed. `kill all` matching nothing
  stays 0, since it names no run. **`--if-exists`** restores exit 0 for a caller to whom an already-ended run is success
  (withdrawing a waiter, a cleanup); it does not go with `--queued`, whose exit 3 is its answer.

### Fixed

- **A run's `CurrentCores` can no longer go negative.** A tree's CPU is the sum over the processes alive at a sample; when one ends between two samples its CPU leaves the sum and the difference is negative (a finished record said `-209.3` cores, and what a run needs is learned from these records). An interval where the sum fell now says nothing: the last reading stands. The run's `cpuSeconds` is summed interval by interval and a fall adds nothing, so it never goes backwards and the mean cores in the history (cpu over wall) cannot be pulled down by an exit.
- **A run already in line keeps the machine config it was judged by when the file stops parsing.** A rollout swaps the binary and the
  machine config while runs wait under the old binary, and a config written for a newer tman carries settings an older one cannot
  read: on build3 (2026-12-16) three waiters re-read the new file at admission and failed to start on `limits { mem-ceiling }`. A run
  that has joined a queue (or a hold waiting for one) now meets a machine config it cannot parse with the last one it parsed at that
  path, and says so once on stderr; it is never left to start-fail. A command that is not in line (`tman queue`, a `tman run` before
  it joins) still refuses the file, so a deploy's read-back still catches a bad config. This protects the rollouts after 0.23;
  waiters of an older tman are not changed by it.
- **`--max-cpu` no longer rounds a quota up by a whole percent because of float noise.** `--max-cpu` is a percentage of the machine,
  so a fifth of a core on a 12-CPU machine is `--max-cpu 1.666667`, read back as 0.20000004 cores, and the scope's `CPUQuota` came out
  21% and a delegated cgroup's `cpu.max` 20001 µs, not 20% and 20000. The rounding up that keeps a share from being cut below what was
  asked now ignores noise below a ten-thousandth of a percent (a tenth of a µs in `cpu.max`). Found by `ConfinementRunTests` on
  beagle-ab (12 CPUs), which failed there on every run, on main too; machines whose CPU count divides the share evenly never saw it.
- **`tman kill` (and every sweep) no longer fails on a process that exits while it is being identified (macOS, Windows).** A run's
  process that exited between the "has it exited" check and the read of its start time threw "the process has exited" out of
  `tman kill`; it is now gone, as the check a moment later would have said.
- **A record is changed by anyone but its own live runner only on the record as it is now (`Store.ChangeIfStill`).** Every
  sweep read the store first and judged each record after it, so it could save a stale copy over what the runner had just
  written: a run killed on request (75) came back "child exit status unknown" (130) on beagle-ab. `tman kill`'s fallback
  could write "killed" over a run that had just exited 0, and the arbiter could write an admission over a waiter's own end,
  booking a slot for a tman that had exited. Each of these now reads the record again under a store-wide record lock and
  never changes a finished one. `--replace` against a holder that had the name but no record yet now kills it once it shows up.

### Tests

- tman's tests run through testwalk (`./test`), with statewalk state models of a run, a hold, `--also-queue`, a singleton
  and a deadline (`./test --tier models`) and race models of several tman processes contending for one record or lock
  (`./test --tier races`), both run by CI (`models.yml`) against the Release build. The race models' pause points exist
  only in that build (`-p:TmanStatewalkSeams=true`); every published binary carries none.

## [0.22.1] - 2026-12-15

### Fixed

- The machine config is kept parsed by its content, not by its time and length, so an edit of the same length is always seen.
  (0.22.0 was tagged but never published: its Windows build failed on this.)

## [0.22.0] - 2026-12-16

### Added

- **`limits { mem-ceiling 0.6 }`: a share of the machine for the memory limit.** `mem-max` x booking can still be most of the machine for a
  large booking. With `mem-ceiling` the limit is `min(max(mem-max x booking, booking + mem-headroom), ceiling x the machine's memory)`, never under
  the booking + 2 GB. Off unless set.
- **`priority { kind "ci"; head-start "10m" }` in the machine config: a class of run goes ahead in the line.** A run labelled `kind=ci` is
  placed as if it had joined 10 minutes earlier (head-start, at most 2h). It is aging, not a lane: a run that waited longer than the head
  start is ahead of every newcomer of the class, so nothing is starved. Position, admission, the reservation and the queue report all
  order by it. Off unless set; an older tman keeps first come, first served.

## [0.21.0] - 2026-12-16

### Added

- **A run's memory ceiling is told to its child: `TMAN_MEM_LIMIT_MB`** (and `TMAN_MEM_BOOKED_MB` when the machine's `limits` set it). A wrapper
  that starts a scope of its own inside the run (a second `systemd-run --scope`) moves the work into a different cgroup, out from under
  the ceiling tman set; it can now hold the work to the same number without computing it a second time.

## [0.20.0] - 2026-12-15

### Added

- **`limits { }` in the machine config: every booked run is held to a multiple of its booking, whoever started it.** Off unless the
  config has the block. It applies to an admitted run with a booking: not a hold, not a service, not a nested run (it stays in its
  parent's scope), and not one that set its own `limit-mem`. `mode "record"` (the default) holds a run only to a far looser stop
  (`min(loose-ram x memory, max(loose-factor x booking, booking + loose-headroom))`, never under the proposed limit) and records, in
  the run's record, the limit enforcing would set and whether the run went past it (`limits` row of `tman show`). `mode "enforce"`
  holds it to `max(mem-max x booking, booking + mem-headroom)` and, with `cpu`, a CPU quota of that many times the booked cores. No soft
  `memory.high` by default: below the max it does not stop a run that cannot swap, it throttles it to a crawl while it keeps its booking
  (`mem-high` exists, off, and must sit within 10% of the max). A run the limit ends says what it used, booked and was held to, and counts as at least
  that much in History, so the next booking of the same work goes up by itself. Where the scope cannot be made the run goes on without
  the limit and says so. An older tman ignores the block with one line.

## [0.19.0] - 2026-12-15

### Added

- **`tman run --also-queue Q[=N]` and `tman hold --also-queue Q[=N]`: one run in several queues, all or none.** A run books slots in queues
  that count them besides its own, admitted in all of them in one step or waiting holding none, so a resource that is counted but is not
  cores or memory (a pool of databases, a card) no longer has to be taken by a lock a booked run holds while it waits. See the README,
  "One run in several queues". An older tman on the same store leaves such a run alone while it waits and counts its own queue's booking
  right once it is admitted.

## [0.18.4] - 2026-12-15

### Fixed

- **A run that outlasts its history no longer holds up every run that would fit.** A run may pass a larger one ahead of it unless it
  would delay it, judged by when the admitted runs are predicted to end. One past its usual duration was taken to end "any moment"
  for as long as it went on, so nothing was let through. Its long estimate (p90) is used next, and past that its end counts as
  unknown, as it does for a run with no history. A larger run still lets others past for 15 minutes at most (`backfill-until`).

## [0.18.3] - 2026-12-15

### Fixed

- **A run whose own hold already books it no longer books twice.** A supervisor can book a step with `tman hold` and then run the
  step's command, whose `tman run` does not carry the hold's run id (it has to queue for something the hold cannot wait on).
  That run queued for memory its own hold had taken, and neither could move. A run whose `task`, `step` and `run` labels are
  all non-empty and equal to those of a live, admitted hold in the same queue is now that hold's nested work (listed under it,
  books nothing, takes no per-directory slot). A hold that is released or still queued is not a booking: the run books for itself.

## [0.18.2] - 2026-12-15

### Added

- **tman notices when a machine is struggling, and can stop starting work on it.** While any tman runs there, one of them
  watches: jobs waiting on memory while the machine reclaims it, far more thread switching than usual under a long
  run queue, or (the floor) memory in use that would not fit a minute from now. Full swap, busy CPUs and large
  bookings are not reasons. It only observes by default, and logs to `~/.tman/pressure.jsonl` what it would have kept
  waiting; `scheduler { pressure "on" }` and `scheduler { floor "on" }` make it act, and `off` turns either off. When
  the trouble is over, work starts again one job, then two, then four, 30 s apart. Nothing is paused or ended. WSL and
  Windows tell each other: CPU trouble and a Windows memory shortage close both sides, a WSL shortage only its own.
  `tman queue --json` reports it as `host.pressure`. Linux and Windows; macOS has no measure of it.

## [0.18.1] - 2026-12-15

### Added

- **tman works out what a run should book in memory, and by default only records it.** Once the same command has 5
  memory-clean runs, its size falls a fifth at a time, 5 clean runs apart, to 1.15 times the highest need plus a
  cache allowance. One run within 5% of its size takes the last cut back at once; the size rests for 7 days and
  the next step is half as deep. `scheduler { sizes "observe" }` is the default: the asked figure is booked, and
  each run's summary has `AskedMemMb` and `SizedMemMb` beside what it needed. `"on"` books the size, and makes
  `--mem` a starting figure instead of a floor. A `mem` in `.tman.kdl` stays a floor. Cores are not sized.

### Changed

- **A large run waiting for room no longer holds back runs that fit until it has waited 15 minutes; it was 5.** Past that
  bound nobody later starts ahead of it unless its history says it ends first, reservations included. On a busy
  machine most waiters pass 5 minutes, so one run at the head kept a whole line waiting beside free cores and memory.
  After 15 minutes the line drains for it as before, so it still cannot starve. A waiting `--exclusive` run keeps 5. `scheduler { backfill-until "15m" }` in
  `~/.tman/tman.kdl` sets it; `"5m"` is the old behaviour. `tman queue --json` reports `backfillUntilSeconds`.

### Fixed

- **A reservation that fits but waits behind an earlier run says so.** It read "any moment" for as long as that run
  waited. It now names the run and gives that run's estimate; `reservation.behind` is its id in the JSON reports.

## [0.18.0] - 2026-12-15

### Added

- **Each run records what it needed and the conditions it ran under.** Its highest memory without file cache
  (`memNeedMb`), its median active cache, the kernel's own peak, how fast it grew, its limit, and the time it waited on
  memory and for a CPU, with a verdict on each: `memClean`, `cpuClean`. They are in the record, the run's summary, its
  history sample, and `needs` in `tman list --json`. Nothing is sized, admitted or ended by them yet. Linux and
  Windows; Windows measures commit and no stall. `scheduler { samples "off" }` in `~/.tman/tman.kdl` turns them off;
  tman 0.17.0 and older refuse a file that has the block.
- **`tman kill <id> --queued` ends a run only if it has not been admitted.** A caller that moves a waiting run
  to another machine read "queued", then killed it; a run admitted in between was killed after it had started.
  The choice is now made under the queue's gate, which every admission holds. Exit 0: it never started and never
  will. Exit 3: it no longer waits, and was left alone. Exit 1: the queue was busy, and nothing was done.

### Changed

- **A block of `~/.tman/tman.kdl` this tman does not know is ignored with a warning, not refused.** Every tman on a
  machine reads that file, so one setting for a newer tman stopped all runs of every older one. From this version
  on, the file can gain a setting before every tman is upgraded; 0.17.0 and older still refuse it. Settings tman
  knows are read strictly as before, and so is a project's `.tman.kdl`.

## [0.17.0] - 2026-12-13

### Fixed

- **A run larger than the budget is admitted alone only when both surfaces of a machine are idle.** The lone-run
  rule, and a run past the starvation bound, ignored the other surface: on beagle-ab2 (2026-12-13) a Windows E2E
  step of 4 cores was admitted alone while the WSL side held a 4-core CI job, 8 cores on a machine with 6 to give.
  While the peer has work booked (`NamedQueue.PeerBusy`, from `Capacity.PeerBusy`) a run must fit what is left.

## [0.16.1] - 2026-12-13

### Fixed

- **A record another process holds open no longer kills a running command.** On beagle-ab-win
  (2026-12-13) an elevated `tman run --name build` was killed 3.7 minutes in, exit 74, with "tman can
  no longer record this run ... being used by another process": a script on that box reads every live
  record once a minute with PowerShell's `Get-Content`, which opens without FILE_SHARE_DELETE, and on
  Windows that refuses even the POSIX-semantics rename a save uses. The save waited about one second.
  Now a live run's heartbeat that finds its record held waits up to 2 s, then says so once on stderr,
  keeps the command running and saves again on the next heartbeat; only a record held for a minute in a
  row ends the run as before. A queued run's heartbeat does the same. Saves that must land (the start,
  admission, the final outcome) wait up to 10 s with backoff instead of about 1 s, then refuse as
  before (exit 74). A save that does not land deletes its temp file; the killed build left its
  `<id>.json.<pid>-<tid>.tmp` in `runs/`.

## [0.16.0] - 2026-12-13

### Fixed

- **One pool for a machine's two surfaces: work the peer booked to run here comes off this surface's budget.**
  A hold labelled `on=peer` (the WSL side's hold for a Windows CI job, an E2E reservation) was skipped by the
  side it runs on, and Windows, which measures none of its own load for admission, booked its budget as if the
  work did not exist (beagle-ab, 2026-12-12). The side the work runs on now reads it from the peer's store, or
  from `forPeerCores`/`forPeerMemMb` in the peer's reading, takes it off its budget, and takes it off its own
  unattributed load so it is charged once. `tman queue --json` reports it as `host.physical.peer.here`.
- **A surface whose peer cannot read it keeps to its share.** Readings carry `seesPeer`; when the peer says it
  could not read this surface's bookings, this surface books no more than its `share`, as the blind peer does.
- **The peer's copy of a reading is never written into a peer store that does not exist.** WSL wrote
  `/mnt/c/Users/<me>/.tman/peer-load.json` into an unmounted `/mnt/c`, creating a Linux directory that looked like
  the Windows store and hid the missing mount.

## [0.15.0] - 2026-12-12

### Added

- **Everything tman keeps is windowed and capped, and `tman storage` says what and why.** A passing
  run's archived record goes after `retain-success` (1h) and its summary line after `retain-summary`
  (7d); a failure keeps its full record for `retain` (24h). The archive (64 MB), the summary index
  (16 MB), history (16 MB), `ceiling-overrides.jsonl` (1 MB) and each project's run logs (256 MB; a
  passing log is cut to a 256 KB tail when its run ends) are capped, evicting the least valuable first.
  Leftover `*.tmp` files and kill requests with no live record go after 1h. Every rewrite is staged
  (temp file, fsync, verify, rename) and skipped on a nearly full volume; deletes are never gated. The
  pass runs from the sweep at most every 15 minutes and `tman clean` forces it. `tman storage [--json]`
  shows each kind's count, size, cap and policy, the volume's free space and the last prune.
  `retain-success` and `retain-summary` are new `.tman.kdl` keys, and durations accept `d`. Inside a
  test host, retention refuses a store `TMAN_HOME` does not name.

### Changed

- **A queued run no longer decides its own admission; one pass admits the whole line.** A waiter used
  to reap and read the run store on every queue event and every ten-second backstop to judge its own
  place: on build3 (2026-12-12) ~28 queued runs held 51-81 MB each, and every release woke all of them
  to read it again. Reading live records only (below) makes each read smaller; this removes them. Now a
  run makes one pass as it joins (admitting itself, or anyone else who fits, in line order), then waits
  reading only its own record; a later pass is started by one elected waiter as a short-lived
  `tman _arbitrate <queue>` process, and only when something changed or the last pass is over 5 s old.
  The admission rule, queue order, reservations, the starvation bound, the queue-timeout, `tman kill`,
  SIGTERM, exit codes and the stderr lines are unchanged. A waiter started by an older tman still
  admits itself; no pass writes it.

### Fixed

- **A queued run no longer parses every finished run on every wake.** Finished records move from
  `~/.tman/runs` to `~/.tman/runs/done` (a compact summary of each in `runs/done/index.jsonl`), and
  admission, the reaper, capacity, confinement, containers and hold transfer read the live directory
  alone (`Store.LoadLive`). `tman list --all`, `tman status` and a cost read from past runs read the
  index (`Store.LoadHistory`). build3's store held 4,321 records, six of them live, and about 28
  waiters held 51-81 MB of RSS each from parsing them with swap full (2026-12-12). The move is
  crash-safe (archive copy fsynced before the live name goes; a duplicate reads as its live copy),
  bounded to 500 records or 2 s per command, and runs beside older tman binaries during a rollout.
- **Holds are admitted within the queue's budget.** A hold past the starvation bound was admitted
  whatever it cost as long as only holds were admitted, so each one let the next in: beagle-ab's default
  queue, 6 cores effective, reached 22 cores booked. A hold now starts past the bound only on an
  otherwise empty queue, and drains nothing while it waits (work that fits passes it). A `--running`
  hold is still never refused and books what it holds; while it, or anything, has the queue over budget,
  nothing else is admitted, starving or exclusive included. A finite or exclusive run past the bound
  still starts beside holds and services it cannot drain — once, not as a stack.
- **Work booked for the peer surface (`on=peer`) is counted where it runs.** It no longer explains
  this host's own load (it hid as much real outside load from admission and from the published host
  reading), and the peer no longer charges it as a booking on top of measuring it as its own host load.
- **Upgrading build3: its store is already partly migrated.** On 2026-12-12 a test run of this change on
  build3 reached the runner's real `~/.tman` (a test class put `TMAN_HOME` back to unset while work was
  still running) and moved finished records into `runs/done`; a retention pass then deleted 306
  archived successes' JSON. Build3's store holds 917 records in `runs/done`, 2,500 lines in
  `runs/done/index.jsonl` (some for the deleted successes), about 2,030 records in `runs/`, and possibly
  a leftover `runs/archive.lock`. No failure's record was lost. The first upgraded tman there moves only
  the finished records still in `runs/`, adds an index line only for a record not already archived,
  reads a summary whose JSON is gone as history (`tman status` resolves it from the summary), and takes
  the left-over lock over as any lock whose holder is gone. Until then tman 0.14.0 on build3 does not
  see `runs/done`, so its `tman list --all` misses those runs. The test suite's default store is now a
  per-process temp dir, so a test can no longer reach a real store.

## [0.14.0] - 2026-12-11

### Added

- **`run-ceiling`: a machine-wide bound on every run.** `run-ceiling { mem "2g"; cores 2; service-mem
  "3g"; override-env "FLEET_HUB_OK"; advice "…" }` in `~/.tman/tman.kdl` holds each run started on the
  machine to that memory (a kernel `limit-mem`) and CPU (`limit-cpus` plus a `max-cpu` quota), whatever
  its project asks for; a run's own tighter limit stands. Long-lived runs (`--service`, `service true`, or
  a recognisable dev server such as `pnpm dev`, `next dev`, `vite`) get the `service-*` figures. A run the
  ceiling ends says so on stderr and in its record, with the machine's advice; `tman status` and
  `--json` (`ceiling`) name what the ceiling lowered. `VAR=1` (the `override-env`) lifts it for one run,
  which is said on stderr and appended to `~/.tman/ceiling-overrides.jsonl`. For an agent hub that must
  not build: one agent's suite there took the memory every other session lived in.

## [0.13.0] - 2026-12-08

### Added

- **`tman hold transfer`: a hold changes owner without being given back.** `tman hold transfer <id>
  --from <old> --to <new>` (or `--from <old> --to <new>` for every hold the old pid owns) rewrites an
  admitted `--wait` hold's owner in place: its admission, cost and slot never leave the queue, so no
  waiter takes it in between, and the old owner's exit no longer ends it. A daemon's live upgrade
  used to release each agent's hold and book it again under the successor's pid, and the next waiter
  in the `agents` queue took the slot in that gap. The sweep now re-reads a detached hold under the
  same lock a transfer writes it under before ending it for a gone owner. `tman list --json` reports
  `owner.transferredFrom` and `owner.transferredAt`.

## [0.12.1] - 2026-12-07

### Fixed

- **A queued run whose caller is gone leaves the line.** `tman run` ends a waiting run when its stdout
  or stderr is a pipe or socket whose reader closed (a killed ssh client, a dead supervisor), within one
  10 s re-check, instead of holding its place for nobody: on beagle-ab a killed fleet-run's run held the
  head for 1h16m. Files, /dev/null and terminals say nothing; holds are unchanged.
- **A booking is cut to its queue's budget.** Above it a run was admitted only alone anyway; the cut
  makes the free room, placement and backfill read what the queue can give.
- **A pooled prediction pools only the same program, and is never scaled by the change.** `echo hi`
  was predicted 7.8G from the repository's test suites, and a 6G pool × a change factor of 1.7 booked
  12.8G.

## [0.12.0] - 2026-12-07

### Added

- **`tman run --reserve` / `tman hold --reserve`: a large run can make its queue drain for it now.**
  A waiting run with `--reserve` holds its queue's reservation at once, rather than after the 5-minute
  starvation bound: no later run is admitted ahead of it, whether it fits or not, unless its history
  says it ends before the reserver could start anyway (below). Running work finishes, and the reserver
  starts as soon as it fits; past the starvation bound it starts once only holds, services and outside
  load remain, as a starving run does. One reservation per queue: later reservers wait in arrival order
  behind it and take it in turn. A reservation ends when its run is admitted, cancelled, killed, or its
  runner (a hold's owner) dies, and **lapses after 30 minutes** (`MaxReservationWait`): the run then waits
  in normal order and drains nothing, starving or not, and says so on stderr, so a mis-sized reserver
  can never hold a machine idle. An exclusive run does not start ahead of an earlier reservation. On
  build3 (2026-12-07) a 12G run sat behind smaller ones that kept fitting in a 22.8G queue, 16 runs
  queued while 23 of 31 cores were idle.
- **Visibility.** A waiter says `queued behind reservation by <name> (<id>) (draining, ~N min)`, and the
  holder says which admitted runs it waits on, when it gives up the reservation, and repeats it in each
  minute's `still queued` line. `tman list` shows the holder as `reserving #N` and a line per draining
  queue; `tman queue` names the reservation, the runs it waits on and its ETA. `tman queue --json` adds
  `draining`, `reservation` (`holderId`, `waitingOn`, `eta`, `etaSeconds`, `lapsesAt`, ...) and
  `maxReservationWaitSeconds` per queue and `reserve`/`holdsReservation`/`reservationLapsed` per waiter;
  `tman list --json` and `tman hold --wait --json` carry `reserve`, `reservedAt` and `reservation` on
  each run, and the hold's `waiting` line repeats when the reservation changes hands.
- History predictions carry `medianWallSeconds`, the typical duration a reservation's ETA projects with.

### Changed

- **Backfill is judged by how long the run will take.** A run that fits a gap an earlier, larger waiter
  cannot take is admitted ahead of it only if its p90 duration ends before that waiter could start,
  projected from the admitted runs' median durations. Past a draining waiter (a reservation, or a run
  past the starvation bound) a run with no history, or an ETA that cannot be projected, is not
  admitted ahead: a starving waiter used to block every later run, and now lets through those that
  provably end first. Past a plain waiter, with no history either side, the gap is filled as before.

## [0.11.1] - 2026-12-07

### Fixed

- The 0.11.0 release build failed on Intel macOS (a history test's runs read as 0 MB there and were not
  recorded); 0.11.0 was never published, so 0.11.1 is the first release with predictive booking.

## [0.11.0] - 2026-12-07 (not published)

### Added

- **A run is booked at what its work used before.** Each finished run is recorded under a key the
  caller's labels name (`repo`, `size.family`, `size.shape`) plus this machine's CPU count, the last 32
  runs per key in `<store>/history/`, pruned by the sweep (30 days unused, at most 2,000 keys).
  Admission books the highest peak × 1.25 for memory and the p90 of mean cores, with `--cores`/`--mem`
  as floors. A key with under 3 runs uses the repository's pooled runs. A change factor from the
  `chg.tests` label (test projects touched over the history's median, bounded 0.5-2) scales the
  figures, and `chg.docs=1` scales the time by 0.3. See README "Sizing and charging a run".
- **`tman predict --label K=V… [--json]`** says what a run with those labels would book here, and why.
- `tman queue` shows each run's prediction beside its booking; `tman queue --json` and
  `tman list --json` carry `predicted`. A queued run prints its prediction on stderr.

## [0.10.2] - 2026-12-06

### Added

- **A run's child gets its own temp directory, removed when the run ends.** `TMPDIR`, `TMP` and
  `TEMP` point at `<inherited temp root>/tman-XXXXXX/t`. tman removes the directory when the run ends,
  however it ended, and the sweep removes the directory a tman killed outright left behind, using its
  owner file. Inside another tool's private temp it nests. `TMAN_PRIVATE_TMPDIR=0` opts out.
  Unix only. Before this change, agnt's engine tests left their files and Chromium profiles in build3's
  /tmp on every run.

### Changed

- **A run over its booking is charged what it uses.** Admission charges an admitted run the larger
  of its booking and its tree's use now, cores and memory each. The overage no longer reads as
  unattributed load that the user's reserve absorbs. `tman queue --json` reports each admitted run's
  `currentMemMb`, `charged` and `overBooking`, and `tman queue` marks it "over its booking". Records
  carry `currentMemMb`. On build3 (2026-12-06), one run booked at 8G held 12.9G with 17 runs queued.
- **A run held at its memory.high reads as `throttled`.** This covers a run in a cgroup of its own:
  a wrapper's `systemd-run --scope -p MemoryHigh=…`, or tman's own `--max-mem` scope. Such a run
  counts as held when memory.events' `high` count rises or memory.pressure's `full avg10` reaches
  `TMAN_MEM_PRESSURE_FULL` (10%). It then lists as `throttled` and is flagged in `tman queue --json`
  (`throttled`, `memThrottled`) and in `tman list --json` (`memThrottledNow`, `memHighEvents`).

## [0.10.1] - 2026-12-06

### Fixed

- **The store removes lock files nobody has claimed within the retention.** Records were pruned after
  24 h, but no lock file was ever removed, because removing one raced a claimant that had opened the name and
  not yet locked it (measured: 2% of rounds ran two runs of one name). The hub's `~/.tman/runs` held 16,260
  `*.lock` files against 888 records, and a Windows peer lists that directory over 9P within a 2 s timeout.
  Every claim of a store lock now holds a store-wide guard (`runs/lockfiles.gc`, never removed) shared across
  its open and its lock, and the sweep removes a lock file only while it holds the guard exclusively, only if
  it can lock the file itself, only if it is older than the retention, and only if no live run uses it. A sweep
  that finds a claim in progress skips its round. Rerunning the race against a sweep unlinking in a tight loop
  (4,000 rounds on build3): 37 rounds ran two runs of one name without the guard, none with it. Windows leaves its lock files in place, as before.

- **Work booked for the peer side is charged once.** A run labelled `on=peer` books, on this surface, work
  that runs on the peer (the WSL broker's hold for a Windows CI job). The peer's host figures show the
  same work as unbooked load, so it was charged twice: a 6-core Windows CI job cut the WSL surface from 10
  cores to 2-5 (soak, 2026-12-06). Its booking now comes off the peer's outside load. A reading whose `Os`
  is neither `linux` nor `windows` (`windows-without-wsl`) is charged as written, with no VM subtraction.

- **`tman watch` ends when its stdin pipe closes or its parent dies, and scans a quarter as often.** A watch learned that its reader
  was gone only by writing, and an idle store gives it nothing to write, so BeagleTerm's session server
  restarting left 6-8 orphaned watchers per host, each re-scanning the store every 500 ms (about 1 core on
  beagle-ab, 2026-12-06). A watch whose stdin is a pipe now ends on its EOF (a killed supervisor closes it, on
  Windows too); a watch ends once it is reparented as a backstop, and its backstop scan runs every 2 s; the
  filesystem watcher still wakes it at once on a change.

- **A surface that cannot read its peer's store still sees the peer's bookings and load.** Each side
  now also writes its reading into the peer's store (`peer-load.json`), and a peer whose runs cannot be
  listed in time is read from that copy while it is fresh. Windows reaches a WSL store only through
  `\\wsl.localhost`, which an ssh session or a service does not see, and where it did, listing 12,743 WSL
  run records overran the 2 s peer timeout, so build1's Windows side fell back to its static share.

- **A peer surface with no fresh load reading leaves this surface its share, not everything else.** A
  WSL surface whose Windows peer published no reading, or one over 2 minutes old, charged the Windows
  host's own load as zero and could book the whole machine less Windows' bookings, while Windows ran CI
  and a spinning `wsl.exe` at 100% (beagle-ab and build1, 2026-12-05). Unknown is now capped at the
  physical host's `share`. `tman queue --json` reports both sides' measured use: `host.physical.measured`
  (this surface), and `host.physical.peer.reading` (`fresh`, `stale` or `missing`) with
  `host.physical.peer.measured` (the peer's published figures and their age).

- **A shared machine's load reading stays fresh when nothing admits there.** A surface that shares its
  physical host published its host's load only during an admission. A Windows surface whose CI jobs are
  booked from the WSL side admits nothing, so its reading went stale (beagle-ab) or never existed
  (build1), and the WSL surface charged the Windows host's own load as none. `tman queue` now publishes
  the reading too, so a periodic `tman queue` keeps it fresh.

- **A queue's budget is the machine's, whatever `DOTNET_PROCESSOR_COUNT` says.** The host's cores were
  `Environment.ProcessorCount`, which .NET takes from `DOTNET_PROCESSOR_COUNT` and narrows to a cgroup
  CPU quota. fleet-run exported that variable (the run's booked cores, for its tools) and launched tman
  in the same environment, so on build3 tman judged its 31-core queue to be 4 cores: beside two 4-core
  holds no run fit, and every run waited out the 5-minute starvation bound. The host's cores are now the
  CPUs the process's affinity mask allows (Linux, Windows), so `taskset` and a cpuset still narrow the
  budget and an environment variable or a quota does not.

## [0.10.0] - 2026-12-04

### Added
- `tman hold --running`: the held work is already running (a CI job, a build a terminal started), so
  the hold is admitted at once, past the cores and memory budget, and only the slot budget binds. A
  queued hold could not delay such work, only hide it: its load counted as outside load and held
  back the run ahead of the hold, which held back the hold, until the starvation bound broke the tie
  (build3, 2026-12-04: a CI job's hold and an agent run waited on each other for five minutes).

## [0.9.0] - 2026-12-03

### Changed
- **Behaviour change: `max-cpu` is a limit, not a kill.** It used to cull a tree above P% of the
  machine for three seconds (exit 126), so a build that legitimately used its cores under a repo's
  `max-cpu 98` runaway guard was killed and its work lost. It now holds the tree to P% with a kernel
  quota set when the run starts, and the tree is throttled and finishes. **Every existing `max-cpu` in a
  `.tman.kdl` changes meaning accordingly**; `max-cpu-action "kill"` (`--max-cpu-action kill`) keeps the
  old cull.
  - Linux: the quota goes on the cgroup `limit-mem` already uses — `CPUQuota` on the run's systemd user
    scope, or `cpu.max` on its leaf in the machine config's `cgroup` — so one cgroup holds both limits.
    A run already inside a quota at or below max-cpu (fleet-run's `CPUQuota` scope, a container) makes no
    cgroup and is reported held by `enclosing`. One whose max-cpu is tighter gets its own scope, which
    carries the tightest CPU quota and `memory.max` of the cgroup it leaves, so a nested run is never
    less bounded than its outer one — `limit-mem`'s scope now carries them too.
  - Windows: a Job Object CPU rate hard cap.
  - Where no quota can be set — macOS, or Linux with no user manager or no delegated `cpu` controller —
    tman culls as before and says so once on stderr.
- `max-cpu 100` or more makes no cgroup and culls nothing: the machine already holds the tree to it.

### Added
- **A throttled run says so.** `tman list` shows a running run the kernel is throttling as
  `throttled`; `tman status` has a `cpu limit` line; `tman list --json` (and the watch/hold event
  documents) carry `cpuLimit` — `{cores, by, throttledPeriods, throttledSeconds, throttledNow}`, read from
  the limiting cgroup's `cpu.stat` — so a slow build reads as held rather than stuck. A throttle in the
  run's own cgroup also counts as activity for `stall`.
- **With nothing admitted, a queue's head waits for outside load.** It used to start whatever the host
  was doing, so on a host saturated by work tman did not start — beagle-ab's coach-portal CI and site
  jobs — the first waiter was always admitted and took the cores that work needed. The head now starts
  only when its cost fits beside the host's outside load (beyond the user reserve; under 1 core and
  1 GB is background and counts as none; a run larger than the budget is judged as the whole budget),
  or once it has waited the starvation bound (5 min), so outside load still cannot hold a queue
  forever. It says `waiting for outside load: N cores, M not tman's` on stderr and carries
  `waitingForOutside` in `tman list --json`, `tman queue --json` and `tman hold --wait --json`.
  Exclusive runs are unchanged. `TMAN_HOST_LOAD=off` turns host measurement off (outside load counts
  as none); the test suite sets it for the tmans it starts.
- **A WSL surface charges its Windows peer's unbooked load** (and the other way round). Each surface on
  a `physical-host` machine publishes its measured host use and its bookings in `host-load.json` at
  every admission attempt (Windows now measures with `GetSystemTimes`/`GlobalMemoryStatusEx`), and the
  peer charges what none of its runs booked, beyond its part (`1 − share`) of the user reserve; reading
  a Windows peer from WSL takes the VM's own use off first. A reading older than 2 minutes, or absent,
  is unknown and charged nothing. This surface's own outside load now eats only its `share` of the
  reserve on such a machine, so the reserve is spent once across both sides. `tman queue --json`
  reports `physical.peer.outside` and `physical.peer.loadAt`.

## [0.8.3] - 2026-12-03

### Fixed
- **`max-cpu` is a share of the machine, never of what the run is held to.** It was judged against
  `Environment.ProcessorCount`, which a cgroup CPU quota and `DOTNET_PROCESSOR_COUNT` narrow: inside a run
  capped to four cores (fleet-run's systemd scope) tman read 4, and a repo's `max-cpu 98` culled every build
  that used the cores it had booked (`cpu 99% > max-cpu 98% sustained`). It is now judged against the
  machine's online CPUs (`/proc/stat` on Linux). `current`/`peak` cores were unaffected and still read right.

## [0.8.2] - 2026-12-03

### Fixed
- **A run waiting for a machine queue sees `tman.kdl` edits.** A waiter read its queue once, when it
  joined, and judged every attempt of the wait against that copy: raising the `agents` queue from
  `slots 4` to `slots 5` showed a free slot in `tman queue` while a `hold --wait` that had joined
  twenty minutes earlier waited on indefinitely, and a lowered budget left waiters fitting
  themselves against the larger one. Every attempt now judges against the file as it is (re-read
  each attempt, parsed only when its bytes change), and the waiter watches the file, so an edit — in
  place or renamed over it — wakes it at once instead of at the next release or the 10 s re-check.
  The budget, default costs, user reserve and physical host follow the file; the run's
  `queue-timeout` and booked cost stay as they were when it joined. A file that does not parse or
  cannot be read, or no longer declares the queue, leaves the waiter on the last good definition: it
  says so once on stderr and keeps waiting, where a bad edit used to throw out of the waiting run.
  A budget change is said on stderr, and `tman hold --wait --json` emits a `waiting` line carrying
  the new `budget`.

## [0.8.1] - 2026-12-02

### Fixed
- **A peer's finished run records are opened once, not on every read.** A WSL surface reading its
  Windows peer through `/mnt/c` opened every record the peer kept, finished ones included; at a few
  hundred records that overran the 2 s budget on every read, and the surface always fell back to its
  `share`. The reader now keeps the ids it has seen finished (`peer-finished.txt` in its own store,
  saved as it goes and pruned to what the peer still has) and opens only the rest.

## [0.8.0] - 2026-12-02

### Added
- **Count budgets: `slots N` in a machine queue** caps how many slot-taking bookings it admits,
  whatever they cost in cores and memory (`queue "agents" { slots 4 }`). A booking takes one slot of
  such a queue by default and none of any other; `tman run --slots N` / `tman hold --slots N` say
  otherwise. A queue that declares only `slots` leaves cores and memory to the host and books none of
  them by default. Neither an exclusive nor a starving run passes the slot count, and in a slot queue
  a hold keeps arrival order behind a slot-taking waiter. Queues without `slots` admit exactly as
  before. `tman queue --slots N` asks the verdict for that many.
- **`tman hold --wait [--queue-timeout T] [--json]`** returns once the hold is admitted, printing its
  id (NDJSON `added` / `waiting` with its position / `admitted` / `ended` with `--json`), and the hold
  lives on with no tman process: it is bound to its owner — `--pid`, else the process that ran tman —
  by pid and start time, and ends when the owner exits. `--cores`/`--mem` are now optional (the
  queue's default cost). The owner exiting while a hold waits ends the wait.
- **`tman release <hold-id>`** gives a hold back; it ends `released` (endReason `released`), not
  killed. `tman kill <hold-id>` ends a `--wait` hold's record without touching its owner.
- **`tman watch --json [--queue Q] [--label K=V]`**: an NDJSON change stream — waiting, admitted,
  exited, killed, hold-added/-waiting/-admitted/-released, removed, budget — each line with a
  monotonic `rev` and the record as `tman list --json` writes it; ends with exit 0 on Ctrl+C or a
  closed reader. It scans the store every 0.5 s (woken early by a filesystem watcher) and reaps dead
  runners every 5 s.
- **`user-reserve { cores 2; mem "6g" }`** in `~/.tman/tman.kdl` keeps part of the machine from
  every queue; the user's own load eats it before it is booked beside admissions.
- **`physical-host "name" { cores; mem; share "50%"; peer "<other surface's tman home>" }`** makes a
  WSL distro and the Windows beside it book against one machine: each reads the other's run store at
  admission and books the machine less the reserve less the peer's admissions (on Windows the WSL
  VM's resident memory stands for WSL's when larger), and takes its static `share` when the peer
  cannot be read within 2 s — never the whole machine.
- JSON, all additive under `"schema": 1`: `tman list --json` runs gain `admittedSlots`, `owner`,
  `detached`, `released`, and the endReason value `released`; `tman queue --json` gains
  `host.userReserve`, `host.physical`, each queue's `declaredBudget`, `slots` in every cost (`null`
  where a queue counts none), and `slots`/`queuedAt`/`admittedAt`/`position`/`detached`/`owner`/
  `agentSession` on admitted and waiting entries. `budget` is now the effective budget admission
  uses, equal to the declared one on a machine with no reserve or physical host.

## [0.7.17] - 2026-11-25

### Added
- **`tman run --cores N --mem M` declare a run's expected cost**, as an alias's `cores`/`mem`
  do: a floor under what the queue has measured for that command. A command the queue has never
  seen was booked at the built-in 1 core / 1 GB, so the first build in a fresh worktree (every
  fleet-run worktree) was admitted as if it were small; on build3 a 32-node dotnet build was booked
  that way. The flags win over the alias and the project defaults.

## [0.7.16] - 2026-11-23

### Changed
- **A run's container cleanup deferred by a docker outage is said, shown, and retried within a
  minute.** A run that ended while docker failed, or inside the backoff after it did, returned
  without a word, and every run's cleanup in the store waited out a 10-minute backoff. Now the run's
  end prints `tman: docker cleanup deferred (backoff until HH:MM:SS); containers labelled
  tman.run=<id> are removed by the first tman command after it`, `tman status <id>` shows
  `removal pending`, and the backoff is 1 minute while any ended run's containers are owed (10
  minutes only when none are), so the first command after it removes them, no `tman clean` needed.

## [0.7.15] - 2026-11-23

### Fixed
- **A run's labelled containers are removed at its end even after another fixture removed its
  own.** The docker daemon is shared by every run's fixtures, and a fixture removes its container
  as its run ends (Testcontainers' dispose, a `--rm` container exiting). When one went between
  tman's `docker ps` and `docker inspect`, or before its `docker rm -f`, tman read docker's error as
  docker failing and started its 10-minute backoff, which skips every run's end-of-run cleanup in
  the store: a run's container stayed up, with no message, until `tman clean`. tman now asks docker
  again, and a container docker no longer holds, or is already removing, has gone.

## [0.7.14] - 2026-11-23

### Added
- **A finished run's docker containers are removed.** A test fixture's Postgres or broker is
  dockerd's child, not the run's, so it outlived the run and held its port. A fixture that labels
  its container `tman.run=$TMAN_RUN_ID` (`docker run --label`, compose `labels:`, Testcontainers'
  `WithLabel`) now has it removed with `docker rm -f -v` once that run, and every run above it, has
  ended: by the run's own tman as it finishes, which says so on stderr and in `tman status`, or by
  the housekeeping sweep for a run whose tman died. A nested run hands its children its own id, and
  its containers stay up until the outermost live run ends, so a database a nested step started
  serves the rest of the outer run. An empty or missing label is never tman's. Docker is asked only
  when an ended run is waiting on it, or hourly, with a 5 s bound and a 10 min backoff after it
  fails to answer, so no command pays for a `docker ps` and no run waits on a dead daemon; without
  `docker` on PATH, or with `TMAN_DOCKER=off`, nothing is asked. `TMAN_DOCKER` also names another
  CLI. `tman clean` asks docker at once and counts the containers it removed.

### Changed
- **Run ids are 16 hex characters, the last six naming the store that issued them.** Every tman on
  a host shares the docker daemon but not the run store — another user's, a Windows tman beside
  WSL's, a test's own `TMAN_HOME` — so a container whose run has no record here is removed only when
  its id carries this store's tag. A 12-character id from an earlier tman is still matched by its
  record, and never removed on a guess. `tman list` and `tman queue` widen their ID column to fit.

## [0.7.13] - 2026-11-22

### Fixed
- **A step of the wall clock no longer wedges a queue.** Admission books a run by its mean cores,
  CPU-seconds over run time, and took the run time from the wall-clock stamps of its start and last
  heartbeat. WSL2 steps its wall clock: on 2026-11-22 a 2 s lint whose span read 0.185 s booked 15.8
  cores of an 8-core queue, a cost that fits beside nothing, and the next lint waited two hours at
  the head of the queue holding every run behind it. Runs now record `wallSeconds`, their time on the
  runner's monotonic clock (also in `tman list --json`), and booking divides by that. A record from
  before it still uses the wall-clock span, and a mean above the queue's cores counts as no sample
  rather than as a cost.
- **`--limit-mem` passes the command line through as given on systemd 259.** Ubuntu 26.04's
  `systemd-run --scope` expands a command line as it does a unit's ExecStart, so a command's `$$`
  arrived as `$` and `${HOME}` as the user manager's value. tman now passes
  `--expand-environment=no`, which systemd has had since 254; an older systemd refuses the flag
  before the command starts rather than rewriting its arguments.

## [0.7.12] - 2026-11-14

### Fixed
- **Runs on Windows are no longer killed because tman "can no longer record this run".** Every tman
  lists the run store, and every queued run polls it, so with several agents building and testing
  at once a runner's save of its record often landed while another tman was reading that record.
  Windows refuses a classic replacing rename (MoveFileEx) while anyone has the destination open, the
  retries (about 70 ms) ran out, the run was killed mid-command, and tman printed "cannot write its
  run store ...: Access to the path is denied", blaming permissions that were fine. Saves now use a
  POSIX-semantics rename (Windows 10 1709+ on NTFS, falling back to the old rename elsewhere), which
  replaces a record that is open, and every reader opens records sharing delete, so the reader keeps
  the version it opened. The retry budget for a rename that is still refused (a virus scanner
  holding the fresh file) grows to about a second. A record removed while it was being listed is
  skipped instead of failing the listing.

## [0.7.11] - 2026-10-27

### Added
- **A run can carry its supervisor's scope as labels.** `tman run --label task=T1 --label step=build`,
  or `TMAN_LABELS="task=T1,step=build"` in the environment, records `Labels` on the run; a flag wins
  a key both name. A supervisor sets the variable once in an agent's environment and every tman that
  agent's shell starts carries the task, step and attempt without its command changing. Worktrack
  matched an agent's runs to its turn by directory and time, which a person running tman in the same
  worktree, or two builds at once, got wrong. A run hands the merged set to its children as
  `TMAN_LABELS`, so a nested run carries its parent's scope. `tman hold --label` labels a hold. A
  label tman cannot read refuses the run with exit 127 rather than filing it under no scope.
- **`tman list --json` prints the run store for another program.** One document carrying
  `"schema": 1`, with each run's id, name, alias, cwd, pid, labels, `state` (queued, running,
  exited), `endReason` (exit, max-time, stall, mem, cpu, queue-timeout, killed, reaped,
  start-failed), the child's `exitCode` and tman's own `tmanExit`, and its queued, admitted, started
  and ended times. Worktrack read tman's record files directly, decoding the state number and
  guessing which record was its run; the files are tman's internal shape. `tman list --label K=V`
  keeps only the runs carrying every pair given, in both forms. A culled run's record now carries
  `CulledBy`, the cap it crossed, and every record its `Alias`; the text `tman list` is unchanged.
- **`tman queue` shows each machine queue as admission sees it.** Its budget, the admitted runs and
  what they book, the host load no admitted run accounts for, what is free, the line in order with
  each waiter's wait, and whether a run of a given cost (`--cores`, `--mem`; the queue's default
  cost otherwise) arriving now would be admitted at once. The verdict is the admission rule itself,
  asked about a run that has not arrived, so a scheduler choosing what to start reads the queue's
  answer instead of re-deriving it from the numbers. `--json` prints it as one document carrying
  `"schema": 1`; `--label` narrows the entries, never the totals.

### Changed
- **`tman queue` is now a command, so an alias named `queue` needs `tman run --alias queue`.** The
  `tman <alias>` shorthand resolves built-in commands first; a `.tman.kdl` that declares an alias
  called `queue` and a script that runs it as `tman queue` now gets the queue report instead.

## [0.7.10] - 2026-10-22

### Fixed
- **Two exclusive runs no longer run at once in a queue.** An exclusive run that waited past the
  starvation bound started beside whatever was still admitted, and that included another exclusive
  run. The escape exists because an ordinary run may never end (a dev server nobody declared a
  service); an exclusive run is finite and holds the queue on purpose. On beagle-ab two runs of an
  exclusive perf-audit alias overlapped this way: the second waited 307 s, started beside the first,
  and each judged the host busy because of the other. A waiting exclusive run now waits for an
  admitted exclusive run to finish, however long it has waited. It still starts beside ordinary runs
  past the bound, as before.

## [0.7.9] - 2026-10-16

### Changed
- **A run that times out in its queue exits 75, not 130.** Waiting out `queue-timeout` — for a
  bucket slot, a named queue's admission, or a `tman hold` — ends a run tman never started, yet it
  exited 130 like a Ctrl+C, so a supervisor charged a busy host to the work: worktrack recorded it as
  the task failing. It is tman stopping the run, as `tman kill` does, and now exits the same 75. Its
  record carries `QueueTimedOut: true` and how long it waited (`QueuedSeconds`, until now set only
  for a run that was admitted). A script that read 130 as "queue timed out" must read 75 and the
  field instead.

### Fixed
- **A run's booked cores no longer read its CPU over a start the clock drifted from.** A finished
  run's mean cores divided its CPU-seconds by the time from the child's start to its last heartbeat,
  and Linux recomputes that start from boot time, which drifts from the wall clock the heartbeat is
  read on. On beagle-ab (WSL2) one record in eight carried a start more than 2 s off, up to 152 s; a
  61 s `test-by-name` run read a start 59 s late, booked 96.8 cores, and lifted its bucket's p90 to
  18.6 cores against a 12-core queue, so every run of that alias waited for an empty queue and timed
  out behind a host at load 2.4. The wall time is now the run's own start to its last heartbeat, both
  on one clock; replaying that host's records books the same runs at 2.9-3.2 cores.
- **A Ctrl+C'd run whose child exits 0 is reported interrupted however late .NET runs tman's
  handler.** .NET runs SIGINT handlers on a thread it starts for the signal, and a loaded host could
  schedule that thread after tman had read the child's exit, so a child that trapped the same Ctrl+C
  and exited 0 was recorded as a clean 0 (the v0.7.8 release job failed on this on macos-15-intel).
  tman now counts SIGINTs in signal context, chained in front of the runtime's handler, and decides
  the run's outcome from that count; the kernel delivers the SIGINT before the child's exit can be
  seen. Building from source on Linux and macOS now needs a C compiler (`cc`).

## [0.7.8] - 2026-10-16

### Fixed
- **A waiting exclusive run no longer holds back every run behind it.** It waits for ordinary runs
  to drain, not for room, yet it sat at the head of the line and was judged by its cost, which
  always fits, so every `tman hold` and every ordinary run that fitted was refused for as long as it
  waited. Now a hold is admitted past it, and an ordinary run that fits is admitted past it until it
  reaches the starvation bound; from then on ordinary arrivals wait, as before. A hold is likewise
  admitted past a starving waiter, which starts beside holds anyway. On beagle-ab (2026-10-15) each
  exclusive `ui-gate` waited out the five-minute bound behind admitted builds while agent turns'
  holds and builds queued behind it; replaying that host's run records since the bound shipped puts
  the queue's summed wait at 6.3 h under the old rule and 2.2 h under this one.

## [0.7.7] - 2026-10-15

### Changed
- **A run ended by `tman kill` exits 75, not 130.** Its record carries `KillRequested: true` beside
  the reason, and `tman kill --reason <text>` records who is stopping it and why
  (`killed via tman kill: <text>`). 130 stays for Ctrl+C, a queue timeout, a dedup refusal and an
  unknown exit. A supervisor could not tell a deploy's kill from the run failing: worktrack charged a
  fleet deploy's kill of a queued gate to the task it was judging (2026-10-15). A run killed by
  another run's `--replace` exits 75 too.

## [0.7.6] - 2026-10-15

### Added
- **A run that never ends can be declared a service.** `service true` on an alias, or
  `tman run --service`, admits a dev server or watcher and books its cost in the queue like a
  `tman hold`, so admission still sees what it uses, but no exclusive or starving run waits for it to
  end. Unlike a hold it is not admitted while an exclusive run holds the queue. `service` cannot be
  given with `no-queue` or `exclusive`.
- **A run that queued says when it is admitted:** `tman: admitted to '<queue>' after <wait>` on
  stderr, the wait as `42s`, `3m05s`, `1h02m` or `2d03h`. A supervisor reading stderr (worktrack's
  drain) can tell a run that left the queue from one still waiting, without waiting for the child's
  first output. A run admitted at once writes no queue line.

### Fixed
- **An exclusive run no longer waits forever behind a run that never ends.** Past the starvation
  bound it starts beside the runs still admitted and names them on stderr; new ordinary runs still
  wait for it. An agency `exclusive true` gate sat queued #1 for over two hours behind a dev server
  admitted as an ordinary run.
- **An alias's declared `cores`/`mem` is a floor under the measured history, not only a no-history
  default.** History measures a run's own process tree, and a `dotnet build` does its compile in
  reused MSBuild nodes and the shared `VBCSCompiler` outside it, so builds were booked at a fraction
  of a core; seven admitted together drove an 8-core host to load 97. Declare a build alias's cost
  (`cores 6`) to book what tman cannot measure.
- **A Ctrl+C that lands as a run ends no longer kills tman by the signal's default.** .NET
  dispatches a SIGINT on its own thread with the handlers registered when it arrived, and a run's
  handler left when the run ended, so a late dispatch — common on a loaded host — found nothing to
  cancel it: exit 130, nothing on stderr, the record possibly never made final. tman now answers
  Ctrl+C for the rest of the process once a run has listened for it; one no run is listening for
  is named on stderr and the run's recorded outcome stands.

## [0.7.5] - 2026-10-14

### Fixed
- **An exclusive run no longer waits on `tman hold` bookings.** It starts once no ordinary run is
  admitted, whatever holds and load outside the queue remain — the rule 0.7.3 gave a starving
  waiter. While it holds the queue ordinary runs still wait, and holds are admitted, since a
  hold's own work runs as ordinary runs. A hold lasts about an hour, so with three agent slots an
  `exclusive true` perf audit waited until its queue-timeout.

## [0.7.4] - 2026-10-14

### Fixed
- **The queue books cores at what a run averages, not what it peaks at.** A test run that spikes
  to 3.7 cores for a few seconds but uses 47 CPU-seconds over 78 s of wall averages 0.6, yet was
  booked at 3.7, so runs queued for tens of minutes beside a mostly idle host. Cores are now the
  p90 of each past run's mean cores; memory still books the peak, since overrunning it kills a run.

## [0.7.3] - 2026-10-14

### Fixed
- **A run that waited past the starvation bound no longer waits forever on holds and outside
  load.** It reserves the queue and starts as soon as no ordinary run is admitted, even when
  `tman hold` bookings or load outside the queue leave it no room, since neither ends because
  the queue waits. In 0.7.2 a 7.5-core suite beside one hold and about 4 cores of outside load
  blocked five runs for 25 minutes.

## [0.7.2] - 2026-10-14

### Fixed
- **The machine queue counts load it did not admit.** Admission summed only the booked cost of
  admitted runs, so work outside every run's tree — build servers reparented to init, agent CLIs,
  headless browsers — never counted, and the queue kept admitting onto a full host (8 cores, ~5.9
  booked, load average 26-37). Beside admitted work the queue now also books the host's measured
  use less what its admitted runs account for, and `tman status` shows it as `unattributed`. With
  nothing admitted the head still starts. Linux only; macOS and Windows report it as not measured.

## [0.7.1] - 2026-10-14

### Fixed
- **A run too large to fit beside a hold no longer blocks the queue.** A run waiting past the
  starvation bound stopped every later arrival, even when the admitted `tman hold` bookings left it
  no room: a hold ends with its owner's work, which may be waiting in the same queue, so the host
  idled until an owner gave up (an 8-core suite beside two agent holds blocked every run for 37
  minutes). Such a run now lets smaller runs fill the gaps, and reserves the budget once the holds
  leave it room.

## [0.7.0] - 2026-10-13

### Changed
- **Machine queues budget the host, not slots.** A queue declares `cores` and `mem` (absolute, or
  a fraction such as `"80%"`) in `~/.tman/tman.kdl`, and a run is admitted when the cost it is
  *expected* to bear fits beside what is already admitted — a 5 GB / 3-core suite and a 120 MB
  single test are no longer the same claim. Expected cost is a high percentile of the run's
  bucket's recent `PeakCores`/`PeakMemMb`; with no history, an alias's declared `cores`/`mem` (or
  the project's, in `defaults`), else the queue's `cores-default`/`mem-default`. A run larger than
  the whole budget still starts alone. The old slot-only queue form (`max-parallel`) is replaced.
  Waiting watches one admission-event file per queue, not a poll and not every run's heartbeat;
  a waiter wakes when an admission is granted or released, when a waiter leaves the line, or when a
  kill request touches its queue, and re-checks on its own every 10 s, so a kill or a `queue-timeout`
  ends a queued run within about a second. Arrival order is kept, but a small run may start ahead of
  a larger waiting one when it fits, and a run waiting past a bound is admitted next.
- **Upgrade: a machine queue still written `max-parallel N` is refused.** It names the file, the
  queue, and the `cores`/`mem` form to write instead, because no machine config works on both this
  version and the last — the old parser refused `cores`/`mem`. Rewrite `~/.tman/tman.kdl`'s queues
  (and any managed dev-setup block that deploys them) **before** installing this build, or every run
  that resolves the machine config is refused.
- **A run joins the machine's `default` queue when nothing else names one.** If
  `~/.tman/tman.kdl` declares `queue "default"`, a run whose alias, `.tman.kdl` defaults and
  `--queue` name no other queue joins it. This gives parallel agent worktrees one shared limit,
  where a per-directory `max-parallel` gives each worktree its own. `--no-queue`, or an alias's
  `no-queue true`, still opts a run out. Before this, of 3,055 records on one host exactly one
  joined a queue.

### Added
- **An alias can opt out of every queue with `no-queue true`.** The `tman <alias>` and `./<alias>`
  shim doors take no tman flags, so a dev server or watcher alias declares its own exemption rather
  than joining the machine's `default` queue and holding an admission for its whole life. It is
  refused together with `queue` or `exclusive`.
- **`--exclusive` / `exclusive true`.** An alias (or `--exclusive`) can declare that it runs alone
  in its queue — a perf audit: it waits for admitted work to finish, then holds the queue until it
  exits.
- **`tman hold --cores N --mem M [--pid P] [--queue Q]`.** Reserve a queue admission for the
  lifetime of a process tree tman did not start, so a client such as an agent runner books the cost
  it is about to incur without tman knowing what the work is.
- **Run records carry what they were admitted with.** `AdmittedCores`, `AdmittedMemMb`, `Exclusive`
  and `QueuedSeconds` say the cost a run was admitted at and how long it queued; `tman status` shows
  them.
- **Run records carry `CpuSeconds` and `PeakCores`.** Tree CPU seconds and the busiest interval in cores, from the samples the monitor already takes, so a scheduler can size a step's share from what it used last time.

### Fixed
- **A queue waiter that loses the gate lock retries it instead of parking ten seconds.** The gate
  is held across the orphan reap and a read of the whole run store, so a waiter woken by one
  release can lose the gate to another woken by the same event; it now retries, paced, rather than
  sleeping to the backstop when no event follows a lost gate. A queue event delivered after the
  waiter's wake is disposed no longer throws out of the file watcher — the late signal is ignored.
  And `tman run --alias <a> --exclusive` on an alias with `no-queue true` is refused (exit 127,
  naming the alias and both settings) instead of silently dropping `--exclusive`.

## [0.6.2] - 2026-10-05

### Added
- **Kernel-enforced limits: `limit-cpus` and `limit-mem`.** Unlike `max-mem` and `max-cpu`,
  which sample the tree once a second and cull it, these are held by the kernel and cannot be
  outrun between samples. `limit-cpus N` runs the tree on N CPUs through an affinity mask, so
  `nproc` and runners' worker pools see N; tman spreads concurrent runs over the least-held CPUs.
  `limit-mem M` is a hard ceiling for the whole tree: on Linux a systemd user scope (`MemoryMax`,
  no swap, `OOMPolicy=kill`), on Windows a Job Object; crossing it ends the tree and the run exits
  126. Without systemd, `cgroup "/sys/fs/cgroup/..."` in `~/.tman/tman.kdl` names a delegated
  cgroup — a container's own, or one an admin handed over — and tman makes each run's cgroup there
  itself; tman must run inside that subtree. Both limits are refused on macOS, and `limit-mem` is
  refused on a Linux machine with neither a systemd user manager nor a usable configured cgroup,
  with exit 127 before the run queues. Available as flags, in `defaults`, and in aliases.
- **`defaults` can name a queue.** `queue "compile"` in a `.tman.kdl` `defaults` block puts every
  run in the project in that machine-wide queue, including runs that no alias names: the PATH
  shims' `tman run -- go test`, the Claude Code hook's rewrite, and bare `tman run`. An alias's
  `queue` and `--queue` still take precedence. `--no-queue` keeps a long-lived run, such as a dev
  server, out of the queue.

## [0.6.1] - 2026-10-02

The first release of this work. `v0.6.0` was tagged, but its release build failed on a Windows
test race (fixed here), so nothing was published under that version.

### Changed
- **`tman kill all` kills only your own runs.** It used to kill every live run in the shared
  store, so an agent stopping its own CI run also killed sibling agents' runs on the same machine.
  `all` now means the same project root (nearest `.tman.kdl` above the cwd, else the cwd) and, when
  both sides carry one, the same agent session (`CLAUDE_CODE_SESSION_ID`). Runs left alone are
  counted in the output. `tman kill all --everywhere` restores the machine-wide kill but needs a
  controlling terminal (`/dev/tty`); without one it refuses with exit 77 and names the command a
  person runs. `tman kill <id|name>` is unchanged and prints the owner when it is outside your
  scope. `tman list` gains a PROJECT column. Runs recorded before this change are scoped by the
  directory they ran in.

### Added
- **Per-command help.** `tman <command> --help`, `-h`, and `tman help <command>` print that
  command's usage, flags, and exit codes. `tman help <alias>` shows what an alias runs, from which
  `.tman.kdl`, and under which caps. The overview is built from the same table, so the two cannot
  disagree. Help is answered before anything else runs: it creates no `~/.tman`, runs no sweep, and
  works with a read-only store.
- **Help is enforced harmless.** A test reads `Main`'s dispatch switch and requires every command it
  handles to have a help entry, then asks each for help in a populated project and checks no file
  changes. This is the guard on the 0.5.1 bug where `tman init --help` wrote a `.tman.kdl`.
- **macOS and Windows meter the whole process tree.** Off Linux a sample read the root process
  alone. A runner that forked its workers, or a shell wrapping the real job, could pin every core
  or fill memory unseen by `--max-cpu` and `--max-mem`, and `--stall` read the busy descendants as
  silence. macOS now walks the tree through libproc and reads each process's rusage. Its cpu
  times are converted from mach time, which is not nanoseconds on Apple silicon. Windows walks
  parent pids from a Toolhelp snapshot, counting a child only if it started after its parent, which
  guards against pid reuse. Process states, and with them the kernel-io-wait signal, remain
  Linux-only.
- **Named queues: one line shared by every project on the machine.** Buckets are per project, so
  three checkouts each running `cargo build` never saw each other. Declare a queue once in
  `~/.tman/tman.kdl` (`queue "compile" { max-parallel 1 }`) and join it from any project with
  `tman run --queue compile` or an alias's `queue "compile"`. Runs are admitted in arrival order,
  after their own bucket admits them. `tman list` shows each waiter's place (`queued #2`). Waiters
  report their position once a minute and give up after the queue's `queue-timeout` (8h by
  default). Ctrl+C or `tman kill` ends a waiter and moves the next one up. An undeclared queue is
  refused with exit 127, and nested runs join no queue.
- **A run waiting for a slot is visible and cancellable.** A run queued behind `max-parallel` had
  no record while it waited: `tman list` could not show it, `tman kill` could not reach it, and
  Ctrl+C ended it with no trace. A waiter whose first claim fails is now recorded as `queued`,
  under the id it will run with. `tman list` shows it with pid `-`, and `tman status` shows how
  long it has waited. `tman kill` and Ctrl+C end it as `killed` with exit 130, and its child is
  never started. A queue timeout is recorded the same way, with the reason. A waiter whose tman
  died is closed out by the next sweep. A run admitted at once writes no queued record, so the
  uncontended path costs nothing extra.

### Fixed
- **`tman init --help` no longer scaffolds a project.** `init`, `clean`, `list`, and `status`
  skipped any argument they did not know and then did their job. `init --help` wrote `.tman.kdl`
  (and shims with `--shims`), `clean --help` ran the sweep, and `clean --dry-run` would have too.
  An argument a command does not take is now refused with exit 127, pointing at that command's
  help, as `run` and `kill` already did.
- **A run store tman cannot write is explained, not a crash.** When `~/.tman` (or `TMAN_HOME`) was
  read-only, full, or not a directory — the everyday case is an agent sandbox such as Codex's
  workspace sandbox, which mounts `$HOME` read-only — every supervised command aborted with an
  unhandled-exception stack trace and exit 134 before the command ran. tman now prints what it
  could not write, why it needs to, and how to fix it (make the directory writable in the sandbox,
  or point `TMAN_HOME` at a shared writable directory), and exits 74. A child already started when
  its record could not be written, or whose store went away mid-run, is killed rather than left
  running where nothing can list, reap, or cap it.
- **Upgrading the Python package runs the new binary.** The launcher cached the downloaded binary at
  one unversioned path and returned it whenever it existed, so after `pip install -U tman` it kept
  exec'ing the version first downloaded. The cache is now `~/.cache/tman/<version>/`. The binary
  is published by an atomic rename, so concurrent first launches can no longer exec a
  half-written file. Only the binary is read out of the archive. A leftover
  `~/.cache/tman/tman` from older versions is unused and can be deleted.
- **A run that finishes inside its deadline is never reported timed out.** The monitor checked
  for exit only before each 1s tick, then judged the caps after the tick. A root that exited during
  that second was measured as if still running, so a run ending just before `--max-time` could be
  recorded `timedout` with exit 124. The same applied to stall and resource kills. The runner now
  re-checks for exit after every tick.
- **A run whose root exits no longer hangs on a leftover holding its output.** Monitoring stopped
  when the root exited, and tman then waited without limit for stdout and stderr to close. A
  background process that kept them open (`sleep 60 &`, `server &`) held the run, its slot, and
  its caller indefinitely, ignoring `--max-time`. Output now drains for at most 2s after the root
  exits. On Linux the processes still holding the run's pipes are then found through
  `/proc/*/fd` and killed. On macOS and Windows tman says the output is still held and stops
  waiting. Descendants that let go of the output are left alone.
- **Deadlines no longer move with the wall clock.** `--max-time`, `--stall`, the CPU interval, the
  queue timeout, and the `--replace` wait all subtracted `DateTime.UtcNow` readings. An NTP step,
  a WSL clock resync after sleep, or a changed date could kill a run early or push its deadline
  out indefinitely. They are now measured on the monotonic clock. Wall-clock time only stamps the
  record for display.
- **`tman kill` and `--replace` no longer lose the killed outcome.** Both saved the record as
  killed while its runner was still alive, and the runner then saved its own stale copy over it, so
  the killed run returned 137 and read as `exited` with no reason instead of `killed` and 130. A
  live runner is now the only writer of its record: the killer leaves the reason in
  `~/.tman/runs/<id>.kill` before it kills, and the runner finishes the run from it. The reaper
  follows the same rule and leaves a live runner's record alone. A run whose runner is already
  dead is still finished by whoever finds it, using the requested reason.
- **A program that cannot be started leaves a digest and a record.** Opening the run log clears the
  previous digest, and a start that failed after that only closed the log. A run that exited 127
  therefore left no `.fail.log`, which is how a pass looks, and no record for `tman status` to show.
  It is now recorded in a new `startfailed` state with the reason, and its digest says why it did
  not start.
- **A failed write to the run log no longer skips the digest and leaks the log's lock.** The first
  write error marked the log closed, so finishing the run returned early: the digest was never
  written, and the writer and the `.lock` were released only when tman exited. Capture now stops
  with one stderr line, and the run still finishes normally. The digest is written with a
  `capture: failed` line, and the lock is released.
- **`tman init --shims` shims the aliases the config defines.** With a `.tman.kdl` already in
  place it still named the shims after what project detection would scaffold, so a config with a
  `custom` alias got a `test` shim that could only fail with "alias not defined", and no `custom`
  shim. Shims and their `.gitignore` entries now come from the config on disk.
- **An alias program written as a relative path runs from the config's directory.** An alias
  already runs there, and its args are read from there, but `command "./tool"` was resolved
  against the caller's directory first — so `tman tool` from a subdirectory looked for
  `sub/tool` and exited 127. The program is now resolved against the directory the child runs in.
- **A cap that cannot be read is refused, not dropped.** `max-time "bogus"` in `.tman.kdl` parsed
  as no deadline, so the command ran unbounded, exited 0, and printed nothing. A setting tman did
  not know (`max_time`), one given twice or with no value, a second `defaults` block, and a
  duplicate alias were skipped the same way. Every one is now a config error naming the file,
  block, key, and value, with exit 127. The flags and the config now share one parser per cap, so
  `max-parallel -1` and `max-cpu NaN` are refused in the file as they already were on the command
  line, and a figure past the type's range (`--max-time 99999999999h`) is refused instead of
  crashing.
- **A truncated `.tman.kdl` is refused.** A file cut off inside a block parsed as if its closing
  brace were there, and an unterminated `/* ...` comment silently swallowed everything after it, so
  an alias could lose its caps — or its existence — to a bad save and still run. Both are now parse
  errors naming the offset where the block or comment opened, and tman exits 127. Every parse error
  in `.tman.kdl` or `~/.tman/tman.kdl` now names the file too, not just the offset.

## [0.5.1] - 2026-09-28

### Added
- **`tman probe --pid <pid> [--start-ticks <ticks>]`.** Answers, for a caller that recorded a pid of
  its own, whether that pid is still the process it recorded. It uses the identity check the
  reaper applies to run records: on Linux a zombie is gone and a start-tick mismatch means the OS
  reused the pid. The verdict is the exit code — 0 mine, 1 gone, 3 not mine, 127 bad arguments —
  and is printed too. A caller that keeps step records can now discount a dead or pid-reused step
  instead of blocking a restart on it. Read-only: no signal, no kill, no housekeeping sweep. Without
  `--start-ticks` a live pid counts as yours, and off Linux `--start-ticks` is refused because no
  ticks are recorded there.

## [0.5.0] - 2026-09-24

### Changed
- **`--max-cpu` meters the whole process tree on Linux.** The cull read the root process's own
  CPU time, so a test runner that forks workers, or a shell wrapping the real job, could pin every
  core while the root slept at 0% and the cap never fired. It now uses the same tree sample the
  stall check already takes, over the interval the two samples span. Off Linux the sample is
  root-only, as the platform note states, so nothing changes there.
- **An alias runs in its `.tman.kdl` directory.** `tman test` from a subdirectory found the root
  config by walking up and then ran the alias where the caller stood, so an alias written relative
  to the config — `dotnet test tests/X.csproj` — failed with a path error from anywhere but the
  root. `tman <alias>` and `tman run --alias` now set the child's working directory to the config's
  directory and record it as the run's cwd. A bare `tman run -- cmd` keeps the caller's directory.
- **`tman kill --stale-only` is removed, and `kill` refuses a flag it does not know.** The flag
  could never match: every command sweeps before it acts, so a run whose runner is dead is reaped
  before `kill` sees the live set. Removing it alone was not safe, because `kill` skipped any `--`
  argument it did not understand — `kill all --stale-only` read as `kill all` and killed the runs
  the caller was trying to keep. An unknown flag now refuses the command with exit 127, as `run`
  already does.
- **A queued run says once that it is waiting, and once when it got through.** It printed
  `slots busy, waiting...` on every 2s poll — 150 identical lines over a full five-minute queue,
  burying the child's own output once it started. It now prints one line when it first has to wait,
  carrying the queue timeout, and `slot acquired after Xs` when a slot is taken. A run that never
  waits prints nothing.
- **The reaper records a vanished child as killed, not exited.** A `running` record whose child was
  gone by the time the sweep found it was marked `exited` with no exit code, which the digest and
  `tman status` read as a normal finish. It is now `killed` with `child exit status unknown`, the
  same state and reason the runner writes for a child it cannot vouch for.

### Fixed
- **A recycled pid tman may not open no longer crashes every command on Windows.** When Windows
  handed a recorded pid to a process this user may not open, `Process.HasExited` threw
  `Access is denied` out of the sweep, so every command, `tman ls` included, died. Liveness and
  identity are now one check that reads such a pid as another process's run and moves on. Only the
  failures the runtime documents for a gone or foreign process count as a verdict; anything else
  surfaces instead of reading as a dead run.
- **A clock step no longer turns a live Linux run into an orphan.** Linux recomputes a process's
  wall-clock start from boot time on every read, so an NTP step or a WSL clock resync after sleep
  moved it past the 2s tolerance and the next sweep treated the live run as a reused pid. Runs now
  record the start in clock ticks after boot (`/proc/<pid>/stat` field 22) and compare those.
  Records written by an older tman have no ticks and still use the wall clock until they are
  pruned. A zombie now reads as gone rather than running.
- **A kill hits only the process that was checked.** The kill reopened the pid after the identity
  check. On Windows the check and the kill now share one handle, and Windows never reuses a pid
  while a handle to it is open. When part of a tree survives a kill, each failure goes to stderr:
  the reaper keeps the record running for the next sweep, `--replace` refuses to start beside the
  survivor, and `tman kill` exits 1.
- **A child exiting under the monitor no longer crashes it.** A memory read taken just as the child
  exited threw out of the monitor loop. A child that exits before its start time can be read is
  now recorded without one, instead of with the current time, which could have matched a later
  process.
- **Two unnamed runs of one command no longer write one log.** A named run is alone by its name
  lock, but `max-parallel 2` admits two `tman run -- npm test` at once, both keyed to
  `.tman/npm.log`, and the second open truncated the first run's capture while it was still being
  written. The log is now claimed through a sidecar `.tman/<alias>.lock`, held the same way as the
  store's locks and never removed for the same reason. The second claimant gets no log and says so
  on stderr: `tman: .tman/npm.log is held by a concurrent run; this run's output is not captured`.
  The log file itself could not be the claim: .NET maps every share mode except `FileShare.None`
  to a shared lock on Unix, and `FileShare.None` would shut out the agent tailing the log.
  The lock is held until the digest is written, so a run claiming the slug as another finishes
  cannot end up with that run's digest beside its own fresh log.
- **A nested run opens no log.** A supervised process that re-enters tman already claims no slot
  because it is the same work as its parent, but it still opened its own log, so `tman test`
  running `dotnet test` through a machine-level PATH shim left `.tman/dotnet.log` beside
  `.tman/test.log` — the same output twice, and the second file is the one an agent reads by
  mistake.
- **The interrupt handler is installed before the child exists.** The run record was saved before
  `Ctrl+C` was subscribed, so a signal landing in that window took the .NET default: tman died with
  exit 130, an empty stderr, and a record left `running`. The 0.4.0 fix for interrupted runs
  covered every moment after that window; this closes the window itself.
- **A bad `--max-cpu` or `--max-parallel` is reported by name.** Every other cap flag answered a bad
  value with `bad --flag` and exit 127; these two went through bare parsing, so a typo got the
  framework's generic message and an oversized `--max-parallel` got an unhandled overflow with a
  stack trace. Both now say `bad --max-cpu` / `bad --max-parallel` and exit 127. `--max-cpu` must be
  a non-negative number and `--max-parallel` a non-negative integer; a negative count of slots is
  not a count of slots.
- **`tman init --gitignore` no longer ignores a directory that shares an alias name.** The shim
  generator already skips a shim when a directory of that name exists, but the gitignore step still
  wrote `/name` for every alias, so any repo with a `test/` or `build/` directory had that whole
  tree silently dropped from git. The entry (and its `.ps1` / `.cmd` companions) is now skipped
  whenever the alias name is an existing directory; `/.tman/` is unaffected.
- **The KDL parser honours `/-` slashdash and refuses `key=value` properties.** `/-node ...`
  became a node literally named `/-node`, so a slashdash-commented alias stayed live, and
  `max-parallel=4` became a bare string argument nothing read, so a cap in property form was
  ignored without a signal. Slashdash now discards the next node or value as the spec intends, and
  a bare `ident=value` token fails with a message naming the `key value` form to write instead.
- **The npm, PyPI, and PSGallery manifests say 0.4.0.** They still said 0.3.0 after the tag moved;
  the publish workflow overwrites the field at release time, so nothing shipped wrong, but the
  checked-in files should state the version actually released.

## [0.4.0] - 2026-08-23

### Added
- **Run logs and failure digests.** A run governed by a `.tman.kdl` now writes its combined output
  to `.tman/<alias>.log`, and a run that does not pass writes `.tman/<alias>.fail.log` — the
  outcome, the command, every failure line in the log with its following context, and the tail.
  The console was previously the only place a suite's output went, so an agent that ran the tests
  and then compacted or handed off its context had no way back to *which* test failed except
  re-running the whole suite. Both files are cleared at the start of every run and the digest is
  deleted when a run passes, so a digest on disk always describes the most recent run of that
  alias; a stale one would read exactly like a real one. Failure lines are matched by shape
  (`FAILED`, `--- FAIL:`, `[FAIL]`, `Failed!`, `panic:`, `not ok`, `: error `, `×`, `●`), and a
  runner nothing matches degrades to the tail rather than to an empty file. `tman init --gitignore`
  now ignores `.tman/`.

### Fixed
- **An interrupted run no longer reports 0.** Ctrl+C reaches the child through the terminal at the
  same moment it reaches tman, and a test runner that traps SIGINT and shuts down cleanly exits 0 —
  which tman then passed through as if the run had finished. An interrupt is now handled like any
  other cancellation: the tree is killed, the record says `interrupted`, and the exit code is 130.
  A child whose exit status tman cannot read is reported the same way instead of defaulting to 0.

## [0.3.0] - 2026-07-26

### Added
- **`tman hook pretooluse` — a Claude Code PreToolUse hook.** PATH shims only cover commands typed
  in a project that has them installed; an agent that runs `npm test`, `go test`, `pytest` or
  `dotnet test` directly bypasses supervision entirely. Registered as a hook, tman rewrites those
  bare commands to run under `tman run` in projects it governs, so an agent's test run gets the
  same caps and reaping as yours. It **never blocks a command**: if anything about the rewrite is
  uncertain — no `.tman.kdl`, an unrecognised command, or a tman binary it cannot positively
  identify — it passes the command through untouched and says why on stderr. The rewrite targets
  this binary's own absolute path, so a hook installed from one tman cannot silently route work
  through another.

### Changed

- **The built-in `--stall` default is now `30m`, up from `60s`.** `stall` is a hang backstop, not a
  runtime budget, and 60s was only ever defensible as the latter. Across 959 supervised runs the
  60s guard fired 32 times and caught no actual hang; it killed `go build ./...` at 60s in
  directories with no `.tman.kdl` while the same command succeeded 14 times elsewhere, once taking
  75s. 0.2.0 scaffolded `30m` into new configs but left the built-in at `60s`, so the hazard
  survived on the two paths the scaffold does not reach.
  **A `.tman.kdl` that omits `stall` now resolves to `30m` as well** — omitting it meant no
  opinion, not a request for 60s. An explicit `stall`, an alias-level `stall`, and `--stall` are
  all unaffected, and widening a backstop cannot turn a passing run into a failing one. Use
  `--max-time` if you want a runtime bound.
- **The sweep no longer removes lock files, and `tman clean` no longer reports freeing them.** No
  unlink of a lock is safe, including one made while holding it exclusively: a run that opened the
  name a moment earlier takes the lock as the unlinker drops it and is then holding a file with no
  name, while the next arrival creates a fresh one. It also bought nothing — a lock whose owner is
  gone is taken over in place, because the kernel drops the hold when the process dies.
  `~/.tman/runs` therefore keeps one `.lock` per bucket it has seen for the name dedup, plus one per
  parallel slot that bucket has ever handed out — see **Documented** below for what that costs and
  how to clear it.
- **`tman run --replace` waits for the run it killed to release the name** instead of taking the
  name from it, and reports that it is not replacing anything if the lock is still held when the
  queue timeout runs out.
- **`tman init` no longer scaffolds a test alias that passes without running anything.** It wrote
  `echo "replace me"`, which exits 0, so a project that adopted tman and never edited the alias got
  a green suite that ran nothing — found byte-identical in 20 repos. When no test command can be
  detected, `tman init` now emits a commented-out template and no alias, so `./test` fails loudly
  with exit 127 naming the undefined alias instead of reporting a pass.

### Fixed

- **`tman clean` could report removals that never happened.** The delete helper swallowed a refused
  or lost-race delete while every caller counted the attempt, so the printed count could name files
  still on disk. It now reports whether it acted, and callers count only real removals.

- **`--max-parallel` did not bound runs that started at the same instant.** The gate counted the
  bucket's live runs and admitted the run when the count was under the limit. Every member of a
  fan-out read that count before any of them had a record to be counted, so all of them started:
  under a barrier-synchronised launch with `max-parallel 2`, three runs were observed overlapping.
  A run is now admitted by **holding** one of its bucket's slot files open exclusively, which only
  one runner can do, so simultaneous launches queue as configured. A slot is given up when the
  handle closes, which includes the runner dying and the kernel closing it — there is no stale-slot
  reclaim to lose a race in. Runs already inside a supervised tree (`TMAN_RUN_ID` set) still claim
  no slot.
- **Two runs of one `--name` could start at once.** The dedup gate broke a stale lock and created
  a fresh one — the sequence the parallel-slot gate above was fixed for, on the path that was left
  behind. Two runners each removed the file the other had just created and each held one of the
  two files answering to the name. A name is now claimed by holding its lock file open
  exclusively, as slots already were.
- **A record could throw `FileNotFoundException` out of the middle of a live run.** A run record's
  runner and another command's housekeeping sweep wrote it through the same temp path, so
  whichever renamed second found the file already gone.
- **`--stall` killed runs that were blocked on the kernel.** A process in uninterruptible sleep —
  waiting on disk or a network filesystem — produces no output and burns no CPU, so it looked
  identical to a hang and was killed at the stall bound. Kernel io-wait now counts as activity.
  Note the honest limit, documented rather than papered over: a process wedged in that state
  *permanently* now looks alive forever, and only `--max-time` bounds it.
- **A slot that could not be opened at all was reported as a busy slot.** An IO fault — no space,
  a missing directory, a dangling symlink — was indistinguishable from contention, so the run
  waited out its whole `--queue-timeout` and then blamed a full bucket for a problem that was
  nothing of the kind. The fault is now surfaced as itself.

### Documented

- **Where tman stops.** It supervises one machine — a laptop, or a department-sized CI host with a
  handful of runners — and is not a fleet scheduler. Stated in the README and on the docs site so
  the boundary is checkable rather than folklore.
- **What lock files cost, and how to clear them.** Nothing in tman removes a `.lock`; each occupies
  one filesystem block, so budget ~4 KB per bucket. A development machine settles at a few dozen
  kilobytes. A CI host whose workspace path carries a build number seeds a new bucket per build and
  accumulates on the order of 20 MB a year at twenty builds a day — clear it with
  `rm ~/.tman/runs/*.lock` while no runs are live. tman does not reclaim them itself: making that
  safe against a concurrent claim costs every `tman run` a store-wide lock, which is a bad trade for
  a few megabytes a year.

## [0.2.0] - 2026-07-25

Limits used to be counted across your whole machine and enforced by defaults that killed healthy
builds. Both are fixed, and the two together mean `tman run -- vite build` now works in a fresh
project with no configuration at all.

### Changed

- **`max-parallel` and dedup locks are now scoped per bucket, not machine-wide.** A run belongs to
  `<name>@<dir>` when named and `<command>@<dir>` otherwise, where `<dir>` is the `.tman.kdl`
  directory governing it. Previously two `dotnet test` runs in one checkout could starve an
  unrelated build in another until it hit the queue timeout, and `~/.tman/runs/test.lock` was a
  single global name, so running the `test` alias in one repo made every other repo's `test`
  refuse to start.
- **`max-cpu` and `max-mem` are no longer applied by default.** A build is supposed to saturate
  cores, and the old built-in `max-cpu 95` culled it with exit 126 after three seconds; the
  `max-mem 2048` default did the same to any bundler large enough to matter. Both still work as
  flags and config keys, and `tman init` now scaffolds them commented out. The built-in floor is
  now only stall detection plus bucket gating.
- **`--stall` requires silence *and* idleness.** The stall check samples the process tree's CPU and
  I/O, so quiet-but-working runs like `go test` and `dotnet build` are no longer killed for not
  printing anything. The kill message reports the tree's process count and states. **Linux only** —
  see the platform note below.
- **`--max-mem` measures the whole process tree** on Linux. It read the direct child's working set,
  which is the wrong process for any wrapper command — `npm run build` reported the npm shell's
  ~15 MB while node grew underneath, so the cap never fired on the run it existed to catch.
- **Run ages and sizes are formatted at human scale.** Ages used `mm:ss`, which wraps: a 90-minute
  run displayed as `30:00`, i.e. shorter than a 31-minute one.
- **`tman status` prints readable detail** instead of a single line of JSON. Use `--json` for the
  record, now indented and without `\uXXXX` escaping of ordinary quotes.
- **`tman clean` reports what it did** — orphans reaped, records pruned, locks freed.

### Added

- **Automatic housekeeping on every command.** Every invocation, including `tman list`, reaps
  orphans, prunes finished records past the retention window, and releases locks whose owning
  runner died. Old data no longer waits for someone to remember `tman clean`.
- **`retain` config key** (default `24h`) sets how long finished run records are kept.
- **`tman init` detects `build` and `typecheck` npm scripts.** A fresh Vite project previously
  produced a config containing only `lint`, so `tman build` printed usage instead of running.
  `dev`, `start`, and `preview` stay excluded on purpose — an idle server produces no output and
  no CPU, which is what the stall cap kills on.
- **Nested runs are tracked as one logical run.** A supervised process that re-enters tman (a PATH
  shim calling `tman` again) records its parent's id, renders indented in `tman list`, and no
  longer claims a second parallel slot.
- **`tman status` and `tman kill` accept an id prefix** of four characters or more, and `status`
  now resolves finished runs — previously it failed the moment a run exited, which is exactly when
  its detail is wanted.
- **`CHANGELOG.md`** and a documented release process.

### Fixed

- A runner killed mid-run no longer wedges its bucket. Locks now record their owning process, so a
  lock is broken only once its owner is provably gone — previously "no live run matches" was used
  as the staleness test, which is also what a run looks like in the instant between taking its
  lock and registering.
- Unreadable and off-schema record files are cleaned up. They were skipped by every reader and so
  were never revisited by anything, accumulating indefinitely.

### Platform note

Tree-walking needs `/proc`, so it is Linux-only. On macOS and Windows a sample sees the supervised
process alone: `--stall` falls back to output-only detection (as in 0.1.x), and `--max-mem`
measures the root process rather than the tree. Give quiet-but-busy runs a longer `--stall` on
those platforms.

### Upgrading

- **Existing `~/.tman` run records are discarded.** Records now carry a schema version, and v1
  records are dropped rather than half-read — a record deserialized to defaults has `Pid` 0, which
  the reaper would act on. Live runs started by an older tman are not supervised by the new one;
  let them finish or `tman kill` them before upgrading.
- **If you relied on the built-in `max-cpu 95` or `max-mem 2048`**, set them explicitly in your
  `.tman.kdl` `defaults` block. Configs that already set them are unaffected.
- **If you relied on `max-parallel` throttling your whole machine**, it now throttles per bucket.
  There is no machine-wide equivalent.

## [0.1.4] - 2026-07-24

### Added

- PowerShell `.ps1` shim alongside the extensionless and `.cmd` shims on Windows.

### Changed

- `max-time` dropped from the built-in and `tman init` defaults; it is opt-in.

## [0.1.3] - 2026-07-23

### Fixed

- Sub-megabyte `--max-mem` values round up instead of truncating to 0.
- Dedup race closed with an atomic name lock.
- `LastOutputUtc` reports the real value; reaping survives runner PID reuse.

## [0.1.2] - 2026-07-23

### Fixed

- `tman init` skips shim paths already taken by directories or foreign files.
- `--version` reads the assembly informational version.

### Changed

- The release pipeline runs the test suite before publishing native binaries.

## [0.1.1] - 2026-07-23

### Fixed

- The npm installer self-heals its binary download on first run.

## [0.1.0] - 2026-07-23

First release. Supervised process runs with wall-time, stall, memory, and CPU limits; orphan
reaping; dedup locks; parallel gating; `.tman.kdl` folder aliases with repo-root shims; NativeAOT
binaries for linux-x64, linux-arm64, win-x64, osx-arm64, and osx-x64, distributed via npm, PyPI,
PSGallery, and a shell installer.

[Unreleased]: https://github.com/standardbeagle/tman/compare/v0.23.0...HEAD
[0.23.0]: https://github.com/standardbeagle/tman/compare/v0.22.1...v0.23.0
[0.22.1]: https://github.com/standardbeagle/tman/compare/v0.22.0...v0.22.1
[0.22.0]: https://github.com/standardbeagle/tman/compare/v0.21.0...v0.22.0
[0.20.0]: https://github.com/standardbeagle/tman/compare/v0.19.0...v0.20.0
[0.19.0]: https://github.com/standardbeagle/tman/compare/v0.18.4...v0.19.0
[0.18.4]: https://github.com/standardbeagle/tman/compare/v0.18.3...v0.18.4
[0.18.3]: https://github.com/standardbeagle/tman/compare/v0.18.2...v0.18.3
[0.18.2]: https://github.com/standardbeagle/tman/compare/v0.18.1...v0.18.2
[0.18.1]: https://github.com/standardbeagle/tman/compare/v0.18.0...v0.18.1
[0.18.0]: https://github.com/standardbeagle/tman/compare/v0.17.0...v0.18.0
[0.17.0]: https://github.com/standardbeagle/tman/compare/v0.16.1...v0.17.0
[0.16.1]: https://github.com/standardbeagle/tman/compare/v0.16.0...v0.16.1
[0.16.0]: https://github.com/standardbeagle/tman/compare/v0.15.0...v0.16.0
[0.15.0]: https://github.com/standardbeagle/tman/compare/v0.14.0...v0.15.0
[0.14.0]: https://github.com/standardbeagle/tman/compare/v0.13.0...v0.14.0
[0.13.0]: https://github.com/standardbeagle/tman/compare/v0.12.1...v0.13.0
[0.12.1]: https://github.com/standardbeagle/tman/compare/v0.12.0...v0.12.1
[0.12.0]: https://github.com/standardbeagle/tman/compare/v0.11.1...v0.12.0
[0.11.1]: https://github.com/standardbeagle/tman/compare/v0.10.1...v0.11.1
[0.10.1]: https://github.com/standardbeagle/tman/compare/v0.10.0...v0.10.1
[0.10.0]: https://github.com/standardbeagle/tman/compare/v0.9.0...v0.10.0
[0.9.0]: https://github.com/standardbeagle/tman/compare/v0.8.3...v0.9.0
[0.8.3]: https://github.com/standardbeagle/tman/compare/v0.8.2...v0.8.3
[0.8.2]: https://github.com/standardbeagle/tman/compare/v0.8.1...v0.8.2
[0.8.1]: https://github.com/standardbeagle/tman/compare/v0.8.0...v0.8.1
[0.8.0]: https://github.com/standardbeagle/tman/compare/v0.7.17...v0.8.0
[0.7.17]: https://github.com/standardbeagle/tman/compare/v0.7.16...v0.7.17
[0.7.16]: https://github.com/standardbeagle/tman/compare/v0.7.15...v0.7.16
[0.7.15]: https://github.com/standardbeagle/tman/compare/v0.7.14...v0.7.15
[0.7.14]: https://github.com/standardbeagle/tman/compare/v0.7.13...v0.7.14
[0.7.13]: https://github.com/standardbeagle/tman/compare/v0.7.12...v0.7.13
[0.7.12]: https://github.com/standardbeagle/tman/compare/v0.7.11...v0.7.12
[0.7.11]: https://github.com/standardbeagle/tman/compare/v0.7.10...v0.7.11
[0.7.10]: https://github.com/standardbeagle/tman/compare/v0.7.9...v0.7.10
[0.7.9]: https://github.com/standardbeagle/tman/compare/v0.7.8...v0.7.9
[0.7.8]: https://github.com/standardbeagle/tman/compare/v0.7.7...v0.7.8
[0.7.7]: https://github.com/standardbeagle/tman/compare/v0.7.6...v0.7.7
[0.7.6]: https://github.com/standardbeagle/tman/compare/v0.7.5...v0.7.6
[0.7.5]: https://github.com/standardbeagle/tman/compare/v0.7.4...v0.7.5
[0.7.4]: https://github.com/standardbeagle/tman/compare/v0.7.3...v0.7.4
[0.7.3]: https://github.com/standardbeagle/tman/compare/v0.7.2...v0.7.3
[0.7.2]: https://github.com/standardbeagle/tman/compare/v0.7.1...v0.7.2
[0.7.1]: https://github.com/standardbeagle/tman/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/standardbeagle/tman/compare/v0.6.2...v0.7.0
[0.6.2]: https://github.com/standardbeagle/tman/compare/v0.6.1...v0.6.2
[0.6.1]: https://github.com/standardbeagle/tman/compare/v0.5.1...v0.6.1
[0.5.1]: https://github.com/standardbeagle/tman/compare/v0.5.0...v0.5.1
[0.5.0]: https://github.com/standardbeagle/tman/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/standardbeagle/tman/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/standardbeagle/tman/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/standardbeagle/tman/compare/v0.1.4...v0.2.0
[0.1.4]: https://github.com/standardbeagle/tman/compare/v0.1.3...v0.1.4
[0.1.3]: https://github.com/standardbeagle/tman/compare/v0.1.2...v0.1.3
[0.1.2]: https://github.com/standardbeagle/tman/compare/v0.1.1...v0.1.2
[0.1.1]: https://github.com/standardbeagle/tman/compare/v0.1.0...v0.1.1
[0.1.0]: https://github.com/standardbeagle/tman/releases/tag/v0.1.0
