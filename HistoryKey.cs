using System.Security.Cryptography;
using System.Text;

namespace Tman;

/// <summary>
/// Keyed hashes for what the history compares but must not show. A run's arguments can hold a secret (<c>login hunter2</c>,
/// <c>mysql -pSECRET</c>), and a history line outlives the run and is read by other tools. Matching runs needs only equality, so the line
/// keeps a hash under a key made on this machine (<c>history.key</c>, readable by its owner only): without the key, a guessed word cannot
/// be tried against it. A lost key costs matches with the lines filed under it, nothing else.
/// </summary>
static class HistoryKey
{
    internal static string File => Path.Combine(Store.Root, "history.key");
    const int Bytes = 32;

    /// <summary>The first 16 hex digits of <paramref name="text"/>'s HMAC-SHA-256; null when no key can be read or made.</summary>
    internal static string? Digest(string text)
    {
        try { return Convert.ToHexStringLower(HMACSHA256.HashData(Key(), Encoding.UTF8.GetBytes(text)))[..16]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static byte[] Key()
    {
        if (Read() is { } key) return key;
        Directory.CreateDirectory(Store.Root);
        var tmp = File + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var s = new FileStream(tmp, options)) s.Write(RandomNumberGenerator.GetBytes(Bytes));
            // two runs ending at once: the first one's key stands; a file that is no key is replaced
            try { System.IO.File.Move(tmp, File, overwrite: System.IO.File.Exists(File) && Read() is null); }
            catch (IOException) when (Read() is not null) { }
        }
        finally { System.IO.File.Delete(tmp); }
        return Read() ?? throw new IOException("no history key: " + File);
    }

    static byte[]? Read()
    {
        try { return System.IO.File.ReadAllBytes(File) is { Length: Bytes } key ? key : null; }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
