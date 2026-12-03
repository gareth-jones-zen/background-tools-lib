namespace WinBackground.Tests;

/// <summary>v0.7, task isolation: the folder per user, ownership, the move out of the root and RIGHT_HAND_TASKS=off.
/// Nothing here reads or changes a real task: the decisions run against a fake script runner, and the scripts
/// themselves run in PowerShell against fake ScheduledTasks cmdlets, with module loading turned off so a cmdlet
/// left unfaked fails rather than reaching Task Scheduler, and made-up folders and names besides.</summary>
public class TaskFolderTests
{
    [Fact]
    public void The_folder_is_per_user_unless_overridden()
    {
        Assert.Equal(@"\right-hand\alex.morgan\", TaskFolder.For(null, "alex.morgan"));
        Assert.Equal(@"\right-hand\Test User\", TaskFolder.For("", "Test User"));
        Assert.Equal(@"\right-hand\j.reed.2\", TaskFolder.For("  ", "j.reed.2"));
        Assert.Equal(@"\rh-test\run 1\", TaskFolder.For(@"rh-test\run 1", "alex.morgan"));
        Assert.Equal(@"\rh-test\run\", TaskFolder.For("/rh-test//run/", "alex.morgan"));
        Assert.Equal(@"\", TaskFolder.For(@"\", "alex.morgan"));
    }

    [Fact]
    public void A_bare_name_is_in_the_current_folder_and_a_path_is_as_given()
    {
        Assert.Equal((@"\right-hand\alex.morgan\", "mail-triage watch"), TaskFolder.Resolve("mail-triage watch", @"\right-hand\alex.morgan\"));
        Assert.Equal((@"\Claude EA\", "Transcript watcher"), TaskFolder.Resolve(@"\Claude EA\Transcript watcher", @"\right-hand\x\"));
        Assert.Equal((@"\", "old name"), TaskFolder.Resolve(@"\old name", @"\right-hand\x\"));
        Assert.Equal((@"\a\b\", "c"), TaskFolder.Resolve(@"a\b\c", @"\right-hand\x\"));
    }

    [Fact]
    public void Which_names_the_folder_for_a_bare_name()
    {
        var task = new ScheduledTask("mail-triage watch") { UserName = "Test User", Variables = _ => null };
        Assert.Equal(@"-TaskName 'mail-triage watch' -TaskPath '\right-hand\Test User\'", task.Which);
        Assert.Equal(@"\right-hand\Test User\", task.Folder);
        var moved = new ScheduledTask("x") { UserName = "u", Variables = v => v == TaskFolder.OverrideVariable ? @"\rh-test\O’Brien" : null };
        Assert.Equal(@"-TaskName 'x' -TaskPath '\rh-test\O’’Brien\'", moved.Which);
        Assert.Contains($"Register-ScheduledTask {task.Which} ", task.EnableScript(@"C:\x\tool.exe", ["watch"], @"C:\x"));
    }

    [Fact]
    public void The_guard_is_off_only_for_off()
    {
        Assert.True(TaskFolder.ChangesOff(_ => "off"));
        Assert.True(TaskFolder.ChangesOff(_ => " OFF "));
        Assert.False(TaskFolder.ChangesOff(_ => null));
        Assert.False(TaskFolder.ChangesOff(_ => "on"));
        Assert.False(TaskFolder.ChangesOff(_ => "0"));
    }
}

public class TaskOwnershipTests
{
    private const string Own = @"C:\Users\alex.morgan\AppData\Local\Programs\doc-filer";

    [Fact]
    public void This_copys_exe_either_one_quoted_or_not_any_case()
    {
        Assert.Equal(TaskOwner.ThisCopy, TaskOwnership.Of(Own + @"\doc-filer-background.exe", Own, _ => true));
        Assert.Equal(TaskOwner.ThisCopy, TaskOwnership.Of("\"" + Own + "\\doc-filer.exe\"", Own, _ => true));
        Assert.Equal(TaskOwner.ThisCopy, TaskOwnership.Of(Own.ToUpperInvariant() + @"\DOC-FILER.EXE", Own + @"\", _ => true));
        Assert.Equal(TaskOwner.ThisCopy, TaskOwnership.Of(Own + @"\sub\..\doc-filer.exe", Own, _ => true));
        // Its own folder counts even if the exe has gone (a half-done upgrade).
        Assert.Equal(TaskOwner.ThisCopy, TaskOwnership.Of(Own + @"\doc-filer-background.exe", Own, _ => false));
    }

    [Fact]
    public void Environment_variables_are_expanded()
    {
        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA")!;
        var own = Path.Combine(local, "Programs", "doc-filer");
        Assert.Equal(TaskOwner.ThisCopy, TaskOwnership.Of(@"%LOCALAPPDATA%\Programs\doc-filer\doc-filer-background.exe", own, _ => true));
        Assert.Equal(Path.Combine(own, "x.exe"), TaskOwnership.ExePath(@"""%LOCALAPPDATA%\Programs\doc-filer\x.exe"""));
    }

    [Fact]
    public void Another_folder_is_another_copys_while_its_exe_exists_and_nobodys_once_gone()
    {
        const string dev = @"C:\src\doc-filer\bin\Release\doc-filer-background.exe";
        Assert.Equal(TaskOwner.Another, TaskOwnership.Of(dev, Own, _ => true));
        Assert.Equal(TaskOwner.Nobody, TaskOwnership.Of(dev, Own, _ => false));
        // A sibling folder whose name starts the same is still another folder.
        Assert.Equal(TaskOwner.Another, TaskOwnership.Of(Own + @"-old\doc-filer.exe", Own, _ => true));
    }

    [Fact]
    public void An_exe_that_cant_be_told_is_left_alone()
    {
        Assert.Equal(TaskOwner.Another, TaskOwnership.Of("", Own, _ => false));
        Assert.Equal(TaskOwner.Another, TaskOwnership.Of(null, Own, _ => false));
        Assert.Equal(TaskOwner.Another, TaskOwnership.Of("pythonw.exe", Own, _ => false));   // found through PATH
        Assert.Equal(TaskOwner.Another, TaskOwnership.Of(@"tools\x.exe", Own, _ => false));
        Assert.Null(TaskOwnership.ExePath("  "));
    }
}

/// <summary>What ScheduledTask decides from what it finds, against a fake runner: no PowerShell at all.</summary>
public class TaskDecisionTests
{
    private const string Own = @"C:\Programs\tool";
    private const string Mine = Own + @"\tool-background.exe";
    private const string Theirs = @"C:\Other\tool\tool-background.exe";
    private const string Gone = @"C:\Gone\tool\tool-background.exe";
    private const string Folder = @"\right-hand\Test User\";

    private sealed class Runner
    {
        public (string Exe, string State)? InFolder, InRoot;
        public List<string> Scripts { get; } = [];
        public string Output = "";
        public int Exit;

        public Completed Run(string script)
        {
            Scripts.Add(script);
            if (script.Contains("# winbackground: query", StringComparison.Ordinal))
            {
                var lines = new List<string>();
                foreach (var (key, found) in new[] { ("folder", InFolder), ("root", InRoot) })
                    if (found is { } f)
                        lines.AddRange([$"{key}.state={f.State}", $"{key}.execute={f.Exe}", $"{key}.arguments=--config c.toml watch",
                                        $"{key}.last_run=01/12/2026 09:00:00", $"{key}.last_result=267009", $"{key}.next_run=",
                                        $"{key}.description=Tool (schedule: v1 watcher logon=yes)"]);
                return new Completed(0, string.Join("\n", lines) + "\n", "");
            }
            return new Completed(Exit, Output, Exit == 0 ? "" : "refused");
        }

        // A raw string literal keeps the source file's line endings: CRLF in a checkout with autocrlf (CI's).
        public List<string> Kinds() => Scripts.Select(s => s.Split('\n').First(l => l.StartsWith("# winbackground: ", StringComparison.Ordinal))[17..].TrimEnd('\r')).ToList();
    }

    private static ScheduledTask Task(Runner runner, List<string>? log = null, string? guard = null, bool anyOwner = false) =>
        new("tool watch", "Tool")
        {
            RunScript = runner.Run,
            Variables = v => v == TaskFolder.GuardVariable ? guard : null,
            UserName = "Test User",
            OwnerDirectory = Own,
            FileExists = p => !p.StartsWith(@"C:\Gone\", StringComparison.OrdinalIgnoreCase),
            Log = (log ?? []).Add,
            AnyOwner = anyOwner,
        };

    [Fact]
    public void Status_reads_the_folder_first_then_this_copys_in_the_root()
    {
        var runner = new Runner { InFolder = (Mine, "Running"), InRoot = (Mine, "Ready") };
        var status = Task(runner).Status()!;
        Assert.Equal(Folder, status["folder"]);
        Assert.Equal("Running", status["state"]);
        Assert.Equal(Mine + " --config c.toml watch", status["command"]);
        Assert.Equal("running", status["last_result"]);
        Assert.Contains("(schedule: v1 watcher logon=yes)", status["description"]);
        Assert.Equal(["query"], runner.Kinds());

        runner.InFolder = null;
        Assert.Equal(@"\ (old place)", Task(runner).Status()!["folder"]);
        runner.InRoot = (Theirs, "Ready");
        Assert.Null(Task(runner).Status());
        runner.InRoot = (Gone, "Ready");
        Assert.Null(Task(runner).Status());
        Assert.NotNull(Task(runner, anyOwner: true).Status());
    }

    [Fact]
    public void The_query_reads_both_places_by_folder()
    {
        var script = Task(new Runner()).QueryScript();
        Assert.Contains(@"Get-ScheduledTask -TaskName 'tool watch' -TaskPath '\right-hand\Test User\' -ErrorAction SilentlyContinue", script);
        Assert.Contains(@"Get-ScheduledTask -TaskName 'tool watch' -TaskPath '\' -ErrorAction SilentlyContinue", script);
        var explicitPath = new ScheduledTask(@"\Claude EA\Transcript watcher") { Variables = _ => null }.QueryScript();
        Assert.DoesNotContain("root.", explicitPath);
        var rootFolder = new ScheduledTask("x") { Variables = v => v == TaskFolder.OverrideVariable ? @"\" : null }.QueryScript();
        Assert.DoesNotContain("root.", rootFolder);
    }

    [Fact]
    public void Enable_moves_this_copys_task_out_of_the_root()
    {
        var log = new List<string>();
        var runner = new Runner { InRoot = (Mine, "Running"), Output = "moved\n" };
        var line = Task(runner, log).Enable(Mine, ["--config", "c.toml", "watch"], @"C:\x");
        Assert.Equal(Mine + " --config c.toml watch", line);
        Assert.Equal(["query", "enable"], runner.Kinds());
        var script = runner.Scripts[1];
        Assert.Contains(@"Export-ScheduledTask -TaskName 'tool watch' -TaskPath '\'", script);
        Assert.Contains(@"Unregister-ScheduledTask -TaskName 'tool watch' -TaskPath '\' -Confirm:$false", script);
        Assert.Contains($"'tool watch' moved from the root folder to {Folder}.", log);
    }

    [Fact]
    public void Enable_replaces_a_dead_exes_task_and_leaves_another_copys_in_the_root()
    {
        var log = new List<string>();
        var runner = new Runner { InFolder = (Gone, "Ready"), InRoot = (Theirs, "Running") };
        Task(runner, log).Enable(Mine, ["watch"], @"C:\x");
        Assert.Equal(["query", "enable"], runner.Kinds());
        Assert.DoesNotContain("-TaskPath '\\' -Confirm", runner.Scripts[1]);
        Assert.Contains(log, l => l.Contains(Theirs, StringComparison.Ordinal) && l.Contains("left alone", StringComparison.Ordinal));
    }

    [Fact]
    public void Enable_refuses_to_replace_another_live_copys_task()
    {
        var runner = new Runner { InFolder = (Theirs, "Running") };
        var error = Assert.Throws<TaskOwnedElsewhereException>(() => Task(runner).Enable(Mine, ["watch"], @"C:\x"));
        Assert.Equal(Theirs, error.Exe);
        Assert.Equal(Folder, error.Folder);
        Assert.Contains("not this copy", error.Message);
        Assert.Equal(["query"], runner.Kinds());
    }

    [Fact]
    public void Enable_reports_task_schedulers_refusal()
    {
        var runner = new Runner { Exit = 1 };
        var error = Assert.Throws<TaskChangeException>(() => Task(runner).Enable(Mine, ["watch"], @"C:\x"));
        Assert.Contains("refused", error.Message);
        Assert.True(error.Retry);
    }

    [Fact]
    public void A_refusal_is_one_line_without_powershells_position()
    {
        var stderr = "Register-ScheduledTask : Access is denied.\r\n(0x80070005)\r\nAt line:12 char:3\r\n+   Register-ScheduledTask -TaskName 'x' ...\r\n" +
                     "+   ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~\r\n    + CategoryInfo          : PermissionDenied\r\n";
        var refusing = new ScheduledTask("tool watch", "Tool")
        {
            RunScript = s => s.Contains("# winbackground: query", StringComparison.Ordinal) ? new Completed(0, "", "") : new Completed(1, "", stderr),
            Variables = _ => null,
            UserName = "Test User",
            OwnerDirectory = Own,
            Log = _ => { },
        };
        var error = Assert.Throws<TaskChangeException>(() => refusing.Enable(Mine, ["watch"], @"C:\x"));
        Assert.Equal("Couldn't create the task: Register-ScheduledTask : Access is denied. (0x80070005)", error.Message);
    }

    [Fact]
    public void Every_refusal_is_a_task_change_exception_and_only_ownership_is_not_worth_a_retry()
    {
        var runner = new Runner { InFolder = (Theirs, "Running") };
        TaskChangeException error = Assert.Throws<TaskOwnedElsewhereException>(() => Task(runner).Enable(Mine, ["watch"], @"C:\x"));
        Assert.False(error.Retry);
        Assert.IsAssignableFrom<InvalidOperationException>(error);   // a catch written before Dec 2026 still catches it
        Assert.Equal("--config c.toml watch", ((TaskOwnedElsewhereException)error).Arguments);

        runner = new Runner { InFolder = (Mine, "Running"), Exit = 1 };
        foreach (var change in new Func<object>[] { () => Task(runner).Stop(), () => Task(runner).Start(), () => Task(runner).Restart(), () => Task(runner).Disable() })
            Assert.True(Assert.Throws<TaskChangeException>(change).Retry);
    }

    [Fact]
    public void Report_prints_one_line_and_says_when_to_try_again()
    {
        var err = new StringWriter();
        Assert.Equal(1, TaskChangeException.Report(new TaskChangeException("Couldn't create the task: Access is denied", retry: true), err));
        Assert.Equal("Couldn't create the task: Access is denied. Run `autostart on` again in a minute." + Environment.NewLine, err.ToString());
        Assert.Equal("Couldn't remove the task: busy. Run `check-shares autostart off` again in a minute.",
            TaskChangeException.Line(new TaskChangeException("Couldn't remove the task: busy.", retry: true), "check-shares autostart off"));
        var owned = new TaskOwnedElsewhereException("t", @"\", @"C:\Other\t.exe", "The task 't' runs C:\\Other\\t.exe, not this copy.");
        Assert.Equal("The task 't' runs C:\\Other\\t.exe, not this copy.", TaskChangeException.Line(owned));
        Assert.Equal("", owned.Arguments);
    }

    [Fact]
    public void Disable_removes_this_copys_and_a_dead_exes_from_both_places()
    {
        var runner = new Runner { InFolder = (Mine, "Running"), InRoot = (Gone, "Ready"), Output = "removed\n" };
        Assert.True(Task(runner).Disable());
        Assert.Equal(["query", "disable"], runner.Kinds());
        var script = runner.Scripts[1];
        Assert.Contains(@"Unregister-ScheduledTask -TaskName 'tool watch' -TaskPath '\right-hand\Test User\' -Confirm:$false", script);
        Assert.Contains(@"Unregister-ScheduledTask -TaskName 'tool watch' -TaskPath '\' -Confirm:$false", script);
        Assert.Contains(@"$service.GetFolder('\right-hand').DeleteFolder('Test User', 0)", script);
    }

    [Fact]
    public void Disable_refuses_another_live_copys_task_and_removes_this_copys()
    {
        var runner = new Runner { InFolder = (Theirs, "Running") };
        var error = Assert.Throws<TaskOwnedElsewhereException>(() => Task(runner).Disable());
        Assert.Contains(Theirs, error.Message);
        Assert.Contains("Remove it in Task Scheduler", error.Message);
        Assert.Equal(["query"], runner.Kinds());

        runner = new Runner { InFolder = (Theirs, "Running"), InRoot = (Mine, "Running"), Output = "removed\n" };
        error = Assert.Throws<TaskOwnedElsewhereException>(() => Task(runner).Disable());
        Assert.Contains("removed this copy's", error.Message);
        Assert.Equal(["query", "disable"], runner.Kinds());
        Assert.DoesNotContain(@"-TaskPath '\right-hand\Test User\' -Confirm", runner.Scripts[1]);
        Assert.Contains(@"-TaskPath '\' -Confirm", runner.Scripts[1]);
    }

    [Fact]
    public void Disable_with_nothing_there_runs_nothing_more()
    {
        var runner = new Runner();
        Assert.False(Task(runner).Disable());
        Assert.Equal(["query"], runner.Kinds());
    }

    [Fact]
    public void Stop_start_and_restart_fall_back_to_this_copys_task_in_the_root()
    {
        var runner = new Runner { InRoot = (Mine, "Running"), Output = "restarted\nstopped\nstarted\n" };
        Assert.True(Task(runner).Restart());
        Assert.True(Task(runner).Stop());
        Assert.True(Task(runner).Start());
        Assert.Equal(["query", "restart", "query", "stop", "query", "start"], runner.Kinds());
        Assert.All(runner.Scripts.Where((_, i) => i % 2 == 1), s => Assert.Contains(@"-TaskName 'tool watch' -TaskPath '\'", s));

        runner = new Runner { InRoot = (Theirs, "Running"), Output = "restarted\n" };
        Assert.False(Task(runner).Restart());
        Assert.Equal(["query"], runner.Kinds());

        runner = new Runner { InFolder = (Mine, "Running"), InRoot = (Mine, "Running"), Output = "stopped\n" };
        Assert.True(Task(runner).Stop());
        Assert.Contains(@"-TaskPath '\right-hand\Test User\'", runner.Scripts[1]);
        Assert.DoesNotContain(@"-TaskPath '\'", runner.Scripts[1]);
    }

    [Fact]
    public void The_guard_refuses_every_change_and_allows_status()
    {
        var log = new List<string>();
        var runner = new Runner { InFolder = (Mine, "Running") };
        var task = Task(runner, log, guard: "off");
        Assert.False(task.Disable());
        Assert.False(task.Stop());
        Assert.False(task.Start());
        Assert.False(task.Restart());
        Assert.StartsWith("not registered (tasks are off here: RIGHT_HAND_TASKS=off): ", task.Enable(Mine, ["watch"], null));
        Assert.Empty(runner.Scripts);
        Assert.Equal(5, log.Count);
        Assert.All(log, l => Assert.Contains("Tasks are off here (RIGHT_HAND_TASKS=off)", l));
        Assert.NotNull(task.Status());
        Assert.Equal(["query"], runner.Kinds());
    }
}

/// <summary>The scripts themselves, run in Windows PowerShell against fake ScheduledTasks cmdlets that keep their
/// tasks in a hashtable. Module autoloading is off and PSModulePath empty, so a cmdlet the fakes miss fails
/// (CommandNotFound) rather than reaching Task Scheduler; the folders and names are made up besides.</summary>
public class TaskScriptTests
{
    private const string Own = @"C:\rh-fake-programs\tool";
    private const string Exe = Own + @"\tool-background.exe";
    private const string Root = @"\rh-fake-root\";
    private const string Folder = @"\rh-fake\Test User\";
    private const string Old = Root + "tool watch", New = Folder + "tool watch";

    private const string Prelude = """
        Import-Module Microsoft.PowerShell.Utility, Microsoft.PowerShell.Management
        $global:PSModuleAutoLoadingPreference = 'None'
        $env:PSModulePath = ''
        if (Get-Module ScheduledTasks) { throw 'the real ScheduledTasks module is loaded' }
        $global:Tasks = @{}
        $global:Clock = [datetime]::new(2026, 1, 1)
        function Note([string]$what) { [Console]::Out.WriteLine("CALL $what"); if ($global:Fail -contains $what) { throw "fake failure: $what" } }
        function Add-Fake($path, $name, $exe, $arguments, $state, $enabled) { $global:Tasks["$path$name"] = @{ Execute = $exe; Arguments = $arguments; State = $state; Enabled = $enabled } }
        function Get-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath)
          $t = $global:Tasks["$TaskPath$TaskName"]
          if ($t) { [pscustomobject]@{ TaskName = $TaskName; TaskPath = $TaskPath; State = $t.State; Description = 'Tool'; Actions = @([pscustomobject]@{ Execute = $t.Execute; Arguments = $t.Arguments }) } } }
        function Get-ScheduledTaskInfo { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath)
          [pscustomobject]@{ LastRunTime = 'then'; LastTaskResult = 0; NextRunTime = 'soon' } }
        function Export-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath)
          Note "export $TaskPath$TaskName"; $t = $global:Tasks["$TaskPath$TaskName"]; "xml|$($t.Execute)|$($t.Arguments)|$($t.Enabled)" }
        function Stop-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath)
          Note "stop $TaskPath$TaskName"; $t = $global:Tasks["$TaskPath$TaskName"]; if ($t) { $t.State = 'Ready' } }
        function Start-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath)
          Note "start $TaskPath$TaskName"; $t = $global:Tasks["$TaskPath$TaskName"]
          if (-not $t) { throw 'no such task' }; if (-not $t.Enabled) { throw 'the task is disabled' }; $t.State = 'Running' }
        function Enable-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath)
          Note "enable $TaskPath$TaskName"; $t = $global:Tasks["$TaskPath$TaskName"]; $t.Enabled = $true; $t }
        function Unregister-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath, [switch]$Confirm)
          Note "unregister $TaskPath$TaskName"; $global:Tasks.Remove("$TaskPath$TaskName") }
        function Register-ScheduledTask { [CmdletBinding()] param([string]$TaskName, [string]$TaskPath, $Action, $Trigger, $Settings, $Principal, [string]$Description, [switch]$Force, [string]$Xml)
          $key = "$TaskPath$TaskName"
          if ($Xml) {
            Note "restore $key"
            if ($global:Tasks.ContainsKey($key)) { throw 'already exists' }
            $p = $Xml.Split('|'); $global:Tasks[$key] = @{ Execute = $p[1]; Arguments = $p[2]; State = 'Ready'; Enabled = [bool]::Parse($p[3]) }
          } else {
            Note ("register $key" + $(if ($Settings.Disable) { ' disabled' } else { '' }))
            if ($global:Tasks.ContainsKey($key) -and -not $Force) { throw 'already exists' }
            $global:Tasks[$key] = @{ Execute = $Action.Execute; Arguments = $Action.Argument; State = 'Ready'; Enabled = -not $Settings.Disable }
          }
          [pscustomobject]@{ TaskName = $TaskName } }
        function New-ScheduledTaskAction { param($Execute, $Argument, $WorkingDirectory) [pscustomobject]@{ Execute = $Execute; Argument = $Argument } }
        function New-ScheduledTaskTrigger { 'trigger' }
        function New-ScheduledTaskSettingsSet { [pscustomobject]@{ Disable = [bool]($args -contains '-Disable') } }
        function New-ScheduledTaskPrincipal { 'principal' }
        function Get-CimInstance { $global:Processes }
        function Get-Date { $global:Clock = $global:Clock.AddSeconds(10); $global:Clock }
        function Start-Sleep { }
        function New-Object { param([string]$ComObject)
          $service = [pscustomobject]@{}
          $service | Add-Member ScriptMethod Connect { Note 'connect' }
          $service | Add-Member ScriptMethod GetFolder {
            param($path)
            $folder = [pscustomobject]@{ Path = $path }
            $folder | Add-Member ScriptMethod GetTasks { param($flags) @($global:Tasks.Keys | Where-Object { $_.StartsWith($this.Path + '\') }) }
            $folder | Add-Member ScriptMethod GetFolders { param($flags) @() }
            $folder | Add-Member ScriptMethod DeleteFolder { param($name, $flags) Note "deletefolder $($this.Path)\$name" }
            $folder }
          $service }

        """;

    private sealed class FakeScheduler
    {
        public List<string> Setup { get; } = [];
        public List<string> Fail { get; } = [];

        /// <summary>The processes Get-CimInstance Win32_Process lists: id, name and command line.</summary>
        public List<(int Id, string Name, string CommandLine)> Processes { get; } = [];

        /// <summary>One process, x.exe (pid -1), still running the task's arguments however long the wait.</summary>
        public string? AliveArgs { init => Processes.Add((-1, "x.exe", $"x.exe {value}")); }

        public List<string> Calls { get; } = [];
        public Dictionary<string, string> State { get; } = [];
        public string LastOutput = "", LastError = "";

        public void Add(string path, string exe, string state, bool enabled, string arguments = "--config c.toml watch") =>
            Setup.Add($"Add-Fake {Shell.Quote(path)} 'tool watch' {Shell.Quote(exe)} {Shell.Quote(arguments)} '{state}' ${enabled.ToString().ToLowerInvariant()}");

        public Completed Run(string script)
        {
            var processes = Processes.Select(p =>
                $"[pscustomobject]@{{ ProcessId = {p.Id}; Name = {Shell.Quote(p.Name)}; CommandLine = {Shell.Quote(p.CommandLine)} }}");
            var full = Prelude +
                       $"$global:Fail = @({string.Join(", ", Fail.Select(Shell.Quote))})\n" +
                       $"$global:Processes = @({string.Join(", ", processes)})\n" +
                       string.Join("\n", Setup) +
                       "\ntry {\n" + script + "\n} finally { foreach ($k in @($global:Tasks.Keys)) { $t = $global:Tasks[$k]; [Console]::Out.WriteLine(\"STATE $k|$($t.Enabled)|$($t.State)|$($t.Execute)\") } }\n";
            var done = Shell.PowerShell(full, 60);
            Calls.Clear();
            State.Clear();
            foreach (var line in done.StandardOutput.Split('\n').Select(l => l.TrimEnd('\r')))
            {
                if (line.StartsWith("CALL ", StringComparison.Ordinal))
                    Calls.Add(line[5..]);
                else if (line.StartsWith("STATE ", StringComparison.Ordinal))
                {
                    var bar = line.IndexOf('|', StringComparison.Ordinal);
                    State[line[6..bar]] = line[(bar + 1)..];
                }
            }
            LastOutput = done.StandardOutput;
            LastError = done.StandardError;
            return done;
        }
    }

    /// <summary>The made-up id of the tool running the script (this process, as far as the script knows).</summary>
    private const int ToolPid = 4242;

    private static ScheduledTask Task(FakeScheduler fake, List<string>? log = null) => new("tool watch", "Tool")
    {
        RunScript = fake.Run,
        Variables = v => v == TaskFolder.OverrideVariable ? Folder : null,
        UserName = "Test User",
        RootFolder = Root,
        OwnerDirectory = Own,
        FileExists = _ => true,
        Log = (log ?? []).Add,
        ProcessId = ToolPid,
    };

    private static void Enable(ScheduledTask task) => task.Enable(Exe, ["--config", "c.toml", "watch"], @"C:\rh-fake-config");

    [Fact]
    public void The_move_registers_disabled_then_removes_the_old_then_enables()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Running", true);
        var log = new List<string>();
        Enable(Task(fake, log));
        Assert.True(fake.Calls.SequenceEqual(
            [$"register {New} disabled", $"export {Old}", $"stop {Old}", $"unregister {Old}", $"enable {New}", $"start {New}"]),
            string.Join(" / ", fake.Calls) + "\n" + fake.LastError);
        Assert.Equal(new Dictionary<string, string> { [New] = $"True|Running|{Exe}" }, fake.State);
        Assert.Contains($"'tool watch' moved from the root folder to {Folder}.", log);
    }

    [Fact]
    public void Re_registering_in_the_folder_stops_the_old_one_first()
    {
        var fake = new FakeScheduler();
        fake.Add(Folder, Exe, "Running", true);
        Enable(Task(fake));
        Assert.True(fake.Calls.SequenceEqual([$"export {New}", $"stop {New}", $"register {New} disabled", $"enable {New}", $"start {New}"]),
            string.Join(" / ", fake.Calls) + "\n" + fake.LastError);
        Assert.Equal(new Dictionary<string, string> { [New] = $"True|Running|{Exe}" }, fake.State);
    }

    [Fact]
    public void A_failed_registration_changes_nothing()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Running", true);
        fake.Fail.Add($"register {New} disabled");
        var error = Assert.Throws<TaskChangeException>(() => Enable(Task(fake)));
        Assert.Contains("so nothing was changed", error.Message);
        Assert.Equal([$"register {New} disabled"], fake.Calls);
        Assert.Equal(new Dictionary<string, string> { [Old] = $"True|Running|{Exe}" }, fake.State);
    }

    [Fact]
    public void An_old_task_that_wont_go_puts_everything_back()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Running", true);
        fake.Fail.Add($"unregister {Old}");
        var error = Assert.Throws<TaskChangeException>(() => Enable(Task(fake)));
        Assert.Contains("out of the root folder, so it was left as it was", error.Message);
        Assert.True(fake.Calls.SequenceEqual(
            [$"register {New} disabled", $"export {Old}", $"stop {Old}", $"unregister {Old}", $"unregister {New}", $"start {Old}"]),
            string.Join(" / ", fake.Calls));
        Assert.Equal(new Dictionary<string, string> { [Old] = $"True|Running|{Exe}" }, fake.State);
    }

    [Fact]
    public void An_old_process_that_wont_exit_puts_everything_back()
    {
        var fake = new FakeScheduler { AliveArgs = "--config c.toml watch" };
        fake.Add(Root, Exe, "Running", true);
        var error = Assert.Throws<TaskChangeException>(() => Enable(Task(fake)));
        Assert.True(error.Message.Contains("still running 30 seconds after it was stopped: x.exe (pid -1)", StringComparison.Ordinal), error.Message);
        Assert.True(error.Retry);
        Assert.DoesNotContain('\n', error.Message);
        Assert.DoesNotContain($"unregister {Old}", fake.Calls);
        Assert.Equal($"unregister {New}", fake.Calls[^2]);
        Assert.Equal(new Dictionary<string, string> { [Old] = $"True|Running|{Exe}" }, fake.State);
    }

    // Finish setup, 3 Dec 2026: right-hand ran `meeting-summaries.exe --config "<abs>" check-shares autostart on`, whose
    // command line contains the task's arguments, so the move waited 30 seconds for the tool itself and was refused.
    private const string ShareArgs = @"--config ""C:\rh-fake-config\meeting-summaries.toml"" check-shares";
    private const string OwnLine = @"""C:\rh-fake-programs\tool\meeting-summaries.exe"" " + ShareArgs + " autostart on";
    private const string TaskLine = @"""C:\rh-fake-programs\tool\meeting-summaries-background.exe"" " + ShareArgs;

    [Fact]
    public void The_alive_filter_matches_only_a_command_line_ending_in_the_tasks_arguments()
    {
        var fake = new FakeScheduler();
        fake.Processes.AddRange([
            (ToolPid, "meeting-summaries.exe", OwnLine),                     // the tool running the script: never counted
            (5150, "meeting-summaries.exe", OwnLine),                        // the same line in another process: contains, doesn't end with
            (7001, "meeting-summaries-background.exe", TaskLine + "  "),     // the task's own process (spaces at the end ignored)
            (7002, "python.exe", @"C:\venv\Scripts\python.exe -m tool " + ShareArgs),   // a launcher still ends with them
            (7003, "other.exe", "other.exe " + ShareArgs + "-old"),
        ]);
        var done = fake.Run($"""
            $toolPid = {ToolPid}
            $taskArgs = {Shell.Quote(ShareArgs + " ")}
            $alive = @({ScheduledTask.AliveFilter})
            'matched=' + ((@($alive) | ForEach-Object {"{"} $_.ProcessId {"}"}) -join ',')
            'names=' + {ScheduledTask.AliveNames}
            """);
        Assert.Contains("matched=7001,7002", done.StandardOutput);
        Assert.Contains("names=meeting-summaries-background.exe (pid 7001), python.exe (pid 7002)", done.StandardOutput);
    }

    [Fact]
    public void The_move_never_waits_for_the_tool_that_asked_for_it()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Running", true, ShareArgs);
        fake.Processes.AddRange([(ToolPid, "meeting-summaries.exe", OwnLine), (5150, "meeting-summaries.exe", OwnLine)]);
        var log = new List<string>();
        Task(fake, log).Enable(Exe, ["--config", @"C:\rh-fake-config\meeting-summaries.toml", "check-shares"], @"C:\rh-fake-config");
        Assert.True(fake.Calls.SequenceEqual(
            [$"register {New} disabled", $"export {Old}", $"stop {Old}", $"unregister {Old}", $"enable {New}", $"start {New}"]),
            string.Join(" / ", fake.Calls) + "\n" + fake.LastError);
        Assert.Contains($"'tool watch' moved from the root folder to {Folder}.", log);
    }

    [Fact]
    public void The_move_still_waits_for_the_tasks_own_process_and_names_it()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Running", true, ShareArgs);
        fake.Processes.AddRange([(ToolPid, "meeting-summaries.exe", OwnLine), (7001, "meeting-summaries-background.exe", TaskLine)]);
        var error = Assert.Throws<TaskChangeException>(() =>
            Task(fake).Enable(Exe, ["--config", @"C:\rh-fake-config\meeting-summaries.toml", "check-shares"], @"C:\rh-fake-config"));
        Assert.EndsWith("still running 30 seconds after it was stopped: meeting-summaries-background.exe (pid 7001)", error.Message);
        Assert.DoesNotContain("4242", error.Message);
        Assert.True(error.Retry);
        Assert.Equal(new Dictionary<string, string> { [Old] = $"True|Running|{Exe}" }, fake.State);
    }

    [Fact]
    public void A_restart_whose_old_process_wont_exit_names_it_and_starts_nothing()
    {
        var fake = new FakeScheduler();
        fake.Add(Folder, Exe, "Running", true, ShareArgs);
        fake.Processes.AddRange([(ToolPid, "meeting-summaries.exe", OwnLine), (7001, "meeting-summaries-background.exe", TaskLine)]);
        var error = Assert.Throws<TaskChangeException>(() => Task(fake).Restart());
        Assert.StartsWith("The task's process was still running 30 seconds after it was stopped (meeting-summaries-background.exe (pid 7001)), so nothing was started",
            error.Message);
        Assert.True(error.Retry);
        Assert.Equal([$"stop {New}"], fake.Calls);

        fake.Processes.RemoveAt(1);   // only the tool itself left: the restart goes ahead
        Assert.True(Task(fake).Restart(), fake.LastError);
        Assert.Equal([$"stop {New}", $"start {New}"], fake.Calls);
    }

    [Fact]
    public void A_failed_enable_restores_the_old_task_from_its_copy()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Running", true);
        fake.Fail.Add($"enable {New}");
        var error = Assert.Throws<TaskChangeException>(() => Enable(Task(fake)));
        Assert.Contains("Couldn't enable the task, so it was put back as it was", error.Message);
        Assert.True(fake.Calls.SequenceEqual(
            [$"register {New} disabled", $"export {Old}", $"stop {Old}", $"unregister {Old}", $"enable {New}",
             $"unregister {New}", $"restore {Old}", $"start {Old}"]),
            string.Join(" / ", fake.Calls));
        Assert.Equal(new Dictionary<string, string> { [Old] = $"True|Running|{Exe}" }, fake.State);
    }

    [Fact]
    public void A_failed_enable_restores_the_folders_own_earlier_task()
    {
        var fake = new FakeScheduler();
        fake.Add(Folder, Exe, "Running", true);
        fake.Fail.Add($"enable {New}");
        Assert.Throws<TaskChangeException>(() => Enable(Task(fake)));
        Assert.Equal([$"unregister {New}", $"restore {New}", $"start {New}"], fake.Calls[^3..]);
        Assert.Equal(new Dictionary<string, string> { [New] = $"True|Running|{Exe}" }, fake.State);
    }

    [Fact]
    public void A_stopped_job_in_the_root_is_moved_without_starting_it_out_of_turn()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Ready", true);
        fake.Fail.Add($"enable {New}");
        Assert.Throws<TaskChangeException>(() => Enable(Task(fake)));
        Assert.DoesNotContain($"start {Old}", fake.Calls);
        Assert.Equal(new Dictionary<string, string> { [Old] = $"True|Ready|{Exe}" }, fake.State);
    }

    [Fact]
    public void Disable_removes_both_and_the_empty_folder()
    {
        var fake = new FakeScheduler();
        fake.Add(Folder, Exe, "Running", true);
        fake.Add(Root, Exe, "Ready", true);
        Assert.True(Task(fake).Disable());
        Assert.True(fake.Calls.SequenceEqual(
            [$"stop {New}", $"unregister {New}", $"stop {Old}", $"unregister {Old}", "connect", @"deletefolder \rh-fake\Test User"]),
            string.Join(" / ", fake.Calls) + "\n" + fake.LastError);
        Assert.Empty(fake.State);
    }

    [Fact]
    public void Disable_keeps_a_folder_that_still_holds_a_task()
    {
        var fake = new FakeScheduler();
        fake.Add(Folder, Exe, "Running", true);
        fake.Setup.Add($"Add-Fake {Shell.Quote(Folder)} 'other run' 'C:\\x\\other.exe' '' 'Ready' $true");
        Assert.True(Task(fake).Disable());
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("deletefolder", StringComparison.Ordinal));
    }

    [Fact]
    public void Status_restart_and_stop_run_against_the_fakes()
    {
        var fake = new FakeScheduler();
        fake.Add(Root, Exe, "Running", true);
        var status = Task(fake).Status()!;
        Assert.Equal(Root + " (old place)", status["folder"]);
        Assert.Equal($"{Exe} --config c.toml watch", status["command"]);
        Assert.True(Task(fake).Restart(), fake.LastError);
        Assert.Equal([$"stop {Old}", $"start {Old}"], fake.Calls);
    }

    [Fact]
    public void Every_script_parses()
    {
        var task = new ScheduledTask("tool watch") { Variables = _ => null, UserName = "Test User" };
        string[] scripts =
        [
            task.EnableScript(Exe, ["watch"], @"C:\x", TaskSchedule.Watcher, moveFromRoot: true),
            task.EnableScript(Exe, ["run"], @"C:\x", new TaskSchedule { Every = TimeSpan.FromMinutes(5), KeepRunning = false, AfterUnlock = TimeSpan.Zero, StartNow = false }),
            task.DisableScript([task.Folder, @"\"]),
            task.QueryScript(),
        ];
        var folder = Directory.CreateTempSubdirectory("winbackground-parse-").FullName;
        try
        {
            for (var i = 0; i < scripts.Length; i++)
                File.WriteAllText(Path.Combine(folder, $"{i}.ps1"), scripts[i]);
            var done = Shell.PowerShell($$"""
                Get-ChildItem {{Shell.Quote(folder)}} -Filter *.ps1 | ForEach-Object {
                  $errors = $null
                  [void][System.Management.Automation.Language.Parser]::ParseFile($_.FullName, [ref]$null, [ref]$errors)
                  foreach ($e in $errors) { "$($_.Name): $($e.Message)" }
                }
                'parsed'
                """, 60);
            Assert.Equal("parsed", done.StandardOutput.Trim());
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
