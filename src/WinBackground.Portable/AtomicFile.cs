namespace WinBackground;

/// <summary>
/// Replacing a file in one step (a temporary file beside it, then one move over it), retrying while another program
/// has the file open for a moment, and naming the file when it still can't.
/// <para>Windows refuses a replace while anything has the destination open without sharing delete: an antivirus
/// scan, the search indexer, OneDrive, another tool reading it. That passes in well under a second, so the move is
/// retried <b>10 times, 0.1 s longer apart each time (about 5.5 seconds in all)</b>. If it still fails, the
/// exception is the same type (UnauthorizedAccessException, or IOException with the same HResult, so existing
/// catches still work) with a message that names the file and what it is, and the original inside it. .NET's own
/// "Access to the path is denied." says neither, which left a 2 Dec 2026 failure undiagnosed.</para>
/// </summary>
public static class AtomicFile
{
    /// <summary>How many times a replace is tried.</summary>
    public const int Tries = 10;

    /// <summary>Move <paramref name="temp"/> over <paramref name="path"/> (made if it isn't there), retrying a sharing
    /// lock or access denied. <paramref name="what"/> says what the file is, for the message ("mail-triage's record of
    /// kept mail"); null leaves it out. The temporary file is left for the caller to delete when this throws.</summary>
    /// <param name="sleep">The wait between tries; Thread.Sleep when null (tests pass their own).</param>
    public static void Replace(string temp, string path, string? what = null, Action<TimeSpan>? sleep = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(temp);
        ArgumentException.ThrowIfNullOrEmpty(path);
        sleep ??= Thread.Sleep;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception error) when (Transient.IsFileLock(error))
            {
                if (attempt >= Tries - 1)
                    throw Named(error, path, what);
                sleep(TimeSpan.FromSeconds(0.1 * (attempt + 1)));
            }
        }
    }

    /// <summary>Write the bytes to a temporary file beside <paramref name="path"/> ("name.pid.tmp"), then
    /// <see cref="Replace"/> it in. The folder is made if needed; the temporary file is removed if the replace fails.</summary>
    public static void Write(string path, byte[] data, string? what = null, Action<TimeSpan>? sleep = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(data);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder))
            Directory.CreateDirectory(folder);
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(temp, data);
        try
        {
            Replace(temp, path, what, sleep);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
            }
            throw;
        }
    }

    /// <summary>The message for a replace that still failed: "Couldn't replace C:\...\x.json (what it is): access
    /// denied; another program (antivirus, OneDrive, another tool) had it open".</summary>
    public static string Message(string path, string? what, Exception error)
    {
        var reason = error is UnauthorizedAccessException ? "access denied" : "the file was in use";
        var full = Path.GetFullPath(path);
        var named = string.IsNullOrWhiteSpace(what) ? full : $"{full} ({what})";
        return $"Couldn't replace {named}: {reason}; another program (antivirus, OneDrive, another tool) had it open";
    }

    private static Exception Named(Exception error, string path, string? what)
    {
        var message = Message(path, what, error);
        return error is UnauthorizedAccessException
            ? new UnauthorizedAccessException(message, error)
            : new IOException(message, error) { HResult = error.HResult };
    }
}

/// <summary>A failure as one line for a tool's log ("run failed: ..."), with a backstop for an access-denied or
/// sharing error that names no file: where it came from, from the stack trace.</summary>
public static class FailureText
{
    /// <summary>"UnauthorizedAccessException: Access to the path is denied. (in MailTriage.StateFiles.Save)": the type
    /// and message, and for a file lock whose message has no path in it, the first method of the tool's own (outside
    /// System and Microsoft) that it passed through. Native AOT keeps method names unless a tool turns
    /// StackTraceSupport off.</summary>
    public static string Line(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var text = $"{error.GetType().Name}: {error.Message}";
        if (Transient.IsFileLock(error) && !NamesAFile(error.Message) && Origin(error) is { } where)
            text += $" (in {where})";
        return text;
    }

    /// <summary>The first method in the stack trace outside System and Microsoft (the first method at all if every
    /// one is), as "Namespace.Class.Method"; null with no stack trace.</summary>
    public static string? Origin(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        string? first = null;
        foreach (var raw in (error.StackTrace ?? "").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("at ", StringComparison.Ordinal))
                continue;
            var method = line[3..];
            foreach (var end in new[] { "(", " + ", " in " })
            {
                var at = method.IndexOf(end, StringComparison.Ordinal);
                if (at > 0)
                    method = method[..at];
            }
            method = method.Trim();
            if (method.Length == 0)
                continue;
            first ??= method;
            if (!method.StartsWith("System.", StringComparison.Ordinal) && !method.StartsWith("Microsoft.", StringComparison.Ordinal))
                return method;
        }
        return first;
    }

    private static bool NamesAFile(string message) =>
        message.Contains(":\\", StringComparison.Ordinal) || message.Contains("\\\\", StringComparison.Ordinal)
        || message.Contains(":/", StringComparison.Ordinal);
}
