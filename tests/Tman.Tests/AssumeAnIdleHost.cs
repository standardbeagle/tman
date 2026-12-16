using System.Runtime.CompilerServices;
using Tman;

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
        foreach (var v in new[] { Confinement.MemScopeEnvVar, Confinement.MemLimitEnvVar, Confinement.MemBookedEnvVar })
            Environment.SetEnvironmentVariable(v, null);
    }
}
