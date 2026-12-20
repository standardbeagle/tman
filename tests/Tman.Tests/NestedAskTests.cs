using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>A nested run that asks for more than its parent holds is told so (NestedAsk).</summary>
public class NestedAskTests
{
    static RunRecord Run(string id, double? cores, long? memMb, string? parent = null) => new()
    {
        Id = id, Command = "x", Args = [], AdmittedCores = cores, AdmittedMemMb = memMb, ParentId = parent,
    };

    [Fact]
    public void ARunThatAsksForMoreThanItsParentHoldsIsWarnedNamingBoth()
    {
        var said = NestedAsk.Warning(Run("parent000001", 4, 6 * 1024), 8, 12 * 1024);
        Assert.NotNull(said);
        Assert.Contains("part of run parent000001", said);
        Assert.Contains("8 cores (it holds 4)", said);
        Assert.Contains("12.0GB (it holds 6.0GB)", said);
    }

    [Fact]
    public void OnlyWhatIsOverIsNamed()
    {
        var said = NestedAsk.Warning(Run("p", 4, 6 * 1024), 2, 8 * 1024);
        Assert.NotNull(said);
        Assert.DoesNotContain("cores", said);
        Assert.Contains("8.0GB (it holds 6.0GB)", said);
    }

    [Fact]
    public void ARunWithinItsParentOrAskingNothingIsNotWarned()
    {
        var parent = Run("p", 4, 6 * 1024);
        Assert.Null(NestedAsk.Warning(parent, 4, 6 * 1024));
        Assert.Null(NestedAsk.Warning(parent, null, null));
        Assert.Null(NestedAsk.Warning(null, 64, 1 << 20));
    }

    [Fact]
    public void ARunNestedInANestedRunIsMeasuredAgainstTheAncestorThatBooked()
    {
        var top = Run("top", 4, 6 * 1024);
        var middle = Run("middle", null, null, parent: "top");
        var runs = new Dictionary<string, RunRecord> { ["top"] = top, ["middle"] = middle };
        Assert.Same(top, NestedAsk.BookedAncestor(middle, id => runs.GetValueOrDefault(id)));
        Assert.Null(NestedAsk.BookedAncestor(Run("lost", null, null, parent: "gone"), id => runs.GetValueOrDefault(id)));
    }
}
