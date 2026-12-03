namespace WinBackground;

/// <summary>A Task Scheduler task, as the tools use one.</summary>
public interface ITask
{
    string Name { get; }

    /// <summary>Create or replace the task (at every logon, kept running) and start it now. Returns the command line.</summary>
    string Enable(string exe, IReadOnlyList<string> args, string? workingDir);

    /// <summary>Create or replace the task with these triggers and limits (a job run every few minutes, say), and
    /// start it now unless the schedule says not to. Returns the command line.
    /// <para>Added after ITask was first published, so it has a default (v0.3): the watcher schedule goes to the
    /// three-argument Enable, as ScheduledTask's does, and any other schedule throws NotSupportedException. A test
    /// fake written before it keeps compiling; one that needs schedules overrides it.</para></summary>
    string Enable(string exe, IReadOnlyList<string> args, string? workingDir, TaskSchedule schedule) =>
        schedule == TaskSchedule.Watcher
            ? Enable(exe, args, workingDir)
            : throw new NotSupportedException($"{GetType().Name} doesn't implement Enable with a schedule.");

    /// <summary>Stop and remove the task. False if there wasn't one.</summary>
    bool Disable();

    /// <summary>Stop the task and wait (up to 30 seconds) for its process to exit. False if there's no task.</summary>
    bool Stop();

    /// <summary>Start the task now, as it is (to undo a Stop when what came after it failed). False if there's no task.
    /// <para>Added after ITask was first published, so it has a default (v0.3) that throws NotSupportedException:
    /// a test fake written before it keeps compiling, and says so plainly if a test reaches it.</para></summary>
    bool Start() => throw new NotSupportedException($"{GetType().Name} doesn't implement Start.");

    /// <summary>Null if there's no task; otherwise state, command, last_run, last_result and next_run, and (v0.6) description.</summary>
    IReadOnlyDictionary<string, string>? Status();

    /// <summary>Stop the task, wait for its process to exit, and start it again: how a watcher picks up a new
    /// version after an upgrade. False if there's no task.
    /// <para>Added after ITask was first published (v0.4, 17 Nov 2026), so it has a default, Stop then Start, which
    /// a test fake gets for free. ScheduledTask's own starts nothing if the old process is still running after the
    /// wait, so the new one never meets the old one's lock and exits.</para></summary>
    bool Restart() => Stop() && Start();
}

/// <summary>Starting a tool at logon through Windows Task Scheduler, by PowerShell's ScheduledTasks module (the
/// same script win-background uses; the COM API isn't available under Native AOT).
///
/// The task runs as you, only while you're logged on, so it needs no admin rights. It catches up a start
/// missed while the laptop was off or asleep. A watcher is restarted if it crashes and never stopped for
/// running too long. Run the tool's own executable directly, never through a wrapper such as a console window
/// or `powershell -File`: stopping the task then stops only the wrapper.
///
/// <para><b>Where, and whose (v0.7).</b> A bare name ("mail-triage watch") lives in <see cref="TaskFolder.Current"/>
/// (<c>\right-hand\&lt;username&gt;\</c>, or <c>RIGHT_HAND_TASK_FOLDER</c>); a name with a backslash is used as given.
/// A bare name's task registered before v0.7 sits in the root, <c>\</c>, and is still found there when it's this
/// copy's, until <see cref="Enable(string, IReadOnlyList{string}, string?, TaskSchedule)"/> moves it. Enable and
/// Disable change only a task whose exe is in this copy's folder (<see cref="OwnerDirectory"/>) or no longer exists
/// (<see cref="TaskOwnership"/>); another live copy's is refused with <see cref="TaskOwnedElsewhereException"/>.
/// With <c>RIGHT_HAND_TASKS=off</c> nothing that changes a task runs: it's logged and nothing is done.</para>
///
/// <para><b>Refusals (Dec 2026).</b> Every change Task Scheduler refuses, or that can't finish, throws
/// <see cref="TaskChangeException"/> (the owned-elsewhere case included) with the reason on one line, so a tool's
/// <c>autostart</c> catches one type and prints it with <see cref="TaskChangeException.Report"/>.</para></summary>
public sealed class ScheduledTask(string name, string description = "", IReadOnlyDictionary<string, string>? results = null) : ITask
{
    private const string NotRunYet = "267011", Running = "267009";   // SCHED_S_TASK_HAS_NOT_RUN, SCHED_S_TASK_RUNNING
    private const string OldPlaceNote = " (old place)";
    private readonly IReadOnlyDictionary<string, string> results = results ?? new Dictionary<string, string>();

    public string Name { get; } = name;
    public string Description { get; } = string.IsNullOrEmpty(description) ? name : description;

    /// <summary>The folder this copy's own exe is in: a task whose exe is here is this copy's. Default
    /// <see cref="AppContext.BaseDirectory"/>.</summary>
    public string OwnerDirectory { get; init; } = AppContext.BaseDirectory;

    /// <summary>Treat any task of this name as this copy's: only for removing a predecessor's task by its old name (a
    /// Python tool's, which runs another program), never for the tool's own task.</summary>
    public bool AnyOwner { get; init; }

    /// <summary>Where a refusal or a move is told (default: standard error, which a console shows and a background
    /// exe drops).</summary>
    public Action<string> Log { get; init; } = text => Console.Error.WriteLine(text);

    /// <summary>Runs a script (default <see cref="Shell.PowerShell"/>); tests put a fake here.</summary>
    internal Func<string, Completed> RunScript { get; init; } = script => Shell.PowerShell(script);

    /// <summary>Reads an environment variable; tests put a fake here.</summary>
    internal Func<string, string?> Variables { get; init; } = Environment.GetEnvironmentVariable;

    internal string UserName { get; init; } = Environment.UserName;

    /// <summary>Where a task was before v0.7: the root. The live test points it at a throwaway folder.</summary>
    internal string RootFolder { get; init; } = TaskFolder.Root;

    internal Func<string, bool> FileExists { get; init; } = File.Exists;

    /// <summary>This process's id, which the wait for a task's process never counts (see <see cref="AliveFilter"/>);
    /// tests put a made-up one here.</summary>
    internal int ProcessId { get; init; } = Environment.ProcessId;

    /// <summary>PowerShell: the line that tells a script which process is the tool running it.</summary>
    private string ToolPid => $"$toolPid = {ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>The folder this task is registered in: <see cref="TaskFolder.Current"/> for a bare name.</summary>
    public string Folder => Place.Folder;

    /// <summary>The task's name without its folder.</summary>
    public string Leaf => Place.Leaf;

    private (string Folder, string Leaf) Place =>
        TaskFolder.Resolve(Name, TaskFolder.For(Variables(TaskFolder.OverrideVariable), UserName));

    /// <summary>The root, when a bare name's task may still be there from before v0.7; null otherwise.</summary>
    private string? OldPlace =>
        !Name.Contains('\\') && !string.Equals(Folder, TaskFolder.Normalise(RootFolder), StringComparison.OrdinalIgnoreCase)
            ? TaskFolder.Normalise(RootFolder)
            : null;

    /// <summary>PowerShell: the task's -TaskName and -TaskPath ("-TaskName 'mail-triage watch' -TaskPath
    /// '\right-hand\alex.morgan\'"). Passing the whole path as -TaskName finds nothing, and -TaskName alone finds a
    /// task of that name in any folder.</summary>
    public string Which => WhichIn(Folder);

    private string WhichIn(string folder) => $"-TaskName {Shell.Quote(Leaf)} -TaskPath {Shell.Quote(folder)}";

    /// <summary>The PowerShell that registers the task, for tests and dry runs.</summary>
    public string EnableScript(string exe, IReadOnlyList<string> args, string? workingDir) =>
        EnableScript(exe, args, workingDir, TaskSchedule.Watcher);

    /// <summary>The PowerShell that registers the task with a given schedule (win-background's Task.enable), with
    /// no task in the root to move.</summary>
    public string EnableScript(string exe, IReadOnlyList<string> args, string? workingDir, TaskSchedule schedule) =>
        EnableScript(exe, args, workingDir, schedule, moveFromRoot: false);

    /// <summary>The PowerShell that registers the task, all or nothing:
    /// <list type="number">
    /// <item>register it in its folder <b>disabled</b>, so no trigger fires it yet (replacing this copy's task there,
    /// stopped first). If that fails, nothing has changed;</item>
    /// <item>with <paramref name="moveFromRoot"/>, stop the root's task of the same name, wait for its process to exit,
    /// and unregister it. If that fails, the new one is removed and the old one put back as it was;</item>
    /// <item>enable the new one, and start it unless the schedule says not to. If that fails, the same.</item>
    /// </list>
    /// So two enabled copies never exist together, and a failure never leaves none where there was one. Prints
    /// "moved" when a root task was taken out.</summary>
    public string EnableScript(string exe, IReadOnlyList<string> args, string? workingDir, TaskSchedule schedule, bool moveFromRoot)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        schedule.Validate();
        var line = Shell.ListToCommandLine(args);
        var folder = workingDir is null
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(workingDir);
        var triggers = new List<string>();
        if (schedule.DailyAt is { } daily)
            triggers.Add($"(New-ScheduledTaskTrigger -Daily -At {Shell.Quote(daily)})");
        if (schedule.AtLogon)
            triggers.Add("(New-ScheduledTaskTrigger -AtLogOn -User $me)");
        if (schedule.Every is { } every)
            // No -RepetitionDuration: without one the repetition is indefinite, and [TimeSpan]::MaxValue, the
            // usual workaround, is refused by Windows 10 and later.
            triggers.Add($"(New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Seconds {(long)every.TotalSeconds}))");
        if (schedule.AfterUnlock is { } unlock)
            // The ScheduledTasks module has no unlock trigger, so it's built from its CIM class (SessionUnlock = 8).
            // Waking from sleep always ends in an unlock, so this catches up runs missed while asleep, which a
            // repetition trigger may skip (the EA's prep engine, 14 Oct 2026).
            triggers.Add("(& { $t = New-CimInstance -CimClass (Get-CimClass -Namespace Root/Microsoft/Windows/TaskScheduler " +
                         "-ClassName MSFT_TaskSessionStateChangeTrigger) -ClientOnly; $t.StateChange = 8; $t.UserId = $me; " +
                         $"$t.Enabled = $true; $t.Delay = {Shell.Quote(System.Xml.XmlConvert.ToString(unlock))}; $t }})");
        var limits = schedule.KeepRunning
            ? "-ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 5)"
            : $"-ExecutionTimeLimit (New-TimeSpan -Seconds {(long)schedule.TimeLimit.TotalSeconds})";
        var root = moveFromRoot ? OldPlace : null;
        var rootWhich = root is null ? null : WhichIn(root);
        var restoreRoot = rootWhich is null ? "" : $$"""

              if ($rootXml -and -not (Get-ScheduledTask {{rootWhich}} -ErrorAction SilentlyContinue)) {
                try { Register-ScheduledTask -Xml $rootXml {{rootWhich}} | Out-Null } catch { }
              }
              if ($rootWasRunning) { try { Start-ScheduledTask {{rootWhich}} } catch { } }
            """;
        var moveRoot = rootWhich is null ? "" : $$"""

            # 2. Take the old task out of the root, once its process has gone.
            $old = Get-ScheduledTask {{rootWhich}} -ErrorAction SilentlyContinue
            if ($old) {
              try {
                $rootXml = Export-ScheduledTask {{rootWhich}}
                $rootWasRunning = $old.State -eq 'Running'
                $taskArgs = $old.Actions[0].Arguments
                Stop-ScheduledTask {{rootWhich}}
                $deadline = (Get-Date).AddSeconds(30)
                while ($taskArgs -and (Get-Date) -lt $deadline) {
                  $alive = {{AliveFilter}}
                  if (-not $alive) { break }
                  Start-Sleep -Milliseconds 500
                }
                if ($taskArgs) {
                  $alive = @({{AliveFilter}})
                  if ($alive) { throw ('its process was still running 30 seconds after it was stopped: ' + {{AliveNames}}) }
                }
                Unregister-ScheduledTask {{rootWhich}} -Confirm:$false
                'moved'
              } catch {
                $why = $_.Exception.Message
                Undo-Move
                Stop-Move ('Couldn''t take the old task out of the root folder, so it was left as it was: ' + $why)
              }
            }
            """;
        return $$"""

            # winbackground: enable
            $ErrorActionPreference = 'Stop'
            $me = "$env:USERDOMAIN\$env:USERNAME"
            {{ToolPid}}
            $action = New-ScheduledTaskAction -Execute {{Shell.Quote(exe)}} -Argument {{Shell.Quote(line)}} -WorkingDirectory {{Shell.Quote(folder)}}
            $triggers = @({{string.Join(", ", triggers)}})
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
                {{limits}} -MultipleInstances IgnoreNew -Disable
            $principal = New-ScheduledTaskPrincipal -UserId $me -LogonType Interactive -RunLevel Limited
            $registered = $false; $folderXml = $null; $folderWasRunning = $false; $rootXml = $null; $rootWasRunning = $false
            function Undo-Move {
              if ($registered) { try { Unregister-ScheduledTask {{Which}} -Confirm:$false } catch { } }
              if ($folderXml -and -not (Get-ScheduledTask {{Which}} -ErrorAction SilentlyContinue)) {
                try { Register-ScheduledTask -Xml $folderXml {{Which}} | Out-Null } catch { }
              }
              if ($folderWasRunning) { try { Start-ScheduledTask {{Which}} } catch { } }{{restoreRoot}}
            }
            # The reason alone, on one line (a throw would add PowerShell's position and wrap it at the console's width).
            function Stop-Move([string]$text) { [Console]::Error.WriteLine($text -replace '[\r\n]+', ' '); exit 1 }

            # 1. Register it in its folder, disabled (replacing this copy's task there, stopped first).
            $before = Get-ScheduledTask {{Which}} -ErrorAction SilentlyContinue
            if ($before) { $folderXml = Export-ScheduledTask {{Which}}; $folderWasRunning = $before.State -eq 'Running' }
            {{StopAndWait()}}
            try {
              Register-ScheduledTask {{Which}} -Action $action -Trigger $triggers -Settings $settings -Principal $principal `
                -Description {{Shell.Quote(schedule.Fingerprint is { } fp ? ScheduleDrift.WithFingerprint(Description, fp) : Description)}} -Force | Out-Null
              $registered = $true
            } catch {
              $why = $_.Exception.Message
              Undo-Move
              Stop-Move ('Couldn''t register the task in ' + {{Shell.Quote(Folder)}} + ', so nothing was changed: ' + $why)
            }
            {{moveRoot}}

            # 3. Enable it, and start it now unless the schedule says not to.
            try {
              Enable-ScheduledTask {{Which}} | Out-Null
              {{(schedule.StartNow ? "Start-ScheduledTask " + Which : "")}}
            } catch {
              $why = $_.Exception.Message
              Undo-Move
              Stop-Move ('Couldn''t enable the task, so it was put back as it was: ' + $why)
            }

            """;
    }

    public string Enable(string exe, IReadOnlyList<string> args, string? workingDir) =>
        Enable(exe, args, workingDir, TaskSchedule.Watcher);

    /// <summary>Register the task in its folder, moving this copy's task out of the root if it's there (see
    /// <see cref="EnableScript(string, IReadOnlyList{string}, string?, TaskSchedule, bool)"/>). Throws
    /// <see cref="TaskOwnedElsewhereException"/> if the folder's task runs another live copy's exe, and
    /// <see cref="TaskChangeException"/> (worth a retry) if Task Scheduler refuses or the root's task's process won't
    /// exit. With <c>RIGHT_HAND_TASKS=off</c> nothing is registered, and the line returned says so.</summary>
    public string Enable(string exe, IReadOnlyList<string> args, string? workingDir, TaskSchedule schedule)
    {
        var line = $"{exe} {Shell.ListToCommandLine(args)}";
        if (Refused("registered"))
            return $"not registered (tasks are off here: {TaskFolder.GuardVariable}=off): {line}";
        var (inFolder, inRoot) = Find();
        if (inFolder is not null && !MayChange(inFolder))
            throw Elsewhere(inFolder, "won't replace it");
        var move = inRoot is not null && MayChange(inRoot);
        if (inRoot is not null && !move)
            Log($"'{Leaf}' in the root folder runs {inRoot.Exe}, not this copy, so it was left alone; remove it in Task Scheduler if it's no longer wanted.");
        var done = RunScript(EnableScript(exe, args, workingDir, schedule, move));
        if (done.ExitCode != 0)
            throw new TaskChangeException($"Couldn't create the task: {Clip(done)}", retry: true);
        if (Lines(done).Contains("moved"))
            Log($"'{Leaf}' moved from the root folder to {Folder}.");
        return line;
    }

    /// <summary>PowerShell: the processes still running the task, found by its arguments ($taskArgs) ending their
    /// command lines (spaces at the end ignored), since Task Scheduler starts a task's process as <c>"exe" args</c>.
    /// <list type="bullet">
    /// <item>Never this script's own powershell.exe ($PID): Enable's script contains the arguments literally, so
    /// without that it always found itself and waited the full 30 seconds.</item>
    /// <item>Never the tool that ran the script ($toolPid, which each script sets to <see cref="ProcessId"/>), and
    /// <b>ends with</b>, not contains: <c>tool.exe --config "C:\...\c.toml" check-shares autostart on</c> contains
    /// its task's <c>--config "C:\...\c.toml" check-shares</c>, so the tool took itself for the task still running,
    /// waited the full 30 seconds and refused the move (Finish setup, 3 Dec 2026).</item>
    /// <item>Not narrowed by the program's path: a launcher (a venv's python, py.exe) can run the real process from
    /// another exe, still with the task's arguments last, and missing a live watcher brings back the race below,
    /// while a false match only costs a wait.</item>
    /// </list>
    /// Where $toolPid isn't set (a script of the caller's own), only $PID is left out.</summary>
    public const string AliveFilter =
        "Get-CimInstance Win32_Process | Where-Object { $_.ProcessId -ne $PID -and $_.ProcessId -ne $toolPid -and $_.CommandLine " +
        "-and \"$taskArgs\".Trim() -and $_.CommandLine.TrimEnd().EndsWith(\"$taskArgs\".Trim(), [StringComparison]::Ordinal) }";

    /// <summary>PowerShell: the processes in $alive by name and id ("tool-background.exe (pid 4120)"), for a message
    /// that says what's still running.</summary>
    internal const string AliveNames = "((@($alive) | ForEach-Object { '' + $_.Name + ' (pid ' + $_.ProcessId + ')' }) -join ', ')";

    /// <summary>PowerShell: stop the task, then wait (up to 30 seconds) until its process has actually gone.
    ///
    /// Stop-ScheduledTask returns before the process exits. Starting again at once lost the race on 11 Nov 2026:
    /// the new watcher found the old one still holding its single-instance lock and exited, then the old one
    /// exited too, leaving no watcher at all. The process is found by the task's own arguments.</summary>
    public string StopAndWait() => StopAndWait(Which);

    private string StopAndWait(string which) => $$"""

        {{ToolPid}}
        $existing = Get-ScheduledTask {{which}} -ErrorAction SilentlyContinue
        if ($existing) {
          $taskArgs = $existing.Actions[0].Arguments
          Stop-ScheduledTask {{which}}
          $deadline = (Get-Date).AddSeconds(30)
          while ($taskArgs -and (Get-Date) -lt $deadline) {
            $alive = {{AliveFilter}}
            if (-not $alive) { break }
            Start-Sleep -Milliseconds 500
          }
        }
        """;

    public bool Stop()
    {
        if (Refused("stopped") || Target() is not { } which)
            return false;
        var done = RunScript($"""

            # winbackground: stop
            {StopAndWait(which)}
            if ($existing) {"{"} 'stopped' {"}"}
            exit 0

            """);
        if (done.ExitCode != 0)
            throw new TaskChangeException($"Couldn't stop the task: {Clip(done)}", retry: true);
        return Lines(done).Contains("stopped");
    }

    /// <summary>Stop the task, wait (up to 30 seconds) for its process to exit, and start it again. Never with
    /// `schtasks /End` then `/Run`: the stop returns before the process exits, so the new process finds the old one
    /// still holding its lock and quits, and nothing runs (three watchers, 11 Nov 2026). If the old process is still
    /// there after the wait, nothing is started and this throws <see cref="TaskChangeException"/> naming it: the old
    /// version carries on running.</summary>
    public bool Restart()
    {
        if (Refused("restarted") || Target() is not { } which)
            return false;
        var done = RunScript($$"""

            # winbackground: restart
            {{StopAndWait(which)}}
            if ($existing) {
              if ($taskArgs) {
                $alive = @({{AliveFilter}})
                if ($alive) { 'still-running'; 'alive: ' + {{AliveNames}}; exit 0 }
              }
              Start-ScheduledTask {{which}}
              'restarted'
            }
            exit 0

            """);
        if (done.ExitCode != 0)
            throw new TaskChangeException($"Couldn't restart the task: {Clip(done)}", retry: true);
        if (Lines(done).Contains("still-running"))
        {
            var alive = Lines(done).FirstOrDefault(l => l.StartsWith("alive: ", StringComparison.Ordinal))?[7..];
            throw new TaskChangeException("The task's process was still running 30 seconds after it was stopped"
                + (string.IsNullOrWhiteSpace(alive) ? "" : $" ({alive})")
                + ", so nothing was started; it carries on as it was. If it doesn't exit, end it in Task Manager.", retry: true);
        }
        return Lines(done).Contains("restarted");
    }

    public bool Start()
    {
        if (Refused("started") || Target() is not { } which)
            return false;
        var done = RunScript($$"""

            # winbackground: start
            $existing = Get-ScheduledTask {{which}} -ErrorAction SilentlyContinue
            if ($existing) { Start-ScheduledTask {{which}}; 'started' }
            exit 0

            """);
        if (done.ExitCode != 0)
            throw new TaskChangeException($"Couldn't start the task: {Clip(done)}", retry: true);
        return Lines(done).Contains("started");
    }

    /// <summary>Stop and remove this copy's task, in its folder and (for a bare name) in the root, and the folder
    /// too once it's empty. A task of the same name that runs another live copy's exe is left, and
    /// <see cref="TaskOwnedElsewhereException"/> thrown after this copy's are removed. False if there was nothing
    /// to remove.</summary>
    public bool Disable()
    {
        if (Refused("removed"))
            return false;
        var (inFolder, inRoot) = Find();
        var remove = new List<string>();
        Found? refused = null;
        foreach (var found in new[] { inFolder, inRoot })
        {
            if (found is null)
                continue;
            if (MayChange(found))
                remove.Add(found.Folder);
            else
                refused ??= found;
        }
        var removed = false;
        if (remove.Count > 0)
        {
            var done = RunScript(DisableScript(remove));
            if (done.ExitCode != 0)
                throw new TaskChangeException($"Couldn't remove the task: {Clip(done)}", retry: true);
            removed = Lines(done).Contains("removed");
        }
        if (refused is not null)
            throw Elsewhere(refused, removed ? "removed this copy's, and left that one" : "left it");
        return removed;
    }

    /// <summary>The PowerShell that removes the task from each of these folders, then the task's own folder if it's
    /// a bare name's and is left empty (any failure there ignored).</summary>
    internal string DisableScript(IReadOnlyList<string> folders)
    {
        var parts = new List<string> { "\n# winbackground: disable" };
        foreach (var folder in folders)
        {
            var which = WhichIn(folder);
            parts.Add(StopAndWait(which));
            parts.Add($"if ($existing) {{ Unregister-ScheduledTask {which} -Confirm:$false -ErrorAction Stop; 'removed' }}");
        }
        if (OldPlace is not null)
        {
            var path = Folder.TrimEnd('\\');
            var cut = path.LastIndexOf('\\');
            var parent = cut <= 0 ? "\\" : path[..cut];
            parts.Add($$"""
                try {
                  $service = New-Object -ComObject Schedule.Service
                  $service.Connect()
                  $mine = $service.GetFolder({{Shell.Quote(path)}})
                  if ($mine.GetTasks(1).Count -eq 0 -and $mine.GetFolders(0).Count -eq 0) {
                    $service.GetFolder({{Shell.Quote(parent)}}).DeleteFolder({{Shell.Quote(path[(cut + 1)..])}}, 0)
                    'folder-removed'
                  }
                } catch { }
                """);
        }
        parts.Add("exit 0\n");
        return string.Join("\n", parts);
    }

    /// <summary>The task in its folder; if there's none, this copy's in the root (registered before v0.7), with
    /// <c>folder</c> saying which ("\right-hand\alex.morgan\", or "\ (old place)"). Null if there's neither.</summary>
    public IReadOnlyDictionary<string, string>? Status()
    {
        var (inFolder, inRoot) = Find();
        if (inFolder is not null)
            return inFolder.Status(Interpret, "");
        if (inRoot is not null && Mine(inRoot))
            return inRoot.Status(Interpret, OldPlaceNote);
        return null;
    }

    public IReadOnlyDictionary<string, string>? ParseStatus(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var info = new Dictionary<string, string>();
        foreach (var line in text.Trim().Split('\n'))
        {
            var cut = line.IndexOf('=');
            if (cut >= 0)
                info[line[..cut]] = line[(cut + 1)..].TrimEnd('\r');
        }
        return Interpret(info);
    }

    private Dictionary<string, string> Interpret(Dictionary<string, string> info)
    {
        info.TryGetValue("last_result", out var result);
        if (result == NotRunYet)
        {
            info["last_run"] = "never";
            info["last_result"] = "-";
        }
        else if (result == Running)
            info["last_result"] = "running";
        else if (result is not null && results.TryGetValue(result, out var meaning))
            info["last_result"] = $"{result} ({meaning})";
        return info;
    }

    /// <summary>The PowerShell that reads the task in its folder and, for a bare name, in the root: one
    /// "folder.key=value" or "root.key=value" line per value. Reads only.</summary>
    internal string QueryScript()
    {
        var parts = new List<string> { "\n# winbackground: query" };
        foreach (var (key, folder) in Places())
        {
            var which = WhichIn(folder);
            parts.Add($$"""
                $task = Get-ScheduledTask {{which}} -ErrorAction SilentlyContinue
                if ($task) {
                  $info = Get-ScheduledTaskInfo {{which}}
                  "{{key}}.state=$($task.State)"
                  "{{key}}.execute=$($task.Actions[0].Execute)"
                  "{{key}}.arguments=$($task.Actions[0].Arguments)"
                  "{{key}}.last_run=$($info.LastRunTime)"
                  "{{key}}.last_result=$($info.LastTaskResult)"
                  "{{key}}.next_run=$($info.NextRunTime)"
                  "{{key}}.description=$(($task.Description -replace '[\r\n]+', ' '))"
                }
                """);
        }
        parts.Add("exit 0\n");
        return string.Join("\n", parts);
    }

    private IEnumerable<(string Key, string Folder)> Places()
    {
        yield return ("folder", Folder);
        if (OldPlace is { } root)
            yield return ("root", root);
    }

    /// <summary>A task found by <see cref="QueryScript"/>.</summary>
    private sealed record Found(string Folder, Dictionary<string, string> Values)
    {
        public string Exe => Values.GetValueOrDefault("execute", "");

        public IReadOnlyDictionary<string, string> Status(Func<Dictionary<string, string>, Dictionary<string, string>> interpret, string note)
        {
            var info = new Dictionary<string, string>
            {
                ["state"] = Values.GetValueOrDefault("state", ""),
                ["command"] = $"{Exe} {Values.GetValueOrDefault("arguments", "")}",
                ["last_run"] = Values.GetValueOrDefault("last_run", ""),
                ["last_result"] = Values.GetValueOrDefault("last_result", ""),
                ["next_run"] = Values.GetValueOrDefault("next_run", ""),
                ["description"] = Values.GetValueOrDefault("description", ""),
                ["folder"] = Folder + note,
            };
            return interpret(info);
        }
    }

    private (Found? InFolder, Found? InRoot) Find()
    {
        var done = RunScript(QueryScript());
        if (done.ExitCode != 0)
            throw new TaskChangeException($"Couldn't read the task: {Clip(done)}", retry: true);
        var values = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var raw in done.StandardOutput.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var dot = line.IndexOf('.');
            var eq = line.IndexOf('=');
            if (dot <= 0 || eq < dot)
                continue;
            var key = line[..dot];
            if (key is not ("folder" or "root"))
                continue;
            if (!values.TryGetValue(key, out var bag))
                values[key] = bag = new Dictionary<string, string>(StringComparer.Ordinal);
            bag[line[(dot + 1)..eq]] = line[(eq + 1)..];
        }
        return (values.TryGetValue("folder", out var f) ? new Found(Folder, f) : null,
                values.TryGetValue("root", out var r) && OldPlace is { } root ? new Found(root, r) : null);
    }

    private TaskOwner OwnerOf(Found found) => TaskOwnership.Of(found.Exe, OwnerDirectory, FileExists);

    private bool Mine(Found found) => AnyOwner || OwnerOf(found) == TaskOwner.ThisCopy;

    private bool MayChange(Found found) => AnyOwner || OwnerOf(found) != TaskOwner.Another;

    /// <summary>Which task Stop, Start and Restart act on: the folder's, else this copy's in the root, else none.</summary>
    private string? Target()
    {
        var (inFolder, inRoot) = Find();
        if (inFolder is not null)
            return WhichIn(inFolder.Folder);
        return inRoot is not null && Mine(inRoot) ? WhichIn(inRoot.Folder) : null;
    }

    private TaskOwnedElsewhereException Elsewhere(Found found, string what) => new(Leaf, found.Folder, found.Exe,
        $"The task '{Leaf}' in {found.Folder} runs {found.Exe}, not this copy ({OwnerDirectory.TrimEnd('\\')}), so this copy {what}. " +
        "Remove it in Task Scheduler if it's no longer wanted.", found.Values.GetValueOrDefault("arguments", ""));

    /// <summary>True (and logged) when RIGHT_HAND_TASKS=off: nothing that changes a task runs.</summary>
    private bool Refused(string what)
    {
        if (!TaskFolder.ChangesOff(Variables))
            return false;
        Log($"Tasks are off here ({TaskFolder.GuardVariable}=off), so '{Leaf}' was not {what}.");
        return true;
    }

    private static HashSet<string> Lines(Completed done) =>
        done.StandardOutput.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet(StringComparer.Ordinal);

    /// <summary>Why a script failed, on one line: its standard error (else its output) up to PowerShell's "At line:1
    /// char:5" and the lines that follow it, which say where in the script rather than why, then at most 400
    /// characters. A <see cref="TaskChangeException"/>'s message is printed as it is.</summary>
    private static string Clip(Completed done)
    {
        var raw = string.IsNullOrWhiteSpace(done.StandardError) ? done.StandardOutput : done.StandardError;
        var kept = new List<string>();
        foreach (var line in raw.Split('\n').Select(l => l.Trim()))
        {
            if (kept.Count > 0 && line.StartsWith("At ", StringComparison.Ordinal) && line.Contains(" char:", StringComparison.Ordinal))
                break;
            if (line.Length > 0)
                kept.Add(line);
        }
        var text = string.Join(' ', kept);
        return text.Length > 400 ? text[..400] : text;
    }
}

/// <summary>When a task runs, and for how long (win-background's Task.enable keywords).</summary>
public sealed record TaskSchedule
{
    /// <summary>A watcher: at every logon, kept running, restarted up to 3 times if it exits with an error.</summary>
    public static TaskSchedule Watcher { get; } = new();

    public bool AtLogon { get; init; } = true;

    /// <summary>"HH:mm": also run daily at this time.</summary>
    public string? DailyAt { get; init; }

    /// <summary>Run repeatedly at this interval, indefinitely, from now. Only for a job (KeepRunning false), and at
    /// least a minute apart. A run still going when the next is due is left to finish, and the next is skipped.</summary>
    public TimeSpan? Every { get; init; }

    /// <summary>Also run this long after each unlock of your session (zero for at once): catches up after sleep, as
    /// waking always ends in an unlock. Added v0.5 (18 Nov 2026).</summary>
    public TimeSpan? AfterUnlock { get; init; }

    /// <summary>A watcher (true), or a job stopped after TimeLimit (false).</summary>
    public bool KeepRunning { get; init; } = true;

    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromMinutes(30);

    public bool StartNow { get; init; } = true;

    /// <summary>The schedule's fingerprint (<see cref="ScheduleSettings.Fingerprint"/>), recorded in the task's description
    /// so <see cref="ScheduleDrift"/> can tell when the settings change. Null records nothing (as before v0.6).</summary>
    public string? Fingerprint { get; init; }

    internal void Validate()
    {
        if (!AtLogon && DailyAt is null && Every is null && AfterUnlock is null)
            throw new ArgumentException("A task needs a trigger: at logon, daily, every, after unlock, or a mix.");
        if (AfterUnlock is { } unlock && unlock < TimeSpan.Zero)
            throw new ArgumentException("AfterUnlock can't be negative.");
        if (Every is { } every && (KeepRunning || every < TimeSpan.FromMinutes(1)))
            throw new ArgumentException("Every is for a job (KeepRunning false), at least a minute apart.");
    }
}
