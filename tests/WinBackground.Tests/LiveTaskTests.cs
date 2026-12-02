namespace WinBackground.Tests;

/// <summary>Task isolation against the real Task Scheduler, opt-in: skipped unless WINBACKGROUND_LIVE_TASKS=1. Works only
/// in a throwaway folder, \right-hand-test\&lt;guid&gt;\, which stands in for the root, with made-up task names and
/// cmd.exe as the harmless exe, never started (a daily trigger at 03:33, not started now). Everything under the folder
/// is removed in finally. CI runs it on GitHub's Windows runner; by hand, set the variable for one run.</summary>
public class LiveTaskTests
{
    private const string Gate = "WINBACKGROUND_LIVE_TASKS";

    private static readonly TaskSchedule Never = new() { AtLogon = false, DailyAt = "03:33", KeepRunning = false, StartNow = false };

    private static string Ps(string script)
    {
        var done = Shell.PowerShell(script, 120);
        Assert.True(done.ExitCode == 0, done.StandardError);
        return done.StandardOutput.Trim();
    }

    private static string Count(string folder) =>
        Ps($"@(Get-ScheduledTask -TaskPath {Shell.Quote(folder)} -ErrorAction SilentlyContinue | Where-Object {{ $_.TaskPath -eq {Shell.Quote(folder)} }}).Count");

    private static string FolderExists(string folder) => Ps($$"""
        try { $s = New-Object -ComObject Schedule.Service; $s.Connect(); [void]$s.GetFolder({{Shell.Quote(folder.TrimEnd('\\'))}}); 'yes' } catch { 'no' }
        """);

    [Fact]
    public void Move_refuse_remove_and_tidy_in_a_throwaway_folder()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable(Gate) == "1", $"Set {Gate}=1 to run against the real Task Scheduler (a throwaway folder only).");
        var top = $@"\right-hand-test\{Guid.NewGuid():N}\";
        var user = top + @"user\";
        Assert.StartsWith(@"\right-hand-test\", top, StringComparison.Ordinal);
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var elsewhere = Directory.CreateTempSubdirectory("winbackground-live-").FullName;
        var log = new List<string>();
        ScheduledTask Subject(string owner) => new("tool", "background-tools-lib live test")
        {
            RootFolder = top,
            Variables = v => v == TaskFolder.OverrideVariable ? user : null,
            OwnerDirectory = owner,
            Log = log.Add,
        };
        try
        {
            // A task in the stand-in root, as every task was before v0.7.
            new ScheduledTask(top + "tool") { OwnerDirectory = Environment.SystemDirectory, Variables = _ => null }
                .Enable(cmd, ["/c", "exit", "0"], elsewhere, Never);
            var mine = Subject(Environment.SystemDirectory);
            Assert.Equal(top + " (old place)", mine.Status()!["folder"]);

            // The move: one task, in the folder, enabled; none left in the stand-in root.
            mine.Enable(cmd, ["/c", "exit", "0"], elsewhere, Never);
            Assert.Equal("0", Count(top));
            Assert.Equal("1", Count(user));
            Assert.Equal(user, mine.Status()!["folder"]);
            Assert.Equal("Ready", mine.Status()!["state"]);
            Assert.Contains(log, l => l.Contains("moved from the root folder", StringComparison.Ordinal));

            // Another live copy's task: refused both ways, and left there.
            var other = Subject(elsewhere);
            Assert.Throws<TaskOwnedElsewhereException>(() => other.Disable());
            Assert.Throws<TaskOwnedElsewhereException>(() => other.Enable(Path.Combine(elsewhere, "tool.exe"), ["x"], elsewhere, Never));
            Assert.Equal("1", Count(user));

            // This copy removes it, and the folder goes with it.
            Assert.True(mine.Disable());
            Assert.Equal("no", FolderExists(user));

            // A task whose exe has gone is nobody's: any copy removes it.
            var gone = $@"C:\right-hand-test-gone-{Guid.NewGuid():N}\tool.exe";
            new ScheduledTask(user + "tool") { OwnerDirectory = Path.GetDirectoryName(gone)!, Variables = _ => null }
                .Enable(gone, ["x"], elsewhere, Never);
            Assert.Equal("1", Count(user));
            Assert.True(other.Disable());
            Assert.Equal("0", Count(user));
        }
        finally
        {
            Shell.PowerShell($$"""
                Get-ScheduledTask -TaskPath {{Shell.Quote(top + "*")}} -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false -ErrorAction SilentlyContinue
                $s = New-Object -ComObject Schedule.Service; $s.Connect()
                try { $s.GetFolder({{Shell.Quote(top.TrimEnd('\\'))}}).DeleteFolder('user', 0) } catch { }
                try { $s.GetFolder('\right-hand-test').DeleteFolder({{Shell.Quote(top.TrimEnd('\\').Split('\\')[^1])}}, 0) } catch { }
                try { $f = $s.GetFolder('\right-hand-test'); if ($f.GetTasks(1).Count -eq 0 -and $f.GetFolders(0).Count -eq 0) { $s.GetFolder('\').DeleteFolder('right-hand-test', 0) } } catch { }
                """, 120);
            Directory.Delete(elsewhere, true);
        }
    }
}
