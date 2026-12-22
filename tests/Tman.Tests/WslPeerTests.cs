using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Tman.Tests;

/// <summary>A hold in a WSL peer's store, read with wsl.exe when the share gives no answer (a scheduled task on Windows).</summary>
[Collection("cwd")]   // changes how long a peer is waited for, and TMAN_HOME
public class WslPeerTests : IDisposable
{
    readonly TimeSpan _prevPeerTimeout = Capacity.PeerTimeout;
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");

    public WslPeerTests() => Capacity.PeerTimeout = TimeSpan.FromSeconds(30);

    public void Dispose()
    {
        Capacity.PeerTimeout = _prevPeerTimeout;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
    }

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
        Assert.Contains("distro Ubuntu is not ", a.Miss);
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
        var v = Nesting.Decide("peer:" + Id, _ => null, loadPeer: id => Nesting.ReadPeer(store, id, Inside, out _, out _));
        Assert.Equal(Nesting.Kind.UnderBooking, v.Kind);
        Assert.True(v.OnPeer);
    }

    [Fact]
    public void AStoreThatAnswers_IsNeverAskedThroughWsl()
    {
        using var peer = new TempDir();
        Directory.CreateDirectory(Path.Combine(peer.Path, "runs"));
        WslPeer.Answer? Never(string s, string id) => throw new InvalidOperationException("asked");
        Assert.Null(Nesting.ReadPeer(peer.Path, Id, Never, out var miss, out _));
        Assert.Equal("the peer store has no such record", miss);
        File.WriteAllText(Path.Combine(peer.Path, "runs", Id + ".json"), Record());
        Assert.Equal(Id, Nesting.ReadPeer(peer.Path, Id, Never, out miss, out _)?.Id);
        Assert.Null(miss);
    }

    [Fact]
    public void WhenNeitherAnswers_TheRunSaysBothReasons()
    {
        using var none = new TempDir();
        var store = Path.Combine(none.Path, "no-such-share");
        Nesting.PeerUnanswered = false;
        Assert.Null(Nesting.ReadPeer(store, Id, (_, _) => new(null, Miss: "distro Ubuntu is not running"), out var miss, out _));
        Assert.Equal("the peer store could not be read; distro Ubuntu is not running", miss);
        Assert.True(Nesting.PeerUnanswered);
        // a peer that is no WSL store has the first reason alone
        Assert.Null(Nesting.ReadPeer(store, Id, (_, _) => null, out miss, out _));
        Assert.Equal("the peer store could not be read", miss);
        // and one the distro says is not there has answered
        Nesting.PeerUnanswered = false;
        Assert.Null(Nesting.ReadPeer(store, Id, (_, _) => new(null), out miss, out _));
        Assert.Equal("the peer store has no such record", miss);
        Assert.False(Nesting.PeerUnanswered);
    }

    static RunRecord Hold() => JsonSerializer.Deserialize(Record(), RunRecordJsonContext.Default.RunRecord)!;

    /// <summary>The distro's own find and cat, on a store here: what is asked for is what is tested, not only that something is.</summary>
    static WslPeer.Answer ReadHere(string store) => WslPeer.Read("Ubuntu", store, Id, (args, timeout) =>
        args.Contains("--running") ? new(0, "Ubuntu\n") : WslPeer.Run("/usr/bin/env", args[3..], timeout));

    [UnixFact("runs find and cat")]
    public void OnlyAFreshReleaseMarkOfThisHold_CountsAsItsRelease()
    {
        var budget = WslPeer.Budget;
        WslPeer.Budget = TimeSpan.FromSeconds(30);
        try
        {
            using var peer = new TempDir();
            var runs = Path.Combine(peer.Path, "runs");
            Assert.Contains("find", ReadHere(peer.Path).Miss);   // no such directory
            Directory.CreateDirectory(runs);
            Assert.Equal(new WslPeer.Answer(null), ReadHere(peer.Path));
            File.WriteAllText(Path.Combine(runs, Id + ".json"), Record());
            File.WriteAllText(Path.Combine(runs, "fedcba9876543210.aa.releasing"), "");
            var mark = Path.Combine(runs, Id + ".aa.releasing");
            File.WriteAllText(mark, "");
            File.SetLastWriteTimeUtc(mark, DateTime.UtcNow - TimeSpan.FromMinutes(5));
            var held = ReadHere(peer.Path);
            Assert.Equal((Id, false, null), (held.Record?.Id, held.Releasing, held.Miss));
            File.SetLastWriteTimeUtc(mark, DateTime.UtcNow);
            Assert.True(ReadHere(peer.Path).Releasing);
        }
        finally { WslPeer.Budget = budget; }
    }

    [Fact]
    public void AHoldBeingReleased_StopsTheRunThatLooksAgain_NotTheWalk()
    {
        using var none = new TempDir();
        var store = Path.Combine(none.Path, "no-such-share");
        // as on the share: the walk nests, so the run marks itself and looks again, and the release or the run sees the other.
        // Booking its own room here instead would be a second booking whenever that release is refused
        var v = Nesting.Decide("peer:" + Id, _ => null,
            loadPeer: id => Nesting.ReadPeer(store, id, (_, _) => new(Hold(), Releasing: true), out _, out _));
        Assert.Equal(Nesting.Kind.UnderBooking, v.Kind);
        Assert.Contains("was being released", Nesting.PeerParentGoing(store, Id, (_, _) => new(Hold(), Releasing: true), out var answered));
        Assert.True(answered);
    }

    [Fact]
    public void ARunLooksAgainAtItsHold_InsideTheDistro_WhenTheShareGivesNoAnswer()
    {
        using var none = new TempDir();
        var store = Path.Combine(none.Path, "no-such-share");
        Assert.Null(Nesting.PeerParentGoing(store, Id, (_, _) => new(Hold()), out var answered));
        Assert.True(answered);
        Assert.Contains("no such record", Nesting.PeerParentGoing(store, Id, (_, _) => new(null), out answered));
        Assert.True(answered);
        Assert.Contains("distro Ubuntu is not running",
            Nesting.PeerParentGoing(store, Id, (_, _) => new(null, Miss: "distro Ubuntu is not running"), out answered));
        Assert.False(answered);
    }

    [UnixFact("takes the read permission from a directory")]
    public void ARecordWhoseReleaseMarksCannotBeListed_IsNotShownToHold()
    {
        if (Environment.UserName == "root") return;   // root reads it all the same
        using var peer = new TempDir();
        var runs = Path.Combine(peer.Path, "runs");
        Directory.CreateDirectory(runs);
        File.WriteAllText(Path.Combine(runs, Id + ".json"), Record());
        Assert.Null(Nesting.PeerParentGoing(peer.Path, Id, (_, _) => null, out _));
        File.SetUnixFileMode(runs, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            Assert.Contains("did not show whether it is being released", Nesting.PeerParentGoing(peer.Path, Id, (_, _) => null, out var answered));
            Assert.False(answered);
            // inside the distro both are read: a listing slower than the time given it must not stop a run under a live hold
            Assert.Null(Nesting.PeerParentGoing(peer.Path, Id, (_, _) => new(Hold()), out answered));
            Assert.True(answered);
            Assert.Contains("was being released", Nesting.PeerParentGoing(peer.Path, Id, (_, _) => new(Hold(), Releasing: true), out answered));
            Assert.True(answered);
        }
        finally { File.SetUnixFileMode(runs, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [WindowsFact("asks wsl.exe")]
    public void AWslPeerThatGivesNoAnswer_IsAskedThroughWslExe()
    {
        using var home = new TempDir();
        Environment.SetEnvironmentVariable("TMAN_HOME", home.Path);
        home.WriteFile("tman.kdl", """
            physical-host "box" {
                cores 64
                mem "64g"
                peer "//wsl.localhost/no-such-distro/home/me/.tman"
            }
            """);
        Assert.Null(Nesting.LoadPeer(Id));
        Assert.Contains("no-such-distro", Nesting.PeerMiss);   // only the read inside the distro names it
    }

    [WindowsFact("runs cmd")]
    public void OnWindows_AProgramThatHangsOrNeverStopsWriting_IsEnded()
    {
        // its pipes take blocking reads there, which a cancelled token does not end
        var took = Stopwatch.StartNew();
        Assert.Contains("no answer within", WslPeer.Run("cmd.exe", ["/c", "ping -n 60 127.0.0.1 >nul"], TimeSpan.FromSeconds(1)).Miss);
        Assert.True(took.Elapsed < TimeSpan.FromSeconds(40), $"took {took.Elapsed}");
        Assert.Contains("wrote more than", WslPeer.Run("cmd.exe",
            ["/c", "for /l %i in (0,0,1) do @echo 0123456789012345678901234567890123456789012345678901234567890123456789"], TimeSpan.FromSeconds(50)).Miss);
        Assert.Equal((3, "hi"), WslPeer.Run("cmd.exe", ["/c", "echo hi&exit 3"], TimeSpan.FromSeconds(30)) is var o ? (o.Exit, o.Out.Trim()) : default);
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
