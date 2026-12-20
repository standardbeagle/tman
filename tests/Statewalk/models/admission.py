#!/usr/bin/env python3
"""Writes admission.kdl, and first proves its admission-pass guards against an oracle.

    python3 tests/Statewalk/models/admission.py > tests/Statewalk/models/admission.kdl
    python3 tests/Statewalk/models/admission.py walks > <scenarios>.feature

statewalk's guards read states only, so one pass of tman's arbiter (Arbiter.PassHeld) is written as one action per
outcome, each guarded by the worlds that produce it. The guards are short formulas; ORACLE below is the pass walked
waiter by waiter as PassHeld walks them. Before writing anything this script evaluates every guard in every world of
the variables a pass reads and fails unless exactly one outcome is enabled in each, and it is the oracle's.
"""
import itertools, re, sys
from collections import namedtuple
from walks import Space, walks, feature

WAIT = ("Waiting", "Noted", "Asked", "AskedNoted")
ASKED = ("Asked", "AskedNoted")
UNASKED = ("Waiting", "Noted")
WAITER_STATES = ("Absent",) + WAIT + ("Running", "Done")
MODES = ("Off", "Observe", "On")
GUARDS = ("Calm", "Short", "Full", "Noticed", "Unwatched", "Reopening", "Used")
ROOMS = ("Busy", "One", "Two")
LINES = ("W1First", "W2First")


def oracle(mode, guard, room, line, w):
    """One pass, as Arbiter.PassHeld makes it. w: {"w1": state, "w2": state}. Returns (admitted, noted, spent)."""
    k = {"Busy": 0, "One": 1, "Two": 2}[room] - sum(1 for s in w.values() if s == "Running")
    order = ["w1", "w2"] if line == "W1First" else ["w2", "w1"]
    admitted, noted = [], []
    # shut: an enforced gate refuses every waiter (Watcher.Refusing); a closed room (no fresh judgement, trouble judged
    # but not enforced) refuses start-now and measured admission, and the bookings fit no waiter beside the holder
    if guard in ("Short", "Full", "Used", "Noticed", "Unwatched"):
        return admitted, noted, False
    ks = k                       # observing: the room the would-start log takes from, apart from the real room
    ahead_waits = False          # a waiter ahead still in line after its turn: the arrival-order rule keeps the next behind it
    for x in order:
        s = w[x]
        if s not in WAIT:
            continue
        if guard == "Reopening" and admitted:
            break                # the reopening step's one admission is taken: shut for the rest
        asked = s in ASKED
        if asked and k >= 1:                                       # start-now: forced, past the line, on the measured room
            admitted.append(x); k -= 1; ks -= 1
        elif not asked and mode == "On" and k >= 1 and not ahead_waits:   # measured admission
            admitted.append(x); k -= 1; ks -= 1
        elif not asked and mode == "Observe" and ks >= 1 and not ahead_waits:  # would-start: logged, its room taken from the log's own
            noted.append(x); ks -= 1; ahead_waits = True
        else:
            ahead_waits = True
    return admitted, noted, guard == "Reopening" and bool(admitted)


def isin(i, states): return f"{i} in ({', '.join(states)})" if len(states) > 1 else f"{i} is {states[0]}"

K0 = "(room is Busy or (room is One and count(Waiter, Running) >= 1) or count(Waiter, Running) >= 2)"
K1 = "((room is One and count(Waiter, Running) == 0) or (room is Two and count(Waiter, Running) == 1))"
K2 = "(room is Two and count(Waiter, Running) == 0)"
KANY = f"({K1} or {K2})"
OPEN = "guard in (Calm, Reopening)"

def admit_e(x): return f"({isin(x, ASKED)} or (mode is On and {isin(x, UNASKED)}))"
def note_e(x): return f"(mode is Observe and {isin(x, UNASKED)})"
def acts(x): return f"({admit_e(x)} or {note_e(x)})"
def quiet(x): return f"not {acts(x)}"

def ordered(a, b):
    """The outcomes of a pass over the line a, b (a first), each as a guard. Keys: (a's act, b's act)."""
    line = "line is W1First" if a == "w1" else "line is W2First"
    g = {
        ("admit", "admit"): f"guard is Calm and {K2} and {admit_e(a)} and {admit_e(b)}",
        ("admit", "note"): f"guard is Calm and {K2} and {admit_e(a)} and {note_e(b)}",
        ("admit", "none"): f"{OPEN} and {admit_e(a)} and ({K1} or ({K2} and (guard is Reopening or {quiet(b)})))",
        # a only noted: it stays in line ahead of b, so b goes past it by start-now alone, on the real room, which a note
        # does not take from (observe changes nothing)
        ("note", "admit"): f"{OPEN} and {KANY} and {note_e(a)} and {isin(b, ASKED)}",
        ("note", "none"): f"{OPEN} and {KANY} and {note_e(a)} and not {isin(b, ASKED)}",
        ("none", "admit"): f"{OPEN} and {quiet(a)} and {KANY} and {admit_e(b)}",
        ("none", "note"): f"{OPEN} and {quiet(a)} and {KANY} and {note_e(b)}",
    }
    return {k: f"{line} and {v}" for k, v in g.items()}

# one action per outcome, named by its effect on w1 and w2; both orders of the line produce each
OUTCOMES = {
    "passAdmitsW1": {("w1", "admit", "w2", "none"), ("w2", "none", "w1", "admit")},
    "passAdmitsW2": {("w1", "none", "w2", "admit"), ("w2", "admit", "w1", "none")},
    "passAdmitsBoth": {("w1", "admit", "w2", "admit"), ("w2", "admit", "w1", "admit")},
    "passNotesW1": {("w1", "note", "w2", "none"), ("w2", "none", "w1", "note")},
    "passNotesW2": {("w1", "none", "w2", "note"), ("w2", "note", "w1", "none")},
    "passAdmitsW1NotesW2": {("w1", "admit", "w2", "note"), ("w2", "note", "w1", "admit")},
    "passAdmitsW2NotesW1": {("w1", "note", "w2", "admit"), ("w2", "admit", "w1", "note")},
}

IDLE = f"not ({OPEN}) or {K0} or ({quiet('w1')} and {quiet('w2')})"

def guards():
    out = {"passIdle": IDLE}
    for name, combos in OUTCOMES.items():
        parts = []
        for a, act_a, b, act_b in sorted(combos):
            parts.append(f"({ordered(a, b)[(act_a, act_b)]})")
        out[name] = " or ".join(parts)
    return out

def py(expr):
    """statewalk's guard language, as far as these guards use it, as a Python expression over a world."""
    e = re.sub(r"count\(Waiter, (\w+)\)", r"cnt('\1')", expr)
    e = re.sub(r"\b(\w+) in \(([^)]*)\)", lambda m: f"W['{m.group(1)}'] in ({', '.join(repr(s.strip()) for s in m.group(2).split(','))},)", e)
    e = re.sub(r"\b(\w+) is (\w+)\b", lambda m: f"W['{m.group(1)}'] == '{m.group(2)}'", e)
    return e

def prove(gs):
    compiled = {n: compile(py(g), n, "eval") for n, g in gs.items()}
    worlds = 0
    for mode, guard, room, line, s1, s2 in itertools.product(MODES, GUARDS, ROOMS, LINES, WAITER_STATES, WAITER_STATES):
        W = {"mode": mode, "guard": guard, "room": room, "line": line, "w1": s1, "w2": s2}
        cnt = lambda st: sum(1 for i in ("w1", "w2") if W[i] == st)
        on = [n for n, c in compiled.items() if eval(c, {"W": W, "cnt": cnt})]
        admitted, noted, _ = oracle(mode, guard, room, line, {"w1": s1, "w2": s2})
        want = None
        if admitted or noted:
            want = "pass" + "".join(
                [("Admits" + ("Both" if len(admitted) == 2 else admitted[0].upper())) if admitted else ""]
                + [("Notes" if not admitted else "Notes") + noted[0].upper() if noted else ""])
            want = want.replace("passNotes", "passNotes")
        expect = [want or "passIdle"]
        if sorted(on) != expect:
            sys.exit(f"guard mismatch in {W}: enabled {on}, the oracle says {expect} (admitted {admitted}, noted {noted})")
        worlds += 1
    return worlds

def admit_effects(i):
    return "\n".join(f'        effect instance="{i}" from="{s}" to="Running"' for s in WAIT)

def note_effects(i):
    return f'        effect instance="{i}" from="Waiting" to="Noted"'

# ---- walks: the same machines as BODY below, stepped by the oracle ----------------------------

World = namedtuple("World", "mode guard room line w1 w2 hr")
START = World("Off", "Calm", "Busy", "W1First", "Absent", "Absent", "Absent")
GUARD_MOVES = {"Calm": [("trouble", "Short"), ("fill", "Full"), ("notice", "Noticed"), ("lose", "Unwatched")],
               "Short": [("reopen", "Reopening")], **{g: [("settle", "Calm")] for g in ("Full", "Noticed", "Unwatched", "Reopening", "Used")}}

def outcome(w):
    admitted, noted, spent = oracle(w.mode, w.guard, w.room, w.line, {"w1": w.w1, "w2": w.w2})
    name = "passIdle"
    if admitted or noted:
        name = "pass" + (("Admits" + ("Both" if len(admitted) == 2 else admitted[0].upper())) if admitted else "") + ("Notes" + noted[0].upper() if noted else "")
    to = w._replace(**{x: "Running" for x in admitted})
    # a waiter noted before stays as it is: only its first would-start is written
    to = to._replace(**{x: "Noted" for x in noted if getattr(w, x) == "Waiting"})
    return name, to._replace(guard="Used") if spent else to

def succ(w):
    for name, to in (("observe", "Observe"), ("on", "On"), ("off", "Off")):
        if w.mode != to: yield name, "mode", "machine", to, w._replace(mode=to)
    for name, to in GUARD_MOVES[w.guard]: yield name, "guard", "machine", to, w._replace(guard=to)
    for name, to in {"Busy": [("quieter", "One")], "One": [("quieter", "Two"), ("busier", "Busy")], "Two": [("busier", "One")]}[w.room]:
        yield name, "room", "machine", to, w._replace(room=to)
    if w.w2 in WAIT: yield "prio", "line", "agent", "W2First", w._replace(line="W2First")
    for i in ("w1", "w2"):
        s = getattr(w, i)
        if s == "Absent" and w.room == "Busy" and (i == "w1" or w.w1 != "Absent"): yield "arrive", i, "machine", "Waiting", w._replace(**{i: "Waiting"})
        if s in WAIT:
            to = "Asked" if s in ("Waiting", "Asked") else "AskedNoted"
            yield "startNow", i, "agent", to, w._replace(**{i: to})
        if s == "Running": yield "exit", i, "machine", "Done", w._replace(**{i: "Done"})
    if w.hr == "Absent" and w.room == "Busy": yield "hold", "hr", "machine", "Held", w._replace(hr="Held")
    name, to = outcome(w)
    yield name, "q", "arbiter", "Ready", to

def targets(w, e):
    """Every transition, and for a pass its kind: what it decided, and what it decided on."""
    action, inst, _, to, _ = e
    if inst != "q": return {(action, inst, getattr(w, inst))}
    left = {"Busy": 0, "One": 1, "Two": 2}[w.room] - [w.w1, w.w2].count("Running")
    waits = [s for s in (w.w1, w.w2) if s in WAIT]
    if not waits: return {("idle", "nobody waits")}
    asked, plain = any(s in ASKED for s in waits), any(s in UNASKED for s in waits)
    # shut or full: which reason, for which waiters. Open with room: who is where in line, and whether one runs already
    if w.guard not in ("Calm", "Reopening") or left <= 0:
        return {("held", w.guard, w.mode, left > 0, asked, plain)}
    kind = lambda s: "asked" if s in ASKED else "plain" if s in UNASKED else "running" if s == "Running" else "gone"
    order = (w.w1, w.w2) if w.line == "W1First" else (w.w2, w.w1)
    return {(action, w.guard, w.mode, left, w.line, *map(kind, order))}

def main():
    if sys.argv[1:] == ["walks"]:
        prove(guards())
        space = Space(START, succ)
        total, out = walks(space, targets)
        print(f"{len(space.edges)} worlds, {sum(map(len, space.edges.values()))} steps; {total} targets in {len(out)} walks, {sum(map(len, out))} steps", file=sys.stderr)
        return feature("tman-admission", "admission.py walks", out)
    gs = guards()
    n = prove(gs)
    effects = {
        "passAdmitsW1": [admit_effects("w1")],
        "passAdmitsW2": [admit_effects("w2")],
        "passAdmitsBoth": [admit_effects("w1"), admit_effects("w2")],
        "passNotesW1": [note_effects("w1")],
        "passNotesW2": [note_effects("w2")],
        "passAdmitsW1NotesW2": [admit_effects("w1"), note_effects("w2")],
        "passAdmitsW2NotesW1": [admit_effects("w2"), note_effects("w1")],
    }
    said = {
        "passAdmitsW1": "w1 is admitted (start-now, or measured admission in mode on); w2 is not",
        "passAdmitsW2": "w2 is admitted; w1 is not",
        "passAdmitsBoth": "both are admitted: the room fits two and the guard lets both in",
        "passNotesW1": "observe: w1 would have started (measuredSince); the room it would take is taken for the rest of the pass",
        "passNotesW2": "observe: w2 would have started",
        "passAdmitsW1NotesW2": "w1 is admitted, and w2 would have started",
        "passAdmitsW2NotesW1": "w2 is admitted, and w1 would have started",
    }
    spent = '\n        effect instance="guard" from="Reopening" to="Used"'
    acts_kdl = []
    for name in OUTCOMES:  # passIdle is written in BODY
        acts_kdl.append(f'''    action "{name}" environment=#true description="{said[name]}" {{
        move from="Ready" to="Ready"
        roles "arbiter"
        requires "{gs[name]}" bound=#true
{chr(10).join(effects[name])}{spent if "Admits" in name else ""}
    }}''')
    print(HEADER.replace("@WORLDS@", str(n)))
    print(BODY.replace("@PASSES@", "\n".join(acts_kdl)).replace("@IDLE@", gs["passIdle"]))

HEADER = '''// GENERATED by admission.py (python3 tests/Statewalk/models/admission.py > tests/Statewalk/models/admission.kdl), which
// first proves the pass guards below against its oracle of Arbiter.PassHeld in all @WORLDS@ worlds a pass reads. Edit
// admission.py, never this file.
//
// Admission past the bookings, on the room the machine really has (README "Measured admission"), together with what
// overrides it and what closes it: `tman start-now`, `tman prio`, the measured switch and margin (tuning.json, over the
// machine config), and the guard (the pressure watcher and the memory floor). Its numbers are replayed from build3
// (tests/Statewalk/replay/admission.json, derived from the host's own measured.jsonl, pressure.jsonl, history and
// queue snapshot by derive-admission.py): the queue's budget and margin, the waiters' work and its history, and for
// each room a real moment's memory in use and still to come.
//
// The fixture: queue q at build3's budget, and a holder admitted at reset that books what kept build3's waiters out by
// bookings, so a waiter here starts only past the bookings: by start-now, or by measured admission. w1 and w2 are two
// runs of the same real work (booked and predicted alike); w1 joins first. Every pass is the driver's own
// (`tman _arbitrate q`, waiters' own passes switched off), and a waiter joins only while the room fits nobody, so its
// own joining pass admits nothing.
//
// What a pass must do, as the guards of the pass actions below say it:
//   - the guard: Short (memory pressure, enforced), Full (the memory floor, enforced) and Used (a reopening step's
//     one admission taken) refuse every waiter. Noticed (trouble judged, not enforced: how the fleet runs today) and
//     Unwatched (no fresh judgement) leave the bookings to rule, and close the measured room: no start-now, no
//     measured admission, nothing logged. Reopening lets one admission in, then refuses the rest (Used). A hold of
//     work already running (hr) is admitted whatever the guard says;
//   - start-now (Asked) starts a waiter past the line on the measured room, whatever the measured switch says;
//   - measured admission (On) starts waiters in line order while the room fits them; Observe starts none, and notes
//     (measuredSince) the first waiter the room would have started, taking what it would have taken from a room of the
//     log's own, never from the room start-now is judged by (observe changes nothing); Off does neither;
//   - the room is taken as the pass admits: Busy fits no waiter, One fits one and Two fits two, less one for each
//     waiter already running, and never more within one pass;
//   - line order (tman prio puts w2 ahead) decides which waiter the room fits, and a waiter still in line ahead keeps
//     the next behind it, except by start-now.
'''

BODY = '''model "tman-admission"
fixture "admission-replay"

actor "agent" role="caller"
actor "arbiter" role="arbiter"
actor "machine" role="machine"

// The measured switch, as tuning.json says it ({"measured": ..., "measuredMargin": build3's}); the machine config says
// `measured "observe"; measured-margin 0.3`, so the rooms below hold only if the tuning file wins.
machine "Mode" {
    state "Off" initial=#true observe="tman queue q --json: measured.mode off, measured.margin the tuning file's"
    state "Observe" observe="measured.mode observe, measured.margin the tuning file's"
    state "On" observe="measured.mode on, measured.margin the tuning file's"
    instance "mode"
    action "observe" environment=#true { move from="Off" to="Observe"; move from="On" to="Observe"; roles "machine"; }
    action "on" environment=#true { move from="Off" to="On"; move from="Observe" to="On"; roles "machine"; }
    action "off" environment=#true { move from="Observe" to="Off"; move from="On" to="Off"; roles "machine"; }
}

// What the pressure watcher judged (pressure.json; the driver stands in for the watcher with build3's own judgements).
machine "Guard" {
    state "Calm" initial=#true observe="host.pressure: both gates open, enforced"
    state "Short" observe="pressure gate closed and enforced: jobs here are waiting on memory"
    state "Full" observe="floor gate closed and enforced: memory in use and still growing would not fit in a minute"
    state "Noticed" observe="memory trouble judged, pressure gate closed but not enforced (observe)"
    state "Unwatched" observe="no fresh judgement: host.pressure null"
    state "Reopening" observe="pressure gate reopening, one job this step"
    state "Used" observe-as="Reopening" observe="the same, its one admission taken"
    instance "guard"
    action "trouble" environment=#true { move from="Calm" to="Short"; roles "machine"; }
    action "fill" environment=#true { move from="Calm" to="Full"; roles "machine"; }
    action "notice" environment=#true { move from="Calm" to="Noticed"; roles "machine"; }
    action "lose" environment=#true { move from="Calm" to="Unwatched"; roles "machine"; }
    action "reopen" environment=#true { move from="Short" to="Reopening"; roles "machine"; }
    action "settle" environment=#true {
        move from="Full" to="Calm"
        move from="Noticed" to="Calm"
        move from="Unwatched" to="Calm"
        move from="Reopening" to="Calm"
        move from="Used" to="Calm"
        roles "machine"
    }
}

// What the host has in use (the seam host.usage): a real build3 moment for each room, judged with the holder's
// charge and the margin. Busy fits no waiter, One fits one, Two fits two.
machine "Room" {
    state "Busy" initial=#true observe="measured.inUseMb the Busy moment's"
    state "One" observe="measured.inUseMb the One moment's"
    state "Two" observe="measured.inUseMb the Two moment's"
    instance "room"
    action "quieter" environment=#true { move from="Busy" to="One"; move from="One" to="Two"; roles "machine"; }
    action "busier" environment=#true { move from="Two" to="One"; move from="One" to="Busy"; roles "machine"; }
}

// The line's order: w1 joined first; `tman prio <w2> 3` places w2 fifteen minutes earlier in line, ahead of it.
machine "Line" {
    state "W1First" initial=#true observe="w1's position before w2's"
    state "W2First" observe="w2's priority 3, its position before w1's"
    instance "line"
    action "prio" description="tman prio --label sw=w2 3" {
        move from="W1First" to="W2First"
        move from="W2First" to="W2First"
        roles "caller"
        requires "w2 in (Waiting, Noted, Asked, AskedNoted)"
        refusal "not-waiting" from="W1First,W2First" reason="guard" text="no waiting run matches"
    }
}

machine "Waiter" {
    state "Absent" initial=#true observe="no record carries its label"
    state "Waiting" observe="state queued; measuredSince and startNowAt null"
    state "Noted" observe="state queued; measuredSince set (observe: it would have started)"
    state "Asked" observe="state queued; startNowAt set"
    state "AskedNoted" observe="state queued; startNowAt and measuredSince set"
    state "Running" observe="state running"
    state "Done" terminal=#true observe="state exited, exit code 0"
    instance "w1"
    instance "w2"
    action "arrive" environment=#true description="tman run --queue q at the replayed work's booking: joins while the room fits nobody" {
        move from="Absent" to="Waiting"
        roles "machine"
        requires "room is Busy and (self == w1 or not (w1 is Absent))" bound=#true
    }
    action "startNow" description="tman start-now --label sw=<w>" {
        move from="Waiting" to="Asked"
        move from="Noted" to="AskedNoted"
        move from="Asked" to="Asked"
        move from="AskedNoted" to="AskedNoted"
        roles "caller"
        refusal "not-waiting" from="Absent,Running,Done" reason="state" text="no waiting run matches"
    }
    action "exit" environment=#true { move from="Running" to="Done"; roles "machine"; }
}

// A hold of work already running (tman hold --running, a real container hold's booking): admitted at once, whatever
// the guard says. It joins while the room fits nobody, so its joining pass admits nothing else.
machine "Working" {
    state "Absent" initial=#true observe="no record carries its label"
    state "Held" observe="state running (a hold)"
    instance "hr"
    action "hold" environment=#true { move from="Absent" to="Held"; roles "machine"; requires "room is Busy" bound=#true; }
}

// One admission pass over q's line (`tman _arbitrate q`). Exactly one of these is enabled in every world, and none in
// a world where the pass admits and notes nothing (admission.py proves both); a Reopening guard whose one job is taken
// becomes Used.
machine "Arbiter" {
    state "Ready" initial=#true observe="tman _arbitrate q exits 0"
    instance "q"
    action "passIdle" environment=#true description="nothing to admit or note: the guard is shut, the room fits nobody, or no waiter may go past the bookings" {
        move from="Ready" to="Ready"
        roles "arbiter"
        requires "@IDLE@" bound=#true
    }
@PASSES@
}

invariant "spent-by-an-admission" "guard is Used => count(Waiter, Running, Done) >= 1"
'''

main()
