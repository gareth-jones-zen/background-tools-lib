using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace RepoCommit;

/// <summary>One sign that a sync client (OneDrive, Dropbox, Google Drive) has put back an older copy of a repository's
/// git state or files. <b>Strong</b> signs refuse a commit; weak ones are said and never block.
/// <para><b>Kind</b> is one of <see cref="SyncRollback"/>'s kind names; <b>Reason</b> one clause, with no file contents;
/// <b>Paths</b> what it found: for <c>conflict-copy</c> paths inside the git folder (<c>refs/heads/main-LAPTOP01</c>,
/// <c>index-LAPTOP01</c>), otherwise repository paths (forward slashes).</para></summary>
public sealed record RollbackSignal(string Kind, bool Strong, string Reason, IReadOnlyList<string> Paths);

/// <summary>What <see cref="SyncRollback.Check"/> found. <b>Blocks</b> when any signal is strong. <b>Error</b>: the check
/// couldn't finish (git missing or failing); the signals found before it are kept, and a caller that only refuses on
/// strong signals carries on.</summary>
public sealed record RollbackReport(string Repo, IReadOnlyList<RollbackSignal> Signals, string? Client, string? Error = null)
{
    /// <summary>What a caller says after the reasons when it has no next step of its own.</summary>
    public const string DefaultNext = "Next: repair it before committing (`right-hand repair-git`, where the kit is installed: a preview; nothing changes without `--yes`).";

    /// <summary>Nothing found and nothing failed.</summary>
    public bool Clean => Signals.Count == 0 && Error is null;

    /// <summary>A strong signal was found: no commit should be made.</summary>
    public bool Blocks => Signals.Any(s => s.Strong);

    public IReadOnlyList<RollbackSignal> Strong => [.. Signals.Where(s => s.Strong)];

    public IReadOnlyList<RollbackSignal> Weak => [.. Signals.Where(s => !s.Strong)];

    /// <summary>"this folder's git state looks rolled back by a sync client (OneDrive): a; b; c": the strong reasons (or,
    /// with none, the weak ones after "worth a look"). Empty when nothing was found.</summary>
    public string Summary =>
        Blocks ? $"this folder's git state looks rolled back by a sync client{(Client is null ? "" : $" ({Client})")}: {string.Join("; ", Strong.Select(s => s.Reason))}"
        : Signals.Count > 0 ? $"worth a look{(Client is null ? "" : $" ({Client})")}: {string.Join("; ", Weak.Select(s => s.Reason))}"
        : "";

    /// <summary>The whole message for a refused commit (the pre-commit hook's, a tool's log): the reasons, that nothing
    /// was committed and the files are saved, the next step, and never to force a push.</summary>
    public string Message(string? next = null) =>
        $"git: {Summary}. Nothing committed: a commit now could undo recent work. Your files are saved. {next ?? DefaultNext} Never `git push --force`.";
}

/// <summary>
/// <b>Catches a sync client's stale copy of a repository before it's committed</b> (OneDrive put back an older index,
/// reflog and branch ref after a restart, 12 Dec 2026, and a whole-index commit then undid a day's work). Read-only: it
/// runs git (never taking an optional lock) and reads a few small files in the git folder.
/// <code>
/// var report = SyncRollback.Check(@"C:\notes");
/// if (report.Blocks) { Console.Error.WriteLine(report.Message()); return 1; }
/// </code>
/// The signals, checked together (each is cheap):
/// <list type="bullet">
/// <item><b>conflict-copy</b> (strong): a conflict copy in the git folder: a name ending <c>-&lt;COMPUTERNAME&gt;</c>
/// (OneDrive's <c>main-LAPTOP01</c>, <c>index-LAPTOP01</c>), containing "conflicted copy" (Dropbox, Box), or with
/// " (1)" in it, or a name under refs or logs that git refuses as a ref (Google Drive's <c>main (1)</c>). The git
/// folder's top, <c>refs/</c>, <c>logs/</c> and <c>packed-refs</c>; never <c>objects/</c>. Lock files are ignored.</item>
/// <item><b>reflog-break</b> (strong): <c>logs/HEAD</c>'s last line doesn't end at HEAD, or, in its last 20 lines, a
/// line's old id isn't the line before's new id (the same for the current branch's log). A line older than 30 days is
/// never a break (<c>git gc</c> drops old unreachable entries), nor one starting from nothing. Skipped when
/// <c>core.logAllRefUpdates</c> is false.</item>
/// <item><b>stale-index</b> (strong at 3 or more paths, else weak): staged changes the working files don't have: the
/// index differs from HEAD where the working file is HEAD's (or, for a file staged as added, missing).</item>
/// <item><b>old-versions</b> (strong at 3 or more, else weak): changed tracked files whose content is an earlier
/// committed version's (from the last 50 commits touching them), not HEAD's. Content is compared as git stores it, so
/// a CRLF checkout of an LF file matches.</item>
/// <item><b>back-from-history</b> (weak): untracked files at paths git deleted or moved in the last 50 commits.</item>
/// <item><b>working-conflict-copy</b> (weak): conflict copies in the working tree: a name ending <c>-&lt;COMPUTERNAME&gt;</c>
/// (<c>notes-LAPTOP01.md</c>) or containing "conflicted copy", or a numbered name (<c>notes (1).md</c>) only when the same
/// path without the number is tracked (Windows Explorer and browsers number a repeat save too).</item>
/// <item><b>ahead-copy</b> (weak, only beside a conflict-copy branch): the copy ahead of its branch, and the branch
/// behind its upstream (from the last fetch).</item>
/// </list>
/// In a <c>pre-commit</c> hook git's own <c>GIT_INDEX_FILE</c> is honoured, so it's the index about to be committed
/// that's checked.
/// </summary>
public static partial class SyncRollback
{
    public const string ConflictCopy = "conflict-copy";
    public const string ReflogBreak = "reflog-break";
    public const string StaleIndex = "stale-index";
    public const string OldVersions = "old-versions";
    public const string BackFromHistory = "back-from-history";
    public const string WorkingConflictCopy = "working-conflict-copy";
    public const string AheadCopy = "ahead-copy";

    /// <summary>stale-index and old-versions refuse a commit at this many paths; fewer is a warning.</summary>
    public const int StrongAt = 3;

    /// <summary>How many reflog lines are checked for a break, and how old a line may be and still count.</summary>
    internal const int ReflogLines = 20;

    internal static readonly TimeSpan ReflogAge = TimeSpan.FromDays(30);

    /// <summary>How far back an older version, or a deleted path, is looked for.</summary>
    internal const int History = 50;

    private const int Chunk = 100;

    /// <summary>Check a repository (its top, or any folder in its working tree).</summary>
    /// <param name="repo">The repository's folder.</param>
    /// <param name="computerName">The name OneDrive puts on its conflict copies; by default <c>COMPUTERNAME</c>.</param>
    /// <param name="weak">Also look for the weak signals (an untracked-file listing); false for a caller that only
    /// refuses (a tool's commit).</param>
    /// <param name="program">git itself; by default git on the PATH.</param>
    /// <param name="now">The time, for the reflog's 30 days (tests).</param>
    public static RollbackReport Check(string repo, string? computerName = null, bool weak = true, string? program = null,
        DateTimeOffset? now = null, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(repo);
        var signals = new List<RollbackSignal>();
        var folder = Path.GetFullPath(repo);
        computerName ??= Environment.GetEnvironmentVariable("COMPUTERNAME") ?? "";
        string? client = ClientOf(folder);
        try
        {
            var git = new Runner(program ?? GitProcess.Find() ?? throw new Win32Exception("git isn't on the PATH."), folder, timeout ?? TimeSpan.FromSeconds(60));
            // One rev-parse for the folders, HEAD and its branch; an unborn HEAD (no commits yet) fails it, so the folders
            // alone are asked again.
            string? headId = null, branch = null;
            var probe = git.Try(["rev-parse", "--path-format=absolute", "--show-toplevel", "--git-dir", "--git-common-dir", "HEAD", "--symbolic-full-name", "HEAD"]);
            var where = (probe.ExitCode == 0 ? probe.Output : git.Must(["rev-parse", "--path-format=absolute", "--show-toplevel", "--git-dir", "--git-common-dir"], "rev-parse"))
                .Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (where.Length < 3)
                return new RollbackReport(folder, signals, client, "git didn't say where the repository's folders are");
            if (probe.ExitCode == 0 && where.Length >= 5)
            {
                headId = where[3].Trim();
                branch = where[4].Trim().StartsWith("refs/", StringComparison.Ordinal) ? where[4].Trim() : null;
            }
            var top = Path.GetFullPath(where[0]);
            var gitDir = Path.GetFullPath(where[1]);
            var commonDir = Path.GetFullPath(where[2]);
            client = ClientOf(top) ?? client;
            git = git.In(top);

            // S1: conflict copies in the git folder.
            var copies = ConflictCopies(gitDir, commonDir, computerName);
            if (copies.Count > 0)
                signals.Add(new RollbackSignal(ConflictCopy, true,
                    copies.Count == 1 ? $"{copies[0]} is a conflict copy" : $"{copies.Count} conflict copies in .git ({Some(copies)})", copies));

            // S2: a break in the reflog at its tip.
            if (headId is not null && LogsRefUpdates(commonDir))
            {
                var when = now ?? DateTimeOffset.Now;
                var breaks = new List<string>();
                if (ReflogProblem(Path.Combine(gitDir, "logs", "HEAD"), headId, when) is { } headBreak)
                    breaks.Add($".git/logs/HEAD {headBreak}" + (headBreak.StartsWith("ends", StringComparison.Ordinal) ? $" but HEAD is {Short(headId)}" : ""));
                if (branch is not null && branch.StartsWith("refs/", StringComparison.Ordinal)
                    && ReflogProblem(Path.Combine(commonDir, "logs", branch.Replace('/', Path.DirectorySeparatorChar)), headId, when) is { } branchBreak)
                    breaks.Add($".git/logs/{branch} {branchBreak}" + (branchBreak.StartsWith("ends", StringComparison.Ordinal) ? $" but {branch["refs/heads/".Length..]} is {Short(headId)}" : ""));
                if (breaks.Count > 0)
                    signals.Add(new RollbackSignal(ReflogBreak, true, string.Join("; ", breaks),
                        branch is null ? ["logs/HEAD"] : ["logs/HEAD", $"logs/{branch}"]));
            }

            // S3, S4 (and S5, S6): from one git status, which reads the index git is about to commit.
            var status = Status(git, weak);
            if (headId is not null)
            {
                // The working files git sees as changed, hashed once for both checks.
                var hashes = Hashes(git, [.. status.Tracked.Where(e => e.Y is 'M' or 'T' || (e.X == 'D' && File.Exists(Path.Combine(top, e.Path)))).Select(e => e.Path)]);
                Stale(status, hashes, signals);
                if (OldVersionsOf(git, status, hashes) is { Count: > 0 } old)
                    signals.Add(new RollbackSignal(OldVersions, old.Count >= StrongAt,
                        $"{Plural(old.Count, "changed file matches", "changed files match")} an older committed version, not HEAD's" + (old.Count < StrongAt ? $" ({Some(old)})" : ""), old));
            }
            if (weak)
            {
                if (headId is not null && status.Untracked.Count > 0 && BackFromHistoryOf(git, status.Untracked) is { Count: > 0 } back)
                    signals.Add(new RollbackSignal(BackFromHistory, false,
                        $"{Plural(back.Count, "file git deleted or moved is", "files git deleted or moved are")} back ({Some(back)})", back));
                var working = WorkingCopies(git, status.Untracked, computerName);
                if (working.Count > 0)
                    signals.Add(new RollbackSignal(WorkingConflictCopy, false,
                        $"{Plural(working.Count, "conflict copy", "conflict copies")} in the working tree ({Some(working)})", working));
                if (copies.Count > 0 && Ahead(git, copies, branch, computerName) is { Count: > 0 } ahead)
                    signals.Add(new RollbackSignal(AheadCopy, false, string.Join("; ", ahead), [.. copies.Where(c => c.StartsWith("refs/", StringComparison.Ordinal))]));
            }
            return new RollbackReport(top, signals, client);
        }
        catch (Exception error) when (error is GitException or Win32Exception or TimeoutException or IOException or UnauthorizedAccessException)
        {
            return new RollbackReport(folder, signals, client, error.Message);
        }
    }

    // ---- S1 -------------------------------------------------------------------------------------------------------

    /// <summary>Conflict copies in the git folder, as paths inside it (forward slashes): its top's names, and everything
    /// under refs/ and logs/ (the worktree's own git folder's top and logs too, when it's a linked worktree).</summary>
    internal static List<string> ConflictCopies(string gitDir, string commonDir, string computerName)
    {
        var found = new List<string>();
        void Top(string dir, string prefix)
        {
            if (!Directory.Exists(dir))
                return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var name = Path.GetFileName(entry);
                if (!IsLock(name) && IsConflictName(name, computerName, refName: false))
                    found.Add(prefix + name);
            }
        }
        void Tree(string root, string under, string prefix)
        {
            var dir = Path.Combine(root, under);
            if (!Directory.Exists(dir))
                return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                var name = Path.GetFileName(entry);
                if (!IsLock(name) && IsConflictName(name, computerName, refName: true))
                    found.Add(prefix + Path.GetRelativePath(root, entry).Replace('\\', '/'));
            }
        }
        Top(commonDir, "");
        Tree(commonDir, "refs", "");
        Tree(commonDir, "logs", "");
        if (!string.Equals(gitDir.TrimEnd('\\', '/'), commonDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            var prefix = Path.GetRelativePath(commonDir, gitDir).Replace('\\', '/') + "/";
            Top(gitDir, prefix);
            Tree(gitDir, "logs", prefix);
        }
        return [.. found.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    private static bool IsLock(string name) => name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase);

    /// <summary>A sync client's conflict copy by its name: <c>-COMPUTERNAME</c> at the end of the name or before its
    /// extension (OneDrive, with an optional "-2"), "conflicted copy" (Dropbox, Box), " (1)" (Google Drive), or, for a
    /// ref's name, anything git refuses in one.</summary>
    internal static bool IsConflictName(string name, string computerName, bool refName)
    {
        if (name.Contains("conflicted copy", StringComparison.OrdinalIgnoreCase) || Numbered().IsMatch(name))
            return true;
        if (computerName.Length > 0 && Regex.IsMatch(name, "-" + Regex.Escape(computerName) + @"(-\d+)?(\.[^.]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return true;
        return refName && BadRef(name);
    }

    /// <summary>A path component git won't have in a ref name (git check-ref-format): a space, a control character,
    /// ~ ^ : ? * [ \, "..", "@{", or a leading or trailing dot.</summary>
    private static bool BadRef(string name) =>
        name.Length == 0 || name.StartsWith('.') || name.EndsWith('.') || name.Contains("..", StringComparison.Ordinal)
        || name.Contains("@{", StringComparison.Ordinal) || name.Any(c => c <= ' ' || c == 0x7f || "~^:?*[\\".Contains(c));

    [GeneratedRegex(@" \(\d+\)", RegexOptions.CultureInvariant)]
    private static partial Regex Numbered();

    /// <summary>Where a conflict-copy ref stands against its branch, and that branch against its upstream.</summary>
    private static List<string> Ahead(Runner git, List<string> copies, string? branch, string computerName)
    {
        var said = new List<string>();
        foreach (var copy in copies.Where(c => c.StartsWith("refs/heads/", StringComparison.Ordinal)))
        {
            var original = OriginalOf(copy, computerName);
            if (original is null || git.Try(["rev-parse", "-q", "--verify", original + "^{commit}"]) is not { ExitCode: 0 })
                continue;
            if (git.Try(["rev-list", "--left-right", "--count", $"{original}...{copy}"]) is { ExitCode: 0 } counts
                && counts.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is [var behind, var ahead]
                && int.TryParse(ahead, CultureInfo.InvariantCulture, out var a) && int.TryParse(behind, CultureInfo.InvariantCulture, out var b))
                said.Add(a > 0 && b == 0 ? $"{copy["refs/heads/".Length..]} is {Plural(a, "commit")} ahead of {original["refs/heads/".Length..]}"
                    : a > 0 ? $"{copy["refs/heads/".Length..]} and {original["refs/heads/".Length..]} have diverged ({a} and {b} commits)"
                    : $"{copy["refs/heads/".Length..]} is {(b == 0 ? "at" : $"{Plural(b, "commit")} behind")} {original["refs/heads/".Length..]}");
        }
        if (branch is not null && said.Count > 0
            && git.Try(["rev-list", "--count", "HEAD..@{upstream}"]) is { ExitCode: 0 } up
            && int.TryParse(up.Output.Trim(), CultureInfo.InvariantCulture, out var n) && n > 0)
            said.Add($"{branch.Replace("refs/heads/", "", StringComparison.Ordinal)} is {Plural(n, "commit")} behind its upstream (at the last fetch)");
        return said;
    }

    /// <summary>The ref a conflict copy is a copy of: refs/heads/main-LAPTOP01 is refs/heads/main. Null when the name
    /// doesn't say.</summary>
    public static string? OriginalOf(string copy, string? computerName = null)
    {
        computerName ??= Environment.GetEnvironmentVariable("COMPUTERNAME") ?? "";
        string? stripped = null;
        if (computerName.Length > 0)
        {
            var m = Regex.Match(copy, "-" + Regex.Escape(computerName) + @"(-\d+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (m.Success)
                stripped = copy[..m.Index];
        }
        if (stripped is null && Numbered().Match(copy) is { Success: true } n)
            stripped = copy.Remove(n.Index, n.Length);
        if (stripped is null && Regex.Match(copy, @" \(.*conflicted copy.*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) is { Success: true } d)
            stripped = copy.Remove(d.Index, d.Length);
        return stripped is { Length: > 0 } s && s != copy ? s : null;
    }

    // ---- S2 -------------------------------------------------------------------------------------------------------

    /// <summary>Whether ref updates are logged: false only when the repository's own config says
    /// <c>logAllRefUpdates = false</c> (git init writes it as true in every non-bare repository, so the local file is
    /// the one that counts; read as text rather than asking git, to save a process at every commit).</summary>
    private static bool LogsRefUpdates(string commonDir)
    {
        try
        {
            var config = Path.Combine(commonDir, "config");
            return !File.Exists(config) || !LogsOff().IsMatch(File.ReadAllText(config));
        }
        catch (IOException)
        {
            return true;
        }
    }

    [GeneratedRegex(@"^\s*logallrefupdates\s*=\s*(false|no|off|0)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LogsOff();

    /// <summary>What's wrong with a reflog: "ends at abc1234" (its last line isn't the ref's id), or "breaks after
    /// abc1234 (the next line starts from def5678)"; null when it's whole, missing or empty.</summary>
    internal static string? ReflogProblem(string file, string tip, DateTimeOffset now)
    {
        var lines = Tail(file);
        if (lines.Count == 0)
            return null;
        if (!string.Equals(lines[^1].New, tip, StringComparison.OrdinalIgnoreCase))
            return $"ends at {Short(lines[^1].New)}";
        for (var i = lines.Count - 1; i > 0; i--)
        {
            var line = lines[i];
            if (line.Old.All(c => c == '0') || now - line.When > ReflogAge)
                continue;
            if (!string.Equals(line.Old, lines[i - 1].New, StringComparison.OrdinalIgnoreCase))
                return $"breaks after {Short(lines[i - 1].New)} (the next line starts from {Short(line.Old)})";
        }
        return null;
    }

    private sealed record LogLine(string Old, string New, DateTimeOffset When);

    [GeneratedRegex(@"\A(?<old>[0-9a-f]{40,64}) (?<new>[0-9a-f]{40,64}) [^\t]*? (?<time>\d+) (?<tz>[+-]\d{4})", RegexOptions.CultureInvariant)]
    private static partial Regex Entry();

    /// <summary>A reflog's last lines (at most 20), from the end of the file only.</summary>
    private static List<LogLine> Tail(string file)
    {
        if (!File.Exists(file))
            return [];
        byte[] bytes;
        bool whole;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var take = (int)Math.Min(stream.Length, 64 * 1024);
            whole = take == stream.Length;
            stream.Seek(-take, SeekOrigin.End);
            bytes = new byte[take];
            stream.ReadExactly(bytes);
        }
        var text = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n");
        var raw = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!whole && raw.Count > 0)
            raw.RemoveAt(0);   // cut part-way through
        var lines = new List<LogLine>();
        foreach (var line in raw.TakeLast(ReflogLines))
        {
            var m = Entry().Match(line);
            if (!m.Success)
                continue;
            var when = DateTimeOffset.FromUnixTimeSeconds(long.Parse(m.Groups["time"].Value, CultureInfo.InvariantCulture));
            lines.Add(new LogLine(m.Groups["old"].Value, m.Groups["new"].Value, when));
        }
        return lines;
    }

    // ---- S3 and S4 ------------------------------------------------------------------------------------------------

    /// <summary>One tracked path from git status: the index's (X) and the working tree's (Y) state, HEAD's and the
    /// index's blob ids.</summary>
    private sealed record Entry1(char X, char Y, string HeadId, string IndexId, string Path);

    private sealed record StatusRead(List<Entry1> Tracked, List<string> Untracked);

    private static StatusRead Status(Runner git, bool untracked)
    {
        var output = git.Must(["status", "--porcelain=v2", "-z", "--no-renames", "--ignore-submodules=all", untracked ? "--untracked-files=all" : "--untracked-files=no"], "status");
        var tracked = new List<Entry1>();
        var others = new List<string>();
        foreach (var item in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (item.StartsWith("? ", StringComparison.Ordinal))
                others.Add(item[2..]);
            else if (item.StartsWith("1 ", StringComparison.Ordinal))
            {
                // 1 XY sub mH mI mW hH hI path
                var parts = item.Split(' ', 9);
                if (parts.Length == 9 && parts[1].Length == 2)
                    tracked.Add(new Entry1(parts[1][0], parts[1][1], parts[6], parts[7], parts[8]));
            }
        }
        return new StatusRead(tracked, others);
    }

    /// <summary>S3: paths staged differently from HEAD whose working file is still HEAD's (or, staged as added, gone).</summary>
    private static void Stale(StatusRead status, Dictionary<string, string> hashes, List<RollbackSignal> signals)
    {
        var stale = new List<string>();
        var toHash = new List<Entry1>();
        foreach (var e in status.Tracked)
        {
            switch (e.X)
            {
                case 'A' when e.Y == 'D':
                    stale.Add(e.Path);   // the index has a file HEAD and the working tree don't
                    break;
                case 'M' or 'T' when e.Y is 'M' or 'T':
                    toHash.Add(e);       // the working file differs from the index: is it HEAD's?
                    break;
                case 'D':
                    toHash.Add(e);       // the index lacks a file HEAD and the working tree have: the same file?
                    break;
            }
        }
        stale.AddRange(toHash.Where(e => hashes.TryGetValue(e.Path, out var id) && string.Equals(id, e.HeadId, StringComparison.OrdinalIgnoreCase)).Select(e => e.Path));
        stale = [.. stale.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (stale.Count > 0)
            signals.Add(new RollbackSignal(StaleIndex, stale.Count >= StrongAt,
                $"{Plural(stale.Count, "staged change", "staged changes")} the working files don't have" + (stale.Count < StrongAt ? $" ({Some(stale)})" : ""), stale));
    }

    /// <summary>S4: tracked files whose working content isn't HEAD's but is an older committed version's.</summary>
    private static List<string> OldVersionsOf(Runner git, StatusRead status, Dictionary<string, string> hashes)
    {
        var working = new Dictionary<string, string>(StringComparer.Ordinal);   // path -> the working file's blob id
        var head = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in status.Tracked)
        {
            if (e.HeadId.All(c => c == '0'))
                continue;   // not in HEAD
            head[e.Path] = e.HeadId;
            if (e.Y is 'M' or 'T')
            {
                if (hashes.TryGetValue(e.Path, out var id))
                    working[e.Path] = id;
            }
            else if (e.Y == '.' && e.X is 'M' or 'T')
                working[e.Path] = e.IndexId;   // the working file is the index's
        }
        var candidates = working.Where(w => !string.Equals(w.Value, head[w.Key], StringComparison.OrdinalIgnoreCase)).Select(w => w.Key).ToList();
        if (candidates.Count == 0)
            return [];
        var seen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var chunk in candidates.Chunk(Chunk))
        {
            var log = git.Must(["log", "--format=", "--raw", "--no-abbrev", "--no-renames", "-z", $"-n{History}", "HEAD", "--", .. chunk], "log");
            var items = log.Split('\0');
            for (var i = 0; i < items.Length - 1; i++)
            {
                var meta = items[i].TrimStart('\n', '\r');
                if (!meta.StartsWith(':'))
                    continue;
                var fields = meta.Split(' ');
                var path = items[++i];
                if (fields.Length < 4)
                    continue;
                if (!seen.TryGetValue(path, out var ids))
                    seen[path] = ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ids.Add(fields[2]);
                ids.Add(fields[3]);
            }
        }
        return [.. candidates.Where(p => seen.TryGetValue(p, out var ids) && ids.Contains(working[p])).Order(StringComparer.Ordinal)];
    }

    /// <summary>Each file's blob id as git would store it (its filters and line-ending rules applied).</summary>
    private static Dictionary<string, string> Hashes(Runner git, List<string> paths)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var present = paths.Where(p => !p.Contains('\n')).ToList();
        foreach (var chunk in present.Chunk(Chunk * 5))
        {
            var done = git.Try(["hash-object", "--stdin-paths"], string.Join('\n', chunk) + "\n");
            if (done.ExitCode != 0)
                continue;   // a file gone between status and now: not counted
            var lines = done.Output.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < Math.Min(lines.Length, chunk.Length); i++)
                ids[chunk[i]] = lines[i].Trim();
        }
        return ids;
    }

    // ---- S5 and S6 ------------------------------------------------------------------------------------------------

    /// <summary>S6: the untracked files that are a sync client's conflict copies. A name a sync client marks as its own
    /// (<c>-COMPUTERNAME</c>, "conflicted copy") always counts; a numbered name (<c>Image (1).jpg</c>) only when the
    /// same path without the number is tracked, since a numbered name is also what Windows Explorer and a browser give a
    /// repeat save (eight photos saved by hand, 14 Dec 2026). Inside <c>.git</c> every numbered name still counts
    /// (<see cref="ConflictCopies"/>): nobody saves there by hand.</summary>
    private static List<string> WorkingCopies(Runner git, List<string> untracked, string computerName)
    {
        var found = new List<string>();
        var numbered = new Dictionary<string, string>(StringComparer.Ordinal);   // the copy -> the path it would be a copy of
        foreach (var path in untracked)
        {
            if (IsWorkingCopyName(NameOf(path), computerName))
                found.Add(path);
            else if (NumberedOriginal(path) is { } original)
                numbered[path] = original;
        }
        if (numbered.Count > 0)
        {
            var tracked = Tracked(git, [.. numbered.Values.Distinct(StringComparer.Ordinal)]);
            found.AddRange(numbered.Where(n => tracked.Contains(n.Value)).Select(n => n.Key));
        }
        return [.. found.Order(StringComparer.Ordinal)];
    }

    /// <summary>A working-tree name a sync client marks as its own conflict copy, whatever else is in the folder:
    /// <c>-COMPUTERNAME</c> at the end or before the extension (OneDrive), or "conflicted copy" (Dropbox, Box).</summary>
    internal static bool IsWorkingCopyName(string name, string computerName) =>
        name.Contains("conflicted copy", StringComparison.OrdinalIgnoreCase)
        || (computerName.Length > 0 && Regex.IsMatch(name, "-" + Regex.Escape(computerName) + @"(-\d+)?(\.[^.]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));

    /// <summary>The path a numbered name would be a copy of (<c>photos/Image (1).jpg</c> is <c>photos/Image.jpg</c>),
    /// or null when the name has no " (n)".</summary>
    internal static string? NumberedOriginal(string path)
    {
        var name = NameOf(path);
        var m = Numbered().Match(name);
        if (!m.Success)
            return null;
        var stripped = name.Remove(m.Index, m.Length);
        return stripped.Length == 0 ? null : path[..^name.Length] + stripped;
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Which of these paths git tracks (one ls-files, every pathspec literal).</summary>
    private static HashSet<string> Tracked(Runner git, List<string> paths)
    {
        var tracked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in paths.Chunk(Chunk))
        {
            var done = git.Try(["--literal-pathspecs", "ls-files", "-z", "--", .. chunk]);
            if (done.ExitCode != 0)
                continue;   // not said: a numbered name doesn't count
            foreach (var path in done.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                tracked.Add(path);
        }
        return tracked;
    }

    private static List<string> BackFromHistoryOf(Runner git, List<string> untracked)
    {
        var log = git.Must(["log", "--format=", "--name-status", "--no-merges", "-z", "--diff-filter=DR", $"-n{History}", "HEAD"], "log");
        var gone = new HashSet<string>(StringComparer.Ordinal);
        var items = log.Split('\0');
        for (var i = 0; i < items.Length; i++)
        {
            var status = items[i].TrimStart('\n', '\r');
            if (status.StartsWith('D') && i + 1 < items.Length)
                gone.Add(items[++i]);
            else if (status.StartsWith('R') && i + 2 < items.Length)
            {
                gone.Add(items[++i]);
                i++;
            }
        }
        return [.. untracked.Where(gone.Contains).Order(StringComparer.Ordinal)];
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    /// <summary>The sync client a folder is in, by its path: OneDrive, Dropbox or Google Drive; null if none.</summary>
    internal static string? ClientOf(string folder) =>
        folder.Contains("OneDrive", StringComparison.OrdinalIgnoreCase) ? "OneDrive"
        : folder.Contains("Dropbox", StringComparison.OrdinalIgnoreCase) ? "Dropbox"
        : folder.Contains("Google Drive", StringComparison.OrdinalIgnoreCase) || folder.Contains("My Drive", StringComparison.OrdinalIgnoreCase) ? "Google Drive"
        : null;

    private static string Short(string id) => id.Length > 7 ? id[..7] : id;

    private static string Some(IReadOnlyList<string> paths) =>
        paths.Count <= 3 ? string.Join(", ", paths) : string.Join(", ", paths.Take(3)) + $" and {paths.Count - 3} more";

    private static string Plural(int n, string one, string? many = null) =>
        n == 1 ? $"1 {one}" : $"{n.ToString(CultureInfo.InvariantCulture)} {many ?? one + "s"}";

    /// <summary>git, in a folder, with a timeout.</summary>
    private sealed class Runner(string program, string folder, TimeSpan timeout)
    {
        public Runner In(string other) => new(program, other, timeout);

        public GitOutput Try(IReadOnlyList<string> args, string? stdin = null) => GitProcess.Run(program, folder, args, stdin, timeout);

        public string Must(IReadOnlyList<string> args, string what)
        {
            var done = Try(args);
            return done.ExitCode == 0 ? done.Output : throw new GitException(what, done);
        }
    }
}
