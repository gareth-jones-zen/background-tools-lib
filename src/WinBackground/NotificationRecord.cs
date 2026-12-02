using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinBackground;

/// <summary>One notification as recorded: when (with its offset), which tool (the exe's name) and the title.</summary>
public sealed record NotificationLine(DateTimeOffset When, string Tool, string Title);

/// <summary>
/// A one-line record of every notification any tool shows, so a later review counts them rather than rebuilding
/// them from each tool's log. <see cref="Toast.Notify"/> appends to it by itself: no tool needs a change.
/// <para>JSON Lines (UTF-8, LF), one line per notification: <c>{"when":"2026-12-02T08:44:29.120+00:00",
/// "tool":"calendar-team-leave-sync","title":"..."}</c>, in <see cref="DefaultPath"/>
/// (<c>%LOCALAPPDATA%\WinBackground\notifications.jsonl</c>, beside no one's folder: nothing of the person's in it but
/// the titles). Appends take a short lock between processes; lines older than <see cref="KeepDays"/> are dropped
/// about once a day. Nothing reads it automatically. Never throws: a notification must never fail because its record
/// couldn't be written.</para>
/// </summary>
public static class NotificationRecord
{
    public const int KeepDays = 90;

    private const string LockName = "winbackground-notifications";

    /// <summary><c>%LOCALAPPDATA%\WinBackground\notifications.jsonl</c>.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinBackground", "notifications.jsonl");

    /// <summary>The tool's name for the record: the running exe's file name without ".exe".</summary>
    public static string ToolName =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "") is { Length: > 0 } name ? name : "unknown";

    /// <summary>Append one line. Returns false (telling <paramref name="problem"/> why) when it couldn't be written.</summary>
    public static bool TryAppend(string path, string tool, string title, DateTimeOffset? when = null, Action<string>? problem = null)
    {
        try
        {
            var at = when ?? DateTimeOffset.Now;
            at = at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMillisecond));
            var line = new JsonObject
            {
                ["when"] = at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
                ["tool"] = tool,
                ["title"] = title.ReplaceLineEndings(" "),
            }.ToJsonString() + "\n";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            using var held = new NamedLock(LockName);
            var locked = held.Acquire(5);
            if (locked)
                PruneIfDue(path, at);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
                    stream.Write(Encoding.UTF8.GetBytes(line));
                    return true;
                }
                catch (Exception error) when (attempt < 5 && Transient.IsFileLock(error))
                {
                    Thread.Sleep(50 * attempt);
                }
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            problem?.Invoke($"notification record: couldn't write to {path}: {error.GetType().Name}: {error.Message}");
            return false;
        }
    }

    /// <summary>The lines at or after <paramref name="since"/> (all, if null), oldest first. A missing file is empty;
    /// a line that isn't one is left out.</summary>
    public static IReadOnlyList<NotificationLine> Read(string? path = null, DateTimeOffset? since = null)
    {
        path ??= DefaultPath;
        var found = new List<NotificationLine>();
        string text;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            text = reader.ReadToEnd();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return found;
        }
        foreach (var raw in text.Split('\n'))
            if (Parse(raw) is { } line && (since is null || line.When >= since))
                found.Add(line);
        return found;
    }

    private static NotificationLine? Parse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject o
                || o["when"]?.GetValueKind() != JsonValueKind.String
                || !DateTimeOffset.TryParse(o["when"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                return null;
            var tool = o["tool"]?.GetValueKind() == JsonValueKind.String ? o["tool"]!.GetValue<string>() : "";
            var title = o["title"]?.GetValueKind() == JsonValueKind.String ? o["title"]!.GetValue<string>() : "";
            return new NotificationLine(when, tool, title);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Under the lock: when the first line is more than KeepDays and a day old, rewrite the file without the
    /// old lines (a temporary file, then one replace). Any failure leaves the file as it was.</summary>
    private static void PruneIfDue(string path, DateTimeOffset now)
    {
        try
        {
            string? first;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                first = reader.ReadLine();
            var cutoff = now - TimeSpan.FromDays(KeepDays);
            if (first is null || Parse(first) is not { } oldest || oldest.When >= cutoff - TimeSpan.FromDays(1))
                return;
            var kept = File.ReadAllText(path, new UTF8Encoding(false)).Split('\n')
                .Where(l => Parse(l) is { } line && line.When >= cutoff)
                .Select(l => l + "\n");
            AtomicFile.Write(path, Encoding.UTF8.GetBytes(string.Concat(kept)), "the notification record");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // pruned on a later notification
        }
    }
}
