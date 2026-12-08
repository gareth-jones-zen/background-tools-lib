using System.Diagnostics;

// Not "TestTemp.Tests": inside a namespace named TestTemp, "TestTemp" would be the namespace, not the class.
namespace BackgroundTools.Testing.Tests;

/// <summary>The shared test temp space (tests/Shared/TestTemp.cs): the delete, the sweep, the run's folder and the
/// redirect, and the source check. The run's own clean-up and guard are the assembly fixture, which this project
/// links like any other.</summary>
public class TestTempTests
{
    private static string Junction(string link, string target)
    {
        // A junction needs no privilege to make (a symbolic link does).
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return link;
    }

    [Fact]
    public void A_folder_holding_read_only_files_in_read_only_folders_is_deleted()
    {
        // As git's objects are: the leak right-hand's tests had (a recursive delete stops at a read-only file).
        var dir = TestTemp.NewFolder("ro");
        var objects = Path.Combine(dir, "repo", ".git", "objects", "ab");
        Directory.CreateDirectory(objects);
        var file = Path.Combine(objects, "cdef");
        File.WriteAllText(file, "an object");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        new DirectoryInfo(objects).Attributes |= FileAttributes.ReadOnly;
        new DirectoryInfo(dir).Attributes |= FileAttributes.ReadOnly;
        Assert.Throws<UnauthorizedAccessException>(() => Directory.Delete(dir, recursive: true));
        Assert.True(TestTemp.Remove(dir));
        Assert.False(Directory.Exists(dir));
        Assert.True(TestTemp.Remove(dir));   // already gone: nothing to do, no error
    }

    [Fact]
    public void A_read_only_file_is_deleted()
    {
        var file = TestTemp.NewFile("ro.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        Assert.True(TestTemp.Remove(file));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_held_file_does_not_fail_the_delete_and_goes_once_released()
    {
        var dir = TestTemp.NewFolder("held");
        var file = Path.Combine(dir, "held.txt");
        using (new FileStream(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(TestTemp.Remove(dir));
            Assert.True(File.Exists(file));
        }
        Assert.True(TestTemp.Remove(dir));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public void A_junction_inside_is_removed_without_touching_what_it_points_at()
    {
        var outside = TestTemp.NewFolder("outside");
        var kept = Path.Combine(outside, "kept.txt");
        File.WriteAllText(kept, "not the folder's");
        File.SetAttributes(kept, FileAttributes.ReadOnly);
        var dir = TestTemp.NewFolder("link");
        var link = Junction(Path.Combine(dir, "link"), outside);
        Assert.True(File.Exists(Path.Combine(link, "kept.txt")));
        Assert.True(TestTemp.Remove(dir));
        Assert.False(Directory.Exists(dir));
        Assert.True(File.Exists(kept));
        Assert.True(File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(kept, FileAttributes.Normal);
    }

    [Fact]
    public void A_junction_given_to_delete_is_removed_and_its_target_left()
    {
        var outside = TestTemp.NewFolder("target");
        var kept = Path.Combine(outside, "kept.txt");
        File.WriteAllText(kept, "not the link's");
        File.SetAttributes(kept, FileAttributes.ReadOnly);
        var link = Junction(Path.Combine(TestTemp.NewFolder("holder"), "link"), outside);
        Assert.True(TestTemp.Remove(link));
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(kept));
        Assert.True(File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly));   // nothing cleared through the link
        File.SetAttributes(kept, FileAttributes.Normal);
    }

    [Fact]
    public void Delete_deletes_unless_the_run_is_kept()
    {
        var dir = TestTemp.NewFolder("delete");
        File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
        Assert.Equal(!TestTemp.Keep, TestTemp.Delete(dir));
        Assert.Equal(TestTemp.Keep, Directory.Exists(dir));
    }

    /// <summary>A run's folder with a file in its temp folder held, as Edge's child processes hold &lt;guid&gt;.tmp files
    /// after it closes; the stream to release when the time comes.</summary>
    private static (string Folder, string File, FileStream Held) HeldRunFolder()
    {
        var folder = TestTemp.NewFolder("end");
        var temp = Path.Combine(folder, "temp");
        Directory.CreateDirectory(temp);
        File.WriteAllText(Path.Combine(temp, "free.txt"), "goes at once");
        var file = Path.Combine(temp, Guid.NewGuid().ToString("D") + ".tmp");
        return (folder, file, new FileStream(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None));
    }

    [Fact]
    public void The_end_of_a_clean_run_removes_its_folder_at_once_and_says_nothing()
    {
        var folder = TestTemp.NewFolder("end-clean");
        File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
        var waits = 0;
        var said = new List<string>();
        var took = TestTemp.EndRun(folder, TestTemp.EndWait, () => TimeSpan.Zero, _ => waits++, said.Add);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(TimeSpan.Zero, took);
        Assert.Equal(0, waits);
        Assert.Empty(said);
    }

    [Fact]
    public void A_file_held_for_two_seconds_at_the_end_no_longer_fails_the_run_and_the_wait_is_said()
    {
        var (folder, _, held) = HeldRunFolder();
        var now = TimeSpan.Zero;
        var waits = new List<TimeSpan>();
        var said = new List<string>();
        var took = TestTemp.EndRun(folder, TestTemp.EndWait, () => now, wait =>
        {
            waits.Add(wait);
            now += wait;
            if (now >= TimeSpan.FromSeconds(2))
                held.Dispose();
        }, said.Add);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(TimeSpan.FromSeconds(2), took);
        Assert.Equal(8, waits.Count);
        Assert.All(waits, w => Assert.Equal(TimeSpan.FromMilliseconds(250), w));
        Assert.Equal("TestTemp: the run's folder took 2.0 s to remove (9 tries): something still held a file in it after the " +
            "last test (as Edge's child processes do for a second or two after it closes).", Assert.Single(said));
    }

    [Fact]
    public void A_wait_of_a_second_or_less_at_the_end_says_nothing()
    {
        var (folder, _, held) = HeldRunFolder();
        var now = TimeSpan.Zero;
        var said = new List<string>();
        var took = TestTemp.EndRun(folder, TestTemp.EndWait, () => now, wait =>
        {
            now += wait;
            if (now >= TimeSpan.FromSeconds(1))
                held.Dispose();
        }, said.Add);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(TimeSpan.FromSeconds(1), took);
        Assert.Empty(said);
    }

    [Fact]
    public void A_file_held_past_ten_seconds_still_fails_the_run_naming_what_is_left()
    {
        var (folder, file, held) = HeldRunFolder();
        var now = TimeSpan.Zero;
        var waits = 0;
        var said = new List<string>();
        var real = Stopwatch.StartNew();
        using (held)
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                TestTemp.EndRun(folder, TestTemp.EndWait, () => now, wait => { waits++; now += wait; }, said.Add));
            Assert.Contains($"couldn't remove its own folder, {folder}, in 10 s of trying", error.Message);
            Assert.Contains(file, error.Message);
            Assert.DoesNotContain("free.txt", error.Message);   // what could go, went
            Assert.Contains("fix the test", error.Message);
        }
        Assert.Equal(40, waits);
        Assert.Empty(said);
        // Each of the end's tries is a single go, not Delete's own three (100 ms, 300 ms): 41 of those would be 16 s.
        Assert.True(real.Elapsed < TimeSpan.FromSeconds(5), $"took {real.Elapsed}");
        Assert.True(TestTemp.Remove(folder));
    }

    [Fact]
    public void The_end_of_the_run_waits_on_the_real_clock_for_a_file_released_in_a_moment()
    {
        var (folder, _, held) = HeldRunFolder();
        using var release = new Timer(_ => held.Dispose(), null, 500, Timeout.Infinite);
        var clock = Stopwatch.StartNew();
        var took = TestTemp.EndRun(folder, TestTemp.EndWait, () => clock.Elapsed, Thread.Sleep, _ => { });
        Assert.False(Directory.Exists(folder));
        Assert.InRange(took, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData("20261205-101500-4242", true)]
    [InlineData("20261205-101500-7", true)]
    [InlineData("20261205-101500-", false)]
    [InlineData("20261205-101500-x", false)]
    [InlineData("2026120-101500-12", false)]
    [InlineData("20261205_101500-12", false)]
    [InlineData("0a1b2c3d4e5f", false)]          // right-hand's old layout: not this file's to sweep
    [InlineData("keep-me", false)]
    [InlineData("", false)]
    public void Run_folders_are_named_for_the_time_and_process(string name, bool isRun) =>
        Assert.Equal(isRun, TestTemp.IsRunName(name));

    [Fact]
    public void The_sweep_takes_only_old_run_folders()
    {
        var parent = TestTemp.NewFolder("sweep");
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        string Make(string name, TimeSpan age, bool readOnlyFile = false)
        {
            var dir = Path.Combine(parent, name);
            Directory.CreateDirectory(Path.Combine(dir, "repo", ".git"));
            var file = Path.Combine(dir, "repo", ".git", "HEAD");
            File.WriteAllText(file, "ref");
            if (readOnlyFile)
                File.SetAttributes(file, FileAttributes.ReadOnly);
            Directory.SetCreationTimeUtc(dir, now - age);
            return dir;
        }
        var oldRun = Make("20261205-101500-4242", TimeSpan.FromDays(2), readOnlyFile: true);
        var justOver = Make("20261206-115900-7", TimeSpan.FromHours(24.1));
        var recentRun = Make("20261207-110000-5150", TimeSpan.FromHours(1));
        var dayOld = Make("20261206-120000-8", TimeSpan.FromHours(23.9));
        var own = Make("20261204-090000-99", TimeSpan.FromDays(3));            // this run's, however old
        var oldLayout = Make("0a1b2c3d4e5f", TimeSpan.FromDays(30));            // right-hand's old layout: left
        var stranger = Make("keep-me", TimeSpan.FromDays(30));
        var nearMiss = Make("20261205-101500-4242-copy", TimeSpan.FromDays(30));
        var oldFile = Path.Combine(parent, "20261101-000000-1");                // a file with a run's name
        File.WriteAllText(oldFile, "not a folder");
        File.SetCreationTimeUtc(oldFile, now - TimeSpan.FromDays(30));
        var target = TestTemp.NewFolder("swept-link-target");
        File.WriteAllText(Path.Combine(target, "kept.txt"), "kept");
        var link = Junction(Path.Combine(parent, "20261101-000000-2"), target); // a link with a run's name
        Directory.SetCreationTimeUtc(link, now - TimeSpan.FromDays(30));
        Assert.True(now - new DirectoryInfo(link).CreationTimeUtc > TimeSpan.FromDays(1));   // the link itself is old

        Assert.Equal(2, TestTemp.Sweep(parent, "20261204-090000-99", now));

        Assert.False(Directory.Exists(oldRun));
        Assert.False(Directory.Exists(justOver));
        foreach (var kept in new[] { recentRun, dayOld, own, oldLayout, stranger, nearMiss })
            Assert.True(File.Exists(Path.Combine(kept, "repo", ".git", "HEAD")), kept);
        Assert.True(File.Exists(oldFile));
        Assert.True(Directory.Exists(link));
        Assert.True(File.Exists(Path.Combine(target, "kept.txt")));
        Assert.Equal(0, TestTemp.Sweep(parent, "20261204-090000-99", now));    // a second run at once finds nothing to do
        Assert.Equal(0, TestTemp.Sweep(Path.Combine(parent, "not-there"), "x", now));
    }

    [Fact]
    public void A_held_old_folder_does_not_stop_the_sweep()
    {
        var parent = TestTemp.NewFolder("sweep-held");
        var now = DateTime.UtcNow;
        var held = Path.Combine(parent, "20261201-080000-1");
        var free = Path.Combine(parent, "20261201-080000-2");
        foreach (var d in new[] { held, free })
        {
            Directory.CreateDirectory(d);
            Directory.SetCreationTimeUtc(d, now - TimeSpan.FromDays(3));
        }
        using (new FileStream(Path.Combine(held, "held.txt"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(1, TestTemp.Sweep(parent, "own", now));
        Assert.True(Directory.Exists(held));
        Assert.False(Directory.Exists(free));
        Assert.Equal(1, TestTemp.Sweep(parent, "own", now));
        Assert.False(Directory.Exists(held));
    }

    [Fact]
    public void The_run_has_its_own_folder_and_the_process_temp_folder_is_inside_it()
    {
        Assert.Equal(Path.Combine(TestTemp.RealTemp, "tool-tests", "TestTemp.Tests"), TestTemp.Parent);
        Assert.Equal(TestTemp.Parent, Path.GetDirectoryName(TestTemp.RunFolder));
        Assert.Matches(@"^\d{8}-\d{6}-" + Environment.ProcessId + "$", Path.GetFileName(TestTemp.RunFolder));
        Assert.True(Directory.Exists(TestTemp.RunFolder));
        // TMP and TEMP were pointed into the run's folder before any test, so the system's answer is inside it: the
        // code under test, or a child process, asking for the temp folder never reaches the real one.
        var processTemp = TestTemp.ProcessTemp;
        Assert.Equal(TestTemp.Temp, processTemp.TrimEnd('\\'));
        Assert.StartsWith(TestTemp.RunFolder + "\\", processTemp, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(TestTemp.RealTemp.TrimEnd('\\'), processTemp.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(TestTemp.Temp, Environment.GetEnvironmentVariable("TMP"));
        Assert.Equal(TestTemp.Temp, Environment.GetEnvironmentVariable("TEMP"));
        Assert.True(TestTemp.FixtureMade);   // xunit found the file's assembly fixture, so the run's clean-up will happen
    }

    [Fact]
    public void A_child_process_gets_the_run_temp_folder()
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "echo %TEMP%;%TMP%"])
        { RedirectStandardOutput = true, CreateNoWindow = true })!;
        var output = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        Assert.Equal(TestTemp.Temp + ";" + TestTemp.Temp, output);
    }

    [Fact]
    public void New_folders_and_files_are_under_the_run_folder()
    {
        var a = TestTemp.NewFolder("edge");
        var b = TestTemp.NewFolder("edge");
        Assert.NotEqual(a, b);
        Assert.True(Directory.Exists(a));
        Assert.Empty(Directory.EnumerateFileSystemEntries(a));
        Assert.Equal(TestTemp.RunFolder, Path.GetDirectoryName(a));
        Assert.Matches("^edge-[0-9a-f]{12}$", Path.GetFileName(a));
        Assert.Matches("^[0-9a-f]{12}$", Path.GetFileName(TestTemp.NewFolder()));

        var file = TestTemp.NewFile("a.toml");
        Assert.Equal(Path.Combine(TestTemp.RunFolder, "files"), Path.GetDirectoryName(file));
        Assert.Matches("^[0-9a-f]{12}-a.toml$", Path.GetFileName(file));
        Assert.False(File.Exists(file));
        Assert.NotEqual(file, TestTemp.NewFile("a.toml"));

        Assert.Throws<ArgumentException>(() => TestTemp.NewFolder(@"a\b"));
        Assert.Throws<ArgumentException>(() => TestTemp.NewFile(@"..\x.txt"));
        Assert.Throws<ArgumentException>(() => TestTemp.NewFile(""));
    }

    [Fact]
    public void The_source_check_finds_direct_temp_use_outside_bin_and_obj()
    {
        var project = TestTemp.NewFolder("project");
        var call = "Path.Get" + "TempPath()";
        File.WriteAllText(Path.Combine(project, "Clean.cs"), "class Clean { string P => TestTemp.NewFolder(\"x\"); }\n");
        TestTemp.AssertNoDirectTempUse(project);

        foreach (var ignored in new[] { "bin", "obj" })
        {
            Directory.CreateDirectory(Path.Combine(project, ignored, "Debug"));
            File.WriteAllText(Path.Combine(project, ignored, "Debug", "Generated.cs"), call);
        }
        File.WriteAllText(Path.Combine(project, "TestTemp.cs"), call);   // the linked file, were it copied in
        TestTemp.AssertNoDirectTempUse(project);

        Directory.CreateDirectory(Path.Combine(project, "Sub"));
        File.WriteAllText(Path.Combine(project, "Sub", "Leaky.cs"), "class Leaky\n{\n    string P => " + call + ";\n    object D => System.IO.Directory.Create" + "TempSubdirectory(\"x-\");\n    string F => System.IO.Path.Get" + "TempFileName();\n}\n");
        Assert.Equal([@"Sub\Leaky.cs:3 Get" + "TempPath", @"Sub\Leaky.cs:4 Create" + "TempSubdirectory", @"Sub\Leaky.cs:5 Get" + "TempFileName"],
            TestTemp.DirectTempUse(project));
        var error = Assert.ThrowsAny<Exception>(() => TestTemp.AssertNoDirectTempUse(project));
        Assert.Contains(@"Sub\Leaky.cs:3 Get" + "TempPath", error.Message);
        Assert.Throws<DirectoryNotFoundException>(() => TestTemp.AssertNoDirectTempUse(Path.Combine(project, "missing")));
    }

    [Fact]
    public void The_project_folder_is_found_from_the_test_binary()
    {
        Assert.True(File.Exists(Path.Combine(TestTemp.ProjectFolder, "TestTemp.Tests.csproj")));
    }

    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is() => TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);
}
