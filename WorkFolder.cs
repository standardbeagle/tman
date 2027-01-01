namespace Tman;

/// <summary>
/// The folder tman was started in, read in this one place. It can be gone while a process still stands in it (a worktree or a
/// temporary folder removed meanwhile); .NET then throws an unnamed file error, which ended in a stack trace and a core dump.
/// </summary>
public static class WorkFolder
{
    public static string Here()
    {
        try { return Directory.GetCurrentDirectory(); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new KnownError("the folder this was started in no longer exists",
                ["change to a folder that exists and run the command again"], Runner.ExitNotFound, e);
        }
    }
}
