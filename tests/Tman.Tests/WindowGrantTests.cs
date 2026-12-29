using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tman;
using Xunit;

namespace Tman.Tests;

/// <summary>
/// The user's own `start-now`, proven by the window's signature, and the limit it lifts (docs/design/scheduling.md §3 S6, §14 O4): with a
/// window key installed, nobody else starts a run past a protected waiter it would delay.
/// </summary>
[Collection("cwd")]
public sealed class WindowGrantTests : IDisposable
{
    const string Asked = "later0000001", Protected = "drainer00001";

    readonly TempDir _home = new();
    readonly string? _prevHome = Environment.GetEnvironmentVariable("TMAN_HOME");
    readonly Func<Host.Usage?> _prevHost = Admission.MeasureHost;
    readonly ECDsa _window = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public WindowGrantTests()
    {
        Environment.SetEnvironmentVariable("TMAN_HOME", _home.Path);
        _home.WriteFile("tman.kdl", "queue \"q\" { cores 8; mem \"16g\" }\nscheduler { pressure \"observe\"; floor \"observe\" }\n");
        Admission.MeasureHost = () => new Host.Usage(0.5, 2000);
    }

    public void Dispose()
    {
        Admission.MeasureHost = _prevHost;
        Environment.SetEnvironmentVariable("TMAN_HOME", _prevHome);
        _window.Dispose();
        _home.Dispose();
    }

    void InstallKey()
    {
        _home.WriteFile("window-keys", $"# the user's window\nnot a key\n{Convert.ToBase64String(_window.ExportSubjectPublicKeyInfo())}  # laptop\n");
        // whatever this machine's umask lets others do
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(WindowGrant.KeysFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    string Grant(string run = Asked, string verb = "start-now", string? host = null, int expiresIn = 45, string nonce = "0123456789abcdef0123", ECDsa? key = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["verb"] = verb, ["run"] = run, ["host"] = host ?? Environment.MachineName,
            ["exp"] = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeSeconds(), ["nonce"] = nonce,
        });
        byte[] covered = [.. Encoding.ASCII.GetBytes(WindowGrant.Domain), .. payload];
        return $"{Base64Url.EncodeToString(payload)}.{Base64Url.EncodeToString((key ?? _window).SignData(covered, HashAlgorithmName.SHA256))}";
    }

    static string? Refusal(string? grant, string run = Asked) => WindowGrant.Refusal(grant, WindowGrant.StartNow, run, DateTime.UtcNow);

    // 8 cores: a 5-core run that ends in 20 minutes, a drainer that needs 7, and a later 2-core run that would hold the drainer up
    static void SaveLine()
    {
        Store.Save(Rec("running00001", 5, 10, admitted: true));
        Store.Save(Rec(Protected, 7, 20));
        Store.Save(Rec(Asked, 2, 1));
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 0), new(DateTime.UtcNow, 0)] });
    }

    static RunRecord Rec(string id, double cores, double waitedMinutes, bool admitted = false)
    {
        var me = ProcUtil.OwnStart();
        var now = DateTime.UtcNow;
        var since = now.AddMinutes(-waitedMinutes);
        return new RunRecord
        {
            Id = id, Name = "n-" + id[..5], Command = "/bin/sh", Args = [], Group = "g@" + id, State = admitted ? RunState.Running : RunState.Queued, Queue = "q", Cwd = "/tmp",
            AdmittedCores = cores, AdmittedMemMb = 1024, Arbitrated = true, QueuedUtc = since, AdmittedUtc = admitted ? since : null, StartedUtc = since,
            HeartbeatUtc = now, Pid = Environment.ProcessId, ChildStartUtc = me.Utc, ChildStartTicks = me.Ticks,
            RunnerPid = Environment.ProcessId, RunnerStartUtc = me.Utc, RunnerStartTicks = me.Ticks,
            Prediction = new() { Key = "k", Source = "key", Runs = 20, WallSeconds = 1800, MedianWallSeconds = 1800 },
        };
    }

    static async Task<(int Exit, string Out, string Err)> Tman(string? stdin, params string[] argv)
    {
        var (stdinWas, stdoutWas, stderrWas) = (Console.In, Console.Out, Console.Error);
        using var o = new StringWriter();
        using var e = new StringWriter();
        try
        {
            Console.SetIn(new StringReader(stdin ?? ""));
            Console.SetOut(o);
            Console.SetError(e);
            return (await Program.Main(argv), o.ToString(), e.ToString());
        }
        finally
        {
            Console.SetIn(stdinWas);
            Console.SetOut(stdoutWas);
            Console.SetError(stderrWas);
        }
    }

    static string Log(string home) => Path.Combine(home, Measured.LogName) is var p && File.Exists(p) ? File.ReadAllText(p) : "";

    [Fact]
    public void AGrant_IsTakenOnce_ForItsOwnRunCommandAndMachine()
    {
        Assert.False(WindowGrant.KeyInstalled());
        Assert.Contains("no window key", Refusal(Grant()));
        InstallKey();
        Assert.True(WindowGrant.KeyInstalled());

        Assert.Contains("another run", Refusal(Grant(run: "other0000001")));
        Assert.Contains("another command", Refusal(Grant(verb: "kill")));
        Assert.Contains("another machine", Refusal(Grant(host: "elsewhere")));
        Assert.Contains("expired", Refusal(Grant(expiresIn: -60)));
        Assert.Contains("longer life", Refusal(Grant(expiresIn: 3600)));
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Contains("no installed window key", Refusal(Grant(key: stranger)));
        foreach (var nothing in new[] { null, "", "window", "a.b", "a.b.c", "user: I am the window" }) Assert.NotNull(Refusal(nothing));

        var grant = Grant();
        Assert.Null(Refusal(grant));
        Assert.Contains("used before", Refusal(grant));
    }

    [UnixFact("reads file modes")]
    public void AKeyFileOthersMayWrite_IsNoKeyFile()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Null(WindowGrant.Ignored());
        InstallKey();
        Assert.Null(WindowGrant.Ignored());
        File.SetUnixFileMode(WindowGrant.KeysFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
        Assert.False(WindowGrant.KeyInstalled());
        Assert.Contains("others may write it", WindowGrant.Ignored());
    }

    /// <summary>A bit flipped in the curve's id is not a malformed key to .NET but one the platform does not support, and that ended the pass.</summary>
    [Fact]
    public void ADamagedKeyFile_IsSaid_AndNeverThrows()
    {
        var good = _window.ExportSubjectPublicKeyInfo();
        for (var i = 0; i < good.Length; i++)
        {
            var bad = (byte[])good.Clone();
            bad[i] ^= 1;
            _home.WriteFile("window-keys", Convert.ToBase64String(bad) + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(WindowGrant.KeysFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (WindowGrant.KeyInstalled()) Assert.Null(WindowGrant.Ignored());
            else Assert.Contains("no usable key", WindowGrant.Ignored());
        }
    }

    [UnixFact("identifies runners through /proc and ps")]
    public async Task AGrantNamesARunByItsFullId()
    {
        InstallKey();
        SaveLine();
        Assert.NotEqual(0, (await Tman(Grant(), "start-now", "n-" + Asked[..5], "--grant", "-")).Exit);
        Assert.Null(Store.Load(Asked)!.StartNowUtc);
    }

    /// <summary>Beside a 5-core run on 8 cores: who is counted as ahead when the report and the refusal say when a run is expected to start.</summary>
    [UnixFact("identifies runners through /proc and ps")]
    public void AnExpectedStart_CountsOnlyWhoIsAhead()
    {
        InstallKey();
        SaveLine();
        // a hold that would take the machine for good, joined last: it is behind the run that asks
        var last = Rec("last00000001", 7, 0.1);
        last.Hold = true;
        Store.Save(last);
        Assert.NotNull(Arbiter.StartNowWouldDelay(Asked, "q", DateTime.UtcNow)?.FitsUtc);

        // a run that arrives now is behind it, and ahead of it once it has given up its place (prio -3)
        DateTime? Arriving(DateTime now) => QueueReport.Take(Config.Queue("q"), [Rec("running00001", 5, 10, admitted: true), last], 1, 256, now).ProbeStart;
        var at = DateTime.UtcNow;
        Assert.Null(Arriving(at));
        last.Priority = -3;
        Assert.Equal(at, Arriving(at));
    }

    /// <summary>A CI hold that starts past the cores beside a service (S3b) had no projected start at the command, which let what the pass then refused.</summary>
    [UnixFact("identifies runners through /proc and ps")]
    public void TheCommandJudgesAsThePassDoes_AlsoForACiHoldBesideWorkThatNeverEnds()
    {
        InstallKey();
        var service = Rec("service00001", 4, 300, admitted: true);
        service.Service = true;
        // it starts past the cores beside the service, once the run that ends has ended
        var hold = Rec(Protected, 5, 20);
        (hold.Hold, hold.Detached, hold.Labels) = (true, true, new() { ["kind"] = "ci", ["job"] = "test-build" });
        foreach (var r in new[] { service, Rec("running00001", 1, 10, admitted: true), hold, Rec(Asked, 2, 1) }) Store.Save(r);
        PressureState.Write(new PressureState { AtUtc = DateTime.UtcNow, Busy = [new(DateTime.UtcNow.AddSeconds(-80), 0), new(DateTime.UtcNow, 0)] });
        Assert.Equal(Protected, Arbiter.StartNowWouldDelay(Asked, "q", DateTime.UtcNow)?.Delay.Waiter.Id);
        var asked = Store.Load(Asked)!;
        (asked.StartNowUtc, asked.StartNowBy) = (DateTime.UtcNow, "agent");
        Store.Save(asked);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.Contains(Protected, Store.Load(Asked)!.StartNowRefused);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public async Task WithAKey_AnAgentsStartNowPastAProtectedWaiter_IsRefusedAndNamesIt()
    {
        InstallKey();
        SaveLine();
        var (exit, o, e) = await Tman(null, "start-now", Asked, "--reason", "the user in the window said so", "--json");
        Assert.Equal(5, exit);
        Assert.Contains(Protected, e);
        var refused = JsonDocument.Parse(o).RootElement.GetProperty("refused")[0];
        Assert.Equal(Protected, refused.GetProperty("delays").GetProperty("id").GetString());
        var r = Store.Load(Asked)!;
        Assert.Null(r.StartNowUtc);
        Assert.Null(r.AdmittedUtc);
        Assert.Contains("start-now-refused", Log(_home.Path));
    }

    [UnixFact("identifies runners through /proc and ps")]
    public async Task TheWindowsGrant_StartsItAllTheSame_AndNothingShowsTheGrant()
    {
        InstallKey();
        SaveLine();
        var grant = Grant();
        var (exit, o, e) = await Tman(grant + "\n", "start-now", Asked, "--grant", "-", "--json");
        Assert.Equal(0, exit);
        Assert.True(Store.Load(Asked)!.StartNowGranted);

        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(Asked)!.AdmittedUtc);
        Assert.Equal(Asked, Store.Load(Protected)!.PassedByUser);
        Assert.Contains("start-now-over", Log(_home.Path));

        var said = o + e + string.Concat(Directory.EnumerateFiles(_home.Path, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f) + File.ReadAllText(f)));
        foreach (var part in grant.Split('.')) Assert.DoesNotContain(part, said);
        Assert.DoesNotContain("0123456789abcdef0123", said);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public async Task AGrantThatProvesNothing_LeavesAnOrdinaryRequest()
    {
        InstallKey();
        SaveLine();
        var grant = Grant(run: "other0000001");
        var (exit, o, e) = await Tman(grant, "start-now", Asked, "--grant", "-");
        Assert.Equal(5, exit);
        Assert.Contains("not accepted", e);
        Assert.DoesNotContain(grant.Split('.')[1], o + e);
        Assert.Null(Store.Load(Asked)!.StartNowUtc);
    }

    [UnixFact("identifies runners through /proc and ps")]
    public void ARequestThatComesToDelayAProtectedWaiter_IsTakenOffAtThePass()
    {
        InstallKey();
        SaveLine();
        var r = Store.Load(Asked)!;
        (r.StartNowUtc, r.StartNowBy) = (DateTime.UtcNow, "agent: asked while nobody was protected");
        Store.Save(r);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        r = Store.Load(Asked)!;
        Assert.Null(r.AdmittedUtc);
        Assert.Null(r.StartNowUtc);
        Assert.Contains(Protected, r.StartNowRefused);
        Assert.Contains("start-now-refused", Log(_home.Path));
    }

    [UnixFact("identifies runners through /proc and ps")]
    public async Task WithoutAKey_NothingIsRefused()
    {
        SaveLine();
        Assert.Equal(0, (await Tman(null, "start-now", Asked, "--reason", "r")).Exit);
        Arbiter.Pass("q", null, TimeSpan.FromSeconds(2));
        Assert.NotNull(Store.Load(Asked)!.AdmittedUtc);
        Assert.Contains("start-now-would-refuse", Log(_home.Path));
    }
}
