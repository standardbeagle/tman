using Xunit;

namespace Tman.Tests;

/// <summary>
/// tman started in a folder that is gone (2026-12-29: 24 core dumps of `tman queue --json` in 14 seconds, from temporary folders a
/// script had removed). Driven through the real binary: inside the test host the working folder always exists.
/// </summary>
public class DeletedFolderTests : IDisposable
{
    readonly TempDir _home = new(), _work = new();

    /// <summary>A queue, as a hold is refused without one before it looks at anything else.</summary>
    public DeletedFolderTests() => _home.WriteFile("tman.kdl", "queue \"default\" {\n    cores 2\n    mem 2g\n}\n");

    public void Dispose() { _home.Dispose(); _work.Dispose(); }

    async Task<TmanProcess.Result> FromADeletedFolder(params string[] args)
    {
        var gone = Directory.CreateDirectory(Path.Combine(_work.Path, "gone")).FullName;
        var r = await TmanProcess.RunInADeletedFolder(_home.Path, gone, args);
        Assert.False(Directory.Exists(gone));
        Assert.DoesNotContain("Unhandled exception", r.Err);
        return r;
    }

    [Theory]
    [InlineData("run", "--", "true")]
    [InlineData("hold", "--cores", "1", "--mem", "1g")]
    [InlineData("init")]
    [InlineData("some-alias")]
    public async Task WhatNeedsTheFolder_EndsWithOneLineThatNamesTheCause(params string[] args)
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await FromADeletedFolder(args);
        Assert.Equal(127, r.Exit);
        Assert.Contains("tman: the folder this was started in no longer exists", r.Err);
    }

    [Theory]
    [InlineData("queue", "--json")]
    [InlineData("list", "--json")]
    [InlineData("storage", "--json")]
    public async Task WhatOnlyReports_Works(params string[] args)
    {
        if (OperatingSystem.IsWindows()) return;
        var r = await FromADeletedFolder(args);
        Assert.True(r.Exit == 0, r.Err);
        using var _ = System.Text.Json.JsonDocument.Parse(r.Out);
    }
}
