namespace WinBackground;

/// <summary>Where a tool's task lives in Task Scheduler: a folder per Windows user, <c>\right-hand\&lt;username&gt;\</c>,
/// so a second account, a test run or an elevated session never meets another's task by name (task names are
/// machine-wide; who may read them is per task). <c>RIGHT_HAND_TASK_FOLDER</c> overrides it, for a test run or a
/// second install. Before v0.7 every task was registered in the root folder, <c>\</c>, and is found there until
/// its tool's next <c>autostart on</c> moves it.</summary>
public static class TaskFolder
{
    /// <summary>Task Scheduler's root folder, where every task was registered before v0.7.</summary>
    public const string Root = "\\";

    /// <summary>The environment variable that names another folder for this process's tasks.</summary>
    public const string OverrideVariable = "RIGHT_HAND_TASK_FOLDER";

    /// <summary>The environment variable that turns task changes off: <c>RIGHT_HAND_TASKS=off</c>.</summary>
    public const string GuardVariable = "RIGHT_HAND_TASKS";

    /// <summary>This process's folder: <c>RIGHT_HAND_TASK_FOLDER</c> if set, else <c>\right-hand\&lt;username&gt;\</c>.</summary>
    public static string Current => For(Environment.GetEnvironmentVariable(OverrideVariable), Environment.UserName);

    /// <summary>The folder for an override (null or blank for none) and a user name, as <c>\a\b\</c>.</summary>
    public static string For(string? overrideFolder, string userName) =>
        Normalise(string.IsNullOrWhiteSpace(overrideFolder) ? $"\\right-hand\\{userName}\\" : overrideFolder);

    /// <summary>A folder path as Task Scheduler's <c>-TaskPath</c> wants it: one leading and one trailing backslash,
    /// forward slashes read as backslashes, empty parts dropped, each part trimmed. Nothing left is the root.</summary>
    public static string Normalise(string folder)
    {
        var parts = folder.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? Root : "\\" + string.Join('\\', parts) + "\\";
    }

    /// <summary>A task name's folder and leaf name. A bare name ("mail-triage watch") is in <paramref name="current"/>;
    /// a name with a backslash is used as given ("\Claude EA\Transcript watcher", or "\old name" for the root).</summary>
    public static (string Folder, string Leaf) Resolve(string name, string current)
    {
        if (!name.Contains('\\'))
            return (Normalise(current), name);
        var trimmed = name.Trim('\\');
        var cut = trimmed.LastIndexOf('\\');
        return cut < 0 ? (Root, trimmed) : (Normalise(trimmed[..cut]), trimmed[(cut + 1)..]);
    }

    /// <summary>True when <c>RIGHT_HAND_TASKS</c> is "off" (any case, spaces ignored): every task change is refused
    /// (logged, nothing done) and reads still work, so a tool run directly in a test environment can't touch a task.</summary>
    public static bool ChangesOff(Func<string, string?>? environment = null) =>
        string.Equals((environment ?? Environment.GetEnvironmentVariable)(GuardVariable)?.Trim(), "off", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Whose a task is, from the exe its action runs.</summary>
public enum TaskOwner
{
    /// <summary>Its exe is in this copy's own folder: this copy may replace or remove it.</summary>
    ThisCopy,

    /// <summary>Its exe no longer exists (a deleted tool, a test folder gone): any copy may replace or remove it.</summary>
    Nobody,

    /// <summary>Another copy's, still there (a dev build, a test copy, the installed one seen from a dev build), or
    /// one that can't be told (no exe, a bare program name found through PATH): left alone.</summary>
    Another,
}

/// <summary>The ownership test: a task belongs to the copy whose folder holds its exe. The same test right-hand
/// makes before restarting a watcher after an upgrade. A tool's exe and its <c>-background</c> twin share a folder,
/// so a task running either is this copy's.</summary>
public static class TaskOwnership
{
    /// <summary>The exe a task's action runs as a full path (quotes stripped, environment variables expanded), or
    /// null when it can't be told (empty, or a bare or relative name that Task Scheduler would look up).</summary>
    public static string? ExePath(string? execute)
    {
        var text = (execute ?? "").Trim().Trim('"').Trim();
        if (text.Length == 0)
            return null;
        var expanded = Environment.ExpandEnvironmentVariables(text);
        if (!Path.IsPathFullyQualified(expanded))
            return null;
        try
        {
            return Path.GetFullPath(expanded);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Whose the task running <paramref name="execute"/> is, seen from the copy in <paramref name="ownDirectory"/>
    /// (normally <see cref="AppContext.BaseDirectory"/>). Folders are compared whole and without regard to case.</summary>
    public static TaskOwner Of(string? execute, string ownDirectory, Func<string, bool>? fileExists = null)
    {
        if (ExePath(execute) is not { } exe)
            return TaskOwner.Another;
        if (string.Equals(Folder(Path.GetDirectoryName(exe)), Folder(ownDirectory), StringComparison.OrdinalIgnoreCase))
            return TaskOwner.ThisCopy;
        return (fileExists ?? File.Exists)(exe) ? TaskOwner.Another : TaskOwner.Nobody;
    }

    private static string Folder(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return "";
        var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
        return full.Length > Path.GetPathRoot(full)!.Length ? full.TrimEnd('\\', '/') : full;
    }
}

/// <summary>A Task Scheduler change that was refused or didn't finish: a task that couldn't be created, removed,
/// stopped, started or restarted, or one this copy may not change (<see cref="TaskOwnedElsewhereException"/>). Its
/// <c>Message</c> is the reason on one line, ready to print. An <see cref="InvalidOperationException"/>, so a catch
/// written before it was added still catches it (Dec 2026).</summary>
public class TaskChangeException(string message, bool retry, Exception? inner = null) : InvalidOperationException(message, inner)
{
    /// <summary>True when trying again in a minute may work (Task Scheduler busy or refusing, a process slow to exit);
    /// false when it won't (another copy's task).</summary>
    public bool Retry { get; } = retry;

    /// <summary>A tool's <c>autostart</c> catch in one line: writes the message to <paramref name="err"/>, with "Run
    /// `autostart on` again in a minute." after it when <see cref="Retry"/> (<paramref name="command"/> names another
    /// command to run again), and returns 1, the exit code. So a refusal is one line rather than a stack trace.</summary>
    public static int Report(TaskChangeException error, TextWriter err, string command = "autostart on")
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(err);
        err.WriteLine(Line(error, command));
        return 1;
    }

    /// <summary>The line <see cref="Report"/> writes.</summary>
    public static string Line(TaskChangeException error, string command = "autostart on")
    {
        ArgumentNullException.ThrowIfNull(error);
        var text = error.Message.Trim();
        if (!error.Retry)
            return text;
        if (text.Length > 0 && text[^1] is not ('.' or '!' or '?'))
            text += ".";
        return $"{text} Run `{command}` again in a minute.";
    }
}

/// <summary>A task this copy won't remove or replace, because it runs another copy's exe that still exists. Never worth
/// retrying (<see cref="TaskChangeException.Retry"/> is false): the other copy's task stays until it's removed there.</summary>
public sealed class TaskOwnedElsewhereException(string task, string folder, string exe, string message, string arguments = "")
    : TaskChangeException(message, retry: false)
{
    /// <summary>The task's name, without its folder.</summary>
    public string Task { get; } = task;

    /// <summary>The task's folder (<c>\right-hand\alex.morgan\</c>, or <c>\</c>).</summary>
    public string Folder { get; } = folder;

    /// <summary>The exe the task runs.</summary>
    public string Exe { get; } = exe;

    /// <summary>The arguments the task passes it ("" when not known), so a caller can tell what the other copy's task
    /// does (a queue runner's end in <c>run-queue</c>).</summary>
    public string Arguments { get; } = arguments;
}
