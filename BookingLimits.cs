using System.Globalization;

namespace Tman;

/// <summary>
/// <c>limits { … }</c> in the machine config: a kernel limit on every run that was admitted with a booking, as a factor of
/// that booking, whoever started it. A run that books 4 cores and 6 GB and then takes 27 cores and 17 GB (growing
/// 30 GB a minute) is the machine's problem, not the run's: a booking is what admission planned with, and nothing held the
/// run to it unless its starter happened to use a tool that did (a bare `ssh host tman run` did not).
/// <para>
/// OFF unless the machine's config has the block. Only an admitted run with a booking is limited: not a hold, not a
/// <c>--service</c> run (or one that looks like a dev server), not a nested run (it stays in its parent's scope), and not one
/// that set its own <c>limit-mem</c> / <c>max-cpu</c> (an explicit limit stands). Where the scope cannot be made (no user
/// systemd session, no memory controller) the run goes on without the limit and says so; it never fails because of it.
/// </para>
/// <para>
/// <c>mode "record"</c> (the default) holds the run only to a far looser stop, <c>loose</c> below, and records the limit it
/// WOULD have been held to (<see cref="RunRecord.LimitProposedMb"/>) and whether the run went past it
/// (<see cref="RunRecord.LimitWouldKill"/>), so a machine can see what enforcing would end before it does.
/// <c>mem-ceiling</c> (a fraction of the machine's memory, off by default) caps that limit at its share of the machine, never under
/// the booking + 2 GB: 2.5 x a large booking can still be most of the machine.
/// <c>mode "enforce"</c> holds it to <c>mem-max</c> x booking (and at least booking + <c>mem-headroom</c>) and nothing softer: a
/// <c>MemoryHigh</c> below it does not stop a run that cannot swap, it throttles it to a crawl (measured: 600 MB asked of a 100 MB
/// booking, still going after 90 s), so the run keeps its booking and holds up everyone behind it. <c>mem-high</c> exists, off, and
/// must then sit within 10% of <c>mem-max</c>. With <c>cpu</c>, a CPU quota of that many times the booked cores.
/// </para>
/// <para>
/// A run the limit ended is "at least this much": its recorded peak is raised to the limit, so the next booking of the same
/// work (History, Sizing) goes up by itself instead of the run dying the same way every time.
/// </para>
/// </summary>
public sealed record BookingLimits(
    bool Enforce,
    double? MemHigh,
    double MemMax,
    long HeadroomMb,
    double LooseRam,
    double LooseFactor,
    long LooseHeadroomMb,
    double? Cpu,
    double? MemCeiling = null)
{
    /// <summary>What mem-ceiling never goes under: the booking and this much (MB).</summary>
    public const long CeilingFloorMb = 2048;

    public static BookingLimits Defaults => new(false, null, 2.5, 4096, 0.5, 3.0, 10240, null, null);

    /// <summary><c>limits { mode "record"; mem-ceiling 0.6; mem-high 1.5; mem-max 2.5; mem-headroom "4g"; loose-ram 0.5; loose-factor 3; loose-headroom "10g"; cpu 1.5 }</c>, every setting optional.</summary>
    internal static BookingLimits Read(KdlNode n, string where, Func<KdlNode, string, long> parseMem)
    {
        if (n.Args.Count > 0) throw new FormatException($"{where}: takes a block, as in limits {{ mode \"record\"; mem-max 2.5 }}");
        var d = Defaults;
        var enforce = d.Enforce;
        double? high = d.MemHigh;
        double max = d.MemMax, looseRam = d.LooseRam, looseFactor = d.LooseFactor;
        long headroom = d.HeadroomMb, looseHeadroom = d.LooseHeadroomMb;
        double? cpu = null, ceiling = null;
        var seen = new HashSet<string>();
        double Num(KdlNode c, double min)
        {
            if (c.Children.Count != 0 || c.Args.Count != 1 || !double.TryParse(c.Arg(0), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < min || double.IsInfinity(v))
                throw new FormatException($"{where}: {c.Name} takes a number of at least {min:0.##}, as in {c.Name} {min:0.##}");
            return v;
        }
        foreach (var c in n.Children)
        {
            if (!seen.Add(c.Name)) throw new FormatException($"{where}: {c.Name} is set twice");
            switch (c.Name)
            {
                case "mode":
                    enforce = c.Arg(0) switch
                    {
                        "record" => false,
                        "enforce" => true,
                        _ => throw new FormatException($"{where}: mode takes \"record\" or \"enforce\""),
                    };
                    break;
                case "mem-high": high = Num(c, 1); break;
                case "mem-max": max = Num(c, 1); break;
                case "mem-headroom": headroom = parseMem(c, where); break;
                case "loose-ram": looseRam = Num(c, 0.05); if (looseRam > 1) throw new FormatException($"{where}: loose-ram is a fraction of the machine's memory, at most 1"); break;
                case "loose-factor": looseFactor = Num(c, 1); break;
                case "loose-headroom": looseHeadroom = parseMem(c, where); break;
                case "cpu": cpu = Num(c, 1); break;
                case "mem-ceiling":
                    ceiling = Num(c, 0.05);
                    if (ceiling > 1) throw new FormatException($"{where}: mem-ceiling is a fraction of the machine's memory, at most 1");
                    break;
                default:
                    throw new FormatException($"{where}: unknown setting \"{c.Name}\" (expected mode, mem-high, mem-max, mem-headroom, loose-ram, loose-factor, loose-headroom, cpu or mem-ceiling)");
            }
        }
        if (high is { } h && (h > max || h < 0.9 * max))
            throw new FormatException(
                $"{where}: mem-high {h:0.##} must be between 0.9 x mem-max ({0.9 * max:0.##}) and mem-max ({max:0.##}). Below that a run is not stopped but " +
                "throttled to a crawl once it cannot swap, keeping its booking and holding up everyone behind it; mem-high is by default off");
        return new BookingLimits(enforce, high, max, headroom, looseRam, looseFactor, looseHeadroom, cpu, ceiling);
    }

    /// <summary>What a booking of <paramref name="bookedMb"/> is held to on a machine of <paramref name="ramMb"/>.</summary>
    public (long ProposedMb, long LooseMb) MemoryMax(long bookedMb, long ramMb)
    {
        var proposed = (long)Math.Ceiling(Math.Max(MemMax * bookedMb, bookedMb + HeadroomMb));
        // a share of the machine, for a booking whose multiple would leave nothing beside it: never under the booking + 2 GB
        if (MemCeiling is { } share) proposed = Math.Max(bookedMb + CeilingFloorMb, Math.Min(proposed, (long)(share * ramMb)));
        var loose = (long)Math.Min(LooseRam * ramMb, Math.Max(LooseFactor * bookedMb, bookedMb + LooseHeadroomMb));
        return (proposed, Math.Max(proposed, loose));
    }

    /// <summary>Whether <paramref name="r"/> is one this applies to, and why not when it is not (null: it applies).</summary>
    internal static string? NotApplicable(RunRecord r) =>
        !OperatingSystem.IsLinux() ? "not Linux"
        : r.Hold ? "a hold"
        : r.Service ? "a service"
        : r.ParentId is not null || Environment.GetEnvironmentVariable(Confinement.MemScopeEnvVar) is { Length: > 0 } ? "nested"
        : r.AdmittedMemMb is not > 0 ? "unbooked"
        : r.Caps.LimitMemMb is not null ? "its own limit-mem stands"
        : null;

    /// <summary>
    /// <paramref name="caps"/> with the machine's limits for this run, and the figures that went into them; null when none apply.
    /// <paramref name="ramMb"/> is the machine's memory.
    /// </summary>
    internal Derived? For(RunRecord r, long ramMb)
    {
        if (NotApplicable(r) is not null) return null;
        var booked = r.AdmittedMemMb!.Value;
        var (proposed, loose) = MemoryMax(booked, ramMb);
        var caps = r.Caps;
        long limit = Enforce ? proposed : loose;
        caps = caps with { LimitMemMb = limit };
        long? highMb = Enforce && MemHigh is { } hf ? Math.Min((long)Math.Ceiling(hf * booked), limit - 1) : null;
        var note = new List<string> { $"memory.max {Canon.Mem(limit)}" + (Enforce ? "" : $" (record mode: the proposed {Canon.Mem(proposed)} is only recorded)") };
        if (highMb is { } h) note.Add($"memory.high {Canon.Mem(h)}");
        if (Enforce && Cpu is { } f && r.AdmittedCores is { } cores and > 0 && caps.MaxCpuPct is null && Host.MachineCpus > 0)
        {
            var pct = Math.Round(Math.Min(f * cores, Host.MachineCpus) / Host.MachineCpus * 100.0, 2);
            if (pct < 100)
            {
                caps = caps with { MaxCpuPct = pct, MaxCpuAction = "limit" };
                note.Add(string.Create(CultureInfo.InvariantCulture, $"cpu {Math.Min(f * cores, Host.MachineCpus):0.##} cores"));
            }
        }
        return new Derived(caps, limit, proposed, highMb, $"booked {Canon.Mem(booked)}: " + string.Join(", ", note));
    }

    internal sealed record Derived(Caps Caps, long LimitMb, long ProposedMb, long? HighMb, string Note);

    /// <summary>Said once the run is over: in record mode, whether the proposed limit would have ended it.</summary>
    internal static void Finish(RunRecord r)
    {
        if (r.LimitProposedMb is not { } proposed || r.BookingLimit is not { } note) return;
        var used = Math.Max(r.PeakMemMb, r.MemPeakMb ?? 0);
        r.LimitWouldKill = used > proposed;
        if (r.LimitWouldKill == true)
            Console.Error.WriteLine($"tman: limits (record only): this run used {Canon.Mem(used)}; the proposed limit {Canon.Mem(proposed)} would have ended it ({note})");
    }

    /// <summary>The message of a run the limit ended: what it used, what it booked, what held it, and what to do.</summary>
    internal static string KillMessage(RunRecord r) =>
        $"used {Canon.Mem(Math.Max(r.PeakMemMb, r.LimitMb ?? 0))}, booked {Canon.Mem(r.AdmittedMemMb ?? 0)}, limit {Canon.Mem(r.LimitMb ?? 0)} " +
        "(this machine's limits hold every booked run to a multiple of its booking); cap its workers or book more";
}
