using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tman;

/// <summary>
/// The user's own request, proven (docs/design/scheduling.md §14, O4). Agents run under the user's uid here, so no file or word on this
/// machine can say "the user asked". The window can: its private key stays on the user's own computer and signs one request per click.
/// This machine holds only the public key (<c>window-keys</c> in the store, one per line), and takes a grant once, for the one verb, run and
/// machine it names, for a minute. The grant arrives on stdin and is never printed, logged or recorded: records say <c>window</c>.
/// <para>
/// While no key is installed there is nothing a grant could be checked against, and the limit on start-now (S6) refuses nothing.
/// </para>
/// </summary>
static class WindowGrant
{
    internal const string StartNow = "start-now";

    /// <summary>What the signature covers before the payload, so that nothing else the key ever signs reads as a grant.</summary>
    internal const string Domain = "tman-window-grant-v1\n";

    /// <summary>The longest life a grant may claim, and how far this machine's clock may be from the window's.</summary>
    internal static readonly TimeSpan Life = TimeSpan.FromSeconds(60), Skew = TimeSpan.FromSeconds(30);

    const int MaxChars = 2048;

    internal static string KeysFile => Path.Combine(Store.Root, "window-keys");
    static string UsedDir => Path.Combine(Store.Root, "window-grants-used");

    /// <summary>Whether this machine can check a grant: at least one usable key is installed.</summary>
    internal static bool KeyInstalled()
    {
        var keys = Keys();
        foreach (var k in keys) k.Dispose();
        return keys.Count > 0;
    }

    /// <summary>Why the key file here is not used although it exists, or null.</summary>
    internal static string? Ignored()
    {
        try
        {
            if (!File.Exists(KeysFile)) return null;
            if (OthersMayWrite()) return $"{KeysFile} is not used: others may write it (chmod go-w)";
            _ = File.ReadLines(KeysFile).FirstOrDefault();
            return KeyInstalled() ? null : $"{KeysFile} is not used: it holds no usable key";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"{KeysFile} is not used: it could not be read"; }
    }

    static bool OthersMayWrite() =>
        !OperatingSystem.IsWindows() && (File.GetUnixFileMode(KeysFile) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;

    /// <summary>
    /// The installed keys: one base64 SubjectPublicKeyInfo (ECDSA P-256) a line, <c>#</c> starts a comment. A line that is no such key is
    /// passed over, and a file others may write is no key file at all.
    /// </summary>
    static List<ECDsa> Keys()
    {
        var keys = new List<ECDsa>();
        try
        {
            if (!File.Exists(KeysFile)) return keys;
            if (OthersMayWrite()) return keys;
            foreach (var line in File.ReadLines(KeysFile).Take(64))
            {
                var text = line.Split('#')[0].Trim();
                if (text.Length == 0) continue;
                var key = ECDsa.Create();
                try
                {
                    key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(text), out _);
                    if (key.KeySize == 256) { keys.Add(key); continue; }
                }
                catch (Exception) { }   // damaged in any way, it is no key: which exception says so is the platform's affair
                key.Dispose();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return keys;
    }

    /// <summary>One grant from <paramref name="input"/>: its first line, bounded; null when there is none.</summary>
    internal static string? Read(TextReader input)
    {
        var sb = new StringBuilder();
        for (int c; (c = input.Read()) is not (-1 or '\n');)
        {
            if (sb.Length >= MaxChars) return null;
            sb.Append((char)c);
        }
        return sb.ToString().Trim() is { Length: > 0 } text ? text : null;
    }

    /// <summary>
    /// Null when <paramref name="grant"/> proves that the user's window asked for <paramref name="verb"/> on the run
    /// <paramref name="runId"/> here, and has not been used; it then is. Otherwise why not, in words that quote nothing of it.
    /// </summary>
    internal static string? Refusal(string? grant, string verb, string runId, DateTime now)
    {
        if (grant?.Split('.') is not [var body, var signed]) return "it is not a grant";
        byte[] payload, signature;
        try { (payload, signature) = (Base64Url.DecodeFromChars(body), Base64Url.DecodeFromChars(signed)); }
        catch (FormatException) { return "it is not a grant"; }

        var keys = Keys();
        try
        {
            if (keys.Count == 0) return "no window key is installed on this machine";
            byte[] covered = [.. Encoding.ASCII.GetBytes(Domain), .. payload];
            if (!keys.Any(k => k.VerifyData(covered, signature, HashAlgorithmName.SHA256))) return "no installed window key signed it";
        }
        finally { foreach (var k in keys) k.Dispose(); }

        // signed by the window from here on
        string nonce;
        DateTime expires;
        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 4 });
            var o = doc.RootElement;
            if (o.GetProperty("verb").GetString() != verb) return "it is for another command";
            if (o.GetProperty("run").GetString() != runId) return "it is for another run";
            if (!string.Equals(o.GetProperty("host").GetString(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                return "it is for another machine";
            expires = DateTimeOffset.FromUnixTimeSeconds(o.GetProperty("exp").GetInt64()).UtcDateTime;
            nonce = o.GetProperty("nonce").GetString() ?? "";
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        { return "it is not a grant"; }
        if (nonce.Length < 16) return "it is not a grant";
        if (now > expires + Skew) return "it has expired";
        if (expires > now + Life + Skew) return "it claims a longer life than a grant may have";
        return Take(nonce, now);
    }

    /// <summary>
    /// Marks a grant used, or says why it cannot be: whoever makes its file has it. The files are kept until long after the grant would be refused as expired. A
    /// marker that cannot be written refuses the grant, which could otherwise be used again.
    /// </summary>
    static string? Take(string nonce, DateTime now)
    {
        var marker = "";
        try
        {
            Directory.CreateDirectory(UsedDir);
            foreach (var old in Directory.EnumerateFiles(UsedDir))
                if (now - File.GetLastWriteTimeUtc(old) > TimeSpan.FromHours(1))
                    try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            marker = Path.Combine(UsedDir, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nonce))));
            using var made = new FileStream(marker, FileMode.CreateNew, FileAccess.Write);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return File.Exists(marker) ? "it was used before" : "its use could not be recorded";
        }
    }
}
