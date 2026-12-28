#!/usr/bin/env python3
"""Swaps an old and a new tman back and forth at one path, on one store, while work runs, waits, is held and is reserved.

    swap.py --old <tman> --new <tman> [--swaps 20] [--only NAME]

The verdict comes from outside tman: each job writes when it began and ended, and the checks read those times. Small jobs that sleep;
nothing loads the machine. Exit 0: every check passed; 1: one failed; 4: a precondition did not hold, which is neither.
"""
import argparse, glob, json, os, shutil, signal, subprocess, sys, tempfile, threading, time
from datetime import datetime

CORES = 4
CONFIG = 'queue "default" { cores %d; mem "4g" }\nqueue "pg" { slots 1 }\n' % CORES
# a value no tman reads: the whole file is refused (a setting it does not know is only ignored)
UNREADABLE = CONFIG.replace("cores %d" % CORES, 'cores "as-many-as-there-are"')

failures = []


class Invalid(Exception):
    pass


def check(ok, what):
    print(("PASS: " if ok else "FAIL: ") + what, flush=True)
    if not ok:
        failures.append(what)


class Site:
    """A throwaway store, and the path a tman is installed at."""

    def __init__(self):
        self.dir = tempfile.mkdtemp(prefix="tman-swap-")
        self.home = os.path.join(self.dir, "home")
        self.jobs = os.path.join(self.dir, "jobs")
        self.tman = os.path.join(self.dir, "bin", "tman")
        for d in (self.home, self.jobs, os.path.dirname(self.tman)):
            os.makedirs(d)
        self.env = {k: v for k, v in os.environ.items() if not k.startswith("TMAN_")}
        self.env.update(TMAN_HOME=self.home, TMAN_HOST_LOAD="off", TMAN_DOCKER="off")
        self.procs = {}
        self.config(CONFIG)

    def config(self, text):
        path = os.path.join(self.home, "tman.kdl")
        with open(path + ".next", "w") as f:
            f.write(text)
        os.replace(path + ".next", path)

    def install(self, binary):
        """What an installer does: the new file beside the old one, then one rename."""
        shutil.copy2(binary, self.tman + ".next")
        os.replace(self.tman + ".next", self.tman)

    def ask(self, *args, by=None):
        return subprocess.run([by or self.tman, *args], env=self.env, cwd=self.jobs, capture_output=True, text=True, timeout=60)

    def start(self, name, args):
        log = open(os.path.join(self.jobs, name + ".log"), "w")
        self.procs[name] = subprocess.Popen([self.tman, *args], env=self.env, cwd=self.jobs, stdout=log, stderr=log, stdin=subprocess.DEVNULL)
        return self.procs[name]

    def run(self, name, seconds, cores, *flags):
        times = os.path.join(self.jobs, name + ".times")
        body = f'echo "$(date +%s.%N)" >> "{times}"; sleep {seconds}; echo "$(date +%s.%N)" >> "{times}"'
        return self.start(name, ["run", "--name", name, "--cores", str(cores), "--mem", "64m", *flags, "--", "sh", "-c", body])

    def times(self, name):
        try:
            with open(os.path.join(self.jobs, name + ".times")) as f:
                return [float(line) for line in f]
        except FileNotFoundError:
            return []

    def said(self, name):
        with open(os.path.join(self.jobs, name + ".log")) as f:
            return f.read().strip()[-600:]

    def records(self, by=None):
        r = self.ask("list", "--all", "--json", by=by)
        if r.returncode != 0:
            raise Invalid(f"list --json failed: {r.stderr.strip()}")
        return {x["name"]: x for x in json.loads(r.stdout)["runs"] if x.get("name")}

    def last_pass(self):
        """When a pass over some line was last begun, by the mark each leaves in the store."""
        return max((os.path.getmtime(p) for p in glob.glob(os.path.join(self.home, "**", "*-gate.arb"), recursive=True)), default=0)

    def until(self, what, look, seconds):
        end = time.time() + seconds
        while time.time() < end:
            if look():
                return True
            time.sleep(0.1)
        return False

    def queued(self, name):
        if not self.until(name, lambda: self.records().get(name, {}).get("state") == "queued", 15):
            raise Invalid(f"{name} is not queued: {self.said(name)}")

    def close(self):
        for p in self.procs.values():
            if p.poll() is None:
                p.send_signal(signal.SIGTERM)
        for p in self.procs.values():
            try:
                p.wait(20)
            except subprocess.TimeoutExpired:
                p.kill()
        shutil.rmtree(self.dir, ignore_errors=True)


def most_at_once(spans):
    """The largest sum of weights over spans (from, to, weight) at one moment."""
    now = most = 0
    for _, w in sorted([(a, w) for a, _, w in spans] + [(b, -w) for _, b, w in spans]):
        now += w
        most = max(most, now)
    return most


class Hold(threading.Thread):
    """A hold --wait, kept for a while and released by whichever tman is installed then."""

    def __init__(self, site, name, seconds):
        super().__init__(daemon=True)
        self.site, self.name_, self.seconds, self.span, self.problem = site, name, seconds, None, None
        self.start()

    def run(self):
        owner = str(os.getpid())
        # 60 s would be too short for a hold that waits the whole walk
        p = subprocess.run([self.site.tman, "hold", "--wait", "--cores", "1", "--mem", "64m", "--pid", owner, "--label", "hold=" + self.name_],
                           env=self.site.env, cwd=self.site.jobs, capture_output=True, text=True)
        if p.returncode != 0:
            self.problem = f"not admitted (exit {p.returncode}): {p.stderr.strip()[-300:]}"
            return
        began, hold = time.time(), p.stdout.strip().split()[-1]
        time.sleep(self.seconds)
        ended = time.time()
        r = self.site.ask("release", hold)
        self.span = (began, ended)
        if r.returncode != 0:
            self.problem = f"not released (exit {r.returncode}): {r.stderr.strip()[-300:]}"


def swaps(site, old, new, count):
    """Work of every kind under way at each of `count` swaps, forward and back."""
    small, joint, reserved, holds = [], [], [], []
    lost, moved, joined = [], [], {}
    met = {"running": 0, "waiting": 0, "held": 0, "reserved": 0}
    site.install(old)
    for n in range(count):
        forward = n % 2 == 0
        for i in range(3):
            small.append(f"small-{n}-{i}")
            site.run(small[-1], 3, 1)
            time.sleep(0.15)
        joint.append(f"joint-{n}")
        site.run(joint[-1], 1, 0.5, "--also-queue", "pg")
        holds.append(Hold(site, f"hold-{n}", 3))
        if n % 3 == 0:
            reserved.append(f"reserved-{n}")
            site.run(reserved[-1], 1, 3, "--reserve")
        time.sleep(1.5)

        site.install(new if forward else old)
        for by in (old, new):
            before = time.time()
            seen = site.records(by)
            after = time.time()
            for name in small + joint + reserved:
                t = site.times(name)
                r = seen.get(name)
                # running before this look began and after it ended: it must be on record, with its booking
                if t and t[0] < before - 0.5 and (len(t) == 1 or t[1] > after) and (r is None or r["state"] != "running" or not r.get("admittedAt")):
                    lost.append(f"{name} as {'old' if by == old else 'new'} saw it after swap {n}: {r and r['state']}")
                if r and r.get("queuedAt") and joined.setdefault(name, r["queuedAt"]) != r["queuedAt"]:
                    moved.append(name)
        waiting = [r for r in seen.values() if r["state"] == "queued"]
        met["running"] += sum(r["state"] == "running" and not r["hold"] for r in seen.values())
        met["waiting"] += len(waiting)
        met["reserved"] += sum(r["reserve"] for r in waiting)
        met["held"] += sum(1 for h in holds if h.span is None and h.is_alive())
        time.sleep(1)

    everything = small + joint + reserved
    ends = {name: site.procs[name].wait(300) for name in everything}
    for h in holds:
        h.join(300)
    final = site.records(new)
    print(f"swaps {count} ({(count + 1) // 2} forward, {count // 2} back); under way at the swaps: " + ", ".join(f"{v} {k}" for k, v in met.items()))
    print(f"runs {len(everything)}, holds {len(holds)}")
    if not all(met.values()):
        raise Invalid(f"no work of some kind was under way at a swap: {met}")

    bad = [f"{n} exit {c}: {site.said(n)}" for n, c in ends.items() if c != 0]
    check(not bad, f"runs ended by a swap: {len(bad)} {bad[:3] if bad else ''}")
    twice = [n for n in everything if len(site.times(n)) != 2]
    check(not twice, f"runs that did not run exactly once: {len(twice)} {twice[:5] if twice else ''}")
    unheld = [f"{h.name_}: {h.problem}" for h in holds if h.problem or h.span is None]
    check(not unheld, f"holds lost: {len(unheld)} {unheld[:3] if unheld else ''}")
    check(not lost, f"bookings lost: {len(lost)} {lost[:3] if lost else ''}")

    spans = [(*site.times(n), 1) for n in small] + [(*site.times(n), 0.5) for n in joint] + [(*site.times(n), 3) for n in reserved] if not twice else []
    spans += [(*h.span, 1) for h in holds if h.span]
    most = most_at_once(spans)
    check(most <= CORES, f"most cores at work at once: {most} of {CORES}")
    if not twice:
        slots = most_at_once([(*site.times(n), 1) for n in joint])
        check(slots <= 1, f"most holders of the one pg slot at once: {slots}")

    # runs of one size have one order: who joined first starts first
    passed = []
    for kind in (small, joint, reserved):
        # as times: tman leaves the zeros at the end of a fraction out, so the texts do not sort
        line = sorted((*(datetime.fromisoformat(final[n][at]) for at in ("queuedAt", "admittedAt")), n) for n in kind if n in final and final[n].get("admittedAt"))
        passed += [f"{b[2]} before {a[2]}" for i, a in enumerate(line) for b in line[i + 1:] if b[1] < a[1]]
    check(not passed and not moved, f"places in line lost: {len(passed) + len(moved)} {(passed + moved)[:5] if passed or moved else ''}")


def unreadable_config(site, old, new):
    """A config neither tman can read, written while a run of the older one is in line and the newer one is in place."""
    site.install(old)
    site.run("holder", 6, CORES)
    if not site.until("holder", lambda: site.times("holder"), 15):
        raise Invalid("the holder did not start")
    site.run("waiter", 0, 1)
    site.queued("waiter")
    site.install(new)
    # a pass by the new tman, so that both have kept a copy of the config
    site.ask("run", "--cores", "1", "--mem", "64m", "--queue-timeout", "1s", "--", "true")
    site.config(UNREADABLE)
    got = site.until("waiter", lambda: len(site.times("waiter")) == 2, 45)
    check(got, "a run in line under the older tman starts after the config became one neither can read")


def no_tman_at_the_path(site, old, new, broken, what):
    """The waiter is the newer tman's; what is at its path cannot make a pass for it."""
    site.install(new)
    site.run("holder", 25, CORES)
    if not site.until("holder", lambda: site.times("holder"), 15):
        raise Invalid("the holder did not start")
    site.run("waiter", 0, 1)
    site.queued("waiter")
    # past a pass it started from its path: until then it has not read that path, and passes by itself whatever is there
    joined = site.last_pass()
    if not site.until("waiter", lambda: site.last_pass() > joined, 20) or site.times("waiter"):
        raise Invalid("the waiter made no pass of its own while it waited")
    with open(site.tman + ".next", "w") as f:
        f.write(broken)
    os.chmod(site.tman + ".next", 0o755)
    os.replace(site.tman + ".next", site.tman)
    got = site.until("waiter", lambda: len(site.times("waiter")) == 2, 45)
    check(got, f"a run in line starts with {what} at tman's path")


def config_next(site, old, new):
    """A changed budget is the next decision's, for a run that already waits."""
    site.install(new)
    site.run("holder", 25, CORES)
    if not site.until("holder", lambda: site.times("holder"), 15):
        raise Invalid("the holder did not start")
    site.run("waiter", 0, 1)
    site.queued("waiter")
    site.config(CONFIG.replace(f"cores {CORES}", f"cores {CORES + 1}"))
    got = site.until("waiter", lambda: site.times("waiter"), 15)
    check(got and len(site.times("holder")) == 1, "a run in line starts on a raised budget, with no restart and beside the run that was there")


SCENARIOS = {
    "swaps": lambda s, o, n: swaps(s, o, n, OPTIONS.swaps),
    "unreadable-config": unreadable_config,
    "no-program": lambda s, o, n: no_tman_at_the_path(s, o, n, "\0not a program\n", "no program"),
    "refusing-program": lambda s, o, n: no_tman_at_the_path(s, o, n, "#!/bin/sh\nexit 64\n", "a program that refuses the pass"),
    "config-next": config_next,
}

parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
parser.add_argument("--old", required=True)
parser.add_argument("--new", required=True)
parser.add_argument("--swaps", type=int, default=20)
parser.add_argument("--only", choices=SCENARIOS, action="append")
OPTIONS = parser.parse_args()


def main():
    old, new = os.path.abspath(OPTIONS.old), os.path.abspath(OPTIONS.new)
    versions = [subprocess.run([b, "--version"], capture_output=True, text=True).stdout.strip() for b in (old, new)]
    print(f"old: {versions[0]}   new: {versions[1]}")
    if not all(versions) or open(old, "rb").read() == open(new, "rb").read():
        print("invalid: two different tmans are needed")
        return 4
    for name in OPTIONS.only or SCENARIOS:
        print(f"== {name}", flush=True)
        site = Site()
        try:
            SCENARIOS[name](site, old, new)
        except Invalid as e:
            print(f"invalid: {e}")
            return 4
        finally:
            site.close()
    print(f"SWAP RESULT: {len(failures)} failed ({versions[0]} and {versions[1]})")
    return 1 if failures else 0


sys.exit(main())
