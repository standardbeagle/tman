using System.Runtime.CompilerServices;
using Tman;
using Xunit;

namespace Tman.Tests;

static class AssumeAnIdleHost
{
    /// <summary>
    /// The host's real load is whatever else this machine is doing, so a test admitting beside an
    /// admitted run would pass or fail with it. Every test sees an unmeasured host unless it fakes one.
    /// </summary>
    [ModuleInitializer]
    internal static void Install()
    {
        Admission.MeasureHost = () => null;
        // and every tman this suite starts as a process: with nothing admitted, a queue's head now
        // waits for outside load, so a child judging the CI machine's real load would wait out the
        // starvation bound behind whatever else that machine runs
        Environment.SetEnvironmentVariable(Host.LoadEnvVar, "off");
        // and no scope of an outer tman: a suite run under a tman that holds its runs to a limit (a machine's `limits`) is told the scope
        // it is in, and every test that drives `tman run` would read it as its own parent's
        foreach (var v in new[] { Confinement.MemScopeEnvVar, Confinement.MemLimitEnvVar, Confinement.MemBookedEnvVar, Confinement.CpuLimitEnvVar })
            Environment.SetEnvironmentVariable(v, null);
        // and no run of an outer tman: its labels are inherited by every run a test starts, in this process and in every tman it
        // spawns, and a `prio` label among them moves that run up the line. fleet-run starts a job with `prio=1`, so a waiter a test
        // saved a minute ahead of the run it started was behind it (NamedQueueRunTests), only under such a job. A helper that
        // removes these from its child's environment was the guard, and one that did not was the hole: cleared here, once, for all
        foreach (var v in TmanProcess.Inherited)
            Environment.SetEnvironmentVariable(v, null);
    }
}

/// <summary>The suite runs as no outer tman's run, whatever started it (hosted CI starts it as none; fleet-run and `tman test` as one).</summary>
[Collection("cwd")]
public class TheSuiteIsNoOuterRunTests
{
    [Fact]
    public void NothingAnOuterRunHandsDown_ReachesATest()
    {
        foreach (var v in TmanProcess.Inherited)
            Assert.True(Environment.GetEnvironmentVariable(v) is null, $"{v} is inherited from the run that started the suite");
    }
}
