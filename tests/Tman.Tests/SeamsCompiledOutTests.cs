using System.Text;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The statewalk race models pause tman at points named in Seams.cs, and those exist only in the build the
/// models tier makes (`-p:TmanStatewalkSeams=true`, which defines TMAN_STATEWALK_SEAMS). Every other build
/// must carry none of them: not the class, not a call, not the environment variable that would arm one. This
/// reads the tman assembly the suite runs against, which is a plain build of tman.csproj in whatever
/// configuration the suite was built in (CI's Release included).
/// </summary>
public sealed class SeamsCompiledOutTests
{
    static string RepoRoot
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tman.csproj"))) return d.FullName;
            throw new InvalidOperationException("tman.csproj not found above the test assembly");
        }
    }

    /// <summary>Every name a seam leaves in an assembly: the type, the variable, and each point's name.</summary>
    static List<string> SeamNames()
    {
        var root = RepoRoot;
        var seams = File.ReadAllText(Path.Combine(root, "Seams.cs"));
        // the precondition: the names looked for are the ones the seams use, so a rename cannot make this vacuous
        Assert.StartsWith("#if TMAN_STATEWALK_SEAMS", seams);
        Assert.Contains("\"TMAN_SEAMS_DIR\"", seams);
        var names = new List<string> { "TMAN_SEAMS_DIR" };
        foreach (var file in Directory.EnumerateFiles(root, "*.cs"))
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                     File.ReadAllText(file), "Seams\\.(?:Pause|Off)\\(\"([a-z.]+)\"\\)"))
            names.Add(m.Groups[1].Value);
        Assert.True(names.Count > 1, "no seam point found in the sources: the scan below would prove nothing");
        return names;
    }

    [Fact]
    public void APlainBuild_CarriesNoSeam()
    {
        var assembly = typeof(Tman.Program).Assembly;
        Assert.Null(assembly.GetType("Tman.Seams"));
        // string literals are UTF-16 in the user-string heap: a seam compiled in leaves its names there
        var bytes = File.ReadAllBytes(assembly.Location);
        foreach (var name in SeamNames())
        {
            var utf16 = Encoding.Unicode.GetBytes(name);
            Assert.True(bytes.AsSpan().IndexOf(utf16) < 0, $"the plain tman build carries the seam name \"{name}\"");
        }
    }
}
