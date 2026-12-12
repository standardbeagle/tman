using System.Runtime.CompilerServices;

namespace Tman.Tests;

static class NeverTheRealStore
{
    /// <summary>
    /// Every test class that touches the store points TMAN_HOME at its own temp dir and, on dispose, puts
    /// back what it found. What it found was unset, and anything still running after a dispose — a
    /// background wait, a task a timed-out test left — then read the developer's or runner's real
    /// ~/.tman. That was harmless enough while stray writes were a record or two; once every sweep moved
    /// finished records into runs/done, a test run on build3 migrated the runner's real store from under
    /// the tman 0.14.0 serving it (2026-12-12: 1,041 records in ~/.tman/runs/done there). The suite's
    /// default is a throwaway store, so "put back what was found" puts back that.
    /// </summary>
    [ModuleInitializer]
    internal static void Install()
    {
        var home = Path.Combine(Path.GetTempPath(), $"tman-tests-{Environment.ProcessId}");
        Directory.CreateDirectory(home);
        Environment.SetEnvironmentVariable("TMAN_HOME", home);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(home, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
    }
}
