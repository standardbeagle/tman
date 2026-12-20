#!/usr/bin/env python3
"""Writes admission_lane.kdl, and first proves its pass guards against an oracle of Arbiter.PassHeld.

    python3 tests/Statewalk/models/admission_lane.py > tests/Statewalk/models/admission_lane.kdl
    python3 tests/Statewalk/models/admission_lane.py walks > <scenarios>.feature

The second admission model (admission.py is the first, and says why a pass is one action per outcome): the light lane
beside an exclusive run, start-now, measured admission and the guard.
"""
import itertools, re, sys
from collections import namedtuple
from walks import Space, walks, feature

MODES = ("Off", "On")
GUARDS = ("Calm", "Short", "Full", "Noticed", "Reopening", "Used")
BOOKERS = ("Shared", "Exclusive", "Open")
SEATS = ("Empty", "Taken")
WAITER = ("Absent", "Waiting", "Asked", "Running")
LIGHT = ("Absent", "Waiting", "InLane", "Beside")
SOLE = WAITER                # the exclusive waiter e
LANE, SEATED = 4, 3          # LightLane.MaxConcurrent, and the seats the three runs of `seats` take

World = namedtuple("World", "mode guard booker seats w1 l1 l2 e hr")
START = World("Off", "Calm", "Shared", "Empty", "Absent", "Absent", "Absent", "Absent", "Absent")


def oracle(w):
    """One pass over the line w1, l1, l2, e, as Arbiter.PassHeld makes it: {instance: its new state} of the admitted."""
    out = {}
    if w.guard in ("Short", "Full", "Used"): return out             # an enforced gate refuses every waiter, light or not
    room_open = w.guard != "Noticed"                                # trouble judged and not enforced closes the measured room alone
    seated = (SEATED if w.seats == "Taken" else 0) + [w.l1, w.l2].count("InLane")
    for x in ("w1", "l1", "l2"):
        s = getattr(w, x)
        if s not in ("Waiting", "Asked"): continue
        if w.guard == "Reopening" and out: break                    # the reopening step's one admission is taken
        if w.booker == "Exclusive": continue                        # nothing but a hold starts while an exclusive run is admitted
        # past the bookings on the measured room (which fits w1 and every light run here), or by bookings once nobody books q
        ordinary = w.booker == "Open" or (room_open and (s == "Asked" or w.mode == "On"))
        if x == "w1":
            if ordinary: out[x] = "Running"
        elif seated < LANE:                                         # the light lane: past the line and the bookings
            out[x] = "InLane"; seated += 1
        elif ordinary: out[x] = "Beside"                            # no seat left: a waiter like any other
    # an exclusive waiter starts, asked to start now or not, once no run that ends by itself is admitted: not the holder, not x, not
    # a run that started before or in this pass (a hold never ends by itself, and is not waited for)
    if w.e in ("Waiting", "Asked") and w.booker == "Open" and w.seats == "Empty" and not out \
            and not {"Running", "InLane", "Beside"} & {w.w1, w.l1, w.l2}:
        out["e"] = "Running"
    return out


GATE = "guard in (Calm, Noticed, Reopening)"
ROOM = "guard in (Calm, Reopening)"
W1 = f"(w1 in (Waiting, Asked) and ((booker is Open and {GATE}) or (booker is Shared and {ROOM} and (w1 is Asked or mode is On))))"
L1 = f"(l1 is Waiting and not (booker is Exclusive) and {GATE})"
L2 = f"(l2 is Waiting and not (booker is Exclusive) and {GATE} and seats is Empty)"
L2B = f"(l2 is Waiting and seats is Taken and ((booker is Open and {GATE}) or (booker is Shared and {ROOM} and mode is On)))"
E = f"(e in (Waiting, Asked) and booker is Open and {GATE} and seats is Empty and w1 is Absent and l1 is Absent)"
STARTS = {"w1": {"Running": W1}, "l1": {"InLane": L1}, "l2": {"InLane": L2, "Beside": L2B}}

def name_of(got):
    return "passAdmits" + "".join(x.upper() + ("Beside" if got[x] == "Beside" else "") for x in ("w1", "l1", "l2", "e") if x in got) if got else "passIdle"

def guards():
    """One action per outcome: the waiters it admits each start, the others do not; a reopening step admits only the first."""
    out = {"passIdle": ({}, f"not {W1} and not {L1} and not {L2} and not {L2B} and not {E}"), "passAdmitsE": ({"e": "Running"}, E)}
    for a, b, c in itertools.product((None, "Running"), (None, "InLane"), (None, "InLane", "Beside")):
        got = {x: s for x, s in (("w1", a), ("l1", b), ("l2", c)) if s}
        if not got: continue
        all_of = " and ".join(STARTS[x][s] for x, s in got.items())
        none_of = [g for x in ("w1", "l1", "l2") if x not in got for g in STARTS[x].values()]
        rule = f"not (guard is Reopening) and {all_of}" + "".join(f" and not {g}" for g in none_of)
        if len(got) == 1:
            (x, s), = got.items()
            earlier = [g for y in ("w1", "l1", "l2")[:("w1", "l1", "l2").index(x)] for g in STARTS[y].values()]
            rule = f"({rule}) or (guard is Reopening and {STARTS[x][s]}" + "".join(f" and not {g}" for g in earlier) + ")"
        out[name_of(got)] = (got, rule)
    return out

def py(expr):
    e = re.sub(r"\b(\w+) in \(([^)]*)\)", lambda m: f"W.{m.group(1)} in ({', '.join(repr(s.strip()) for s in m.group(2).split(','))},)", expr)
    return re.sub(r"\b(?<!W\.)(\w+) is (\w+)\b", r"W.\1 == '\2'", e)

def possible(w):
    """The worlds the fixture can be in, as far as a pass is concerned: l2 joins after l1, so l1 is ahead of it, and only l2 ever finds the lane full."""
    return not (w.l1 == "Absent" and w.l2 != "Absent") and w.l1 != "Beside" and not (w.l1 == "Waiting" and w.l2 in ("InLane", "Beside")) \
        and not (w.seats == "Taken" and w.l1 == w.l2 == "InLane") \
        and not (w.e == "Running" and (w.booker != "Open" or w.seats == "Taken" or w.w1 != "Absent" or w.l1 != "Absent"))

def prove(gs):
    compiled = {n: compile(py(g), n, "eval") for n, (_, g) in gs.items()}
    n = 0
    for v in itertools.product(MODES, GUARDS, BOOKERS, SEATS, WAITER, LIGHT, LIGHT, SOLE):
        w = World(*v, "Absent")
        if not possible(w): continue
        on, want = [k for k, c in compiled.items() if eval(c, {"W": w})], [name_of(oracle(w))]
        if on != want: sys.exit(f"guard mismatch in {w}: enabled {on}, the oracle says {want}")
        n += 1
    return n

# ---- walks: the machines of BODY, stepped by the oracle ------------------------------------------

GUARD_MOVES = {"Calm": [("trouble", "Short"), ("fill", "Full"), ("notice", "Noticed")], "Short": [("reopen", "Reopening")],
               **{g: [("settle", "Calm")] for g in ("Full", "Noticed", "Reopening", "Used")}}

def succ(w):
    nobody_waits = w.e == "Absent" and w.w1 in ("Absent", "Running") and "Waiting" not in (w.l1, w.l2)
    yield ("on", "mode", "agent", "On", w._replace(mode="On")) if w.mode == "Off" else ("off", "mode", "agent", "Off", w._replace(mode="Off"))
    for name, to in GUARD_MOVES[w.guard]: yield name, "guard", "agent", to, w._replace(guard=to)
    if w.booker == "Shared" and w.guard == "Calm" and w.seats == "Empty" and w.w1 == w.l1 == w.e == "Absent":
        yield "handOver", "booker", "agent", "Exclusive", w._replace(booker="Exclusive")
    if w.booker == "Shared": yield "leave", "booker", "agent", "Open", w._replace(booker="Open")
    if w.booker == "Exclusive": yield "finish", "booker", "agent", "Open", w._replace(booker="Open")
    if w.seats == "Empty" and w.booker == "Shared" and w.guard == "Calm" and nobody_waits and [w.l1, w.l2].count("InLane") <= 1:
        yield "fillUp", "seats", "agent", "Taken", w._replace(seats="Taken")
    if w.seats == "Taken": yield "drain", "seats", "agent", "Empty", w._replace(seats="Empty")
    if w.w1 == w.l1 == w.e == "Absent": yield "arrive", "w1", "agent", "Waiting", w._replace(w1="Waiting")
    if w.w1 in ("Waiting", "Asked"): yield "startNow", "w1", "agent", "Asked", w._replace(w1="Asked")
    if w.e == "Absent": yield "arrive", "e", "agent", "Waiting", w._replace(e="Waiting")
    if w.e in ("Waiting", "Asked"): yield "startNow", "e", "agent", "Asked", w._replace(e="Asked")
    if w.l1 == w.e == "Absent": yield "arrive", "l1", "agent", "Waiting", w._replace(l1="Waiting")
    if w.l2 == w.e == "Absent" and w.l1 != "Absent": yield "arrive", "l2", "agent", "Waiting", w._replace(l2="Waiting")
    if w.hr == "Absent": yield "hold", "hr", "agent", "Held", w._replace(hr="Held")
    got = oracle(w)
    to = w._replace(**got)
    yield name_of(got), "q", "agent", "Ready", to._replace(guard="Used") if got and w.guard == "Reopening" else to

def targets(w, e):
    action, inst, *_ = e
    if inst == "hr": return {("hold", w.guard, w.booker)}           # whatever the guard says, and beside an exclusive run
    if inst != "q": return {(action, inst, getattr(w, inst))}
    if w.e != "Absent":                                             # by whom e waits, or that it starts
        beside = "Running" if w.w1 == "Running" else "light" if w.seats == "Taken" or {"InLane", "Beside"} & {w.l1, w.l2} else "nobody"
        if w.e == "Running": return {("e runs", action)}
        if w.guard in ("Short", "Full", "Used"): return {("e held", w.guard, w.e, w.booker)}
        if action == "passAdmitsE": return {("e starts", w.guard, w.e)}
        # held back: what it waits for, not which guard or mode, which the passes without it cover
        return {("e waits", w.e, w.booker, beside, action != "passIdle")}
    if w.w1 not in ("Waiting", "Asked") and "Waiting" not in (w.l1, w.l2): return {("idle", "nobody waits")}
    if w.guard in ("Short", "Full", "Used"):                        # refused: by which gate, beside whom, which kinds of waiter
        return {("held", w.guard, w.booker, w.w1, "Waiting" in (w.l1, w.l2))}
    # the measured switch decides only where the bookings do not: not beside an exclusive run, nor once nobody books q
    return {(action, w.mode if w.booker == "Shared" else "either", *w[1:-2])}

def main():
    gs = guards()
    n = prove(gs)
    if sys.argv[1:] == ["walks"]:
        space = Space(START, succ)
        assert all(possible(w) for w in space.edges)
        total, out = walks(space, targets)
        print(f"{len(space.edges)} worlds, {sum(map(len, space.edges.values()))} steps; {total} targets in {len(out)} walks, {sum(map(len, out))} steps", file=sys.stderr)
        return feature("tman-admission-lane", "admission_lane.py walks", out)
    acts = []
    for name, (got, rule) in gs.items():
        fx = "".join(f'\n        effect instance="{x}" from="{s}" to="{to}"' for x, to in got.items() for s in (("Waiting", "Asked") if x in ("w1", "e") else ("Waiting",)))
        if got: fx += '\n        effect instance="guard" from="Reopening" to="Used"'
        said = ", ".join({"Running": f"{x} starts", "InLane": f"{x} starts on the light lane", "Beside": f"{x}, the lane full, starts on the measured room"}[to] for x, to in got.items()) or "nobody may start"
        acts.append(f'    action "{name}" environment=#true description="{said}" {{\n        move from="Ready" to="Ready"\n        roles "caller"\n        requires "{rule}" bound=#true{fx}\n    }}')
    print(HEADER.replace("@WORLDS@", str(n)) + BODY.replace("@PASSES@", "\n".join(acts)))

HEADER = '''// GENERATED by admission_lane.py (python3 tests/Statewalk/models/admission_lane.py > tests/Statewalk/models/admission_lane.kdl),
// which first proves the pass guards below against its oracle of Arbiter.PassHeld in all @WORLDS@ worlds a pass reads.
// Edit admission_lane.py, never this file.
//
// The light lane (LightLane: tiny control work starts past the line and the bookings, four runs at once) beside what may
// still hold it: the guard, an exclusive run, its own four seats. The numbers are build3's, as in admission.kdl
// (tests/Statewalk/replay/admission.json), at the moment whose room fits two waiters, so no refusal here is for want of room.
//
// The fixture: queue q at build3's budget, booked out by the holder, so nothing here starts by bookings while it runs. The
// line is w1 (ordinary work), then l1 (light by its own history, a real key of build3's), then l2 (light because the machine
// config names its program), then e (an exclusive waiter, always last). Both light runs ask for 640 MB: on the lane they are booked at its 256.
//
// What a pass must do, as the guards of the pass actions say it:
//   - a light run starts whoever waits ahead of it, whatever the measured switch says, also where trouble is judged and
//     not enforced (Noticed);
//   - an enforced gate (Short, Full, a reopening step's one admission taken) holds light runs as it holds any new work;
//   - an admitted exclusive run holds the queue until it exits: no light run, no start-now and no measured admission starts
//     beside it. A hold of work already running does;
//   - an exclusive waiter, asked to start now or not, starts once no admitted run that ends by itself is left, and not before;
//   - at most four runs are on the lane. The fifth waits as ordinary work: it starts on the measured room or not at all.
'''

BODY = '''model "tman-admission-lane"
fixture "admission-lane-replay"

actor "agent" role="caller"

machine "Mode" {
    state "Off" initial=#true observe="tman queue q --json: measured.mode off"
    state "On" observe="measured.mode on"
    instance "mode"
    action "on" environment=#true { move from="Off" to="On"; roles "caller"; }
    action "off" environment=#true { move from="On" to="Off"; roles "caller"; }
}

// As in admission.kdl (pressure.json, the driver standing in for the watcher).
machine "Guard" {
    state "Calm" initial=#true observe="host.pressure: both gates open, enforced"
    state "Short" observe="pressure gate closed and enforced"
    state "Full" observe="floor gate closed and enforced"
    state "Noticed" observe="memory trouble judged, pressure gate closed but not enforced"
    state "Reopening" observe="pressure gate reopening, one job this step"
    state "Used" observe-as="Reopening" observe="the same, its one admission taken"
    instance "guard"
    action "trouble" environment=#true { move from="Calm" to="Short"; roles "caller"; }
    action "fill" environment=#true { move from="Calm" to="Full"; roles "caller"; }
    action "notice" environment=#true { move from="Calm" to="Noticed"; roles "caller"; }
    action "reopen" environment=#true { move from="Short" to="Reopening"; roles "caller"; }
    action "settle" environment=#true {
        move from="Full" to="Calm"
        move from="Noticed" to="Calm"
        move from="Reopening" to="Calm"
        move from="Used" to="Calm"
        roles "caller"
    }
}

// Who books q. The exclusive run books and is predicted what the holder was, so the measured room stays the same: only the
// rule that nothing starts beside an exclusive run holds a waiter then.
machine "Booker" {
    state "Shared" initial=#true observe="the holder runs: an ordinary run that books q out"
    state "Exclusive" observe="x runs: tman run --exclusive"
    state "Open" observe="neither runs"
    instance "booker"
    action "handOver" environment=#true description="the holder exits and x, next in line, starts" {
        move from="Shared" to="Exclusive"
        roles "caller"
        requires "guard is Calm and seats is Empty and w1 is Absent and l1 is Absent and e is Absent" bound=#true
    }
    action "leave" environment=#true description="the holder exits, and nobody takes over" { move from="Shared" to="Open"; roles "caller"; }
    action "finish" environment=#true description="x exits" { move from="Exclusive" to="Open"; roles "caller"; }
}

// Three light runs at once, which take three of the lane's four seats.
machine "Seats" {
    state "Empty" initial=#true observe="none of the three runs"
    state "Taken" observe="all three run, each booked at 256 MB"
    instance "seats"
    action "fillUp" environment=#true description="three light runs join, and their own joining passes start them" {
        move from="Empty" to="Taken"
        roles "caller"
        requires "booker is Shared and guard is Calm and e is Absent and w1 in (Absent, Running) and count(Light, Waiting) == 0 and count(Light, InLane) <= 1" bound=#true
    }
    action "drain" environment=#true description="the three exit" { move from="Taken" to="Empty"; roles "caller"; }
}

machine "Waiter" {
    state "Absent" initial=#true observe="no record carries its label"
    state "Waiting" observe="state queued; startNowAt null"
    state "Asked" observe="state queued; startNowAt set"
    state "Running" observe="admitted, or state running"
    instance "w1"
    action "arrive" environment=#true description="tman run --queue q at the replayed work's booking" {
        move from="Absent" to="Waiting"
        roles "caller"
        requires "l1 is Absent and e is Absent" bound=#true
    }
    action "startNow" description="tman start-now --label sw=w1" {
        move from="Waiting" to="Asked"
        move from="Asked" to="Asked"
        roles "caller"
        refusal "not-waiting" from="Absent,Running" reason="state" text="no waiting run matches"
    }
}

machine "Light" {
    state "Absent" initial=#true observe="no record carries its label"
    state "Waiting" observe="state queued"
    state "InLane" observe="admitted at the lane's 256 MB"
    state "Beside" observe="admitted at the 640 MB it asked for"
    instance "l1"
    instance "l2"
    action "arrive" environment=#true description="tman run --queue q --mem 640m" {
        move from="Absent" to="Waiting"
        roles "caller"
        requires "(self == l1 or not (l1 is Absent)) and e is Absent" bound=#true
    }
}

// An exclusive waiter. It joins last, so nothing in line is behind it.
machine "Sole" {
    state "Absent" initial=#true observe="no record carries its label"
    state "Waiting" observe="state queued; startNowAt null"
    state "Asked" observe="state queued; startNowAt set"
    state "Running" observe="admitted, or state running"
    instance "e"
    action "arrive" environment=#true description="tman run --exclusive --queue q at the replayed work's booking" { move from="Absent" to="Waiting"; roles "caller"; }
    action "startNow" description="tman start-now --label sw=e" {
        move from="Waiting" to="Asked"
        move from="Asked" to="Asked"
        roles "caller"
        refusal "not-waiting" from="Absent,Running" reason="state" text="no waiting run matches"
    }
}

// A hold of work already running: admitted at once, whatever the guard says, and beside an exclusive run.
machine "Working" {
    state "Absent" initial=#true observe="no record carries its label"
    state "Held" observe="state running (a hold)"
    instance "hr"
    action "hold" environment=#true { move from="Absent" to="Held"; roles "caller"; }
}

// One admission pass over q's line (`tman _arbitrate q`): exactly one of these is enabled in every world.
machine "Arbiter" {
    state "Ready" initial=#true observe="tman _arbitrate q exits 0"
    instance "q"
@PASSES@
}

invariant "alone" "booker is Exclusive => count(Waiter, Running) == 0 and count(Light, InLane, Beside) == 0"
invariant "sole" "e is Running => booker is Open and seats is Empty and count(Waiter, Running) == 0 and count(Light, InLane, Beside) == 0"
invariant "four-seats" "seats is Taken => count(Light, InLane) <= 1"
'''

main()
