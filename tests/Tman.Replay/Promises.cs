namespace Tman;

/// <summary>
/// Guaranteed starts. A promised run has a moment it starts by; whatever is admitted before then must fit beside it at that moment or be
/// predicted (p90) to have ended. Pure arithmetic over what stands on the machine, so the arbiter, the report and a replay ask one rule.
/// </summary>
static class Promises
{
    /// <summary>What a run takes and for how long (its p90 duration; null = nothing predicts it: for ever), and the moment it was promised.</summary>
    public readonly record struct Claim(string Id, double Cores, long MemMb, int Slots, TimeSpan? P90, DateTime? By);
    /// <summary>What an admitted run is charged, and when it is predicted to be gone; null = never, as a hold or a run that outlasted its history.</summary>
    public readonly record struct Standing(string Id, double Cores, long MemMb, int Slots, DateTime? End);
    public readonly record struct Room(double Cores, long MemMb, int? Slots);

    static bool Fits(Claim c, double cores, long mem, int slots, Room room) =>
        cores + c.Cores <= room.Cores + 1e-9 && mem + c.MemMb <= room.MemMb && (room.Slots is not { } n || c.Slots == 0 || slots + c.Slots <= n);

    static (double Cores, long MemMb, int Slots) At(DateTime t, IEnumerable<Standing> standing)
    {
        double cores = 0; long mem = 0; var slots = 0;
        foreach (var s in standing) if (s.End is not { } e || e > t) (cores, mem, slots) = (cores + s.Cores, mem + s.MemMb, slots + s.Slots);
        return (cores, mem, slots);
    }

    /// <summary>The first moment the claim fits beside what is predicted to stand then; null when that is never, or nobody can say.</summary>
    public static DateTime? Earliest(Claim c, IReadOnlyCollection<Standing> standing, Room room, DateTime now)
    {
        foreach (var t in standing.Where(s => s.End is { } e && e > now).Select(s => s.End!.Value).Prepend(now).Order())
            if (At(t, standing) is var (cores, mem, slots) && Fits(c, cores, mem, slots, room)) return t;
        return null;
    }

    /// <summary>
    /// Whether <paramref name="c"/>, started now, leaves every promise whole. Each promised run is looked at on its moment (or, when that can no
    /// longer be kept, on the first moment it could start): what still stands then, the newcomer unless it is predicted to be gone, and the
    /// runs promised for earlier must leave it its room. A promise whose moment nobody can project is not made worse: nothing passes it.
    /// </summary>
    public static bool Keeps(Claim c, IReadOnlyCollection<Claim> promised, IReadOnlyCollection<Standing> standing, Room room, DateTime now)
    {
        foreach (var p in promised)
        {
            if (p.Id == c.Id || p.By is not { } by) continue;
            // an earlier promise goes first: a later one never holds it back
            if (c.By is { } own && (own < by || own == by && string.CompareOrdinal(c.Id, p.Id) < 0)) continue;
            var before = promised.Where(q => q.Id != p.Id && q.Id != c.Id && q.By is { } b && (b < by || b == by && string.CompareOrdinal(q.Id, p.Id) < 0))
                .Select(q => new Standing(q.Id, q.Cores, q.MemMb, q.Slots, q.P90 is { } d ? (q.By > now ? q.By!.Value : now) + d : null));
            var stands = standing.Concat(before).ToList();
            if (Earliest(p, stands, room, now) is not { } first) return false;
            var at = first > by ? first : by;
            if (c.P90 is { } w && now + w <= at) continue;
            var (cores, mem, slots) = At(at, stands);
            if (!Fits(p, cores + c.Cores, mem + c.MemMb, slots + c.Slots, room)) return false;
        }
        return true;
    }
}
