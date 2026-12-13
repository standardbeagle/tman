# Storage and retention

What tman keeps on disk, how long it keeps it, and who reads it. This is the design that the archive
split (`fix/store-archives-finished-runs`), the retention and `tman storage` work, and the lightweight
waiters (`feat/lightweight-queued-runs`) share. Where it says **[archive]**, **[retention]** or
**[waiters]**, that piece belongs to that change.

## Why this exists

On 2026-12-12 build3 (a shared 31-core / 28 GB fleet runner) had its swap 100% full. `~/.tman/runs`
held 4,321 record files (26 MB). Six were live. Every queued `tman run` parsed all of them on every
wake of its admission loop, and each of about 28 waiters held 51-81 MB of RSS from that parsing,
against about 25 MB on a small store. The memory the waiters held blocked the queue they were
waiting in.

A sample of that store:

| kind | count | bytes | note |
|---|---|---|---|
| `runs/*.json` | 4,321 | 26 MB | 6 live; the rest finished, kept 24 h. Mean 3.1 KB, max 28 KB |
| command + args in a record | | mean 961 B, max 24 KB | fleet-run embeds its whole wrapper script |
| `runs/*.lock` | 822 | ~0 | one per bucket, slot and queue gate seen |
| `runs/*.kill` | 88 | small | kill requests, most for runs long finished |
| `history/*.jsonl` | 1,996 | 8.6 MB | per-key prediction history, capped at 2,000 keys × 32 lines |

The hub this was written on also had six `~/.tman/host-cpu.<pid>.tmp` files, left by processes
killed between a write and its rename. Nothing removes them.

The rule that follows from this is that **work that repeats while a run waits reads only live
state.** History is read by commands a person or a supervisor runs on purpose, and it is read
through a summary, never by opening every record.

## Principles

1. **Live and history live apart.** A path that repeats (each admission attempt, each reap, each
   booking) must not be able to reach history, even by accident. Keeping them in separate
   directories, each read by its own API (`Store.LoadLive()` and `Store.LoadAll()`), makes that hold
   by construction, not by a filter someone has to remember.
2. **Keep what is evidence, summarise what is not.** A failure's log and record explain the failure,
   so they are kept for the retention window. A success needs a compact summary (what ran, where,
   how long, how much), not its full output or its full record.
3. **Every kind has a hard cap**, per kind and per host. Past the cap, the oldest or least valuable
   entries go first. Age is not the only bound: a busy host can make a day's worth of data
   arbitrarily large.
4. **Writes are staged.** Each write goes to a temp file, is verified, then renamed into place. A
   failed write is rolled back, leaves no temp file behind, and is said on stderr once. Free space is
   checked before a write that is optional (archive, summaries, logs). A run's own live record is not
   optional: it is saved or the run refuses to start (`Store.Unwritable`, exit 74). A save whose
   rename is refused because another process holds the record open (on Windows, any reader that does
   not share delete) is waited out with backoff, for up to `Store.SaveBudget` (10 s). A live run's
   heartbeat waits `Store.HeartbeatBudget` (2 s) and then defers to the next heartbeat (`Store.SaveLive`):
   the command keeps running, and the run ends as unrecorded only when its record stays held for
   `Runner.DefaultHeldRecordGrace` (1 min) in a row. A store that cannot take the temp file is
   refused at once, as before. **Anything outside tman that reads the store must open with
   FILE_SHARE_DELETE** (`FileShare.ReadWrite | FileShare.Delete`), or read `tman list --json` instead;
   PowerShell's `Get-Content` does not share delete.
5. **Migrations are crash-safe and bounded.** A crash can leave a duplicate but can never lose
   anything. One process moves at most a batch, so no single tman call stalls on a migration.
6. **Leftovers are reaped.** This covers temp files from killed writers, stale locks, dead runs'
   scratch directories, and kill requests for runs that have ended.

## Data kinds

### 1. Run records

**Where:**

- `~/.tman/runs/<id>.json` holds the live records.
- `~/.tman/runs/done/<id>.json` holds the full records of finished runs **[archive]**.
- `~/.tman/runs/done/index.jsonl` holds one summary line per finished run **[archive]**.

**Live** means queued or running, plus a finished record that live work still needs: a run that
started a child and whose containers are still owed a sweep (`Containers.Unswept`). The sweep and a
nested run's outer run find those records among the live ones. Everything else is **history**
(`Store.Archivable`).

**Why a subdirectory of `runs/`.** The archive is on the same filesystem, so a record moves into it
by one rename and never by a copy across devices. Every existing enumeration of the store is
`runs/*.json` in the top directory only. That includes an older tman's admission and prune, the
peer-surface read (`Capacity.ReadPeerStore`), the lock sweep and `tman watch`. All of them stop
paying for history without being changed, and the queue's event-file watchers are not recursive, so
the move adds no extra wake-ups.

**The move**, `Store.ArchiveOne`, under `runs/archive.lock`:

1. Read and parse the live file. Skip a record that is unreadable, from another schema, or not
   archivable. Unreadable and off-schema records stay where `Prune` ages them out.
2. Append the summary line to `index.jsonl` (see below).
3. Write the archive copy to `done/<id>.json.<pid>-<tid>.tmp`, fsync it, then rename it to
   `done/<id>.json`.
4. Rename the live file over the archive copy. A newer finished version that another writer saved in
   between is what lands. A delete would have lost that version.
5. Delete the run's `.kill`. A kill request for a run that has ended is moot.
6. Set the archive file's mtime to the record's heartbeat. That lets retention age the archive
   without opening any file.

A crash between steps 3 and 4 leaves the record in both places. A crash before step 3 leaves it
live. There is no window in which it is in neither place. Every reader takes the **live copy** of a
duplicate, and the next sweep moves it again.

**When it moves:**

- **At the end of a run.** `Store.Save` of an archivable record first lands the record live (so a
  crash never leaves the live copy older than the archived one), then archives it. It tries the
  archive lock briefly (5 × 10 ms). If a migration holds the lock, the record stays live and is
  moved by that migration or by the next sweep.
- **In every command's sweep.** `Reaper.Sweep` calls `Store.ArchiveFinished()` first, so the reads
  that follow see live records only. A sweep moves at most 500 records or spends at most 2 s,
  whichever comes first. If another tman holds the lock, the sweep leaves the work to it rather than
  waiting. When there is nothing to move, the cost is one listing of the live directory.

**Rollout.** An older tman still running during a rollout writes finished records into `runs/` as
it always has, and the next new tman moves them. An older tman's `ls --all` does not see the
archive. That is the only regression during a mixed rollout, and it ends when the rollout does.

**Readers:**

| reader | needs | reads |
|---|---|---|
| admission attempt (`Admission.TryAdmit`), position, reservation | live | `LoadLive` |
| reaper (`ReapOrphans`, `LiveRuns`), housekeeping sweep | live | `LoadLive` |
| capacity (`Capacity.OwnPeerWork`), host-load publish | live | `LoadLive` |
| confinement CPU choice | live | `LoadLive` |
| containers (sweep, `AfterRun`, `Pending`) | live, plus an ended parent by id | `LoadLive`, then `Store.Load(id)` for an id not among them |
| hold transfer, `tman hold` events, `tman queue`, lock sweep | live | `LoadLive` |
| `tman watch` | live, plus the end of a run that was archived between two passes | its own scan of `runs/`, then `Store.Load(id)` for a record that disappeared |
| `tman list` | live | `LoadLive` |
| `tman list --all`, `tman status` (counts) | history | index **[archive]**; today `LoadAll` |
| `tman status <id>`, `Reaper.Resolve` | one run, ended or not | index to find the id, then that one record **[archive]**; today `LoadAll` |
| admission cost fallback (`Admission.Uncapped`, no `History` key yet) | history of one bucket | index filtered by group **[archive]**; today `LoadAll(where)`, filtered while it streams |
| `tman predict`, cost prediction | per-key history | `history/<key>.jsonl`, never the run records |

`LoadAll` stays available as the full read (live plus archive, de-duplicated with the live copy
winning) for tests and for the rare caller that needs a whole record. A caller with a filter passes
it to `LoadAll(where)`, so the archive is never held in memory all at once.

**The summary index** (`runs/done/index.jsonl`) **[archive]** has one JSON line per finished run,
written before the full record is moved:

```json
{"id":"…","name":"test","alias":"test","group":"test@/repo","queue":"default","project":"/repo",
 "host":"build3","state":"exited","exit":0,"started":"…","ended":"…","wall":151.9,"cpu":204,
 "peakMemMb":3396,"cores":4,"memMb":4096,"cmd":"bash -c …(truncated)","cmdHash":"9f2c…",
 "labels":{"repo":"…"},"killReason":null}
```

- `cmd` is a display label cut to 160 characters. `cmdHash` (sha256, 16 hex) identifies the full
  command line, so fleet-run's wrapper script (often more than 1 KB, up to 24 KB) is never copied
  per run. Runs of the same command share a hash.
- A summary is about 400-600 B, against a mean of 3.1 KB for a full record.
- The index is append-only while the archive lock is held, so it has one writer. A reader streams it
  line by line, keeps only the lines its filter wants, and de-duplicates by id (the last line wins).
  A torn last line (from a crash) is skipped.
- Retention compacts the index: it rewrites it to a temp file, fsyncs, and renames, dropping lines
  past retention or over the cap and duplicate ids. This runs under the archive lock.

**Retention [retention]:**

| what | kept | cap per host |
|---|---|---|
| live records | while live | none (bounded by the work) |
| full record of a **failure** (exit ≠ 0, killed, timed out, culled, start failed) | `retain` (24 h) | 64 MB of `done/*.json`, oldest out |
| full record of a **success** | `retain-success`, default 1 h, so `tman status <id>` right after a run still shows everything | inside the 64 MB above |
| summary line | `retain-summary`, default 7 d | 16 MB; oldest out on compaction |

`Prune` ages the archive by file mtime (the heartbeat) without parsing. An unreadable file or a
leftover `.tmp` in `done/` follows the same age rule.

### 2. Run logs and output captures

**Where:** `<project>/.tman/<slug>.log` (the full combined output of the **last** run of that slug),
`<slug>.fail.log` (the failure digest, present only after a failing run), and `<slug>.lock`. The
slug is the alias, the name, or the command label (`RunLog.Open`).

**Today:** one log per slug, truncated at the start of every run, capped at 64 MB with a 512 KB
tail ring past the cap. The digest is deleted when a run passes. Slugs from unaliased commands are
never removed, and neither are their `.lock` files.

**Policy [retention]:**

- **Success:** at close, cut the log to a bounded tail (the last 256 KB, written whole through a
  temp file and a rename) so that `tail` of the last run still works. The digest is already deleted.
- **Failure:** keep the full log and the digest as evidence. A failure is **superseded** by the next
  pass of the same slug, which truncates it (that happens already). A failing log not superseded
  within 7 days is cut to its tail. Its digest stays until superseded or the project cap evicts it.
- **Per project cap:** 256 MB across `.tman/*.log`. Past it, evict in this order: success tails,
  then the oldest failure logs (keeping their digests), oldest first. A slug log untouched for 30
  days goes, together with its digest and its `.lock` (a lock outside `runs/` is never claimed by a
  sweep, so the `.lock` can go only together with its slug, under that slug's lock).
- The summary line in the index records the log's path, so `tman status <id>` and `ls` can name it
  while it is still the last run of that slug.

### 3. History (`~/.tman/history`)

One `<hash>.jsonl` per prediction key, with the last 32 finished runs (about 250 B a line). Keys
unused for 30 days go, and at most 2,000 keys are kept, oldest first (`History.Sweep`, hourly). That
bounds it at about 16 MB. build3 had 8.6 MB. This is already the index `predict` reads: per key and
per pool by glob, never by run record. **Policy:** unchanged, plus a byte cap of 16 MB enforced in
the same sweep **[retention]**.

### 4. Locks, kill requests, event files

- `runs/*.lock` (names, slots, queue gates): unlinked only by `LockSweep` under the store-wide guard,
  once unclaimed past `retain`. Windows leaves them in place (see README "Housekeeping"). There is no
  cap: they are bounded by the buckets that were active in the last day.
- `runs/<id>.kill`: deleted when its run is archived **[archive]**. Otherwise it ages out with
  `retain`, as before.
- `runs/*-gate.evt`: one per queue, a few bytes. Kept.
- `runs/archive.lock`: the archive's own lock. Kept, like every lock file.

### 5. Other files under `~/.tman`

| file | what | bound | policy |
|---|---|---|---|
| `host-cpu` | the last CPU sample | 1 file | keep |
| `host-cpu.<pid>.tmp` | a killed writer's temp file | **unbounded today** | reap `*.tmp` under the root older than 1 h in the sweep **[retention]** |
| `host-load.json`, `peer-load.json` | host readings | 1 file each | keep |
| `peer-finished.txt` | peer ids already read as finished | the size of the peer's live directory (the peer's archive takes the rest out of its listing) | keep |
| `ceiling-overrides.jsonl` | run-ceiling override log | **unbounded today** (append-only) | cap at 1 MB: on overflow, rewrite to keep the newest half **[retention]** |
| `runs/containers.checked`, `runs/containers.backoff` | stamps | 1 file each | keep |
| `history/.swept` | sweep stamp | 1 file | keep |
| private temp dirs (`PrivateTmp`, under the system temp root) | a run's scratch | per live run | already reaped when the owner is gone (`PrivateTmp.Sweep`) |
| `tman.kdl`, backups | config | user's | never touched |

### 6. Watch state, timings, flakes

`tman watch` keeps nothing on disk. It holds one entry per file in `runs/`, which is now bounded by
live work. tman has no `timings` or `flakes` command. Those reports belong to the projects that call
tman (BeagleTerm's `scripts/test-timings.ps1` and `flake-report.ps1` read their own
`test-results/`). If tman grows such a command, it reads the summary index or `history/`, never the
records.

## Space checks and failure handling

- Before an optional write (an archive copy, an index append, an index compaction, a log tail
  rewrite), check free space on the target's volume. Below 64 MB free (or 1% of the volume, whichever
  is larger), skip the write and say so once per process on stderr. An archive copy that is skipped
  leaves the record live, which is correct, only slower. **[retention]**
- Each write is staged to a temp file and renamed into place. A failure deletes its own temp file in
  a `finally` block. A crash's temp file is reaped by age.
- Every prune and compaction counts only what it actually removed (`Store.Delete` returns whether
  the file went).

## The one-time migration at upgrade

The first new tman on a host moves the finished records already in `runs/` into `runs/done/`. It
writes each one's summary line, then moves it as described above, 500 records or 2 s per process,
under `runs/archive.lock`. With many tman processes starting at once, one does the work and the rest
skip. Older binaries keep working throughout. The migration is idempotent and needs no version
stamp: it is simply what every sweep does with a finished record it finds live. build3's 4,315
finished records move in about nine sweeps, which means within seconds on a busy host.

**[retention]** adds compaction: a success older than `retain-success` gets its summary line written
and its full record deleted instead of moved. `tman clean` reports what the pass did, for example
`moved 500 records to the archive, compacted 3,800 (11.2 MB freed)`.

## `tman storage` [retention]

```
$ tman storage
kind              files     size     cap      policy
live records          6    18 KB        -     while queued or running
archived records    412   1.9 MB    64 MB     failures 24h, successes 1h
run summaries     4,321   2.2 MB    16 MB     7d
history keys      1,996   8.6 MB    16 MB     30d unused, 2000 keys
locks               822     0 B         -     unclaimed 24h
run logs (this project)  14   3.1 MB   256 MB  success: 256 KB tail; failure: kept until passed, 7d
last prune: 2026-12-12 12:51:03 (2 min ago): 31 records, 1.2 MB freed
```

`--json` gives the same data as one document. The last prune comes from a stamp file that `Prune`
writes (`runs/prune.last`: time, counts, bytes).

## Retention as implemented [retention]

Where the design above left a choice open, or was wrong for this part, this is what the code does
(`Retention.cs`, `Staged.cs`, `StorageReport.cs`).

- **Cadence.** The retention pass runs from every command's sweep at most once per 15 minutes,
  gated by the write time of `runs/prune.last`, which the pass touches before it starts so the tman
  calls that start together do not all run it. `tman clean` forces it. A success's full record
  therefore lives `retain-success` plus up to 15 minutes.
- **Success or failure, without opening records.** The archive is aged by file mtime as designed. To
  tell a success from a failure, the pass reads the index, and parses only the lines whose id
  (found by a plain string search) names a record it must judge. A record with no index line is
  read once. **A success with no summary line is not compacted**: its record is all that is left of
  it, so it ages out with `retain`. The index line is read by field name in either case (`Id` or
  `id`, `State` as a number or a name, `HeartbeatUtc` or `ended`), so retention does not depend on
  the rest of the summary's shape.
- **Archive cap order (64 MB).** Unreadable records, then successes, then failures that a later
  pass of the same group superseded, then failures that a newer failure of the same group repeats,
  then the rest; oldest first within each. Superseded and repeated failures are dropped early only
  under cap pressure. Inside the cap a failure keeps its full record for `retain` (24 h), as the
  table says. The brief's "deduplicated, aged out once a pass supersedes it" is applied in full to
  **logs** (one log per slug, which a pass replaces) and to records as this eviction order.
- **Index compaction** drops torn lines, all but the last line of an id, and lines past
  `retain-summary`, then the oldest lines over 16 MB. It never drops a line whose full record is
  still in `done/`. It rewrites the index only when it is over its cap or its oldest line is past
  the window by a seventh of the window (a day of 7 d). A busy host therefore rewrites it about once
  a day, not every pass. `tman clean` always reads it and rewrites it if anything is to go. If the
  index changed size while it was read, it is not replaced.
- **Order in the sweep.** Retention runs after `Store.Prune`, which owns the `retain` age-out of the
  live and archived records. Retention trims successes to their summaries and holds each kind to its
  cap.
- **Windows in `.tman.kdl`.** `retain-success` and `retain-summary` are new keys beside `retain`.
  Durations take `d`. A success is never kept longer than `retain`, and a summary never shorter
  than it: both are clamped.
- **Kill requests** with no live record are reaped after 1 h (the age guard), not only at archive
  time or after `retain`.
- **Temp files.** `*.tmp` older than 1 h anywhere under the store (4 levels deep) and in a
  project's `.tman/`.
- **Run logs.** A passing run's log is cut at close, under its slug lock, to 256 KB **including**
  the one-line header that says so. That way the next sweep finds it within the bound and leaves it
  alone. Each run's close also sweeps its project's other slugs, each only under its own lock, and
  a slug a run holds is skipped. On Windows a lock opened exclusive cannot be unlinked, so an
  unused slug's lock is released first and then removed.
- **Ceiling overrides** are appended and capped under `~/.tman/ceiling-overrides.lock`. Past 1 MB
  the log is rewritten to its newest half from a line boundary. If the lock stays held for 1 s the
  override is still appended: losing the record is worse than a log briefly over its cap.
- **History** gets its 16 MB byte cap in the retention pass (newest kept), beside `History.Sweep`'s
  key count and age bounds.
- **Space.** A volume whose free space cannot be read is not treated as full: an unknown is not a
  refusal, and every guarded write is staged anyway. Deletes are never gated, so a full disk still
  gets what is due removed. A skipped or failed rewrite is said once per process on stderr.
- **Migration compaction.** It happens in the sweep's move (`Store.ArchiveFinished` →
  `ArchiveOne(compact: true)`), not in the move at a run's own save, whose heartbeat is fresh. The
  summary line is appended and fsynced, and then the live record is deleted. A crash between the two
  leaves the record live with its line written: the next sweep appends a second line for the id and
  deletes the record, and index compaction drops the duplicate (the last line wins until then). A record
  already archived with the same bytes (a move cut short after the copy) is not compacted: it finishes
  its move without a second index line (the archive's rule), and the archive's own pass trims it. The
  archive's move also checks space first (twice the record plus 4 KB). A short volume leaves the
  record live and is said once.
- **Never the real store from a test.** Inside a test host, retention (the pass and the
  migration's compaction) refuses a store that TMAN_HOME does not name. On 2026-12-12 a testhost that
  reached the store after a test had unset TMAN_HOME again ran the pass against build3's live
  `~/.tman`, which deleted 306 archived success records (their summary lines kept). The suite's
  throwaway default (`NeverTheRealStore`) is the first lock; this is the second.
- **`tman storage`** has a `count` column rather than `files`, because summaries are lines. It adds
  `ceiling overrides`, `other` (stamps, host readings, config) and a `free:` line for the store's
  volume. The JSON form (schema 1) has `kinds[]` (`kind`, `label`, `files`, `bytes`, `capBytes`,
  `policy`), `storeBytes`, `policy` (every window and cap), `volume`, and `lastPrune` (the stamp:
  `at`, `tookMs`, `forced`, `files`, `bytes`, `compacted`, `evicted`, `indexCompactedUtc`, `kinds[]`).

## Tests that hold this

- A synthetic store of 10,000 archived records. The live path (`LoadLive` plus an admission attempt)
  allocates the same with or without them. **[archive]**
- Migration crash safety: a crash between the archive copy and the live removal leaves a duplicate,
  the live copy is read, and the next pass leaves exactly one archived copy. **[archive]**
- Concurrent starters neither lose a record nor move it twice. **[archive]**
- The index stays correct: every archived record has exactly one effective summary line,
  de-duplicated by id, and a torn last line is skipped. **[archive]**
- Caps evict oldest first and count only what went; staged writes leave no temp file after a
  failure. **[retention]**
