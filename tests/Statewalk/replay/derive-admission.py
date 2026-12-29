#!/usr/bin/env python3
"""Derives tests/Statewalk/replay/admission.json, the numbers admission.kdl's driver replays, from traces copied
read-only off the fleet's runners. Numbers only: no command line, label (other than a hold's kind), path, name or
time leaves this script.

    derive-admission.py <traces-dir> > tests/Statewalk/replay/admission.json

<traces-dir>/<host>/ holds that host's measured.jsonl (~/.tman/measured.jsonl), queue.json (`tman queue default
--json`) and hist/ (~/.tman/history/*.jsonl). For each host it picks:

  - the queue's real budget and measured margin (queue.json);
  - three real moments of measured admission (measured.jsonl, else the snapshot's own measured block): the memory
    in use, the memory still to come from admitted work, and so the free room, one moment for each of the model's
    rooms: Busy (fits no waiter), One (fits one), Two (fits both);
  - the waiters' work: a real history key, whose peaks and cores tman predicts from as it would on the host;
  - the holder: the admitted work at those moments, as one run that books what kept the waiters out by bookings and
    is charged the least of the moments' still-to-come; what the moment had still to come beyond that is reported
    as in use, so tman's free room at each moment is the moment's own;
  - the light work (LightLane): the real history key with the most runs that tman would call tiny by its history;
  - a running hold: the smallest real container hold in the snapshot;
  - the guard's judgements: real pressure.jsonl events (memory pressure closed, the floor closed, reopening), whose
    figures the driver writes into the pressure state it stands in for the watcher with.

Durations are set to an hour, except the light work's, which is part of what makes it light: the driver cannot move tman's clock, and a charge that decays as a run ages
(Measured.ToComeMb, unit-tested in MeasuredTests) would move a room's band during a scenario.
"""
import json, math, os, sys

T = 256          # how far a room's free memory stays from a band's edge (a run's own tree, a hold's booking)
HEADROOM = 1.1   # History.MemHeadroom
WALL = 3600

def p90(values):
    s = sorted(v for v in values if v > 0)
    return s[min(max(math.ceil(0.9 * len(s)) - 1, 0), len(s) - 1)] if s else 0

def predict(entries):
    """History.From for a key's own runs (source "key", change factor 1)."""
    peak = max(p90([e["peakMemMb"] for e in entries]), entries[-1]["peakMemMb"])
    mem = math.ceil(peak * HEADROOM / 256.0) * 256
    peak_cores = max(e["peakCores"] for e in entries)
    cores = round(min(p90([e["meanCores"] for e in entries]), peak_cores if peak_cores > 0 else 1e9), 1)
    return mem, cores

def lines(path):
    if not os.path.exists(path): return []
    return [json.loads(l) for l in open(path) if l.strip()]

def moments(d, budget, margin):
    out = []
    for m in lines(os.path.join(d, "measured.jsonl")):
        if m.get("closed") or m.get("inUseMb") is None or m.get("freeMemMb") is None: continue
        taken = 0
        if m["event"] in ("started", "would-start", "admitted"):
            booked, pred = m.get("bookedMemMb") or 0, m.get("predictedMemMb")
            taken = min(booked, pred) if pred else booked
        free = m["freeMemMb"] + taken
        # only moments judged by this budget: free = budget - in use - to come - margin
        if abs(free + m["inUseMb"] + m["toComeMb"] + m.get("marginMb", int(margin * budget)) - budget) > 2: continue
        out.append({"inUseMb": m["inUseMb"], "toComeMb": m["toComeMb"], "freeMemMb": free})
    return out

def reading(text):
    """The figures of a pressure.jsonl "reading" (PressureReading.Describe), as numbers."""
    out = {}
    for part in (text or "").split(", "):
        if part.startswith("memory stall "): out["memStallPct"] = float(part[13:].rstrip("%"))
        elif part.endswith(" queued per cpu"): out["queuePerCpu"] = float(part.split()[0])
        elif part.endswith(" switches per busy cpu-second"): out["switchesPerBusyCpuSecond"] = float(part.split()[0])
    return out

def judgements(d):
    """The first real event of each kind the model's guard stands for, from the host's pressure.jsonl."""
    want = {"short": ("pressure", "closed"), "full": ("floor", "closed"), "reopening": ("pressure", "reopening 1")}
    out = {}
    for e in lines(os.path.join(d, "pressure.jsonl")):
        for name, (gate, event) in want.items():
            if name not in out and e["gate"] == gate and e["event"] == event:
                out[name] = {"why": e["why"], "expectedMb": e.get("expectedMb"), "limitMb": e.get("limitMb"),
                             "bookedMb": e.get("bookedMb"), "reading": reading(e.get("reading"))}
    return out

def light(d):
    """The key with the most runs whose own history makes it light: LightLane's 256 MB, 0.25 cores and 30 s, over 3 runs."""
    best = []
    hdir = os.path.join(d, "hist")
    for f in sorted(os.listdir(hdir)):
        if not f.endswith(".jsonl") or f.count("-") != 2: continue
        es = sorted(lines(os.path.join(hdir, f)), key=lambda e: e["endedUtc"])
        if len(es) < 3 or any(e.get("peakMemMb", 0) <= 0 or e.get("wallSeconds", 0) <= 0 for e in es): continue
        mem, cores = predict(es)
        if mem <= 256 and cores <= 0.25 and round(p90([e["wallSeconds"] for e in es])) <= 30 and len(es) > len(best): best = es
    if not best: return None
    mem, cores = predict(best)
    return {"predictedMemMb": mem, "predictedCores": cores,
            "history": [{k: e[k] for k in ("peakMemMb", "meanCores", "peakCores", "cpuSeconds", "wallSeconds")} for e in best[-32:]]}

def derive(host, d):
    q = json.load(open(os.path.join(d, "queue.json")))
    dq = next(x for x in q["queues"] if x["name"] == "default")
    ms = dq["measured"]
    budget = {"cores": round(dq["budget"]["cores"], 2), "memMb": dq["budget"]["memMb"]}
    margin = ms["margin"]
    M = budget["memMb"]
    mom = moments(d, M, margin)
    mom.append({"inUseMb": ms["inUseMb"], "toComeMb": ms["toComeMb"], "freeMemMb": ms["freeMemMb"]})
    busy = ms["busyCores"]

    holds = [a for a in dq["admitted"] if a["hold"] and (a.get("labels") or {}).get("kind") == "container"]
    hold = min(holds, key=lambda a: a["memMb"]) if holds else {"memMb": 64, "cores": 0.1}
    hold = {"kind": "container", "memMb": hold["memMb"], "cores": hold["cores"]}

    best = None
    hdir = os.path.join(d, "hist")
    for f in sorted(os.listdir(hdir)):
        if not f.endswith(".jsonl"): continue
        es = sorted(lines(os.path.join(hdir, f)), key=lambda e: e["endedUtc"])
        es = [e for e in es if e.get("peakMemMb", 0) > 0 and e.get("wallSeconds", 0) > 0]
        if len(es) < 3: continue
        pw, pc = predict(es)
        booked = [e["bookedMemMb"] for e in es if e.get("bookedMemMb")]
        bw = max(pw, sorted(booked)[len(booked) // 2]) if booked else pw
        if pc <= 0 or bw > M // 2: continue
        bands = {}
        for name, ok in (("Busy", lambda fr: fr < pw - T), ("One", lambda fr: pw + T <= fr < 2 * pw - T),
                         ("Two", lambda fr: fr >= 2 * pw + T)):
            fit = [m for m in mom if ok(m["freeMemMb"])]
            if not fit: break
            # the moment nearest the middle of its band (Two: nearest its edge, the tightest real test)
            mid = {"Busy": pw / 2, "One": 1.5 * pw, "Two": 2 * pw + T}[name]
            bands[name] = min(fit, key=lambda m: abs(m["freeMemMb"] - mid))
        if len(bands) < 3: continue
        ph = 256 * (min(m["toComeMb"] for m in bands.values()) // 256)
        if ph < 256: continue
        # the holder books what kept the waiters out by bookings; tman books it at least its prediction
        bh = max(ph, M - bw + 256)
        if bh > M or bh + bw <= M: continue
        # cores never decide: one waiter admitted beside a fresh holder and the hold still leaves the other's cores
        if budget["cores"] - busy - 1 - hold["cores"] - 2 * pc < 0.5: continue
        cand = (len(es), host, es, pw, pc, bw, bands, ph, bh)
        if best is None or cand[0] > best[0]: best = cand
    if best is None:
        # its recorded moments never span the three rooms: kept for its guard's judgements, never replayed as rooms
        frees = sorted(m["freeMemMb"] for m in mom)
        return {"budget": budget, "margin": margin, "rooms": None, "guard": judgements(d),
                "why": f"no history key and recorded moments give all three rooms (free memory ranged {frees[0]}-{frees[-1]} MB "
                       f"over {len(frees)} moments)"}
    n, _, es, pw, pc, bw, bands, ph, bh = best
    hpeak = math.floor(ph / HEADROOM)
    while math.ceil(hpeak * HEADROOM / 256.0) * 256 > ph: hpeak -= 1
    assert predict([{"peakMemMb": hpeak, "meanCores": 0.5, "peakCores": 1}] * 3)[0] == ph
    rooms = {}
    for name, m in bands.items():
        rooms[name] = {"inUseMb": m["inUseMb"] + m["toComeMb"] - ph, "busyCores": busy,
                       "freeMemMb": M - (m["inUseMb"] + m["toComeMb"] - ph) - ph - int(margin * M),
                       "moment": {"inUseMb": m["inUseMb"], "toComeMb": m["toComeMb"]}}
        assert rooms[name]["freeMemMb"] == m["freeMemMb"]
    return {
        "budget": budget, "margin": margin, "hold": hold,
        "holder": {"bookedMemMb": bh, "bookedCores": 1, "predictedMemMb": ph,
                   "history": [{"peakMemMb": hpeak, "meanCores": 0.5, "peakCores": 1, "cpuSeconds": WALL / 2, "wallSeconds": WALL}] * 3},
        "waiter": {"bookedMemMb": bw, "bookedCores": 1, "predictedMemMb": pw, "predictedCores": pc,
                   "history": [{"peakMemMb": e["peakMemMb"], "meanCores": e["meanCores"], "peakCores": e["peakCores"],
                                "cpuSeconds": round(e["meanCores"] * WALL, 1), "wallSeconds": WALL} for e in es[-32:]]},
        "light": light(d),
        "rooms": rooms,
        "guard": judgements(d),
    }

def main():
    src = sys.argv[1]
    out = {"schema": 1, "about": "numbers replayed by tests/Statewalk/models/admission.kdl; derived by derive-admission.py", "hosts": {}}
    for host in sorted(os.listdir(src)):
        d = os.path.join(src, host)
        if os.path.isdir(d) and os.path.exists(os.path.join(d, "queue.json")):
            got = derive(host, d)
            if got: out["hosts"][host] = got
    json.dump(out, sys.stdout, indent=1)
    print()

main()
