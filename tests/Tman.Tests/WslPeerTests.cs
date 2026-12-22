using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Tman.Tests;

/// <summary>A hold in a WSL peer's store, read with wsl.exe when the share gives no answer (a scheduled task on Windows).</summary>
public class WslPeerTests
{
    const string Id = "0123456789abcdef";
    const string Runs = "/home/me/.tman/runs";

    static string Record() => JsonSerializer.Serialize(new RunRecord
    {
        Id = Id, Command = "hold", Args = [], State = RunState.Running, Queue = "default", Hold = true, AdmittedUtc = DateTime.UtcNow,
        AdmittedCores = 4, AdmittedMemMb = 8192, QueuedUtc = DateTime.UtcNow, StartedUtc = DateTime.UtcNow, HeartbeatUtc = DateTime.UtcNow, Cwd = "/tmp",
    }, RunRecordJsonContext.Default.RunRecord);

    /// <summary>A wsl.exe with one distro, whose find names <paramref name="found"/>; every call it gets is kept.</summary>
    static Func<string[], TimeSpan, WslPeer.Output> Wsl(List<string> calls, string running, string found, string? record = null, int findExit = 0) => (args, _) =>
    {
        calls.Add(string.Join(' ', args));
        return args.Contains("--running") ? new(running.Length > 0 ? 0 : -1, running)
            : args.Contains("find") ? new(findExit, found)
            : new(record is null ? 1 : 0, record ?? "");
    };

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu-26.04\home\me\.tman", "Ubuntu-26.04", "/home/me/.tman")]
    [InlineData(@"\\wsl$\Debian\home\me\.tman\", "Debian", "/home/me/.tman")]
    [InlineData("//WSL.localhost/Ubuntu/root/.tman", "Ubuntu", "/root/.tman")]
    public void TheDistroIsTheOneThePeersPathNames(string store, string distro, string path)
    {
        Assert.True(WslPeer.TryParse(store, out var d, out var p));
        Assert.Equal((distro, path), (d, p));
    }

    [Theory]
    [InlineData("/mnt/c/Users/me/.tman")]
    [InlineData(@"C:\Users\me\.tman")]
    [InlineData(@"\\server\share\.tman")]
    [InlineData(@"\\wsl.localhost\Ubuntu")]
    [InlineData(@"\\wsl.localhost\\home")]
    public void AnyOtherPath_IsNotAskedThroughWsl(string store) => Assert.False(WslPeer.TryParse(store, out _, out _));

    [Fact]
    public void AHoldInARunningDistro_IsRead()
    {
        var calls = new List<string>();
        var a = WslPeer.Read("Ubuntu", "/home/me/.tman", Id, Wsl(calls, "docker-desktop\r\nubuntu\r\n", $"{Runs}/{Id}.json\n", Record()));
        Assert.Null(a.Miss);
        Assert.False(a.Releasing);
        Assert.Equal((Id, true, 4.0), (a.Record?.Id, a.Record?.Hold, a.Record?.AdmittedCores));
        Assert.Equal("-l --running -q", calls[0]);
        Assert.All(calls.Skip(1), c => Assert.StartsWith("-d Ubuntu --exec ", c));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ubuntu-24.04\n")]
    public void ADistroThatIsNotRunning_IsNeverStarted(string running)
    {
        var calls = new List<string>();
        var a = WslPeer.Read("Ubuntu", "/home/me/.tman", Id, Wsl(calls, running, $"{Runs}/{Id}.json", Record()));
        Assert.Equal("distro Ubuntu is not running", a.Miss);
        Assert.Equal(["-l --running -q"], calls);
    }

    [Fact]
    public void ARecordThatIsNotThere_IsAnAnswer_AndAStoreThatCannotBeReadIsNone()
    {
        var gone = WslPeer.Read("Ubuntu", "/home/me/.tman", Id, Wsl([], "Ubuntu", ""));
        Assert.Null(gone.Record);
        Assert.Null(gone.Miss);
        Assert.Contains("find " + Runs, WslPeer.Read("Ubuntu", "/home/me/.tman", Id, Wsl([], "Ubuntu", "", findExit: 1)).Miss);
        Assert.Contains("cat", WslPeer.Read("Ubuntu", "/home/me/.tman", Id, Wsl([], "Ubuntu", $"{Runs}/{Id}.json")).Miss);
        Assert.Contains("no record", WslPeer.Read("Ubuntu", "/home/me/.tman", Id, Wsl([], "Ubuntu", $"{Runs}/{Id}.json", "{\"Id\":")).Miss);
    }

    [Fact]
    public void AllItsCallsShareOneBudget()
    {
        var budget = WslPeer.Budget;
        WslPeer.Budget = TimeSpan.Zero;
        try
        {
            var calls = new List<string>();
            Assert.Contains("no answer within", WslPeer.Read("Ubuntu", "/home/me/.tman", Id, Wsl(calls, "Ubuntu", "")).Miss);
            Assert.Empty(calls);
        }
        finally { WslPeer.Budget = budget; }
    }

    [Fact]
    public void AShareThatGivesNoAnswer_IsReadInsideTheDistro_AndTheRunNests()
    {
        using var none = new TempDir();
        var store = Path.Combine(none.Path, "no-such-share");
        WslPeer.Answer? Inside(string s, string id) { Assert.Equal((store, Id), (s, id)); return new(JsonSerializer.Deserialize(Record(), RunRecordJsonContext.Default.RunRecord)); }
        var v = Nesting.Decide("peer:" + Id, _ => null, loadPeer: id => Nesting.ReadPeer(store, id, Inside, out _));
        Assert.Equal(Nesting.Kind.UnderBooking, v.Kind);
        Assert.True(v.OnPeer);
    }

    [Fact]
    public void AStoreThatAnswers_IsNeverAskedThroughWsl()
    {
        using var peer = new TempDir();
        Directory.CreateDirectory(Path.Combine(peer.Path, "runs"));
        WslPeer.Answer? Never(string s, string id) => throw new InvalidOperationException("asked");
        Assert.Null(Nesting.ReadPeer(peer.Path, Id, Never, out var miss));
        Assert.Equal("the peer store has no such record", miss);
        File.WriteAllText(Path.Combine(peer.Path, "runs", Id + ".json"), Record());
        Assert.Equal(Id, Nesting.ReadPeer(peer.Path, Id, Never, out miss)?.Id);
        Assert.Null(miss);
    }

    [Fact]
    public void WhenNeitherAnswers_TheRunSaysBothReasons()
    {
        using var none = new TempDir();
        var store = Path.Combine(none.Path, "no-such-share");
        Nesting.PeerUnanswered = false;
        Assert.Null(Nesting.ReadPeer(store, Id, (_, _) => new(null, Miss: "distro Ubuntu is not running"), out var miss));
        Assert.Equal("the peer store could not be read; distro Ubuntu is not running", miss);
        Assert.True(Nesting.PeerUnanswered);
        // a peer that is no WSL store has the first reason alone
        Assert.Null(Nesting.ReadPeer(store, Id, (_, _) => null, out miss));
        Assert.Equal("the peer store could not be read", miss);
        // and one the distro says is not there, or is being released, has answered
        Nesting.PeerUnanswered = false;
        Assert.Null(Nesting.ReadPeer(store, Id, (_, _) => new(null), out miss));
        Assert.Equal("the peer store has no such record", miss);
        var hold = JsonSerializer.Deserialize(Record(), RunRecordJsonContext.Default.RunRecord);
        Assert.Null(Nesting.ReadPeer(store, Id, (_, _) => new(hold, Releasing: true), out miss));
        Assert.Contains("being released", miss);
        Assert.False(Nesting.PeerUnanswered);
    }

    [UnixFact("runs sh")]
    public void AProgramThatHangsOrNeverStopsWriting_IsEnded()
    {
        var took = Stopwatch.StartNew();
        Assert.Contains("no answer within", WslPeer.Run("/bin/sh", ["-c", "sleep 60"], TimeSpan.FromMilliseconds(300)).Miss);
        Assert.Contains("wrote more than", WslPeer.Run("/bin/sh", ["-c", "yes"], TimeSpan.FromSeconds(30)).Miss);
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(25), $"took {took.Elapsed}");
        Assert.Equal((3, "hi\n"), WslPeer.Run("/bin/sh", ["-c", "echo hi; echo no >&2; exit 3"], TimeSpan.FromSeconds(30)) is var o ? (o.Exit, o.Out) : default);
        Assert.Contains("could not be started", WslPeer.Run("/no/such/wsl.exe", [], TimeSpan.FromSeconds(30)).Miss);
    }
}
