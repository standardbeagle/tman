namespace Tman;

/// <summary>
/// <c>priority { kind "ci"; head-start "10m" }</c> in the machine config: a run labelled <c>kind=ci</c> is placed in the line as if it had joined
/// <c>head-start</c> earlier. It is aging, not a lane: a run that has waited longer than the head start is ahead of every newcomer
/// of the class, so nothing is starved, and the class cannot pass a run that joined more than <c>head-start</c> before it. Off unless
/// the block is there; an older tman ignores it (and keeps first come, first served).
/// </summary>
public sealed record QueuePriority(string Kind, TimeSpan HeadStart)
{
    internal static QueuePriority Read(KdlNode n, string where)
    {
        if (n.Args.Count > 0) throw new FormatException($"{where}: takes a block, as in priority {{ kind \"ci\"; head-start \"10m\" }}");
        string? kind = null;
        TimeSpan? head = null;
        var seen = new HashSet<string>();
        foreach (var c in n.Children)
        {
            if (!seen.Add(c.Name)) throw new FormatException($"{where}: {c.Name} is set twice");
            switch (c.Name)
            {
                case "kind":
                    kind = c.Children.Count == 0 && c.Args.Count == 1 && c.Arg(0) is { Length: > 0 } k && k.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
                        ? k : throw new FormatException($"{where}: kind takes one label value, as in kind \"ci\"");
                    break;
                case "head-start":
                    head = Caps.ParseDuration(c.Arg(0)) is { } t && t > TimeSpan.Zero && t <= TimeSpan.FromHours(2)
                        ? t : throw new FormatException($"{where}: head-start takes a duration of up to 2h, as in head-start \"10m\"");
                    break;
                default:
                    throw new FormatException($"{where}: unknown setting \"{c.Name}\" (expected kind or head-start)");
            }
        }
        if (kind is null || head is null) throw new FormatException($"{where}: needs kind and head-start, as in priority {{ kind \"ci\"; head-start \"10m\" }}");
        return new QueuePriority(kind, head.Value);
    }
}
