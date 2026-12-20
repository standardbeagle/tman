using System.Text.RegularExpressions;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// tman's test seams are statics of the process, and xUnit runs collections side by side. A class that changes one, or calls what reads one,
/// belongs in the serial collection "cwd": five backfill tests outside it failed on one CI machine only, when a neighbour had set the
/// starvation bound to 100 ms (2026-12-20).
/// </summary>
public class SharedSettingsTests
{
    static readonly Regex Seam = new(@"\b(Admission\.(StarvationBound|MeasureHost|MaxReservationWait)|Arbiter\.PassHost|Clock\.Source|HoldUsage\.Sampler)\b");
    /// <summary>What decides by them: the admission rule and its line, the report, a pass.</summary>
    static readonly Regex Reader = new(@"\b(Admission\.(Admits|Drains\w*|Starving|PastBackfill|BackfillUntil|DefaultBackfillUntil|LapsedReserver|ReservationHolder|ReservationOf|UnattributedLoad)|QueueReport\.(Take|Json|Text|Of)\w*|Arbiter\.Pass)\(");
    static readonly Regex Class = new(@"(?m)^(?<attributes>(?:(?:\[|//).*\r?\n)*)(?:public|internal) (?:sealed |static |abstract |partial )*class (?<name>\w+)");

    internal static IEnumerable<string> Outside(string source)
    {
        var classes = Class.Matches(source);
        for (var i = 0; i < classes.Count; i++)
        {
            if (classes[i].Groups["attributes"].Value.Contains("[Collection(\"cwd\")]", StringComparison.Ordinal)) continue;
            var body = source[classes[i].Index..(i + 1 < classes.Count ? classes[i + 1].Index : source.Length)];
            body = Regex.Replace(body, @"//.*|""(?:\\.|[^""\\\n])*""", "");
            if ((Seam.Match(body) is { Success: true } s ? s : Reader.Match(body)) is { Success: true } m)
                yield return $"{classes[i].Groups["name"].Value}: {m.Value.TrimEnd('(')}";
        }
    }

    [Fact]
    public void AClassThatUsesASharedSettingIsInTheSerialCollection()
    {
        var found = Directory.GetFiles(Path.Combine(RepoRoot(), "tests", "Tman.Tests"), "*.cs").Order(StringComparer.Ordinal).SelectMany(f => Outside(File.ReadAllText(f))).ToList();
        Assert.True(found.Count == 0, "put [Collection(\"cwd\")] on: " + string.Join("; ", found));
    }

    [Fact]
    public void BothAChangeAndADependenceAreSeen()
    {
        Assert.Equal(["A: Admission.StarvationBound"], Outside("public class A\n{\n    void T() => Admission.StarvationBound = default;\n}\n"));
        Assert.Equal(["B: Admission.Admits"], Outside("public class B\n{\n    bool T() => Admission.Admits(x);\n}\n"));
        Assert.Empty(Outside("[Collection(\"cwd\")] // why\npublic class C\n{\n    bool T() => Admission.Admits(x);\n}\n"));
        Assert.Empty(Outside("public class D\n{\n    // Admission.StarvationBound\n}\n"));
    }

    static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "tman.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("no tman.csproj above " + AppContext.BaseDirectory);
    }
}
