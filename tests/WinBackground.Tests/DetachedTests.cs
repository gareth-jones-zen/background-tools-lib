using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;

namespace WinBackground.Tests;

/// <summary>Shell.StartDetached (8 Dec 2026): a background program that inherits none of its starter's handles, so a
/// hook that starts one returns to whatever is reading its output, and a program that fails at once is reported to
/// its starter. The programs are LockHelper's linger, fail-fast, start-detached and start-inheriting modes. Run alone:
/// another test's Process.Start in parallel would hand its child this class's inheritable pipe ends.</summary>
[Collection(nameof(DetachedTests))]
public class DetachedTests : IDisposable
{
    private static readonly string Helper = Path.Combine(AppContext.BaseDirectory, "LockHelper.exe");
    private readonly string folder = TestTemp.NewFolder("detached");
    private readonly List<int> started = [];

    public void Dispose()
    {
        foreach (var pid in started)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // already gone
            }
        }
        TestTemp.Delete(folder);
        GC.SuppressFinalize(this);
    }

    private static int PidFrom(string output) =>
        int.Parse(output.Split('\n').First(l => l.StartsWith("pid=", StringComparison.Ordinal))["pid=".Length..].Trim(),
            System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void A_hook_run_by_shell_run_returns_in_its_own_time_not_its_childs()
    {
        // The fault of 7 Dec 2026, put right: doc-filer's Shell.Run reads the hook's output to the end; the hook starts
        // a 30-second runner and ends. Run returns in about the hook's own time (its 2-second check, and start-up).
        var marker = Path.Combine(folder, "child-done.txt");
        var clock = Stopwatch.StartNew();
        var done = Shell.Run(Helper, ["start-detached", "30", marker], TimeSpan.FromSeconds(25));
        var took = clock.Elapsed;
        started.Add(PidFrom(done.StandardOutput));
        Assert.Equal(0, done.ExitCode);
        Assert.True(took < TimeSpan.FromSeconds(10), $"Shell.Run took {took.TotalSeconds:0.0} s");
        Assert.Contains("started (pid ", done.StandardOutput);
        Assert.False(File.Exists(marker));
        using var child = Process.GetProcessById(PidFrom(done.StandardOutput));
        Assert.False(child.HasExited);   // still lingering, after its starter has gone
    }

    [Fact]
    public void Started_with_process_start_the_child_held_shell_run_for_its_whole_life()
    {
        // The old way, for contrast: the child inherits the hook's output pipes, so Run waits for the child too.
        var marker = Path.Combine(folder, "inherited-done.txt");
        var clock = Stopwatch.StartNew();
        var done = Shell.Run(Helper, ["start-inheriting", "6", marker], TimeSpan.FromSeconds(25));
        var took = clock.Elapsed;
        Assert.Equal(0, done.ExitCode);
        Assert.True(took >= TimeSpan.FromSeconds(5.5), $"Shell.Run took {took.TotalSeconds:0.0} s");
        Assert.Contains("lingering\n", done.StandardOutput);   // the child's own output came back through the hook's pipe
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void A_program_that_fails_at_once_is_reported_with_its_code_and_what_it_said()
    {
        var clock = Stopwatch.StartNew();
        var result = Shell.StartDetached(Helper, ["fail-fast", "two words", "a \"quoted\" one", @"C:\a folder\"], folder);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"took {clock.Elapsed.TotalSeconds:0.0} s: should return once it exits");
        Assert.Equal(2, result.ExitCode);
        Assert.True(result.FailedAtStart);
        // Both streams, in order, with the arguments as given and the working folder.
        Assert.Equal("usage: tool [--config CONFIG] run-queue\nNo settings file: C:\\nowhere\\tool.toml\narg=two words\n"
                     + "arg=a \"quoted\" one\narg=C:\\a folder\\\ncwd=" + folder + "\n", result.Output);
        Assert.Equal(@"exited 2 at start: usage: tool [--config CONFIG] run-queue | No settings file: C:\nowhere\tool.toml | "
                     + "arg=two words | arg=a \"quoted\" one | arg=C:\\a folder\\ | cwd=" + folder, result.Describe());
    }

    [Fact]
    public void A_program_still_running_after_the_check_is_left_running_and_carries_on_past_a_closed_pipe()
    {
        var marker = Path.Combine(folder, "linger-done.txt");
        var clock = Stopwatch.StartNew();
        var result = Shell.StartDetached(Helper, ["linger", "1.5", marker], check: TimeSpan.FromSeconds(0.5));
        started.Add(result.ProcessId);
        var took = clock.Elapsed;
        Assert.True(took >= TimeSpan.FromSeconds(0.45) && took < TimeSpan.FromSeconds(1.4), $"took {took.TotalSeconds:0.00} s");
        Assert.Null(result.ExitCode);
        Assert.False(result.FailedAtStart);
        Assert.Equal("lingering\n", result.Output);
        Assert.Equal($"started (pid {result.ProcessId})", result.Describe());
        // It writes to its output again after the pipe was closed, and still finishes its work.
        using var child = Process.GetProcessById(result.ProcessId);
        Assert.True(child.WaitForExit(15000));
        Assert.Equal("done", File.ReadAllText(marker));
    }

    [Fact]
    public void A_program_that_finishes_at_once_is_no_failure()
    {
        var marker = Path.Combine(folder, "quick-done.txt");
        var result = Shell.StartDetached(Helper, ["linger", "0", marker]);
        Assert.Equal(0, result.ExitCode);
        Assert.False(result.FailedAtStart);
        Assert.Contains("still here on stderr\n", result.Output);
        Assert.Equal($"started (pid {result.ProcessId}) and finished at once", result.Describe());
    }

    [Fact]
    public async Task The_child_inherits_no_inheritable_handle_of_its_starter()
    {
        // An inheritable pipe end in this process: Process.Start would hand it to the child, and a reader of the
        // other end would wait for the child. StartDetached doesn't, so closing ours ends the pipe at once.
        using var server = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var marker = Path.Combine(folder, "handles-done.txt");
        var result = Shell.StartDetached(Helper, ["linger", "20", marker], check: TimeSpan.FromMilliseconds(200));
        started.Add(result.ProcessId);
        Assert.Null(result.ExitCode);
        server.DisposeLocalCopyOfClientHandle();
        var read = Task.Run(() => server.ReadByte(), TestContext.Current.CancellationToken);
        var first = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(first == read, "the pipe stayed open: the child inherited its write end");
        Assert.Equal(-1, await read);
    }

    [Fact]
    public void A_program_that_cannot_start_throws_as_shell_run_does()
    {
        var error = Assert.Throws<Win32Exception>(() => Shell.StartDetached(Path.Combine(folder, "missing.exe"), []));
        Assert.Equal("[WinError 2] The system cannot find the file specified", Shell.WinErrorText(error));
    }

    [Fact]
    public void Describe_shows_a_large_exit_code_in_hex_and_shortens_long_output()
    {
        Assert.Equal("exited -1073741515 (0xC0000135) at start, saying nothing", new DetachedStart(1, unchecked((int)0xC0000135), "").Describe());
        var longText = new DetachedStart(1, 1, new string('x', 600) + "\n").Describe();
        Assert.Equal("exited 1 at start: ".Length + 500, longText.Length);
        Assert.EndsWith("...", longText);
    }
}

[CollectionDefinition(nameof(DetachedTests), DisableParallelization = true)]
public sealed class DetachedTestsCollection;
