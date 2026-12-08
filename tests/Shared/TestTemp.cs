// The tools' shared test temp space (background-tools-lib, tests/Shared/TestTemp.cs). A test project takes it with
// one line, and nothing else:
//
//   <Compile Include="$(BackgroundToolsLib)tests\Shared\TestTemp.cs" Link="TestTemp.cs" />
//
// It is compiled into each test assembly that links it (internal there, so two assemblies that both link it never
// clash), and brings its own assembly fixture and module initialiser. Don't copy it into a repo: link it, so there is
// one version. README: "Test temp space".
#nullable enable

global using BackgroundTools.Testing;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

[assembly: Xunit.AssemblyFixture(typeof(BackgroundTools.Testing.TestTemp))]

namespace BackgroundTools.Testing;

/// <summary>One run of a test assembly: its own folder, %TEMP%\tool-tests\&lt;test assembly name&gt;\&lt;yyyyMMdd-HHmmss&gt;-&lt;pid&gt;,
/// which every folder and loose file a test asks for goes under, and which is removed when the run ends. The
/// process's TMP and TEMP point at &lt;run&gt;\temp from before the first test, so whatever a test, the code under
/// test or a child process (git, Edge, Python) asks the system's temp folder for is inside the run's folder too. A run
/// that can't remove its folder fails, naming what's left. When a run starts it deletes its own assembly's run
/// folders left over a day ago (a killed run), and nothing else.
///
/// TOOL_TESTS_KEEP=1 keeps the run's folder to look at: nothing under it is deleted, the run says where it is, and a
/// run more than a day later sweeps it.</summary>
internal sealed class TestTemp : IDisposable
{
    /// <summary>The environment variable that keeps a run's folder.</summary>
    public const string KeepVariable = "TOOL_TESTS_KEEP";

    /// <summary>The folder in the real temp folder that every tool's test runs go under, one folder per test assembly.</summary>
    public const string ToolTestsFolder = "tool-tests";

    /// <summary>How old a left-over run's folder must be before another run deletes it: long enough that a run in
    /// progress is never touched.</summary>
    public static readonly TimeSpan SweepAge = TimeSpan.FromHours(24);

    /// <summary>The waits between tries at a delete (a file held for a moment by antivirus or a child process).</summary>
    private static readonly int[] RetryWaitsMs = [100, 300];

    /// <summary>How long the end of the run keeps trying to remove its folder before failing: after Edge closes, its
    /// child processes hold &lt;guid&gt;.tmp files in the run's temp folder for a second or two (8 Dec 2026).</summary>
    public static readonly TimeSpan EndWait = TimeSpan.FromSeconds(10);

    /// <summary>The wait between the end of the run's tries.</summary>
    public static readonly TimeSpan EndRetryEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>The user's real temp folder, as it was before this process's TMP and TEMP were pointed away (with its
    /// trailing separator, as the system gives it).</summary>
    public static string RealTemp { get; }

    /// <summary>This test assembly's own folder, %TEMP%\tool-tests\&lt;assembly name&gt;: one folder per run inside it.</summary>
    public static string Parent { get; }

    /// <summary>This run's folder.</summary>
    public static string RunFolder { get; }

    /// <summary>Where this process's TMP and TEMP point: &lt;run&gt;\temp.</summary>
    public static string Temp { get; }

    /// <summary>What the system gives as the temp folder now: inside the run's folder (&lt;run&gt;\temp\), as the
    /// redirect makes it. For a test that checks that; anything else wants NewFolder or NewFile.</summary>
    public static string ProcessTemp => Path.GetTempPath();

    /// <summary>TOOL_TESTS_KEEP=1: leave the run's folder for a person to look at.</summary>
    public static bool Keep { get; } = Environment.GetEnvironmentVariable(KeepVariable) == "1";

    /// <summary>Whether xunit made the assembly fixture (so the end-of-run clean-up and guard will run).</summary>
    public static bool FixtureMade { get; private set; }

    static TestTemp()
    {
        RealTemp = Path.GetTempPath();
        var assembly = typeof(TestTemp).Assembly.GetName().Name ?? "tests";
        Parent = Path.Combine(RealTemp, ToolTestsFolder, assembly);
        var name = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        RunFolder = Path.Combine(Parent, name);
        Temp = Path.Combine(RunFolder, "temp");
        Directory.CreateDirectory(Temp);
        Sweep(Parent, name, DateTime.UtcNow);
        Environment.SetEnvironmentVariable("TMP", Temp);
        Environment.SetEnvironmentVariable("TEMP", Temp);
    }

    /// <summary>Made by xunit once per run, before the first test; disposed after the last.</summary>
    public TestTemp() => FixtureMade = true;

    /// <summary>Before any test (and before any other code in the assembly asks): the run's folder is made, old ones
    /// swept, and TMP and TEMP pointed into it.</summary>
    [ModuleInitializer]
    internal static void Start() => _ = RunFolder;

    /// <summary>A new, empty folder of the test's own under the run's folder, created: &lt;run&gt;\&lt;label&gt;-&lt;12 hex&gt;.
    /// Keep the label short (an Edge profile inside it has deep paths of its own).</summary>
    public static string NewFolder(string label = "")
    {
        if (label.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException($"A folder label can't hold a path or a character a file name can't: \"{label}\".", nameof(label));
        var id = Guid.NewGuid().ToString("N")[..12];
        var path = Path.Combine(RunFolder, label.Length == 0 ? id : $"{label}-{id}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>A path for a loose file a test needs, &lt;run&gt;\files\&lt;12 hex&gt;-&lt;name&gt;: its folder exists, the file
    /// isn't created.</summary>
    public static string NewFile(string name)
    {
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException($"A file name, not a path: \"{name}\".", nameof(name));
        var dir = Path.Combine(RunFolder, "files");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"{Guid.NewGuid().ToString("N")[..12]}-{name}");
    }

    /// <summary>Deletes a folder (and everything in it) or a file: read-only files included (git writes its objects
    /// read-only, and a plain recursive delete stops at them); a link or junction is removed, never what it points
    /// at. Tried three times; something still held after that is left without an error, for the end of the run or a
    /// later run's sweep. True when it's gone. With TOOL_TESTS_KEEP=1, anything under the run's folder is kept (false).</summary>
    public static bool Delete(string path)
    {
        if (Keep && IsUnder(path, RunFolder))
            return false;
        return Remove(path);
    }

    /// <summary>The delete itself, whatever TOOL_TESTS_KEEP says (the sweep's, the fixture's and the tests' of this file).</summary>
    internal static bool Remove(string path) => Remove(path, RetryWaitsMs);

    /// <summary>The delete, waiting retryWaitsMs between tries (none: one try).</summary>
    private static bool Remove(string path, int[] retryWaitsMs)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists && !Directory.Exists(path) && info.LinkTarget is null)
                    return true;
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    var dir = new DirectoryInfo(path);
                    if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        dir.Delete();   // a link or junction: the link only
                        return true;
                    }
                    ClearReadOnly(dir);
                    if (dir.Attributes.HasFlag(FileAttributes.ReadOnly))
                        dir.Attributes &= ~FileAttributes.ReadOnly;
                    dir.Delete(recursive: true);
                }
                else
                {
                    if (attributes.HasFlag(FileAttributes.ReadOnly))
                        File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                    File.Delete(path);
                }
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= retryWaitsMs.Length)
                    return !File.Exists(path) && !Directory.Exists(path);
                Thread.Sleep(retryWaitsMs[attempt]);
            }
        }
    }

    /// <summary>Read-only off, for every file and folder below dir. A link or junction is not followed.</summary>
    private static void ClearReadOnly(DirectoryInfo dir)
    {
        foreach (var entry in dir.EnumerateFileSystemInfos())
        {
            var isLink = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
            if (entry.Attributes.HasFlag(FileAttributes.ReadOnly))
            {
                try { entry.Attributes &= ~FileAttributes.ReadOnly; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (entry is DirectoryInfo sub && !isLink)
                ClearReadOnly(sub);
        }
    }

    /// <summary>Whether a name is a run folder's, yyyyMMdd-HHmmss-&lt;pid&gt;.</summary>
    public static bool IsRunName(string name)
    {
        if (name.Length < 17 || name[8] != '-' || name[15] != '-')
            return false;
        for (var i = 0; i < name.Length; i++)
        {
            if (i is 8 or 15)
                continue;
            if (name[i] is < '0' or > '9')
                return false;
        }
        return true;
    }

    /// <summary>Deletes what earlier runs left in parent: only folders directly in it, named as run folders are,
    /// created more than a day before now, not links, and not this run's (own). Anything else is left. A folder
    /// that can't be deleted is left without an error and tried again by the next run; two runs sweeping at once do
    /// no harm. The number deleted.</summary>
    public static int Sweep(string parent, string own, DateTime nowUtc)
    {
        var gone = 0;
        try
        {
            foreach (var dir in new DirectoryInfo(parent).GetDirectories())
            {
                if (string.Equals(dir.Name, own, StringComparison.OrdinalIgnoreCase) || !IsRunName(dir.Name))
                    continue;
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                if (nowUtc - dir.CreationTimeUtc <= SweepAge)
                    continue;
                if (Remove(dir.FullName))
                    gone++;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return gone;
    }

    /// <summary>What's still in a folder, at most max paths (for the guard's message).</summary>
    public static List<string> Remaining(string path, int max = 10)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories).Take(max).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [path];
        }
    }

    /// <summary>The test project's folder, found from the test binary's (the nearest folder above it holding
    /// &lt;assembly name&gt;.csproj), for <see cref="AssertNoDirectTempUse"/>.</summary>
    public static string ProjectFolder
    {
        get
        {
            var project = (typeof(TestTemp).Assembly.GetName().Name ?? "") + ".csproj";
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, project)))
                    return dir.FullName;
            }
            throw new InvalidOperationException($"No {project} in any folder above {AppContext.BaseDirectory}: pass the test project's folder.");
        }
    }

    /// <summary>Fails if any .cs file in the test project (bin and obj aside) other than this one asks the system
    /// for its temp folder (the three calls), where nothing removes what it makes and the guard can't see it.</summary>
    public static void AssertNoDirectTempUse(string testProjectFolder)
    {
        var found = DirectTempUse(testProjectFolder);
        if (found.Count > 0)
            Xunit.Assert.Fail("Use TestTemp.NewFolder, TestTemp.NewFile or TestTemp.RunFolder, not the system's temp folder: " + string.Join("; ", found));
    }

    /// <summary>Each call to the system's temp folder in the project's sources, as "file:line call".</summary>
    public static List<string> DirectTempUse(string testProjectFolder)
    {
        if (!Directory.Exists(testProjectFolder))
            throw new DirectoryNotFoundException($"No test project folder at {testProjectFolder}.");
        // Put together here so this file doesn't hold them.
        string[] calls = ["Get" + "TempPath", "Create" + "TempSubdirectory", "Get" + "TempFileName"];
        var found = new List<string>();
        var sources = Directory.GetFiles(testProjectFolder, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(testProjectFolder, f).Split('\\', '/').Any(p => p is "bin" or "obj"))
            .Where(f => !string.Equals(Path.GetFileName(f), "TestTemp.cs", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
        foreach (var file in sources)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (var call in calls.Where(c => lines[i].Contains(c, StringComparison.Ordinal)))
                    found.Add($"{Path.GetRelativePath(testProjectFolder, file)}:{i + 1} {call}");
            }
        }
        return found;
    }

    private static bool IsUnder(string path, string folder)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\', '/');
        var root = Path.GetFullPath(folder).TrimEnd('\\', '/');
        return full.Equals(root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The end of the run (xunit disposes the assembly's fixture after the last test): one more go at
    /// anything a test's own clean-up couldn't shift, then the guard. A run that leaves its folder behind fails.</summary>
    public void Dispose()
    {
        if (Keep)
        {
            Console.WriteLine($"{KeepVariable}=1: this run's folder is kept at {RunFolder} (a run more than a day later deletes it).");
            return;
        }
        var clock = Stopwatch.StartNew();
        EndRun(RunFolder, EndWait, () => clock.Elapsed, Thread.Sleep, Console.WriteLine);
    }

    /// <summary>Removes the run's folder, trying again every <see cref="EndRetryEvery"/> while something still holds
    /// it, for up to limit (by elapsed); a folder that goes at once costs no wait. When it took over a second, says
    /// so. Throws, naming up to ten paths left, if it's still there at the limit. How long it took.</summary>
    internal static TimeSpan EndRun(string folder, TimeSpan limit, Func<TimeSpan> elapsed, Action<TimeSpan> wait, Action<string> say)
    {
        for (var tries = 1; ; tries++)
        {
            if (Remove(folder, []))
            {
                var took = elapsed();
                if (took > TimeSpan.FromSeconds(1))
                    say(string.Create(CultureInfo.InvariantCulture,
                        $"TestTemp: the run's folder took {took.TotalSeconds:0.0} s to remove ({tries} tries): something still held a file in it after the last test (as Edge's child processes do for a second or two after it closes)."));
                return took;
            }
            if (elapsed() >= limit)
                break;
            wait(EndRetryEvery);
        }
        var left = Remaining(folder);
        throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture,
            $"The test run couldn't remove its own folder, {folder}, in {limit.TotalSeconds:0} s of trying. Still there (up to ten): {string.Join("; ", left)}. ") +
            "Something is holding it, or a test left a file it can't delete: fix the test, don't delete by hand and move on.");
    }
}
