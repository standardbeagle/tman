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
        // Windows refuses a read while the key is being renamed into place: read again under the lock, where nobody renames it
        try { if (Read() is { } key) return key; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Directory.CreateDirectory(Store.Root);
        // one maker at a time: File.Move without overwrite looks and then renames on Unix, so of two runs ending at once each could
        // rename its own key into place, and the first had hashed its line under a key that was gone
        using var made = Lock();
        if (Read() is { } theirs) return theirs;
        var tmp = File + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var s = new FileStream(tmp, options)) s.Write(RandomNumberGenerator.GetBytes(Bytes));
            System.IO.File.Move(tmp, File, overwrite: true); // over a file that is no key, if anything
        }
        finally { System.IO.File.Delete(tmp); }
        return Read() ?? throw new IOException("no history key: " + File);
    }

    /// <summary>Held while a key is made. After 2 s it throws, and the line is filed without a shape rather than under a second key.</summary>
    static FileStream Lock()
    {
        for (var i = 0; ; i++)
        {
            try { return new FileStream(Path.Combine(Store.Root, "history-key.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (i < 200) { Thread.Sleep(10); }
        }
    }

    static byte[]? Read()
    {
        try { return System.IO.File.ReadAllBytes(File) is { Length: Bytes } key ? key : null; }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
