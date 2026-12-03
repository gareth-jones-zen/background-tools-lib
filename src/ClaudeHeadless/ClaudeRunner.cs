using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using PyCompat;
using WinBackground;

namespace ClaudeHeadless;

/// <summary>Runs Claude Code headless. Tools take this rather than ClaudeRunner, so their tests can give a fake and
/// never spend usage.</summary>
public interface IClaudeRunner
{
    /// <summary>command is everything after the executable, such as ["-p", "--output-format", "json", "--model",
    /// "opus"]; the prompt goes on stdin. Returns the parsed JSON result. Throws LimitReachedException at the
    /// usage limit (or while one is in force), TimeoutException, or ClaudeRunException for anything else.</summary>
    JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout);
}

/// <summary>Starts a process with the prompt on stdin and returns what it wrote. Tests give a fake.</summary>
public interface IProcessStarter
{
    Completed Run(string exe, IReadOnlyList<string> args, string input, string cwd, IReadOnlyDictionary<string, string> extraEnv, TimeSpan timeout);
}

/// <summary>One headless Claude Code run: `claude -p ... --output-format json`, with the prompt on stdin.
///
/// Learned on a laptop running it unattended (October 2026):
/// - **The usage limit comes back in three shapes:** plain text on stderr ("You've hit your session limit ·
///   resets 7pm (Europe/London)"), a JSON result with is_error, or an API 429. All become LimitReachedException,
///   with the reset time read from the message (an hour from now if it can't be read).
/// - **Once a limit is known, later runs don't start** until it has passed, so a batch doesn't fail one job
///   after another against it.
/// - **An auto-update briefly removes npm's `claude` shim**, which killed a run; the executable is waited for,
///   and each run turns the auto-updater off for itself.
/// - **No console window**, and the output is read as UTF-8 whatever the console's code page.</summary>
public sealed class ClaudeRunner(JobQueue? queue = null, IProcessStarter? starter = null, Func<string?>? findExe = null,
    Action<TimeSpan>? sleep = null) : IClaudeRunner
{
    private readonly JobQueue queue = queue ?? JobQueue.Default;
    private readonly IProcessStarter starter = starter ?? new ProcessStarter();
    private readonly Func<string?> findExe = findExe ?? (() => Which("claude", Environment.GetEnvironmentVariable));
    private readonly Action<TimeSpan> sleep = sleep ?? Thread.Sleep;

    /// <summary>The claude executable, waiting up to two minutes for it (an auto-update briefly removes it).</summary>
    public string Exe()
    {
        for (var i = 0; i < 24; i++)
        {
            if (findExe() is { } found)
                return found;
            sleep(TimeSpan.FromSeconds(5));
        }
        throw new ClaudeRunException("The claude CLI isn't on the PATH (is Claude Code installed?)");
    }

    /// <summary>Set in every headless run's environment (v0.6, 18 Nov 2026), so a Claude Code hook can tell a run
    /// started by a tool from a person's session and stay out of it: a SessionStart hook that briefs a person, say,
    /// has nothing to say to a job drafting a summary. Claude Code passes its environment on to its hooks.</summary>
    public const string HeadlessVariable = "CLAUDE_HEADLESS";

    /// <summary>The variables every headless run gets on top of the environment.</summary>
    public static readonly IReadOnlyDictionary<string, string> HeadlessEnvironment =
        new Dictionary<string, string> { ["DISABLE_AUTOUPDATER"] = "1", [HeadlessVariable] = "1" };

    public JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout)
    {
        if (queue.LimitUntil() is { } until)
            throw new LimitReachedException(until, $"Claude's usage limit is in force until {Limits.Clock(until)}");
        var done = starter.Run(Exe(), command, prompt, cwd, HeadlessEnvironment, timeout);
        JsonNode? parsed;
        try
        {
            parsed = PyJson.Parse(done.StandardOutput);
        }
        catch (JsonException)
        {
            var text = done.StandardError.Length > 0 ? done.StandardError : done.StandardOutput;
            if (Limits.LimitText().IsMatch(text))
                throw new LimitReachedException(queue.Remember(Limits.ResetTime(text)), PyStr.Head(PyStr.Strip(text), 200));
            throw new ClaudeRunException($"claude exited {done.ExitCode}: {PyStr.Head(text, 300)}");
        }
        var result = parsed as JsonObject;
        if (result is null || Py.Truthy(result["is_error"]) || !Py.Truthy(result["result"]))
        {
            var text = PyJson.Dump(parsed);
            var status = result?["api_error_status"];
            var is429 = status is JsonValue v && v.GetValueKind() == JsonValueKind.Number && Py.Float(v) == 429;
            if (is429 || Limits.LimitText().IsMatch(text) || text.Contains("rate_limit", StringComparison.Ordinal))
            {
                var said = result is not null && Py.Truthy(result["result"]) ? Py.Str(result["result"]) : null;
                throw new LimitReachedException(queue.Remember(Limits.ResetTime(said ?? text)), PyStr.Head(said ?? "rate limited", 200));
            }
            throw new ClaudeRunException($"claude reported an error: {PyStr.Head(text, 300)}");
        }
        return result;
    }

    /// <summary>shutil.which on Windows: each folder on the PATH, each extension in PATHEXT. (Python 3.12 and later
    /// also look in the current folder first; this doesn't, so a stray claude.cmd there can't be run.) Falls back
    /// to npm's shim in %APPDATA%\npm, as the Python version does.
    /// <para><b>npm's shim is taken through to the exe it runs (Dec 2026)</b>, and while that exe is missing there's
    /// no claude yet (null), so <see cref="Exe"/> waits for it (up to two minutes) as it does for a missing shim.
    /// Claude Code's auto-updater rewrites the npm package, leaving the shim there and the exe under it gone for a
    /// while; running the shim then failed a job with cmd.exe's "'"...\npm\\node_modules\...\claude.exe"' is not
    /// recognized" (meeting-preps, 2 Dec 2026). Running the exe directly also keeps cmd.exe's own parsing away from
    /// the arguments. See <see cref="NpmShim"/>.</para></summary>
    public static string? Which(string name, Func<string, string?> env) =>
        Found(name, env) is { } found ? NpmShim.Behind(found, NpmShim.Read, File.Exists) : null;

    private static string? Found(string name, Func<string, string?> env)
    {
        var extensions = (env("PATHEXT") is { Length: > 0 } pathext ? pathext : ".COM;.EXE;.BAT;.CMD;.VBS;.VBE;.JS;.JSE;.WSF;.WSH;.MSC")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        var hasExtension = extensions.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        var files = hasExtension ? [name] : extensions.Select(e => name + e).ToArray();
        foreach (var folder in (env("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var file in files)
            {
                string candidate;
                try
                {
                    candidate = Path.Combine(folder.Trim('"'), file);
                }
                catch (ArgumentException)
                {
                    continue;
                }
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        var npm = Path.Combine(env("APPDATA") ?? "", "npm", "claude.cmd");
        return name == "claude" && File.Exists(npm) ? npm : null;
    }
}

/// <summary>npm's <c>.cmd</c> shim for a package's exe. Its last line runs
/// <c>"%dp0%\node_modules\@anthropic-ai\claude-code\bin\claude.exe"   %*</c> (%dp0% is the shim's own folder, ending in a
/// backslash, so the path cmd.exe reports has a harmless doubled one). Moved here from meeting-preps 1.14.0's
/// ClaudeExe.</summary>
public static partial class NpmShim
{
    [System.Text.RegularExpressions.GeneratedRegex(@"""%dp0%\\*(?<path>[^""%]+\.exe)""",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Target();

    /// <summary>What to run for <paramref name="path"/>: the exe a <c>.cmd</c> shim names, if it's there; null if the
    /// shim names one that isn't (an update in progress) or the shim can't be read just now (being replaced); the
    /// path itself for anything else (an exe, or a shim of another shape, such as an older one run through node).</summary>
    public static string? Behind(string path, Func<string, string?> read, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(exists);
        if (!path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            return path;
        var text = read(path);
        if (text is null)
            return null;   // there a moment ago and unreadable now: being replaced
        if (Target().Match(text) is not { Success: true } match)
            return path;
        var folder = Path.GetDirectoryName(path) ?? "";
        var target = Path.GetFullPath(Path.Combine(folder, match.Groups["path"].Value.Replace('/', '\\')));
        return exists(target) ? target : null;
    }

    /// <summary>The shim's text, or null if it can't be read just now.</summary>
    public static string? Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>The real process starter: no console window, the environment plus the extra variables.</summary>
public sealed class ProcessStarter : IProcessStarter
{
    public Completed Run(string exe, IReadOnlyList<string> args, string input, string cwd, IReadOnlyDictionary<string, string> extraEnv, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(exe) { WorkingDirectory = cwd };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        foreach (var (key, value) in extraEnv)
            info.Environment[key] = value;
        return ChildProcess.Run(info, input, timeout, $"Command {exe}");
    }
}
