using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinBackground;

namespace M365Graph;

/// <summary>The token cache file, shared with every other program that signs in through it, Python ones included.
///
/// Several programs share one cache (GJ's watchers, prep engine and triage all wake together). Until m365-graph
/// 0.1.1 it was rewritten in place, so two writers could interleave: on 10 Nov 2026 a shorter write over a longer
/// one left two stray characters after the JSON, and every tool then failed to start with "Extra data". So, as in
/// Python: writes go to a temporary file swapped in with one atomic replace, Windows' brief sharing locks are
/// retried, and a damaged file is read up to the end of its first complete JSON value.
///
/// <b>A lock between processes (Dec 2026).</b> Every writer is .NET now, so a write takes a named mutex,
/// <c>m365-token-cache-{key}</c> (<see cref="LockName"/>), for the temporary write and the replace (milliseconds),
/// and a read waits up to 5 seconds for it, then reads anyway. On 30 Nov 2026 a watcher read the cache while another
/// program was rewriting it, found no account, and notified "needs a sign-in" for nothing. The last writer still
/// wins, which is safe because every refresh token written stays valid.</summary>
public static class TokenCacheFile
{
    /// <summary>How long a read or a write waits for another program's write to finish.</summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>The name of the lock between processes for this cache file: <c>m365-token-cache-</c> and the first 16
    /// hex characters of the SHA-256 of its full path, lower-cased (the same as WinBackground's Locks.Key for any
    /// ordinary path).</summary>
    public static string LockName(string path) =>
        "m365-token-cache-" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant())))[..16];

    /// <summary>The cache's JSON as UTF-8, or null if there's no file yet. Waits up to <see cref="LockWait"/> for a
    /// write in progress. A file with stray text after the JSON keeps its first complete value. Throws
    /// InvalidDataException if there's no complete value at all.</summary>
    public static byte[]? Read(string path, Action<TimeSpan>? sleep = null)
    {
        using var held = CacheLock.Take(path, LockWait);
        if (!File.Exists(path))
            return null;
        byte[] bytes;
        try
        {
            bytes = Retrying(() => File.ReadAllBytes(path), sleep);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        return Salvage(bytes);
    }

    /// <summary>The first complete JSON value in the bytes (a byte order mark and leading whitespace skipped), or
    /// the bytes themselves if they're already valid JSON.</summary>
    public static byte[] Salvage(byte[] bytes)
    {
        ReadOnlySpan<byte> text = bytes;
        if (text.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            text = text[3..];
        var reader = new Utf8JsonReader(text, new JsonReaderOptions { AllowMultipleValues = true });
        try
        {
            if (!reader.Read())
                throw new InvalidDataException("The token cache file is empty.");
            reader.Skip();
            var end = (int)reader.BytesConsumed;
            var rest = text[end..].Trim(" \t\r\n"u8);
            return rest.IsEmpty && text.Length == bytes.Length ? bytes : text[..end].ToArray();
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"The token cache file has no complete JSON: {error.Message}", error);
        }
    }

    /// <summary>Replace the cache in one step, under the lock: a temporary file beside it ("name.pid.tmp", as Python
    /// names it), then one atomic replace (WinBackground's AtomicFile.Replace: ten tries over about 5.5 seconds). False
    /// if Windows kept the file locked; the caller tries again on its next write.</summary>
    public static bool Write(string path, byte[] data, Action<TimeSpan>? sleep = null)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);
        using var held = CacheLock.Take(path, LockWait);
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(temp, data);
        try
        {
            AtomicFile.Replace(temp, path, "the shared Microsoft sign-in", sleep);
            return true;
        }
        catch (Exception error) when (IsSharingLock(error))
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return false;
        }
    }

    /// <summary>What the cache file holds, for a log line, never a token: "cache file absent", "present, 14 KB, no
    /// accounts", "present, 1 account, written 12:35:01", or "present, 3 KB, unreadable (...)".</summary>
    public static string Describe(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            return "cache file absent";
        var size = file.Length < 1024 ? $"{file.Length} bytes" : $"{file.Length / 1024} KB";
        int accounts;
        try
        {
            var bytes = Read(path);
            if (bytes is null)
                return "cache file absent";
            using var json = JsonDocument.Parse(bytes);
            accounts = json.RootElement.ValueKind == JsonValueKind.Object
                       && json.RootElement.TryGetProperty("Account", out var list) && list.ValueKind == JsonValueKind.Object
                ? list.EnumerateObject().Count()
                : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return $"present, {size}, unreadable ({error.GetType().Name})";
        }
        var written = file.LastWriteTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return accounts switch
        {
            0 => $"present, {size}, no accounts, written {written}",
            1 => $"present, {size}, 1 account, written {written}",
            _ => $"present, {size}, {accounts} accounts, written {written}",
        };
    }

    /// <summary>Windows' "in use by another process" and "access denied", which Python sees as PermissionError.</summary>
    internal static bool IsSharingLock(Exception error) => Transient.IsFileLock(error);

    /// <summary>Ten tries, 0.1 s longer apart each time, on a sharing lock only.</summary>
    internal static T Retrying<T>(Func<T> action, Action<TimeSpan>? sleep = null, int tries = 10)
    {
        sleep ??= Thread.Sleep;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception error) when (IsSharingLock(error) && attempt < tries - 1)
            {
                sleep(TimeSpan.FromSeconds(0.1 * (attempt + 1)));
            }
        }
    }
}

/// <summary>The named mutex round a cache write (and a read): taken and released on the same thread, as a mutex must
/// be, which is fine because both are synchronous. Not taken (and nothing waits) where the mutex can't be made: a
/// name made by an elevated process, or a platform without named mutexes; the file's own atomic replace still
/// holds then.</summary>
internal sealed class CacheLock : IDisposable
{
    private readonly Mutex? mutex;
    private bool owned;

    private CacheLock(Mutex? mutex, bool owned)
    {
        this.mutex = mutex;
        this.owned = owned;
    }

    /// <summary>Whether this process holds it now.</summary>
    public bool Owned => owned;

    public static CacheLock Take(string path, TimeSpan wait)
    {
        Mutex mutex;
        try
        {
            mutex = new Mutex(false, @"Local\" + TokenCacheFile.LockName(path));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException
                                          or PlatformNotSupportedException or ArgumentException)
        {
            return new CacheLock(null, false);
        }
        bool owned;
        try
        {
            owned = mutex.WaitOne(wait);
        }
        catch (AbandonedMutexException)
        {
            owned = true;   // its last holder ended mid-write; the file's own replace kept it whole
        }
        return new CacheLock(mutex, owned);
    }

    public void Dispose()
    {
        if (mutex is null)
            return;
        if (owned)
        {
            owned = false;
            try
            {
                mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // not ours after all (another thread): Windows releases it when the process ends
            }
        }
        mutex.Dispose();
    }
}
