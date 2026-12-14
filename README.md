# background-tools-lib

Shared .NET libraries for a set of small personal background tools on Windows: watchers, sync jobs and helpers that run under Task Scheduler with nobody watching. The tools are being ported from Python to .NET 11 with Native AOT, and these are the pieces they have in common.

**This is a personal project. It is not an official Zen Internet product**, and it isn't supported by Zen.

## What's in it

| Project | What it does | Platforms |
|---|---|---|
| `src/WinBackground` | Running quietly in the background on Windows: power requests (keeping the machine awake), Task Scheduler tasks, single-instance locks between processes, a log that never throws, toast notifications (each one recorded), child processes without a console window flashing up, and failures just after a wake retried quietly (`Settling`, `Settle`) | Windows only (`net11.0-windows`) |
| `src/WinBackground.Portable` | The parts of WinBackground with nothing Windows-only in them, in the same namespace, so a cross-platform library can use them: the failure markers (`ISignInFailure`, `ITransientFailure`, `IThrottledFailure`, `IDeliveryUnknown`), `Transient` (which failures pass by themselves), `AtomicFile` (a replace that retries and names the file), `FailureText`, and the pause gate (`Pause`, `PauseGate`, `PauseState`, `Actor`: whether a tool may write now). WinBackground references it, so a tool gets it with no change | Any (`net11.0`) |
| `src/M365Graph` | A small Microsoft Graph client: one sign-in per process, a token cache shared with the Python tools, requests with a timeout and retries, paging, and IPv4 first; files uploaded to OneDrive, an Office file made a PDF there, and Safe Links unwrapped | Any (`net11.0`) |
| `src/ClaudeHeadless` | Running Claude Code headless (`claude -p`) from background tools, and surviving the usage limit: one job queue per seat, shared with the Python claude-headless. Also `claude-headless.exe` and its windowless twin | Windows only (`net11.0-windows`) |
| `src/PyCompat` | The bits of Python's behaviour a port has to reproduce exactly, so its files and output match the Python tool's byte for byte: `str` methods, `json.dumps`, `pathlib`, `datetime`, `re`, `html` and `difflib` | Any (`net11.0`) |
| `src/EdgeDevTools` | The installed Microsoft Edge driven over the DevTools protocol through a pipe, with no Playwright or Node: launch on a profile, pages, script, clicks, request headers, a clean close, and Edge ending with the process that started it. Also the Edge profile's lock key (the same as the Python tools') and Microsoft sign-in page recognition | Windows only (`net11.0-windows`) |
| `src/PeopleFirstClient` | People First (MHR's HR system) read as you through its web app's own single sign-on: a hidden Edge takes the token, then HttpClient reads the API. GETs, and one POST that's never resent. A port of `people-first-client` | Windows only (`net11.0-windows`) |
| `src/ReviewQueue` | A review queue a session reads: one JSON file where background tools leave items for a person (or an assistant's next session) to look at and clear, written under a lock between processes and replaced atomically, in a format a Python program can share byte for byte | Windows only (`net11.0-windows`) |
| `src/ActivityJournal` | A shared journal of what background tools did: one JSON line per action (when, tool, what, subject, rule, why, the item's id, an undo command, sensitivity) appended to one file under a lock between processes, pruned after 90 days, and read back by time and tool, for a "while you were away" view | Windows only (`net11.0-windows`) |
| `src/RepoCommit` | Committing exactly the files a tool wrote into a git repository, and nothing else, then pushing: git run as a child process, every pathspec literal, renames, another git's `index.lock` waited for, a push failure reported rather than thrown, and no commit into a repository a sync client has rolled back (`SyncRollback`, which a pre-commit hook can run too). Also a tool's `[git]` settings | Any (`net11.0`) |
| `src/CalendarDays` | What a calendar says about a day: leave (your own entries by subject or category, with a minimum of hours; half days and which half), bank holidays, the shared `[leave]` settings, your reports' leave titles, a day away working (a conference by name, or an event shown as working elsewhere), a weekend. The day rules the calendar tools share, so they agree on what counts. Pure: the tool reads the events | Any (`net11.0`) |
| `src/MeetingRooms` | Meeting rooms: a `[[rooms]]` list in settings, the order rooms are tried in (preferences, floors, the smallest that seats everyone), whether a room is free, whether a room's own schedule shows a given meeting, and rooms' schedules read through free/busy (Graph's getSchedule) | Any (`net11.0`) |
| `src/Decks` | PowerPoint decks read from their Open XML (no Office, no Open XML SDK) and written as markdown slide by slide: text in reading order, tables, chart data, SmartArt text, notes; optionally the pictures placed on slides pulled out (PNG, JPEG, GIF) and linked where they sit | Any (`net11.0`) |
| `src/Frontmatter` | A markdown file's frontmatter, kept to the flat subset of YAML the tools' line readers understand: a value written so it reads back (quoted only when needed, single quotes, one line), a header checked line by line with the fix for each problem, a broken header repaired, and values read back. No YAML library | Any (`net11.0`) |
| `src/Tiers` | An instruction file in tiers beside the owner's own: `X.kit.md` (a kit's base), any `X.<word>.md` (an organisation's layer), then `X.md` (the owner's additions), found in that order, read, and composed under fixed headings that say the owner's rules win; one tier comes back exactly as read | Any (`net11.0`) |
| `src/Outbound` | The outbound guard: one check on the exact text and files about to leave (need-to-know terms, personnel markers, secrets, drafts, personal data; the `kit` profile for notes to a kit's maintainer), failing closed, naming what it found by alias or rule, never the term; overrides per send, by hand. Also the need-to-know definitions block for prompts (`PromptBlock`) and terms redacted to aliases in anything printed (`Redact`) | Any (`net11.0`) |
| `src/WriteDoor` | The one call a writing tool makes at its write door: the pause gate, then the outbound guard; a hold is exit 2 with nothing sent, an unattended hold a review item, an override a journal line. `PauseFile` (in `WinBackground`) writes the pause file under its lock | Windows only (`net11.0-windows`) |

Windows-only code lives in the Windows-only projects (`WinBackground`, `ClaudeHeadless`, `ReviewQueue`, `ActivityJournal` and `WriteDoor` (for their locks), and `EdgeDevTools` and `PeopleFirstClient`, which drive Edge on Windows), so `M365Graph`, `WinBackground.Portable`, `PyCompat`, `RepoCommit`, `CalendarDays`, `MeetingRooms`, `Decks`, `Frontmatter`, `Tiers` and `Outbound` can later build for other platforms, and any of them could become a NuGet package.

All the libraries are AOT- and trim-checked (`IsAotCompatible`), build with warnings as errors, and publish under Native AOT with no warnings.

### WinBackground

Copied from the `dotnet` branch of [ai-keep-awake](https://github.com/gareth-jones-zen/ai-keep-awake), where it was first written as the port of the Python `win-background` package. Same namespace, same behaviour, apart from `NamedLock` (below).

#### Locks between processes

```csharp
using WinBackground;

using var watcher = Locks.SingleInstance("my-tool-watch");   // null: another one is running
if (watcher is null)
    return;

using var run = new NamedLock("my-tool-run-" + Locks.Key(configPath));
if (!await run.AcquireAsync(timeoutSeconds: 600, cancellationToken))
    throw new TimeoutException("Another run didn't finish within 10 minutes.");
await DoTheRunAsync();   // any number of awaits: release works from whichever thread finishes
run.Release();
```

A `NamedLock` is a mutex named `Local\{name}`, the same object the Python `win-background` locks create, so .NET and Python tools exclude each other by name. Windows releases a mutex when the process holding it ends (it's "abandoned"), so a crash never leaves a lock stuck.

**To restart a watcher, use its task's `Restart` (a tool's `autostart restart`), never `schtasks /End` then `/Run`.** `/End` returns before the process has exited, so the new watcher finds the old one still holding its single-instance lock and quits, and nothing runs. `Restart` stops the task, waits for the process to exit, then starts it, and starts nothing if the old one outlives the wait.

**Each held lock has a small thread of its own** (fixed 12 Nov 2026). A Win32 mutex belongs to the thread that took it, and `ReleaseMutex` fails on any other thread. The first version took and released the mutex on the caller's thread, so in async code (acquire, `await`, release) the release ran on another thread, failed without a word, and left the lock held until the process exited whenever another process had the mutex open, such as one waiting for it. Now the lock's own thread takes the mutex, waits, and releases it when asked, so:

- `Acquire`, `AcquireAsync`, `Release` and `Dispose` work from any thread, either side of an `await`;
- `Acquire(timeoutSeconds)` waits up to that long; 0 tries once, and a negative timeout waits indefinitely. `AcquireAsync` waits without blocking a thread and can be cancelled;
- releasing twice, or disposing after a release, is safe; a release that Windows refuses throws `InvalidOperationException` rather than passing silently;
- `Dispose` without `Release` releases it, and stops an acquire in progress (which throws `ObjectDisposedException`);
- `WasAbandoned` says the last holder ended without releasing it. The lock is still yours;
- the thread is a background thread, so a lock that's never released (a watcher's single-instance lock) never keeps the process alive, and is freed as abandoned when the process ends.

**Differences from the first version, and from Python:**

- **Not re-entrant.** Two `NamedLock`s with the same name exclude each other inside one process, even on one thread. A bare mutex let the same thread take it twice.
- **Acquiring twice with one object** throws `InvalidOperationException`, and a disposed object can't be acquired again (`ObjectDisposedException`). The first version overwrote its handle.
- **A mutex made by a process this one can't open** (an elevated one) counts as held by someone else: `Acquire` returns false, as in Python. Any other failure to open it throws.

`Locks.Held(name)` says whether any process (this one included) has the lock, **without ever taking it**, for a `status` command to see whether the watcher is running. A probe that took the lock, even for a moment, could make a watcher starting at that moment think another was running and exit. It also says true while a `NamedLock` is waiting for it, as the waiter has the mutex open.

#### Fixes from ai-keep-awake's review (12 Nov 2026)

Brought over once ai-keep-awake had them, so the two copies are one again:

- **System programs by their full path.** `Shell.PowerShell` runs `Shell.PowerShellExe` (Windows PowerShell 5.1 in System32) and the powercfg fallback runs `Power.PowercfgExe`. Windows looks in the program's own folder and the current folder before System32, and an exe is often run from wherever it was unzipped, so a stray `powershell.exe` there would run instead. `Shell.SystemProgram(...)` gives any other System32 program.
- **`Shell.Quote` doubles the curly single quotes (U+2018 to U+201B) as well as `'`.** PowerShell ends a single-quoted string at any of them, so a path such as `C:\Users\O’Brien` ended the string early: a syntax error at best, a way to inject script at worst.
- **Stopping a task no longer waits for its own PowerShell.** The script that registers a task contains the task's arguments, so the wait for the old process found the script itself and always ran the full 30 seconds. `ScheduledTask.AliveFilter` leaves out `$PID`.
- **`ITask.Start()`** starts the task as it is, to undo a `Stop` when what came after it failed. False if there's no task.

#### Added for the tools' ports (13 Nov 2026)

What teams-channel-notes', mail-triage's and onenote-sync's ports had each written for themselves:

```csharp
// subprocess.run(args, input=payload, cwd=folder, capture_output=True, text=True, encoding="utf-8", errors="replace")
var done = Shell.Run(hook[0], hook[1..], TimeSpan.FromSeconds(60), stdin: payload, workingDirectory: folder, utf8: true);

Console.SetOut(ConsoleText.Out);          // Unicode to a console, UTF-8 when redirected, as Python's
using var run = Locks.Exclusive(name, 600, "triage run");   // win_background's exclusive()
```

- **`Shell.Run`'s optional `stdin`, `workingDirectory` and `utf8`.** stdin is written in text mode (each LF as CRLF) and then closed, and a program that exits without reading it is no error. With `utf8`, stdin, stdout and stderr are UTF-8 with no byte order mark, bad bytes are read as U+FFFD, and the output has universal newlines. **Without them, nothing changes:** stdin is closed at once, output is in the console's code page, and only CRLF becomes LF.
- **A timeout throws `ShellTimeoutException`** (a `TimeoutException`, so existing catches still work), after killing the program and everything it started. Its message is the library's own; `PythonMessage` is Python's `TimeoutExpired` text (`Command '[...]' timed out after 60 seconds`), for a log that has to match. `Shell.WinErrorText(Win32Exception)` gives an `OSError`'s (`[WinError 2] The system cannot find the file specified`).
- **`ConsoleText.Out` and `.Error`**: `WriteConsoleW` to a console, so an emoji shows rather than `?`, and UTF-8 with no byte order mark when redirected. .NET's own `Console.Out` uses the console's code page for both.
- **`Locks.Exclusive(name, timeoutSeconds, what)`** returns the `NamedLock` held, or throws `TimeoutException` with Python's words: "Another {what} didn't finish within {minutes} minutes." (minutes rounded half to even, as `{:.0f}` does). `Locks.SingleInstance` is `single_instance()`.
- **`Logger` writes a newline inside a message as CRLF,** as Python's text mode did: a multi-line message (a diff, a hook's output) has each LF written as CRLF in the file, and as the echo writer's own `NewLine`. **Before 13 Nov 2026 an LF inside a message was written as it was.** A caller that converted LF to CRLF itself (onenote-sync's port) must stop, or it gets CR CR LF.
- **`Locks.Key` lower-cases as Python's `str.lower()` (v0.3),** through `PyStr.Lower` (WinBackground now references PyCompat), so a .NET and a Python tool always name the same lock. Before v0.3 it used .NET's invariant lower case, which differs only for U+0130 (capital I with dot) and a capital sigma ending a word: a key for a path with either of those changed with v0.3, and every other key is the same as before. Checked against `win_background.locks.key()` (`tests/WinBackground.Tests/V03Tests.cs`). One difference left: Python can't encode a lone surrogate and raises, where .NET hashes U+FFFD.

#### [schedule]: the shared scheduling settings (v0.6, 22 Nov 2026)

Every tool describes its task with one `[schedule]` table, the same keys everywhere, and `ScheduleSettings` builds the task from it:

```toml
[schedule]
every_minutes = 15            # a job: how often the task runs it; a watcher: how often it polls (0 = not repeated)
daily_at = "07:30"            # a job: daily at this time instead (not with every_minutes; every_minutes = 0 + daily_at is allowed)
hours = "08:00-19:00"         # active window; a run outside it does nothing ("00:00-24:00" all day; may wrap past midnight)
days = "Mon-Fri"              # active days: "Mon-Fri", "Mon,Wed,Fri" or ["Mon", "Wed"] (default every day)
at_logon = true               # also at logon (default true; a watcher always starts at logon)
after_unlock_minutes = 0      # a job: also this many minutes after each unlock (0, the default, is no unlock trigger)
end_date = "2027-01-01"       # from this date a run does nothing
```

- **The tool passes its own defaults** (`ScheduleSettings.Parse(table, defaults, TaskKind.Job | Watcher, where)`), so a tool without the table behaves as before. The table is strict: an unknown key, a bad value, both `every_minutes` and `daily_at`, or a job with no trigger is a `FormatException` naming the file. A watcher can't take `daily_at`, `after_unlock_minutes` or `at_logon = false`.
- **Registering:** `task.Enable(exe, args, dir, settings.ToTaskSchedule(kind, timeLimit, startNow))`.
- **Each run gates itself:** `settings.IsActive(now, out why)` checks `hours`, `days` and `end_date`, so changing those needs no re-registration.
- **Drift.** The trigger keys (a job's `every_minutes`, `daily_at`, `at_logon`, `after_unlock_minutes`) are fixed when the task is registered, so `ToTaskSchedule` records `settings.Fingerprint(kind)` in the task's description as `(schedule: v1 job every=15 daily=- logon=yes unlock=0)`. `ITask.Status()` now returns `description`, and `ScheduleDrift.Check(task, settings, kind)` (or `Check(status, fingerprint)`, for the watchdog) says `Matches`, `Changed`, `Unknown` (registered before fingerprints) or `NotRegistered`; `ScheduleDrift.Advice(state, tool)` is the line for `autostart status`: "settings changed since this task was registered: run `tool autostart on`".

#### Quieter notifications: settling after a wake, transient failures, named file errors, a record (Dec 2026)

Most false alarms in a week of notifications came from runs that started as the laptop woke, before the network, Edge and Microsoft's single sign-on were ready; every next run worked. These pieces let a tool retry those quietly and notify only a failure that lasts. How a tool adopts them, with the exact calls: [Adopting quieter notifications](#adopting-quieter-notifications-dec-2026).

- **`Settling`**: when the machine last woke, or this session logged on, and whether that was less than the window ago. `Settling.Default` reads the System event log (the newest Kernel-Power 507 or 107, or Power-Troubleshooter 1, through `EvtQuery`/`EvtNext`/`EvtRender`, newest first, one event) and the session's logon time (`WTSQuerySessionInformation`, `WTSSessionInfoEx`): P/Invoke only, no admin rights, UTC throughout, kept 30 seconds. `Since()` is the later of the two (`Last()` says which); `Within(window)` and `Ends(window)` answer for the window, which defaults to `Settling.Window`, set from the tool's top-level `settle_minutes` (`Settling.Configure(settings)`; a whole number 0 to 60, **default 5**, 0 turns it off). **If the event log can't be read**, `Since()` is null, so a tool behaves exactly as it did before, and the log says so once. An unlock isn't a separate signal: a wake is logged before the unlock, and a lock without standby doesn't drop the network. Tests give their own `IWakeSource` (no event log needed).
- **`Transient.Is(error)`** (and `Transient.Kind`): the failures that pass by themselves, looking through inner exceptions. **Network**: `HttpRequestException` with `NameResolutionError` or `ConnectionError`, `SocketException`, Edge's `net::ERR_INTERNET_DISCONNECTED`, `ERR_NAME_NOT_RESOLVED`, `ERR_NETWORK_CHANGED` and `ERR_NETWORK_IO_SUSPENDED`. **Not ready**: anything marked `ITransientFailure` (EdgeDevTools' `EdgeLaunchException`). **File lock**: an `IOException` sharing or lock violation, `UnauthorizedAccessException`. **Sign-in**: anything marked `ISignInFailure` (M365Graph's and PeopleFirstClient's `SignInNeededException`; a tool's own can carry it). **Throttled** (3 Dec 2026): anything marked `IThrottledFailure` whose `Throttled` is true: M365Graph's `GraphRequestException` for a 429, or a 503 that came with a `Retry-After` (Graph throttles with both; a 503 without one is an outage and isn't held). Every tool runs at once on a wake, so Graph throttling then is expected: calendar-bank-holidays got 429 `ApplicationThrottled` a few seconds after a wake, Graph's own three tries gave up after about 15 seconds, and the run failed where its next one worked. **Like the network, a throttle is held only inside the settle window**: outside it, one that outlasts Graph's tries fails the run as before. **Never**: anything marked `IDeliveryUnknown` anywhere inside (`GraphDeliveryUnknownException`, `PeopleFirstDeliveryUnknownException`: a write that may have happened is never sent again), a cancellation, a refusal from Graph, a settings error, a safety stop, a bug.
- **`Settle.RunAsync(run, log)`** (and `Run` for synchronous work): a transient failure inside the window is logged as held ("settle: held, not notified: sync failed 40 s after waking (sign-in: ...); trying again at 08:44:55, notified only if still failing after 08:49:00") and tried again **after 15 seconds, then every 30 seconds**, until it works ("settle: sync worked on try 3, 1 min 25 s after waking") or the window has passed. **The first try that fails after the window is the last**: its exception is thrown unchanged (same type, same stack), so the tool notifies exactly as it did, and **`Settle.Note(error)`** gives the words to add to the notification: " (also failing since 08:44, just after waking)" ("" for any failure that wasn't held). Anything not transient, or outside the window, is thrown at once. Nothing is stored, so it works for a daily job. The worst case for a real failure is about five minutes after a wake; at once at any other time. `SettleOptions` (all optional): `What` for the log, `Window`, `FirstRetry`, `RetryEvery`, `Classify`, and `Settling` and `Delay` for tests.
- **A run that sleeps partway through its retries isn't failed for it (4 Dec 2026).** On 3 Dec a run started in a
  battery-budget blip out of Modern Standby at 18:05, failed, slept 85 minutes in its 15-second wait, and on waking got
  "no such host": it was logged "run failed" and counted towards the third-failure notification, where two other tools
  held the same failure and worked a minute later. Two causes, both fixed:
  - **`Settle` settles again from a wake during the retries.** A failure after the window has passed, when the machine
    has woken since the window began (a newer wake in the System log, or, when the log has none, a wait that ran on
    more than `SettleOptions.Overslept` (2 minutes) past what was asked), starts a new window from that wake:
    "settle: the machine slept during the retries and woke at 19:30:41; settling run again from then". A failure
    still there five minutes after it is thrown as before, with its note.
  - **`SettleOptions.ForRun(taskLimit, what, elapsed, settling, delay)`**: the time-limit guard the scheduled tools
    each had as `Cli.RunSettle` (hold nothing once the run has gone on for the limit less `LastTryReserve`, 2 minutes,
    less the next wait, so the last try and its notification finish before Task Scheduler stops the run), measured in
    **time awake** (`AwakeClock`), as Task Scheduler's limit is; a `Stopwatch` counted the 85 minutes asleep, so the
    guard took the run for one about to be stopped and stopped holding. **A tool adopts it by making its `RunSettle`
    return `SettleOptions.ForRun(taskLimit, "run", elapsed, settling, delay)`** (its tests' `elapsed` still passes
    through); calendar-out-of-office, calendar-work-location, calendar-bank-holidays and claude-usage have the old guard.
  - **`AwakeClock`** (`StartNew()`, `Elapsed`, `Asleep`, `Sleeps`): a timer samples a monotonic clock every second and
    counts each step, but at most 15 seconds of one (`MaxStep`); a longer step is time asleep (standby, sleep or
    hibernate). It doesn't depend on which of Windows' clocks count which kind of sleep; off by at most 15 s a sleep,
    counted as awake, the safe side for a time limit.
  - **`AwakeClock.AsleepNote()` (7 Dec 2026), for a tool's done line.** A done line timed with a `Stopwatch` (or a
    wall-clock difference) counts time asleep: on 6 Dec 2026 a mail-triage run frozen by a weekend's sleep logged
    "took 127908.8s". Time it from `Elapsed` and put `AsleepNote()` on the end: `""` when the clock saw no sleep, so
    the line is exactly as before, else `", plus 35 h 31 min asleep"` (`", plus 31 min asleep"` under an hour,
    `", plus 40 s asleep"` under a minute): "took 12.4s, 15 Graph calls, plus 35 h 31 min asleep". The number keeps
    its place and format, so whatever reads the logs still works, and a line with "asleep" in it is the one to leave
    out of timings (it's approximate by up to 15 s a sleep). `AwakeClock.AsleepNote(TimeSpan)` is the same note for a
    time a tool's tests inject.
- **`Settle.Hold(error, log)`**, for a watcher that keeps its own loop: true (and one "held" line) when the failure is transient and inside the window, so it isn't notified or counted and the next pass decides.
- **`AtomicFile.Replace(temp, path, what)`** and **`AtomicFile.Write(path, bytes, what)`**: the replace retried on a sharing lock or access denied (10 tries, about 5.5 seconds), then the same exception type with "Couldn't replace C:\Users\you\AppData\Local\my-tools\state.json (my-tool's record of kept mail): access denied; another program (antivirus, OneDrive, another tool) had it open", the original inside. .NET's own "Access to the path is denied." names no file. ClaudeHeadless' job queue, ReviewQueue's queue, ActivityJournal's pruning and M365Graph's token cache use it.
- **`FailureText.Line(error)`** for a "run failed" log line: the type and message, and for an access-denied or sharing error that names no file, where it came from: "(in MyTool.StateFiles.Save)", the first method outside System and Microsoft in the stack trace (Native AOT keeps method names unless a tool turns `StackTraceSupport` off).
- **Every notification is recorded.** `Toast.Notify` first appends one JSON line (when, the exe's name, the title) to `%LOCALAPPDATA%\WinBackground\notifications.jsonl` (`NotificationRecord.DefaultPath`), under a short lock between processes, dropping lines older than 90 days about once a day; it never throws. Nothing reads it automatically; `NotificationRecord.Read(path, since)` counts them for a review. No tool needs a change for this.

#### ITask's later members have defaults (v0.3)

`Enable(..., TaskSchedule)` and `Start()` were added to `ITask` after the ports had written test fakes, and every fake broke. They now have default implementations: the scheduled `Enable` with `TaskSchedule.Watcher` calls the three-argument `Enable` (as `ScheduledTask` does), any other schedule throws `NotSupportedException`, and `Start()` throws `NotSupportedException`. A fake that needs them overrides them.

#### Tasks in a folder per user, and only this copy's (v0.7, 2 Dec 2026)

Task names are machine-wide, and until v0.7 every task was a fixed name in Task Scheduler's root folder that any copy's `autostart off` removed and any copy's `autostart on` replaced, whatever exe it ran: a test copy, a dev build or an elevated session could delete or hijack the installed tool's task.

- **The folder.** A bare name (`"mail-triage watch"`) now lives in `TaskFolder.Current`: `\right-hand\<username>\`, or `RIGHT_HAND_TASK_FOLDER` if set (a test run, a second install). A name with a backslash is used as given (`\Claude EA\Transcript watcher`; `\old name` for the root). `ScheduledTask.Which` always carries `-TaskPath`.
- **Ownership.** `Enable` and `Disable` change only a task whose exe is in this copy's folder (`OwnerDirectory`, default `AppContext.BaseDirectory`, so `tool.exe` and `tool-background.exe` both count) or whose exe no longer exists (`TaskOwnership.Of`: quotes stripped, variables expanded, folders compared whole, any case). Another live copy's is refused with `TaskOwnedElsewhereException` (a `TaskChangeException`, below) naming its exe and the task's arguments. A task whose exe can't be told (none, or a bare name found through `PATH`) is treated as another's. `AnyOwner = true` is only for removing a predecessor's task by its old name (a Python tool's).
- **The move.** A task registered before v0.7 stays in the root and keeps working: `Status`, `Stop`, `Start` and `Restart` use the folder's task, else this copy's in the root, and `Status` adds `folder` (`\right-hand\alex.morgan\` or `\ (old place)`). The next `autostart on` moves it, all or nothing: register the new task in the folder **disabled**, stop the root's and wait for its process, unregister it, then enable the new one and start it. A failure at any step puts back what was there (the old task from its exported XML, restarted if it was running), so there are never two enabled copies, nor none where there was one. A root task of the same name that isn't this copy's is left alone, and said so. `Disable` removes this copy's task in both places, then the user's folder if it's left empty.
- **`RIGHT_HAND_TASKS=off`.** Every change (`Enable`, `Disable`, `Stop`, `Start`, `Restart`) is refused before anything runs: it's logged (`ScheduledTask.Log`, standard error by default), the `bool`s return false, and `Enable` returns a line starting "not registered (tasks are off here...)". `Status` still reads. So a tool run directly in a test environment can't touch a task.

**What changes for a tool: nothing in its code.** Its constant stays bare and it rebuilds against this version. Its own tests that assert script text with `-TaskName '...'` still find it (the `-TaskPath` comes after); a test that compares the whole `Which` needs the folder added. Each change now reads both places first (one more PowerShell run), and an `autostart on` or `off` refused by ownership exits with that message rather than replacing or removing another copy's task.

**Tests.** `TaskIsolationTests.cs` runs the decisions against a fake runner, and the scripts themselves in PowerShell against fake ScheduledTasks cmdlets (module loading off, so a cmdlet left unfaked fails rather than reaching Task Scheduler): the move's order, each rollback, the empty-folder tidy. `LiveTaskTests.cs` is opt-in (`WINBACKGROUND_LIVE_TASKS=1`) and works only in a throwaway `\right-hand-test\<guid>\` with made-up names and cmd.exe never started; CI runs it on GitHub's runner.

#### Refused changes: one exception, one line; the wait never counts the tool itself (Dec 2026)

- **The wait for a task's process matches a command line that *ends with* the task's arguments, and never the tool running the script.** Finish setup ran `meeting-summaries.exe --config "C:\...\meeting-summaries.toml" check-shares autostart on`, whose command line *contains* the task's arguments (`--config "C:\...\meeting-summaries.toml" check-shares`), so moving the task out of the root waited 30 seconds for the tool itself and was refused (3 Dec 2026). `ScheduledTask.AliveFilter` now leaves out `$PID` (the script's PowerShell) and `$toolPid` (this process, which every script that waits sets), and matches only a line ending in the arguments (spaces at the end ignored). Task Scheduler starts a task's process as `"exe" args`, and a launcher (a venv's python) still ends with them. When the wait does run out, the message names what's still running: `...still running 30 seconds after it was stopped: tool-background.exe (pid 4120)`, for the move and for `Restart`.
- **`TaskChangeException`** (an `InvalidOperationException`, so earlier catches still work) is what every refused or unfinished change throws: `Enable`, `Disable`, `Stop`, `Start` and `Restart` when Task Scheduler refuses or a process won't exit, reading the task when PowerShell fails, and `TaskOwnedElsewhereException`, now derived from it. `Message` is the reason on one line (PowerShell's "At line:12 char:3" and what follows it left off). `Retry` is true where trying again in a minute may help (busy, refused, still running) and false for another copy's task. **A tool's own test** that uses `Assert.Throws<InvalidOperationException>` for one of these needs `TaskChangeException` (or `Assert.ThrowsAny`).
- **A tool's `autostart` catches it in one line**, so a refusal prints the reason rather than a stack trace:

  ```csharp
  catch (TaskChangeException error)
  {
      return TaskChangeException.Report(error, host.Err);   // the message, " Run `autostart on` again in a minute." if Retry; returns 1
  }
  ```

  `Report(error, err, command)` names another command to run again (`"check-shares autostart on"`, `"autostart off"`); `TaskChangeException.Line(error, command)` is the same line as text.

#### Starting something in the background: `Shell.StartDetached` (8 Dec 2026)

```csharp
var started = Shell.StartDetached(backgroundExe, ["--config", config.Path, "run-queue"]);
if (started.FailedAtStart)
    log($"hook: its queue runner {started.Describe()}");   // "exited 2 at start: No settings file: ..."
```

Starts a program windowless and returns once it has run for 2 seconds (`check`, default `Shell.DetachedCheck`) or exited, whichever is first. It never waits beyond that.

- **It inherits none of the caller's handles.** `Process.Start` always passes `bInheritHandles = TRUE` to `CreateProcess`: the child gets every inheritable handle the caller has, and its standard handles even when nothing is redirected. A tool run as a hook by `Shell.Run` has its output pipes inheritable, so a runner it started with `Process.Start` kept them open, and `Shell.Run`, reading them to the end, waited for the whole runner. On 7 Dec 2026 doc-filer waited 4-5 minutes for meeting-summaries' draft before running the next hook. `StartDetached` calls `CreateProcessW` with a handle list (`PROC_THREAD_ATTRIBUTE_HANDLE_LIST`), so the child gets exactly two handles: the NUL device for its input, and a pipe of the call's own for its output and error.
- **A program that fails at once is reported to its caller.** A background program that fails before it opens its own log, such as a bad command line or a missing settings file, leaves no trace. meeting-preps' runner did this for three weeks. If the program exits during the check, `DetachedStart` has its `ExitCode` and what it wrote (`Output`, up to 64 KB). `FailedAtStart` is true for an exit code other than 0, and `Describe()` gives the line for the caller's log: `exited 2 at start: <its output, lines joined with " | ", up to 500 characters>`, `exited 2 at start, saying nothing`, `started (pid 4120) and finished at once`, or `started (pid 4120)`. **Log the failure in the caller's own log**, because the program may have had no log open yet.
- **After the check its output goes nowhere.** The pipe is closed, so a later write fails as a closed pipe. .NET's `Console` ignores that, and the program carries on. A program that would stop when a write fails mustn't write to its output once started.
- **Give a full path** (`Shell.SystemProgram(...)` for System32). It is never searched for on the `PATH`. Arguments are joined by the C runtime's rules (`ListToCommandLine`), as `ProcessStartInfo.ArgumentList` does. `workingDirectory` is optional. It throws `Win32Exception` if the program can't be started (`WinErrorText` gives Python's wording).
- **What it doesn't change:** the child stays in the caller's job (a Task Scheduler task's), as with `Process.Start`.

**An `after_run` hook must return quickly.** A tool that runs its `after_run` list with `Shell.Run` waits for each command and reads its output to the end (doc-filer, and the tools that still support `after_run`). A hook with long work to do should start it with `Shell.StartDetached` and return. A process it starts with `Process.Start` keeps the tool waiting until that process ends, and holds up every hook after it.

Tests: `tests/WinBackground.Tests/DetachedTests.cs`, with LockHelper as the programs. `Shell.Run` of a hook that starts a 30-second child returns in about 2 seconds. The old way, `Process.Start`, holds `Run` for the child's whole life. A child exiting 2 at once is reported with both streams, its arguments and its working folder. A child still running after the check is left running, writes again after the pipe is closed, and finishes. An inheritable pipe end in the caller isn't inherited. A missing program throws. The AOT smoke starts a failing child.

### M365Graph

A port of the Python library `m365-graph` (0.1.2), with the same capabilities and much the same shape:

```csharp
using M365Graph;

var graph = new GraphClient(new GraphClientOptions
{
    CachePath = @"C:\Users\me\AppData\Local\my-tools\msal-cache.json",
    Tenant = "<tenant id>",
    LoginHint = "me@example.com",
    SignInHint = "Run my-tool sign-in at a console.",
});

var me = await graph.GetAsync("/me?$select=displayName");
await foreach (var message in graph.PagesAsync("/me/messages?$top=50", ["Mail.Read"]))
    Console.WriteLine((string?)message!["subject"]);
```

- **One sign-in per process.** Every `GraphClient` on the same cache file, client and tenant shares one MSAL app and its tokens.
- **No browser when nobody's there.** Under Task Scheduler, a service, or with input redirected, a missing sign-in throws `SignInNeededException` (its message includes your `SignInHint`) rather than opening a browser nobody will see. `Interactive = true` or `false` overrides the check.
- **Scopes per call**, so a new consent for one tool never breaks another.
- **A 60-second timeout and three tries** for 429, 500, 502, 503, 504 and dropped connections (honouring `Retry-After`, seconds or a date, **up to a minute** (`Graph.MaxRetryAfter`), otherwise 5 s then 10 s), **for a call that's safe to repeat.** A longer `Retry-After` doesn't add tries or block a run: the call fails after its tries, with `GraphRequestException.RetryAfter` saying what Graph asked for, and a 429 (or a 503 with a `Retry-After`) is `Throttled`, which WinBackground's `Settle` holds just after a wake. The silent sign-in refresh is retried the same way on a dropped connection.
- **A write that may have reached Microsoft is never resent.** Each call's retries come from its method unless the caller names a policy (`GraphRetryPolicy.For`): GET, HEAD, OPTIONS, PUT and DELETE retry as above; **POST, PATCH and anything else are sent once**, retried only after a 429 (throttled, so not processed: its `Retry-After` honoured as above) or a request that never connected (DNS, refused, TLS); a 503 to one, with or without a `Retry-After`, is still `GraphDeliveryUnknownException`, never held or resent. A 5xx, a timeout or a connection dropped after sending throws **`GraphDeliveryUnknownException`** (`Status` and `Body` for a 5xx, null when no answer came): it may have been applied, so the tool says "may have gone, check" rather than sending it again. A PATCH is sent once by default because some send mail (adding attendees sends invitations; an automatic-reply setting answers people). **Opt in** with `policy: GraphRetryPolicy.Read` for a POST that only reads (`getSchedule`) or a PATCH that notifies nobody. A DELETE that's retried and then finds the item gone (404) counts as done.
- **IPv4 first**, through `SocketsHttpHandler.ConnectCallback`, for Graph calls and MSAL's sign-in calls alike. login.microsoftonline.com lists its IPv6 addresses first, and on a network where IPv6 to Microsoft goes nowhere, trying them in order stalled sign-ins for minutes.
- **Typed replies through source generation**: `GetAsync(url, MyJsonContext.Default.MyType)`, as well as `JsonObject` replies. No Graph SDK.

#### At most three Outlook requests in flight, across every tool (3 Dec 2026)

Every tool signs in as one app and reads one mailbox, and Exchange Online allows about four concurrent requests per app
per mailbox. On 3 Dec at 07:52 nine tools woke together and calendar-bank-holidays got `429 ApplicationThrottled` on its
calendar reads. So `GraphClient` now takes one of **three machine-wide slots** (per Windows user) for each Outlook
request, across all the tools' processes, and gives it back as soon as the reply has been read.

- **What counts as Outlook** (`OutlookLimiter.IsOutlook(url, batchBody)`): under `/me/...`, `/users/{id}/...` or
  `/users('{id}')/...`, a first segment of `messages`, `mailFolders`, `sendMail`, `getMailTips`, `inferenceClassification`,
  `mailboxSettings`, `outlook`, `events`, `calendar` (so `getSchedule`), `calendars`, `calendarGroups`, `calendarView`,
  `findMeetingTimes`, `reminderView`, `contacts` or `contactFolders`; under `/groups/{id}/...`, `events`, `calendar`,
  `calendarView`, `conversations` or `threads`. Relative or full (an `@odata.nextLink`, v1.0 or beta), any case, the
  query ignored. A `/$batch` counts when any request in its body would. **Not capped**: `/me` itself, Teams (chats,
  channels, online meetings, transcripts), Drive, SharePoint, OneNote, the directory, places, subscriptions, presence.
- **How**: a slot is a lock file, `%LOCALAPPDATA%\m365-graph\outlook-slots\slot-1.lock` to `slot-3.lock`, opened with no
  sharing for the call. **Windows closes the handle when its process ends, however it ends**, so a run stopped at its
  time limit never keeps a slot (a named semaphore would have; a mutex would have needed the same thread to release
  it). Works under Native AOT; nothing is written to the files.
- **Held only for the HTTP call and the reading of its reply**: not while the token is fetched, and never across a
  retry's wait (a 429's `Retry-After` is waited out with the slot free).
- **Waiting**: a request that finds all three taken looks again every 100-250 ms (random). One that waited more than
  5 s logs `Graph: waited 7s for an Outlook slot (3 in flight across the tools): GET /me/calendarView`; after
  **2 minutes** it logs `... going ahead without one: ...` and is sent anyway, rather than hang a run. A folder that
  can't be used is logged once and the cap is off for that process. Cancellation is honoured while waiting.
- **Which clients**: `new GraphClient(options)` (every tool's real client) uses `OutlookLimiter.Machine`; a client
  made with a handler (a tool's tests) is uncapped unless `options.OutlookLimiter` names one. `OutlookLimiter.None`
  turns it off; `new OutlookLimiter(folder, slots) { MaxWait, LogAfter, Poll }` for tests.
- **At 2am**: `M365GRAPH_OUTLOOK_SLOTS=0` (an environment variable) turns the machine-wide cap off for any process that
  sees it; another number changes the cap. No tool's code changes: a rebuild on this library brings it.

#### Several GETs in one call, each Outlook request one slot (4 Dec 2026)

```csharp
var answers = await graph.BatchGetAsync(ids.Select(id => $"/me/messages/{id}?$select=id,subject").ToList(), Scopes,
    headers: new Dictionary<string, string> { ["Prefer"] = "outlook.timezone=\"UTC\"" });
foreach (var answer in answers)        // in the order asked, one each
    if (answer.IsSuccess) Use(answer.Json());          // Json() throws answer.Error for a failure, as RequestAsync would
```

A tool that reads many items one by one (the per-email reads of a triage run) can read them through Graph's `/$batch`
in fewer calls, without getting round the shared cap: **each Outlook request in a batch counts as one slot**, as it would
on its own, because Exchange counts a batch's requests one by one against its four per app per mailbox.

- **GET only** (`GraphClient.BatchGetAsync(urls, scopes, headers)`), so nothing in it can be applied twice. `headers`
  go on every request. Urls are relative to v1.0 or a full v1.0 url (an `@odata.nextLink`); a beta or foreign url is an
  `ArgumentException`, as `/$batch` is v1.0's. An empty list sends nothing.
- **Slots**: each call takes as many slots as it has Outlook requests, **waiting for the first and taking whichever others
  are free at that moment** (`OutlookLimiter.EnterManyAsync(what, most)`, an `OutlookSlots` with its `Count`), so two
  batches never hold some slots while waiting for the rest. With the machine-wide cap that's **at most three Outlook
  requests a call**; requests that aren't Outlook's (Teams, Drive, the directory) fill it up to Graph's 20
  (`GraphClient.MaxBatch`). An uncapped client sends 20 a call; when no slot can be had (a folder it can't use, or none
  free for two minutes, both logged as for one request) it sends one Outlook request a call. Held for the call and the
  reading of its reply only, never across a wait.
- **Answers** (`GraphBatchResponse`: `Url` as given, `Status`, `Body`, `RetryAfter`, `IsSuccess`, `Error`, `Json()`) come
  back in the order asked, whatever order Graph answered in. A failure isn't thrown: `Error` is the
  `GraphRequestException` RequestAsync would have thrown (`Throttled` for a 429 or a 503 with a `Retry-After`), and
  `Json()` throws it.
- **Retries, as a GET's**: a request answered 429, 500, 502, 503 or 504 goes again in a later call, up to three tries,
  after its `Retry-After` (at most a minute) or 5 s then 10 s, with every slot free while it waits (logged:
  `Graph retry 1 in 7s: 1 of a $batch, GET /me/messages/...`); after its last try its answer comes back as it came. The
  whole call failing (one of those statuses, or a dropped connection) is a try for every request in it, and is thrown
  once one of them has had its three; any other failure of the call (a 400 or 403, or a 401 that a new token doesn't cure) is thrown at once.
- **Which tools**: none yet. A tool that hand-builds a `/$batch` through `RequestAsync` still takes one slot for the
  whole call (`IsOutlook(url, batchBody)`), so use `BatchGetAsync` instead.

#### One fresh token after a 401, and no control characters in an address (7 Dec 2026)

**A 401 gets one renewal and one more send.** A token is checked for five minutes' life and then used, and the two
aren't atomic: a process suspended between them (calendar-work-location, asleep for 35 hours in the middle of a run on
5 Dec 2026; mail-triage's watcher on 20 Nov) wakes and sends a token that was good when checked and is hours expired
when it arrives. Graph answered 401 "Invalid token lifetime", which nothing retried, so the run failed and a scheduled
one notified. Now, in every request (`RequestAsync`, `GetAsync`, `PagesAsync`, `SendRawAsync`, and a `BatchGetAsync`'s
post), **once per call**:

- On a **401** the held token for those scopes is dropped and MSAL is asked for a new one silently with force refresh
  (`SignIn.RenewAsync`, under the sign-in's gate; if another call has already replaced the refused token, that one is
  used and MSAL isn't asked again).
- With a new token, one line is logged, `Graph 401 (InvalidAuthenticationToken: Invalid token lifetime.): token
  renewed, sending again`, and **the same request is sent once more**. It isn't one of the policy's tries and has no
  wait.
- If there's no new token (no account, a refused or failed refresh, the network), or the second send is also a 401,
  **the first 401 is thrown as before** (`SendRawAsync` returns it, as it returns any status). It can't loop, and **it
  never opens a browser**, whoever is at the console.
- **For every method.** A 401 is Graph refusing the request before any service sees it: a refusal, not a lost answer,
  so a POST or PATCH sent again after one can't be applied twice. **A 5xx, a timeout or a dropped connection is
  untouched: still `GraphDeliveryUnknownException` for a write, and never resent**, including when it answers the send
  that followed a renewal.
- A client given a token function (a tool's adapter tests) has nothing to renew: its 401 is thrown at once, as before.

No tool's code changes; a tool gets it when it's built on this commit.

**An address with a control character is refused before anything is sent.** `RequestAsync`, `SendRawAsync` and each
url of a `BatchGetAsync` throw `ArgumentException("The Graph address has a control character (U+000D) at position N:
nothing was sent.")` (N from 0) for any character below U+0020, or U+007F, anywhere in the address, **the end
included**, before a token is asked for. On 7 Dec 2026 mail-triage was given ids from a file with CRLF line ends, each
with a carriage return after it: .NET's `Uri` trims one at the end, so `PATCH /me/messages/{id}\r` went to
`/me/messages/{id}` and succeeded at an address nobody asked for, and percent-encodes one in the middle, so `POST
/me/messages/{id}\r/move` was a 400 "Invalid URL". A mistyped address must not become a different, valid one. Spaces
are left alone (`$filter=subject eq 'x'` is legitimate and .NET encodes it). A tool that takes ids from a command line
should still trim and check them itself (mail-triage 1.43.1 does) so its message can name the reference.

#### Files to OneDrive, an Office file as a PDF, and Safe Links (11 Dec 2026)

- **`DriveUpload`** uploads a local file to a drive path (`/me/drive/root:/Folder/name.pptx`, segments escaped),
  replacing one of that name: up to `SimpleUploadBytes` (4 MB) one PUT, retried as any PUT; larger, an upload session in
  5 MiB parts sent to the session's own pre-authenticated URL with no Authorization header, each part tried up to four
  times (Retry-After up to a minute, else 5, 10, 20 s, asking the session what it already has first), and the session
  cancelled with `UploadFailedException` when it can't finish, so nothing is left half-uploaded. Returns the item's id.
  A tool can pass its own `DriveSend` for the PUT and the session's POST, to keep its own errors. Lifted from teams-post
  0.10.2, which now uses it, so there's one implementation.
- **`OfficePdf.Convert(path)`** is a local Office file's PDF made by Microsoft 365, not an Office app on the machine
  (PowerPoint over COM is fragile in a scheduled task): the file is uploaded as `<8 hex>-<name>` to the signed-in
  person's OneDrive folder `PDF conversions (temporary)` (or the folder given), fetched back with `?format=pdf` (asked
  again after 5, 10 and 20 s while OneDrive answers 404, 409 or 423 just after the upload), checked to start `%PDF-`,
  and deleted whatever happened (a delete that fails is logged, and the file stays in that folder). Needs
  Files.ReadWrite or Files.ReadWrite.All. A 406 means Graph can't convert that kind of file. claude-headless's `pdf`
  prepare step uses it.
- **`SafeLinks`**: `Unwrap(url)` gives the real address inside a Microsoft Defender Safe Link (`url=`, percent-decoded)
  or the address as it is; `In(text)` is every `http(s)://` link in an email's text in the order they appear, each
  once, trailing `. , ; : ! ?` taken off, Safe Links unwrapped and any that can't be left out (`FoundLink(Url,
  WasSafeLink)`). The rules of the PowerShell script it replaced (claude-headless's `links` step), kept exactly.

#### A fake handler for tests, raw requests, and connect failures (13 Nov 2026)

```csharp
// A tool's adapter test: every request through a fake handler, a token with no MSAL, waits recorded.
var graph = new GraphClient(options, fakeHandler, token: (scopes, _) => Task.FromResult("t"),
    delay: (wait, _) => { waits.Add(wait); return Task.CompletedTask; }, clock: () => now);

// Bytes in, bytes out: the Content-Type exactly as given, the reply as served, the status returned.
var page = await graph.SendRawAsync(HttpMethod.Get, $"/me/onenote/pages/{id}/content");
var reply = await graph.SendRawAsync(HttpMethod.Patch, url, body, "application/json", GraphRetryPolicy.Write with { Tries = 5 });
if (!reply.IsSuccess) ...   // reply.Status, reply.Body
```

- **`new GraphClient(options, handler, token?, delay?, clock?)`** sends every request through the handler. With `token`, MSAL is never used (it's given the scopes asked for and returns a token); without it, the sign-in is the usual one through the cache file, with MSAL's calls through the handler too, and isn't shared with other clients. `clock` is "now" for a `Retry-After` date.
- **`SendRawAsync(method, url, body, contentType, policy, scopes, headers)`** sends the body's bytes with the `Content-Type` exactly as given (no `; charset=utf-8`, which `StringContent` adds), and returns `GraphRawResponse(Status, Body, ContentType)` (and `RetryAfter`, what the reply's header asked for; pass it on when turning a failed reply into a `GraphRequestException`, so a 503 throttle counts as one) whatever the status, except a 5xx to a send-once call, which throws `GraphDeliveryUnknownException`. The policy defaults from the method, as `RequestAsync`'s does. The default client for raw calls asks for no compression, so the bytes arrive as served (Python's urllib didn't ask either).
- **`GraphRetryPolicy(Tries, Statuses, ResendAfterDelivery)`** per call, on `RequestAsync(..., policy:)` and `SendRawAsync`. `Read`: 429 and 5xx retried, and a dropped connection. `Write`: only a 429, or a request that never connected, is sent again; a 5xx, a timeout or a dropped connection after sending throws `GraphDeliveryUnknownException`, because a retried insert or create could be applied twice. Both default to `Graph.Retries` (3) tries; `with { Tries = 5 }` for more. Retries are logged through `Options.Log`, as other calls' are.
- **Connect failures say so by type.** The IPv4-first connect throws `HttpRequestException` with `HttpRequestError.NameResolutionError` or `ConnectionError` (SocketsHttpHandler wraps it in its own `ConnectionError`), and **`Net.NeverSent(error)`** reads the chain: true when the request certainly never reached the server, so it's safe to resend a write. No message matching.
- `Net.CreateHandler(decompress: false)` gives the IPv4-first handler without compression.

#### What's missing, exactly (30 Nov 2026)

A tool that falls back when a permission isn't there should say which kind of problem it is, because each has a different fix:

```csharp
catch (Exception error) when (graph.Explain(error, ["Presence.Read.All"],
    new PermissionContext("calendar-report") { Feature = "free: Teams status", ConsentCommand = "calendar-report sign-in --presence" }) is { } why)
{
    log($"Teams status not shown: {why.Message}");
}
```

| Kind | From | The fix it gives |
|---|---|---|
| `NotConsented` | AADSTS65001 (`ConsentRequired`), where users may consent | run `<tool> sign-in` (or the feature's own consent command) at a console |
| `NeedsAdmin` | AADSTS90094, or a permission that's admin-only (`type = Admin`) or one users here can't consent to | ask IT to approve it for Microsoft Graph Command Line Tools, with its app id; `ItRequest` is the request word for word (the permission, the app's name and id, the tool and feature, why) |
| `SignInExpired` | any other refusal of the silent request (`invalid_grant`, `interaction_required`), or no sign-in at all | run `<tool> sign-in` at a console |
| `RefusedByGraph` | a 401 or 403 on the call while the token holds the permission | Graph's error code and message; usually a setting on the other side (a calendar's sharing, a room's settings, a policy or licence) |

- **`SignInNeededException.Problem`** keeps what Microsoft said about a refused silent request (MSAL's error code, classification and AADSTS code), and its message names it: "Presence.Read.All isn't consented for this sign-in (AADSTS65001)", "The sign-in has expired (AADSTS700082)". No sign-in in the cache is still "No cached sign-in for ...".
- **`PermissionProblems.Classify(error, scopes, context)`** is the pure classification; **`graph.ExplainAsync`** (or `Explain`) adds two things: **which of the scopes are missing**, from the scopes the sign-in holds (`HeldScopesAsync`: a silent `.default` token's `scp` claim, names only, never the token), and **whether only an admin can grant them**, from `ConsentRules`. A 401 or 403 while the token lacks the permission becomes a consent problem; with it held, it stays `RefusedByGraph`.
- **`ConsentRules`** are read with the sign-in's `.default` token: Microsoft Graph's service principal (each permission's `type`), its `delegatedPermissionClassifications` (the low-risk ones) and `/policies/authorizationPolicy` (what users may consent to). Reading them needs Application.Read.All and Policy.Read.All in the token; any part that can't be read is left unknown, and the answer becomes "not consented (it may need an admin)", with both fixes. They're kept for a week in `graph-consent-rules.json` beside the token cache (`ConsentRulesPath`; "" keeps none), so a scheduled run reads them at most weekly. `GraphClientOptions.ConsentRules` supplies them instead (tests); a client given a token function reads none.
- **`graph.ExplainMissingAsync(scopes, context)`** (or `ExplainMissing`), for a sign-in's summary with no failure to go on: null when the sign-in holds every scope, else the problem for the ones it doesn't.
- **`GraphRequestException.Code` and `GraphMessage`** are Graph's error code and message from the body; `Method` and `Url` the request.
- **`AccessRefusal.Reason(error, explained)` (Dec 2026)**: whether a failure means the person can't read a source (a
  folder, a channel, a notebook): a 403 with the permission held (`explained` is `RefusedByGraph`, or no explanation
  given) or a 404 ("not found, or not shared with you"). Not consented, needs an admin, a lapsed sign-in, the network or
  a 5xx give null: those stay real failures. Pass the tool's `Explain` result when it has one. The skip itself is
  ReviewQueue's `AccessRefusals`.

#### Sharing the token cache with the Python tools

During the move from Python, .NET and Python tools sign in through **the same cache file**, at the same time. That works because:

- both use MSAL's unified cache format (`SerializeMsalV3` in MSAL.NET), with the same client (Microsoft's "Graph Command Line Tools" app by default) and authority;
- MSAL.NET's **instance discovery is off**, so it files tokens under `login.microsoftonline.com`, as MSAL Python does. With it on, MSAL.NET used `login.windows.net`; each side could still read the other's tokens, but the file held two of everything and neither reused the other's access tokens;
- writes follow m365-graph 0.1.1: a temporary file beside the cache, then one atomic replace, with Windows' brief sharing locks retried;
- a damaged file (stray text after the JSON, as two interleaved writers once left) is read up to the end of its first complete JSON value.

**A lock between processes, and a second look (Dec 2026).** Every writer is .NET now, so `TokenCacheFile.Write` takes a named mutex, `m365-token-cache-{key}` (`TokenCacheFile.LockName(path)`: the first 16 hex characters of the SHA-256 of the full path, lower-cased), for the temporary write and the replace (milliseconds), and `Read` waits up to 5 seconds for it, then reads anyway. The last writer still wins, which is safe because every refresh token written stays valid. And because a read during another program's sign-in once found no account and notified "needs a sign-in" for nothing:

- **When the cache has no account and nobody is there to sign in**, the sign-in reads the file again after 2 and then 5 seconds before throwing "No cached sign-in", and logs what it found each time (`TokenCacheFile.Describe`: "cache file absent", "present, 14 KB, no accounts, written 12:35:01", "present, 1 account, ..."; never a token), so the next one is diagnosed, not guessed. Someone at the console isn't kept waiting.
- **A cache file that was there and has vanished** is waited for (up to 5 seconds), as a replace in flight, rather than read as no sign-in.
- **The lock only helps among tools on this version; the second look helps each tool the day it's rebuilt.**

This was checked against a copy of a real cache: .NET redeemed a refresh token Python had written, Python redeemed one .NET had written, and each reused the access token the other had just written (also from a Native AOT build).

#### Deliberate differences from the Python library

- **Async.** `TokenAsync`, `RequestAsync`, `GetAsync` and `PagesAsync` (an `IAsyncEnumerable`), each taking a `CancellationToken`.
- **The cache file is re-read when another program has replaced it.** Python loads it once per process. A long-running .NET watcher therefore picks up a refresh a Python tool made, rather than writing its older view back over it.
- **Each address gets 20 seconds to connect** before the next is tried. Python waits the full timeout on each; with IPv4 first this only matters if an IPv4 address is dead too.
- **Errors.** A non-retried HTTP error is a `GraphRequestException` (status and body); a write whose outcome is unknown is a `GraphDeliveryUnknownException`; a sign-in that can't happen is a `SignInNeededException`.
- **Instance discovery is off** (see above), which also saves a call to login.microsoftonline.com.
- **No command line.** Python's `python -m m365_graph sign-in` stays the way to sign in for now; a tool can call `TokenAsync(interactive: true)` from a console to do the same.

### ClaudeHeadless

A port of the Python library `claude-headless` (0.1.0):

```csharp
using ClaudeHeadless;

IClaudeRunner claude = new ClaudeRunner();
try
{
    var result = claude.Run(["-p", "--output-format", "json", "--model", "opus"], prompt, cwd, TimeSpan.FromMinutes(30));
    var text = (string?)result["result"];
}
catch (LimitReachedException limit)
{
    if (JobQueue.Default.Retry([exe, "draft", path], cwd, limit.Reset))
        Toast.Notify("Claude usage limit reached", [$"Carries on after {limit.Reset:HH:mm}"]);
}
```

```
claude-headless status        # the limit, and what's queued
claude-headless run-queue     # run what's queued now, if the limit has passed
claude-headless autostart on  # run the queue every 15 minutes and at logon (claude-headless-background.exe)
```

- **One queue per seat**, in `%LOCALAPPDATA%/claude-headless` (or `CLAUDE_HEADLESS_HOME`), whichever tool queued the job and whichever language it's written in. `queue.json` and `limit.json` are written **byte for byte as the Python version writes them** (checked against Python on a copy of a real queue), and the runner takes **the same named lock** (`claude-headless-runner-<key of the folder>`), so Python and .NET tools can share one queue while they move across, and only one runner of either kind works it at a time.
- **The limit is read from whichever shape it comes in**: text on stderr, a JSON result with `is_error`, or an API 429. The reset time is read from the message as a wall-clock time in `CLAUDE_HEADLESS_TZ` (Europe/London by default), with Python's choice of offset in the hour the clocks change; if it can't be read, an hour from now.
- **Once a limit is known, later runs don't start** until it has passed (plus five minutes). **One notification per limit:** `Retry()` returns true only the first time a limit is seen.
- **The prompt goes on stdin with Windows line ends**, exactly as Python's text-mode pipe sent it, and the output is read as UTF-8 with universal newlines.
- **Tools take `IClaudeRunner`**, so their tests give a fake and never spend usage.
- **npm's shim is run through to its exe (Dec 2026).** `ClaudeRunner.Which` reads npm's `claude.cmd` and returns the
  `claude.exe` it names (`NpmShim.Behind`), or null while that exe is missing, so `Exe()` waits for it (up to two
  minutes) as it does for a missing shim. Claude Code's auto-updater rewrites the npm package, leaving the shim and not
  yet the exe; running the shim then failed a job with cmd.exe's `'"...\npm\\node_modules\...\claude.exe"' is not
  recognized` (2 Dec 2026). The exe is run directly, so cmd.exe no longer parses the arguments. An exe on the PATH, or
  a shim of another shape (node and `cli.js`), is run as found. Moved here from meeting-preps 1.14.0; a tool that
  calls `Which` itself (once, with no wait) gets null for that moment rather than a shim that fails.
- **The queue task is the seat's, whichever tool registered it (Dec 2026).** `claude-headless run-queue` can be
  registered by claude-headless or by another tool built on `HeadlessCli` (meeting-summaries' `autostart on`), each
  from its own exe, and the task-ownership check refuses one tool replacing another's. `HeadlessCli`'s `autostart` now
  reads that refusal: when the other copy's task is a queue runner (`HeadlessCli.RunsTheQueue`: its arguments end in
  `run-queue`, or, when they aren't known, its exe is one of `HeadlessCli.QueueRunnerTools` or its `-background` twin),
  `on` prints "Autostart is already on: 'claude-headless run-queue' runs the whole queue, from <exe>." and exits 0, as
  any runner works the whole queue; `off` says whose it is and to turn it off there, and exits 1, since one tool never
  removes another's task. Any other refusal is `TaskChangeException.Report`'s line, exit 1. A tool with its own
  `autostart` for the queue task (claude-headless) gets the same with
  `catch (TaskChangeException e) { return HeadlessCli.AutostartRefused(e, action, Out, Err); }`.

#### Deliberate differences from the Python version

- **The current folder isn't searched for `claude`.** Python 3.12 and later look there first on Windows, so a stray `claude.cmd` in a workspace could be run.
- **A job that runs past its timeout is killed with everything it started** (Python kills only the job itself), and **a job's stdin is closed** rather than inherited, so a job can never wait on a console.
- **A queue file that isn't the expected shape is read as empty** rather than stopping the runner, and a time with no offset is taken as being in the seat's zone.
- **Errors are .NET exceptions:** `LimitReachedException` (with `Reset`), `ClaudeRunException` (Python's RuntimeError) and `TimeoutException`. Log lines for a failed job name the .NET exception, so their text differs.
- **`autostart on` runs `claude-headless-background.exe`** (no window) under the same task name, `claude-headless run-queue`, so switching from Python replaces the Python task rather than adding a second. `TaskSchedule` was added to WinBackground's `ScheduledTask` for this (a job every N minutes with a time limit, as win-background's `Task.enable` does); the watcher script is unchanged.

### PyCompat

One set of Python-compatibility helpers, merged on 13 Nov 2026 from the ports' own copies (ai-keep-awake, claude-headless, mail-triage, onenote-sync, teams-channel-notes, and EdgeDevTools' `str.lower()`). Where two ports had written the same thing differently, the more complete one was kept and both ports' tests run against it.

| Class | Python | What's in it |
|---|---|---|
| `PyStr` | `str` | `IsSpace` (U+001C to U+001F included; checked against every BMP character), `Strip`/`LStrip`/`RStrip` (and with chars), `Split`, `Collapse`, `SplitLines` (and keep-ends), `Length`/`Head`/`Tail` by code point, `IsDigit`, `Int` (any script's digits, sign, underscores), `Lower` and `CaseFold` (Python's full mappings and final-sigma rule, from Python's tables), `ExpandTabs`, `CompareCodePoints`/`Order`, text-mode files (`ReadText`, `WriteText`, newlines), `SpaceClass`, `Space` and `NotSpace` for a tool's own regexes |
| `Py` | values | Truthiness and `int`/`float`/`str` of JSON values, `repr` of a float or a string (non-printable characters escaped as Python does), `{:.Nf}` and `{:g}`, `From` (a slice from a negative start) |
| `PyFormat` | `str.format` | `Format(template, values)` for `{name}`, `{name!s}`/`{name!r}`, a date's strftime spec (`{date:%Y-%m}`, `%z` on an aware time) and `str()` of dates and datetimes, text's and whole numbers' specs (fill, align, sign, width, precision, grouping); Python's errors as `PyFormatException` (`Kind` is `KeyError`, `IndexError`, `ValueError` or `TypeError`, with Python's message); `Problem` refuses at load what isn't supported (`{a.b}`, `{a[0]}`, nested fields, `!a`, other strftime codes); `FieldNames`. Merged from ev-charging's, mail-triage's and teams-channel-notes' templates, for teams-transcripts' |
| `PyUtf8` | `bytes.decode` | `Decode` throws `DecoderFallbackException` with Python's `UnicodeDecodeError` message, the bad bytes and Python's position; `FirstError` finds it as CPython's decoder does. `PyStr.ReadText` uses it |
| `PyJson` | `json` | `Parse` (a duplicate key as a dict keeps it), `Dump(node, indent, ensureAscii, sortKeys)` byte for byte in every mode, `Quote` for one string, Python's `==` |
| `PyPath` | `pathlib`, `ntpath` | `Pure`, `IsAbsolute`, `Home`, `ExpandUser`, `ExpandVars` (`%VAR%`, `$VAR`, `${VAR}`), `Resolve` (links followed and the case corrected, through the final path, as `Path.resolve()` does), `ResolveAgainst`, `Absolute` (by the text alone), `Same` |
| `PyTime` | `datetime`, `zoneinfo` | `Zone` (IANA or Windows names), `At`/`Offset` (a wall time with fold=0), `Local`, `Now`, `AddWall`, `Iso` and `IsoFormat` in every timespec, `FromIso`/`FromIsoFormat`/`TimeFromIso` (an exact port of CPython's `fromisoformat`, every form 3.14 accepts, "24:00" included), `Strftime` (a checked subset, C locale), `Weekday`, `Micro`, `TimeMax` |
| `PyRegex` | `re` | Python's patterns translated for .NET, each class and escape worked out as the code points Python matches (`\w`, `\d`, `\s`, `.`, `[...]` from Python's tables, an emoji matched whole), Python's IGNORECASE (`_sre`'s lower case and `re._casefix`), named groups with Python's numbering (`PyMatch`), `{,n}`, scoped flags; a guard that refuses what the two read differently; `Search`, `Find`, `FindIter`, `MatchStart`, `FullMatch`, `FindAll`, `Sub`, `Split` stepping as Python does, `Escape`; a time limit per match (30 s on the clock, so a busy machine doesn't trip it). First written for mail-triage |
| `PyHtml` | `html` | `Unescape` exactly (all 2,231 HTML5 names, longest prefix, the numeric-reference rules), `Escape(text, quote)`, `IsEntity` |
| `UnifiedDiff` | `difflib` | `unified_diff` line for line, including SequenceMatcher's popular-lines rule: `Of` (lines with endings) and `Lines` (`lineterm=""`) |

**Deliberate behaviour changes for callers of the 12 Nov version:** `PyPath.Resolve` now follows links and corrects case (the old text-only behaviour is `PyPath.Absolute`), and so does `ResolveAgainst`; `PyTime.Zone("UTC")` is `TimeZoneInfo.Utc`; `FromIsoFormat` accepts every form Python does and keeps microseconds only, as Python does (it took up to seven fraction digits before).

**Checked against Python itself.** `tools/gen/gen_tables.py` writes the HTML5 entity table, the whitespace table and `PyUnicode.g.cs` (re's `\w`, `\d` and `\s`, `str.isprintable`, cased and case-ignorable characters, the full lower and casefold mappings, and `_sre`'s cased set, simple lower case and `_EXTRA_CASES`) from Python's own data, so none of it depends on .NET's Unicode version; `tools/gen/gen_expected.py` writes the expected values for `fromisoformat`, `time.fromisoformat`, `unified_diff`, `json.dumps` in four modes, `html.unescape`, `str.lower`, `str.casefold`, `repr`, `read_text`'s decode errors, `re` (finditer, sub and split over 70 patterns, and IGNORECASE over every cased character for 45 patterns), `str.format` (91 templates) and `int` (`tests/PyCompat.Tests/Generated`). Each carries the Python version it came from (3.14.5, what the Python tools run); re-run both after a Python upgrade and diff.

#### v0.3 (13 Nov 2026): what changed for callers

- **`PyRegex` reads more patterns the way Python does, and refuses fewer.** Patterns refused before and now translated: `(?P<name>...)` and `(?P=name)`, `{,n}`, `(?u)`, `\z`, `\U0001F600`, `(?>...)`, `(?#...)`, `(?-i:...)`, and classes .NET would have read its own way (`[\W]`, `[[:alpha:]]`, `[a-z-[aeiou]]`), so `Problem` now accepts them, as Python does. **Matching changed only where it used to differ from Python:** an emoji is one character for `.`, `\W`, `\D`, `\S` and negated classes (it was two halves); IGNORECASE folds exactly as Python's (İ and ı in a pattern included); after an empty match a non-empty one may start at the same place. The options from `Translate` no longer include `IgnoreCase`: case-folding is written into the pattern. **`Search` and `MatchStart` still return .NET's `Match`, numbered as before** (a pattern with named groups numbers them last: use `Find`, `MatchGroups` or `Wrap` for Python's numbering). `FindAll` with one group now gives the group, as Python's does (it gave the whole match), and refuses more than one; `Split` refuses a pattern with groups; `Sub` refuses a backslash in the replacement. Fuzzed against Python with 10,000 random patterns over 40,000 texts: 3 differ, all one engine difference (a group inside a repeated group whose iterations match empty: .NET reports None where Python reports ""), now documented on the class.
- **`PyStr.Lower` comes from Python's table**, so it no longer depends on .NET's Unicode version, and keeps a lone surrogate (it became U+FFFD).
- **`PyStr.ReadText`'s error message is Python's**; it's still a `DecoderFallbackException`, so existing catches work. A port that rewrote the message itself can drop that.
- **`Py.ReprString` escapes what Python's `repr` escapes**: a no-break space is `\xa0`, a zero-width space `​`, a lone surrogate `\ud800`. Messages that quote such text now match Python's.

**A trap worth knowing:** a C# hex escape such as the one for U+001C takes up to four hex digits, so when it's followed by a letter that is also a hex digit it swallows it. Use the four-digit `u` escape in tests.
### EdgeDevTools

Drives the installed Edge directly over the DevTools protocol, for tools that only need a browser for a sign-in. Playwright for .NET can't be compiled with Native AOT and brings Node (about 110 MB); this is a few hundred KB of AOT-clean code, and a tool built on it publishes as a single exe of about 6 MB.

```csharp
using EdgeDevTools;

await using var edge = await EdgeBrowser.LaunchAsync(new EdgeLaunchOptions { UserDataDir = profile });   // hidden
edge.RequestSent += request => { /* request.Url, request.Header("authorization") */ };
var page = await edge.NewPageAsync("https://example.com/");
var title = (await edge.EvaluateAsync(page, "document.title")).GetString();
if (await edge.FindTextAsync(page, "Sign in", exact: true) is { } at)
    await edge.ClickAsync(page, at.X, at.Y);
```

- **The pipe, not a port.** Edge is started with `--remote-debugging-pipe`, so nothing listens on the network. .NET's `Process` can't hand a child the extra file descriptors (3 and 4) that needs, so `PipeTransport` calls `CreateProcessW` and passes them the way the C runtime inherits them (`STARTUPINFO.lpReserved2`), as Node does.
- **Edge dies with the tool.** It runs in a job object that ends every process in it when the tool's handle closes, however the tool ends; Edge also exits when the pipe closes. `CloseAsync` (or disposing) asks Edge to close, waits up to 15 seconds, then ends it.
- **Every page, frame and worker is attached from its first request** (`Target.setAutoAttach` with each one paused until its network events are on), so a sign-in pop-up or a redirect through another site can't slip past. `RequestSent` merges `requestWillBeSent` with its extra-info event, which carries the headers the page's own list leaves out.
- **No reflection:** messages are written with `Utf8JsonWriter` and read with `JsonDocument`.
- **It only reads and clicks.** Nothing in it reads or changes cookies or storage, or types into a page.
- **`EdgeProfile`**: `Key(path)` is the 16-character key win-background (Python) gives the same profile, byte for byte: it spells the path as `str(pathlib.Path(os.path.abspath(p)))` does and lower-cases as Python's `str.lower()` does (`PyStr.Lower`, which differs from .NET's for U+0130 and a final capital sigma). So a .NET and a Python tool sharing a profile lock the same mutex. `IsOpen(path)` says whether an Edge has the profile open (Edge holds `lockfile` in it, shared for reading only, and deletes it on close); `LaunchAsync` checks it rather than handing a second Edge to the first.
- **A profile in use is waited for (Dec 2026).** `LaunchAsync` waits up to `EdgeLaunchOptions.ProfileWait` (**2 minutes**; zero doesn't wait), looking every 2 seconds and logging once through `EdgeLaunchOptions.Log` ("edge: the profile is in use; waiting up to 2 minutes"), then throws `EdgeLaunchException` as before. **`CloseAsync` returns only once the profile is free** (up to 20 seconds after Edge exits or is ended), so a tool's lock on the profile is released when the next tool can really open it: one tool's Edge was ended and its lock released, and another tool found the profile still open 19 seconds later and gave up for the day. `EdgeLaunchException` is an `ITransientFailure`, so `Settle` retries it just after a wake.
- **A new tab that doesn't appear says so (7 Dec 2026).** `NewPageAsync` waits 30 seconds for Edge to attach the new tab and 30 more for it to be ready; either running out throws `TimeoutException("Edge didn't open a new tab within 30 s.")` (the original inside), where it used to be .NET's own "The operation has timed out.", which left a tool's log unable to say what had. Still a `TimeoutException`, so nothing that catches or classifies it changes.
- **`MicrosoftSignIn`**: one probe script per tab reports what's showing (the address, a button, an account tile, password, email, code and approval prompts, Windows Hello), and `Classify` decides, in C# where it's tested without a browser, whether it's the account picker (which needs no one) or something that needs a person.

It lives apart from `WinBackground` because it's about Edge, and so `EdgeProfile` sits with it: a future Playwright-based project can reference this small project for the profile key.

### PeopleFirstClient

A port of the Python [people-first-client](https://github.com/gareth-jones-zen/people-first-client) 0.1.0, for org-directory and team-leave.

```csharp
using PeopleFirstClient;

var settings = new Settings(url: "https://yourorg.people-first.com", account: "you@example.com",
                            edgeProfile: @"C:\Users\you\AppData\Local\my-tool\edge-profile",
                            signInHint: "At a console, run: my-tool sign-in");
using var api = await Session.OpenAsync(settings, new SessionOptions { Log = Console.WriteLine });
var me = await api.MeAsync();
foreach (var person in await api.TeamMembersAsync(me))
{
    var absences = await api.EventsAsync(person.GetProperty("personId").GetString()!, start, end);
}
```

- **The same API as Python:** `Settings` (the url loses trailing slashes; the tenant code defaults to the url's first part), an `Api` (`MeAsync`, `TeamAsync`, `TeamMembersAsync`, `EventsAsync`, `ContactAsync`, `GetAsync`, and `GetBytesAsync` for raw bodies, plus `PostAsync`, below), `ReportingLine.GetAsync`, `SignInWindow.RunAsync` (a visible window for a sign-in that needs a person), `SignInNeededException` (its message ends with the settings' sign-in hint) and `PeopleFirstException`. Paging, query strings and error messages are Python's.
- **`GetBytesAsync(path, accept)` asks for something other than JSON (20 Nov 2026)**, for a file attached to a record: People First's download link for an attachment answers `Accept: application/json` with the attachment's details, and the file itself only to another type (`application/pdf` for a receipt). Every other header is as a GET's.
- **`GetWithEtagAsync(path)` and `PostAsync(path, body, headers)` (20 Nov 2026): People First refuses a write to a record with 412 unless it carries `If-Match` with the ETag of the GET it was read from** (its web app does the same). `GetWithEtagAsync` returns the JSON and the `ETag` header (null if none); `PostAsync`'s `headers` adds `If-Match` (the usual headers can't be replaced), and the POST is still never resent: a 412 is a refusal, with `Status`, like any 4xx.
- **Edge closes as soon as the token is captured.** People First needs only the bearer token, `TenantCode`, an empty `EnvironmentCode` and `Accept`, and no cookies, so the API is read with `HttpClient` (IPv4 first, 60-second timeout) after the browser has gone. Checked on a copy of a real profile on 13 Nov 2026: `/profile`, `team/people` and `team` were byte-identical to Python's, compared by hash and length only.
- **A sign-in that needs a person stops at once.** Python's only check was for a password box, so an Authenticator prompt, Windows Hello or an email box sat there for the full 3 minutes (found by the DevTools spike, 12 Nov 2026). Now, unattended, any Microsoft page that needs a person raises `SignInNeededException` on the next look, and any other Microsoft page still showing 20 seconds after the account tile was clicked (or after it appeared) does too. Redirects through Microsoft pass in a second or two, so they aren't cut short. A sign-in window never stops early: a person is there.
- **A sign-in that doesn't finish in time is a `SignInTimedOutException` (Dec 2026)**, a `SignInNeededException` (no longer sealed), so every catch of that still catches it, while a log or a test can tell a timeout from "wants a password or MFA" (`Limit` says how long it had). Both are `ISignInFailure`, so `Settle` holds them just after a wake.
- **Just after a wake or logon, an unattended sign-in gets 45 seconds, not 3 minutes** (`SessionOptions.SettlingWait`; only when `Minutes` isn't given, and never for a sign-in window), so a sign-in that would never finish doesn't use up the settling window in one try and `Settle` can try again. It's logged: "people first: just after waking, so the sign-in gets 45 s (3 minutes otherwise)". Outside the window it's 3 minutes, as before.
- **The profile lock** is `people-first-edge-{EdgeProfile.Key(profile)}`, the same named mutex as Python's, so Python and .NET tools take turns on a shared profile (tested both ways against Python itself). Without a held lock, `Session.OpenAsync` takes it only while Edge is open, a few seconds.
- **Hold one `ProfileLock` for a run.** Python's lock is re-entrant within a process; `NamedLock` isn't. A tool that wants the profile for more than one sign-in takes `ProfileLock.AcquireAsync(profile)` once and passes it in `SessionOptions.HeldLock`. Taking a second one for the same profile while the process holds the first throws `InvalidOperationException` at once, rather than waiting 15 minutes on itself.
- **`PostAsync(path, body)` is the one write (17 Nov 2026, for team-leave's leave approvals), and it's never resent.** It sends the same headers as a GET, with the body as JSON, and has no retry at all, so a failure says whether it might have happened: a 4xx is a `PeopleFirstException` with `Status` (refused: nothing happened); a name that didn't resolve, a connection that never opened or a failed TLS handshake is one with `NeverSent` (the IPv4-first connect now marks its failure as `HttpRequestError.ConnectionError`, so it's recognised); a timeout, a dropped connection, a 5xx or a 2xx whose reply isn't JSON is a `PeopleFirstDeliveryUnknownException` (it may or may not have happened, so read back rather than send it again). A GET's refusal carries `Status` too.

**Before sharing a tool built on it:** the token is taken from People First's web app, and the tool isn't a registered API client. That's fine for reading your own permitted data on your own machine; distributing it to other people needs clearing with the HR system's owners and information security first (as the Python library's README says).

### ReviewQueue

A review queue a session reads: **one JSON file of items that background tools leave for a person to look at**, such as a question only they can answer, or a change a tool made that they should hear about. Whatever starts their session (a script, an assistant) shows the items and clears them once dealt with. Tools add to it; nothing needs to run in between.

```csharp
using ReviewQueue;

var queue = new QueueFile(@"C:\Users\you\AppData\Local\my-tools\review.json");
queue.Add("my-tool", "added", new JsonObject { ["title"] = "Ben annual leave 24/12 to 31/12 added", ["start"] = "2026-12-24" });
queue.Replace("my-other-tool", [new ReviewItem("question", new JsonObject { ["title"] = "Thu 26 Nov: book it?" })]);   // its current state
queue.Update("my-tool", new JsonObject { ["start"] = "2026-12-24" }, new JsonObject { ["seen"] = true });
var waiting = queue.Items("my-tool");
queue.Done([waiting[0]["id"]!.GetValue<string>()]);   // or a source name, for all of it
```

```json
{"items": [{"id": "a7910e09", "source": "my-tool", "type": "added", "added": "2026-11-17T09:30:05", "title": "...", "start": "2026-12-24"}]}
```

- **`Add`** keeps an item once: the same source, type and fields give the same id, so a tool that reports the same thing twice doesn't queue it twice. **`Replace`** is for a source whose items are its current state (a run's open questions): its old items go and these take their place, all with the same added time; an empty list clears it. **`Update`** sets fields on the matching items (a missing field matches null) without changing their ids. **`Items`** and **`Done`** read and clear.
- **Every write takes a lock between processes and replaces the file atomically**: a temporary file beside it (`{name}.{pid}.tmp`), then one move over it, so tools writing at the same moment never lose an item and a reader never sees half a file. The lock is a `NamedLock` (`Local\{name}`, waiting up to 60 seconds). By default it's named from the file's folder and name, lower-cased (`...\my-tools\review.json` is `my-tools-review`); or give one. A Python program that takes the same mutex (win-background's `exclusive(name)`) shares it.
- **An item's id** is the first 8 hex characters of the SHA-256 of all its fields but `id` and `added`, as Python's `json.dumps(fields, sort_keys=True)` writes them: `", "` and `": "` between, everything outside printable ASCII as `\uXXXX` (a character beyond U+FFFF as its two surrogates), keys in code point order at every level. So the same item gets the same id from either language. `QueueFile.Id(item)` gives it.
- **The file** is `json.dumps(data, indent=2, ensure_ascii=False)` as Python writes it in text mode on Windows: UTF-8 with no byte order mark, CRLF line ends, no newline at the end, characters kept as they are. An added item's keys are `id, source, type, added`, then its fields; a replaced one's are `id, added, source, type`, then its fields. Other top-level fields are kept.
- **A file that isn't JSON** is renamed `{name}.broken-{yyyyMMdd-HHmmss}{extension}` beside it, for a person to look at, and the queue starts empty. **JSON that isn't a queue** (no `items` list of objects) is an `InvalidDataException`, and nothing is written. Text that isn't UTF-8 is a `DecoderFallbackException`, also writing nothing. (JSON with `NaN` or `Infinity` in it counts as broken here, though Python reads it.)
- **`id`, `source`, `type` and `added` are the queue's**, so an item's own fields can't use them (`ArgumentException`).

**`ReviewSettings`** is a tool's optional `[review]` settings section, checked strictly (an unknown key, a value that isn't text, or an empty one is a `FormatException` naming the settings file), with the file path made full by the tool's own path rules:

```toml
[review]                                      # no section: the tool queues nothing
file = "%LOCALAPPDATA%/my-tools/review.json"
source = "my-tool"
# lock = "my-tools-review"                    # optional: the default is the folder and file name
```

```csharp
var review = raw.TryGetValue("review", out var section) ? ReviewSettings.Read(section, settingsPath, MyPathRules) : null;
review?.Open().Add(review.Source, "added", fields);
```

#### A source the person can't read: `AccessRefusals` (Dec 2026)

**A refused source is a logged skip and one review item, raised once and cleared when it reads again; never a
failure, a notification or a watchdog alarm.** For a SharePoint folder, a Teams channel or a OneNote notebook the
person isn't (or is no longer) given access to.

```csharp
var refusals = new AccessRefusals("sharepoint-files", AccessRefusals.Beside(config.StateFile, "sharepoint-files"), review?.Open(), log);
refusals.Retain(config.Sources.Select(s => s.Name));            // forget sources taken out of the settings
try { Read(source); refusals.Readable(source.Name); }
catch (Exception error) when (AccessRefusal.Reason(error, graph.Explain(error, scopes)) is { } why)
{
    refusals.Refused(source.Name, why, what: "the page's folder");   // skipped; the run carries on and stamps "checked"
}
```

- **`Refused(name, reason, what, fix)`**: the first time, a log line (`name: access refused, skipped: reason`) and one
  item, **queue source `access`, type `refused`** (so one `[guide]` key, `access/refused` or `access`, covers every
  tool's), fields `title` ("<tool>: can't read <what>"), `tool`, `name`, `reason`, `since`, `fix`. Later calls log at
  most hourly (`still refused (since ...)`) and **never raise it again until the source has read again**, even if the
  person has cleared the item. Returns true for a new refusal.
- **`Readable(name)`** after a source is read: its item cleared, it's forgotten (a later refusal raises a new item).
  **`Retain(names)`** forgets the sources no longer in the settings and clears their items. `IsRefused`, `Names`.
- **What it remembers** is `<tool>-access-refused.json` beside the tool's state file (`Beside`; tools often share a state folder): `{"refused": {name: {since,
  reason, what, raised, logged}}}`, written through `AtomicFile`. **It never throws** for the queue or that file: a
  problem is logged and the item tried again next time. With no `[review]` (queue null) it only logs.
- **The tool decides what's refused** (`AccessRefusal.Reason` for a Graph call; a notebook missing from those shared
  with you) and keeps the rest of its run as it was, writing its `checked` stamp, so a watchdog sees a run.

The tests check ids and the file's bytes against values computed by Python (pinned, so they run on CI) and, where Python and a win-background checkout are found (`REVIEW_QUEUE_PYTHON`, `WIN_BACKGROUND_SRC`, or the usual places), against a Python implementation of the same format (`tests/ReviewQueue.Tests/reference_queue.py`): each reads and rewrites the other's file byte for byte, they take each other's lock, and they write at the same moment without losing an item.

### ActivityJournal

**One shared record of what the tools did**, for a person (or the screen that shows them "while you were away") to read back: one JSON line per thing done, every tool appending to the same file, `%EA_LOCAL%\journal.jsonl` by convention (`Journal.FileName`).

```csharp
using ActivityJournal;

var journal = new Journal(@"C:\Users\you\AppData\Local\my-tools\journal.jsonl");
journal.TryWrite(new JournalEntry
{
    Tool = "mail-triage", What = "delete", Subject = "Your weekly digest", Rule = "Newsletters", Why = "Read on the web if at all",
    Item = "<abc@mail.example.com>", Undo = "mail-triage restore 0d1e2f3a4b5c", Sensitivity = Sensitivity.Private,
}, problem: log);                                               // never throws: the action has already happened

var overnight = journal.Read(since: DateTimeOffset.Now.AddHours(-12));          // every tool's, oldest first
var mail = journal.Read(since: lastLook, tool: "mail-triage");
```

```json
{"id":"3f9c0a1b2c4d","when":"2026-11-25T07:42:10.512+00:00","tool":"mail-triage","what":"delete","by":"auto","subject":"Your weekly digest","rule":"Newsletters","why":"Read on the web if at all","item":"<abc@mail.example.com>","undo":"mail-triage restore 0d1e2f3a4b5c","sensitivity":"private"}
```

**The format** (JSON Lines: UTF-8 with no byte order mark, one object per line, each ending in LF; keys in this order; an optional field that's null is left out):

| Field | | What it holds |
|---|---|---|
| `id` | always | 12 hex characters, random, made when the line is written: for a reader to remember what it has shown |
| `when` | always | ISO 8601 to the millisecond, with the writer's offset (`2026-11-25T07:42:10.512+00:00`) |
| `tool` | always | the tool's name, as its exe is called |
| `what` | always | a short verb of the tool's own: `delete`, `file`, `accept`, `move`, `keep`... (each tool documents its own) |
| `by` | always | `auto` (the tool on its own: a rule, a watcher's pass) or `hand` (a person, through one of its commands) |
| `subject` | optional | what it was done to, **only where the tool already shows it** (an email's subject, a meeting's title) |
| `rule` | optional | the rule's name, or what it was for something done by hand |
| `why` | optional | the rule's reason as the person wrote it, or the tool's own (a check's result) |
| `item` | optional | the item's or message's id, to find it again (an internet message ID, an event id) |
| `undo` | optional | a command that undoes it, where there is one; left out when it can't be undone by a command (it told someone) |
| `sensitivity` | always | `normal` (show it), `private` (hide the subject when others can see the screen) or `restricted` (hide the line) |
| `outcome` | optional | `unconfirmed` when it was sent but not confirmed, so it may or may not have happened; left out when it was done |

- **Never a message body**, and no field for one. Text fields are cut at 1,000 characters; a newline inside one is escaped, so a line is always one line.
- **Writes take a lock between processes** (`NamedLock`, `Local\{name}`, by default the folder and file name lower-cased: `...\my-right-hand\journal.jsonl` is `my-right-hand-journal`) and append one whole line. A last line a crashed writer left with no newline is ended before the next line, and left out by readers.
- **`Read(since, tool)` takes no lock**: it reads the file shared (so it never holds up a writer, or the pruning move) and leaves out anything that isn't a whole journal line. A field it doesn't know is ignored, so an older reader reads a newer writer's lines; a sensitivity it doesn't know reads as `restricted`.
- **Pruned after `KeepDays` (90 by default)**: a write whose first line is more than KeepDays and a day old rewrites the file without the old lines (a temporary file, then one move), so about once a day. If something holds the file open without sharing deletion, the move is refused and pruning waits for a later write; nothing is lost. `Prune()` does it now.
- **`Write`** throws for a line that isn't valid (no tool or what, an unknown `sensitivity` or `by`), a lock held too long (`TimeoutException`) or a file that can't be written; **`TryWrite`** never throws, and says why through its callback: a tool calls it after the action, which has happened whatever the journal does.
- **Who writes it** is the tool, after each thing it did (not a dry run or a preview); each tool's README lists its `what`s, and its `undo` commands.

### RepoCommit

**Commits exactly the files a tool wrote into a git repository, and nothing else**, then optionally pushes. For a tool that writes into a repository someone also works in by hand: whatever else is changed or staged there is left exactly as it was.

```csharp
using RepoCommit;

var git = new Committer(@"C:\notes", log.Info);   // the repository's top
var result = git.Commit("Ingest exco-notes 2026-10-23", ["reports/exco-notes/2026-10-23.md"],
    renames: [new Rename("preps/2026-10-01.md", "preps/archive/2026-10/2026-10-01.md")],
    trailers: ["Co-Authored-By: Claude <noreply@anthropic.com>"], push: true);
if (result.Skipped is not null) { /* git isn't set up here: the files are saved, nothing to tell anyone */ }
if (result.Error is not null) { /* nothing committed: tell someone */ }
if (result.PushError is not null) { /* committed, not pushed */ }
if (git.Skipped is { } why) { /* ask up front: git not installed, not a repository, or not its top */ }

var changed = git.Changed(paths);   // which of these git sees as changed, in git status's order
var tracked = git.Tracked(paths);   // which of these are in the index
var message = Committer.Message("Subject", "Body.", ["Co-Authored-By: ..."]);
```

- **Only the given paths, and both sides of each rename, are staged and committed**: `git add -A` and then `git commit`, each with exactly those paths as pathspecs (read from stdin, so there's no limit on how many), and only those of them git sees as changed. `git commit` with paths commits only those paths, even when something else is staged.
- **Every pathspec is literal** (`--literal-pathspecs`), so a file named `[ab].md` is only that file, never a pattern.
- **A path outside the repository**, the top itself, or anything in `.git` refuses the whole commit: nothing is staged. Paths may be in full, or relative to the repository's top (as git reports them: what `Changed` returns can be committed as it is), even when the folder given is inside it.
- **Nothing changed in the given paths**: no commit, no error (`CommitResult.Nothing`), and "git: nothing to commit" in the log.
- **Another git holding the index** (`index.lock`, say a person committing at the same moment): the command is tried again, every half second for up to ten seconds by default, then reported.
- **A push** (`git push -q`, to the branch's upstream) that fails is reported in `PushError` and the log, never thrown; the commit stays. git is never left waiting for a person: `GIT_TERMINAL_PROMPT=0`, and no optional index lock while reading status (`GIT_OPTIONAL_LOCKS=0`).
- **git not set up is `Skipped`, not an error**: git not installed (none on the PATH), the folder not a git repository, or a folder *inside* a repository rather than its top (nothing is ever committed into a repository the folder only happens to sit in). `Commit` returns `CommitResult.Skipped` with the reason and `Error` null; `Changed` and `Tracked` return nothing; `Skipped` on the committer gives the reason up front. It's found out once a process for each folder, and logged once a process ("git: not committing: ..."), so a watcher says it once a logon and a one-shot run once. A tool should never notify it or fail a run for it: the files are saved. (After `git init`, restart a watcher for it to start committing.)
- **No upstream, no push**: when the branch has no upstream (no remote, or never pushed), the commit stays and no push is tried: `PushSkipped` says why, logged once a process.
- **git's own failures never throw from `Commit`**: they're in `Error` and the log, as before (a repository that refuses a commit: a hook, a lock, a conflict). `Changed` and `Tracked` throw `GitException` for those (or `InvalidOperationException` for a folder that doesn't exist).
- **The log holds no file contents and no commit messages**: counts, the commit id, and git's own error lines, each starting `git: `.
- **git is found on the PATH by its full path**, never by bare name (which would also look in the tool's own folder and the current folder first). Each command has a timeout: two minutes, five for the push.

- **A repository a sync client has rolled back refuses the commit** (`SyncRollback`, below; added 14 Dec 2026): before anything is staged, the strong signals are checked, and any found is `Error` ("not committing: this folder's git state looks rolled back by a sync client (OneDrive): ...; ... never `git push --force`"), so the files stay saved and a tool's "saved, not committed" path (md-inbox's exit 3) and its notification follow. A check that can't run (git failing) is logged once a process and the commit goes ahead. `ComputerName` (an init property, default `COMPUTERNAME`) is for tests. There's no override: the repair is the way through.

**`SyncRollback`** catches a sync client's stale copy of a repository before it's committed. After a restart on 12 Dec 2026, OneDrive put back its older copies of `.git/index`, `.git/logs/HEAD` and the branch ref at different moments, keeping the newer ref as `main-<COMPUTERNAME>`; a session's plain `git commit` then committed the whole stale index (81 files) and the push went through as a fast-forward. Read-only: git is run (never taking an optional lock) and a few small files in `.git` are read.

```csharp
var report = SyncRollback.Check(@"C:\notes");            // computerName: COMPUTERNAME; weak: true
if (report.Blocks) { Console.Error.WriteLine(report.Message()); return 1; }   // a strong signal: refuse
foreach (var s in report.Signals) Console.WriteLine($"{s.Kind} {(s.Strong ? "refuses" : "warns")}: {s.Reason}");
```

| Kind | Signal | Strength |
|---|---|---|
| `conflict-copy` | A conflict copy in `.git` (its top, `refs/`, `logs/`, `packed-refs*`; never `objects/`; lock files ignored): a name ending `-<COMPUTERNAME>` (optionally `-2`, before any extension), containing "conflicted copy" (Dropbox, Box) or " (1)" (Google Drive), or a name under `refs/` or `logs/` git refuses as a ref | Strong |
| `reflog-break` | `logs/HEAD` (and the current branch's log) doesn't end at HEAD, or, in its last 20 lines, a line's old id isn't the previous line's new id. A line older than 30 days is never a break (`git gc` drops old unreachable entries), nor one starting from nothing (an orphan). Skipped when `core.logAllRefUpdates` is false | Strong |
| `stale-index` | Staged changes the working files don't have: the index differs from HEAD where the working file is HEAD's (a staged deletion of a file still there as HEAD has it; a staged add whose file is gone) | Strong at 3 or more paths (`StrongAt`), else weak |
| `old-versions` | Changed tracked files whose content (as git stores it: filters and `core.autocrlf` applied, so a CRLF checkout of an LF blob matches) is an earlier committed version from the last 50 commits touching them, not HEAD's; a whole-index `git add` of such files counts too | Strong at 3 or more, else weak |
| `back-from-history` | Untracked files at paths git deleted or moved in the last 50 commits | Weak |
| `working-conflict-copy` | Conflict copies in the working tree: a sync client's own mark (`notes-LAPTOP01.md`, "conflicted copy") always; a numbered name (`notes (1).md`) only when the same path without the number is tracked, since Windows Explorer and browsers number a repeat save too (`Image (1).jpg` beside an untracked `Image.jpg` isn't one). Inside `.git` a numbered name always counts | Weak |
| `ahead-copy` | Beside a conflict-copy branch: the copy ahead of (or diverged from) its branch, and the branch behind its upstream at the last fetch | Weak |

- **One `git status --porcelain=v2`** gives the index's and HEAD's blob ids, so the cost is a handful of git processes (about half a second); `weak: false` (a tool's commit) skips the untracked listing. In a `pre-commit` hook git's `GIT_INDEX_FILE` is inherited, so it's the index about to be committed that's checked.
- **`RollbackReport`**: `Signals` (each with its `Kind`, `Strong`, a one-line `Reason` with no file contents, and `Paths`: inside `.git` for `conflict-copy`, else repository paths), `Blocks`, `Clean`, `Client` (OneDrive, Dropbox or Google Drive, from the path), `Summary` ("this folder's git state looks rolled back by a sync client (OneDrive): a; b", or "worth a look: ..." with only weak ones), `Message(next)` (the whole refusal: the reasons, "Nothing committed ... Your files are saved.", the next step, "Never `git push --force`."). **`Error`**: the check couldn't finish (not a repository, git failing); never thrown. `SyncRollback.OriginalOf("refs/heads/main-LAPTOP01")` is `refs/heads/main`, for a repair.
- The kit's rollback guard is built on it (the right-hand kit's `docs/git.md`): a `pre-commit` hook, `right-hand git-check` and `repair-git`, and tool-watchdog's `[[git]]` check.

**`GitSettings`** is a tool's optional `[git]` settings section, checked strictly (an unknown key or a value of the wrong kind is a `FormatException` naming the settings file), with the repository path made full by the tool's own path rules. A JSON object works the same way, for a tool whose settings are JSON (give the name the errors should use, as `"\"git\""`).

```toml
[git]                                     # no section: the tool commits nothing
repo = ".."                               # the repository: its top (a folder inside one is skipped)
commit = true                             # optional (default true): false keeps the section but commits nothing
push = true                               # optional (default false): push after each commit
trailers = ["Co-Authored-By: Claude <noreply@anthropic.com>"]   # optional: the message's last paragraph
```

```csharp
var git = raw.TryGetValue("git", out var section) ? GitSettings.Read(section, settingsPath, MyPathRules) : null;
if (git is { Commit: true })
    git.Open(log).Commit(message, written, trailers: git.Trailers, push: git.Push);
```

The tests run real git on temporary repositories: other changes left untouched, a path outside refused, renames, deletions, nothing to commit, odd names, 250 paths at once, a folder inside the repository (skipped), a plain folder and git off the PATH (skipped, said once), `index.lock` waited for and given up on, and a push to a local bare remote (and a failed one, and none tried with no upstream).

### CalendarDays

The day rules work-location, out-of-office and meeting-preps share (and mail-triage is moving to), written once so the tools agree on what a day is. The tool reads
its calendar and hands in the events as `DayEvent`s (local time; `Mine` for your own entries, `Attendees` not counting
rooms).

```csharp
var leave = new LeaveRules(new Regex(@"^\s*(holiday\b|annual leave)", RegexOptions.IgnoreCase), ["Bank holiday"], MinHours: 6);
var away = new ElsewhereRules(new Regex(@"\b(conference|summit)\b", RegexOptions.IgnoreCase), ["workingElsewhere"]);

DayRules.Leave(leave, events, day)        // LeaveDay: DayOff (6 hours or more, or all day), Hours (overlaps merged), Entries
DayRules.Elsewhere(away, events, day)     // ElsewhereDay?: the event and why; a matching all-day subject first, then show-as
DayRules.Weekend(day)
```

- **Leave is only your own entries with no one else invited**, so a meeting called "Holiday planning" isn't leave.
- **A conference subject counts only on an all-day event** unless `SubjectsAllDayOnly = false`; then, like a show-as
  signal, it must cover `MinHours` of the day (0, the default: any length).
- `Elsewhere`'s `notASignal` leaves out events whose show-as says nothing, such as a tool's own entries.

#### `[leave]`: the shared leave settings

Every tool that asks "is this a day off?" reads its `[leave]` table with `LeaveSettings.Parse(table, file, toolKeys,
defaults)`, so the rules are written, and can be kept, once. With PyCompat's `BaseSettings`, a base file's `[leave]`
fills in whatever a tool's own `[leave]` doesn't set (the tool must have the section, even empty; its own keys win).

| Key | Meaning | Default |
|---|---|---|
| `subjects` | Your own entries whose subject matches are leave | `^\s*(holiday\b\|annual leave\|on leave\|summer holidays?)` |
| `categories` | Your own entries in these categories are leave too | none |
| `min_hours` | Leave covering this much of a day (or all day) makes it a day off; less is a half day | 6 |
| `half_day` | A leave entry whose subject matches is a half day whatever its length | `\(half day\)` |
| `bank_holiday_subjects` | Your own entries marking a bank holiday | `^\s*bank holiday\b` |
| `bank_holiday_categories` | ... or in these categories | `["Bank holiday"]` |

A tool's own keys (out-of-office's messages, meeting-preps' `min_working_days`) sit in the same table: it names them in
`toolKeys`; anything else is an error. **A bank holiday is its own kind of day, not leave**, so "bank holiday" isn't in
the default `subjects`; a tool that treats it as a day off says so.

```csharp
var leave = LeaveSettings.Parse(table, "x.toml", ["min_working_days"]);
DayOffRules.Classify(leave, events, day)   // DayOff: Kind (None, BankHoliday, Leave, HalfDay), Half, Entry, Share (1, 0.5, 0)
DayOffRules.HalfOf(entries, day, midday)   // HalfOfDay: Am, Pm or Unknown
```

`Classify` is out-of-office's and meeting-preps' rule: a bank holiday first; then leave, a half day when every entry
says half day or the leave is under `min_hours`. **A half day says which half where it can**: from its subject ("AM",
"(PM)", "from PM" on a longer entry's first day, "to AM" on its last, "morning", "afternoon"), else from its hours when
it's a timed entry wholly before or after midday, else `Unknown` (People First's "Holiday (half day) (job title)" over
the whole day doesn't say).

#### `ReportLeaveTitles`: your reports' leave entries

The one definition of the titles calendar-team-leave-sync writes for your reports' leave and mail-triage reads for the
1:1 rules: "Dan Clark annual leave", "... (AM)" / "(PM)" for a single half day, "(from PM)" when a longer absence starts
in the afternoon, "(to AM)" when it ends after the morning.

```csharp
var halves = ReportLeaveTitles.Halves(start, end, "HALF_PM", "FULL");    // People First's day parts
ReportLeaveTitles.Format("{name} annual leave", "Dan Clark", halves)     // "Dan Clark annual leave (from PM)"
ReportLeaveTitles.Parse("Dan Clark on leave PM", "Dan Clark")            // name, kind, Each "PM", First, Last
ReportLeaveTitles.Markers("annual leave half day")                        // ("half", null, null): which half isn't known
```

`Parse` takes mail-triage's `leave_pattern` (`{name}` for the name) and reads hand-made titles with or without
brackets. The tests format every combination team-leave can write and read each back to the same halves.

### MeetingRooms

The room pieces a tool that books or suggests meeting rooms needs, written once (calendar-room-booking first; calendar-report's `slots` and mail-triage's `hold --room` can move onto it).

```csharp
var rooms = RoomList.Parse(raw["rooms"], settingsPath);                      // [[rooms]]: name, address, floor, capacity
var order = RoomOrder.Rank(rooms, ["Booth 4.8", "Room 4.2"], ["4", "3"], seats: 2);   // RankedRoom(Room, Why)
var schedules = new GraphRoomSchedules(graph, ["Calendars.Read"], zone).Read([.. rooms.Select(r => r.Address)], from, to);
RoomSchedule.Free(schedules[address]!, start, end)
RoomSchedule.Showing(schedules[address]!, start, end, organiserName, organiserAddress, subject)   // (ScheduleItem?, ShowingMatch)
```

- **`RoomList.Parse`** reads a `[[rooms]]` array strictly (an unknown key, no name or address, an address without an @, a capacity outside 1-1000, or the same room twice is a `FormatException` naming the file); `RoomList.Find` finds a room by name or address in any case.
- **`RoomOrder.Rank`** gives the rooms that seat `seats` (a room of unknown capacity counts as fitting) in the order they're tried: the preferred names or addresses in order, then rooms on the listed floors in order, then the smallest of known size, then those of unknown size, then by name; each with why ("preference 1", "floor 3, seats 2").
- **`RoomSchedule.Showing`** says whether a room's own schedule shows a meeting: an item at its times (to within a minute) not shown as free, whose subject names the organiser (many rooms show the organiser's name as the subject), or is the meeting's subject, or is blank (`Hidden`: the room hides subjects, so only the times matched). A room merely listed on someone's copy of a meeting may have declined; its schedule is what counts.
- **`GraphRoomSchedules.Read`** posts `getSchedule` for up to 20 rooms at a time and 60 days at a time, as a read (`GraphRetryPolicy.Read`), with the times in the given zone; a room whose schedule comes back with an error is null, so it's never taken to be free.

### Decks

A PowerPoint deck as markdown, slide by slide, read straight from its Open XML (the zip and the slide XML; no Office,
no Open XML SDK), so it runs under Native AOT. sharepoint-files (the monthly decks) and doc-filer (`converter = "Pptx"`)
share it.

```csharp
var deck = Deck.Read("update.pptx");                          // or bytes, or a stream; DeckException if it isn't a deck
var body = DeckMarkdown.Write(deck, [line => Regex.IsMatch(line, "(?i)^classified as \\w+$")]);

var shown = Deck.Read("talk.pptx", new DeckOptions { Pictures = true });   // MinPictureSide 150, MaxPictureBytes 20 MB
foreach (var picture in shown.Pictures)
    File.WriteAllBytes(Path.Combine("talk-assets", picture.Name), picture.Data);
var md = DeckMarkdown.Write(shown, new DeckMarkdownOptions { PicturesFolder = "talk-assets", PdfPages = false });
shown.SlidesWithUnshownVisuals   // [3, 7]: slides a reader should open the deck for
shown.LeftOut                    // the pictures the size cap left out, largest first
```

- **`## Slide N: <title>`** for each slide in the deck's order, `(hidden)` after a hidden one's. Text frames in reading
  order (top to bottom, then left to right), placeholders where their layout puts them, groups placed in slide space;
  several paragraphs become bullets, nested by level. Tables as markdown tables (merged cells blank, `|` escaped),
  charts as their type and title and a table of the cached series, SmartArt as bullets, speaker notes quoted under
  `Notes:`. Only slides are read, never layouts or masters ("Click to edit Master title style" never appears).
- **A slide with no readable text says so**: with `PdfPages` (the default) it names its page in the deck's PDF, for a
  tool that keeps one; without, it says to see the original deck. A `Drop` pattern leaves out the paragraphs, titles
  and notes it matches (a classification label on every slide).
- **Pictures are off by default**: the media is never read, and a picture is `[image: <alt text>]`, as it always was.
- **With `Pictures`**, each picture placed on a slide (`p:pic`, its `r:embed` resolved through the slide's
  relationships to `ppt/media/...`) is pulled out when it's **PNG, JPEG or GIF** (from its first bytes, not its name)
  and at least `MinPictureSide` pixels on one side (the size from the image's own header; no System.Drawing). It's
  named by the first slide it's on and its place there in reading order (`slide-07-1.png`), **written once however
  often it's used** (by SHA-256), and linked where it sits: `![Slide 7, picture 1: <alt text>](talk-assets/slide-07-1.png)`.
  A slide with a picture pulled out reads as its pictures. **Not taken:** EMF, WMF, TIFF, SVG and the rest
  (`[picture (EMF, not extracted)]`), anything on a layout or master, icons smaller than `MinPictureSide` on both sides
  (left as `[image]`), and a picture that's linked rather than embedded.
- **The size cap:** past `MaxPictureBytes` for the deck's pictures, the largest are left out (`[picture (6.2 MB) left
  out by the deck's size cap for pictures]`) until the rest fit, and listed in `LeftOut`. One bigger than the whole cap
  is never read into memory.
- **`SlidesWithUnshownVisuals`** is the frontmatter's list of slides the markdown can't fully show: a picture not
  pulled out (every picture, with `Pictures` off; never a skipped icon), an embedded object, or a chart or SmartArt with
  nothing readable in the file. Charts and shapes drawn in PowerPoint aren't pictures, so their text is all there is.

### Frontmatter

A markdown file's header, kept to the flat subset of YAML that the tools read line by line, so that a header a tool
writes reads in every strict reader (pandoc, VS Code, GitHub) and in the tools' own single-line readers alike.

```csharp
using BackgroundTools.Frontmatter;

Frontmatter.Line("source", "alex@example.com \"FW: Update\", received 3 Dec")   // source: 'alex@example.com "FW: Update", received 3 Dec'
Frontmatter.Line("status", "draft")                                              // status: draft
Frontmatter.Line("shared", ["teams 2026-12-01 10:00", "a, b"])                   // shared: [teams 2026-12-01 10:00, 'a, b']

foreach (var problem in Frontmatter.Check(text))   // line 3: ': ' in an unquoted value; write it as `status: 'a: b'`
    log(problem.ToString());
var repair = Frontmatter.Repair(text);             // repair.Text, repair.Fixed, repair.Left
var header = Frontmatter.Read(text);               // header.Get("status"), header.List("tags"), header.Keys, header.Body
```

**The subset.** A header is `---` on the first line, then lines that are blank, a `# comment`, `key: value`,
`key: [a, b]`, or `key:` followed by `- item` lines (indented or not), then `---`. A key is letters, digits, `-` and
`_`. A value is plain, single-quoted (`''` for a quote), or double-quoted (YAML's escapes), always closed on its line,
optionally followed by a comment.

- **`Value` and `List` write a value so it reads back as it was:** plain when it can be (`status: draft`,
  `date: 2026-12-01`, `path: C:\Users\alex`), otherwise single-quoted with `'` doubled. A plain value can't start with
  `[ ] { } , # & * ! | > ' " % @` or a backtick, or with `- `, `? ` or `: `; can't contain `: ` or ` #`; can't end with
  `:`; has no space at either end. A list item also can't contain `, [ ] { }` or start with `:`. **Always one line:**
  line breaks (CRLF counted once), tabs and characters YAML can't print become spaces. An empty value is `''`. No value
  is typed: `yes`, `null` and `2026-12-01` are text to every reader here. `Line` throws for a key outside the subset.
- **`Check` names each problem** with its line number in the file (the opening `---` is line 1), its key, the line,
  what's wrong in plain words, and the line as it should be when the fix is obvious: the value quoted as `Value` would
  write it (a double-quoted Windows path, `"C:\Users"`, becomes the path as typed; a list with an empty item loses
  the empty item). **A quoted value that doesn't read** (text after its closing quote, or never closed) that starts
  and ends with the same quote keeps that pair as its wrapper: the inside is single-quoted with every `'` doubled
  (`'built GJ's request'` to `'built GJ''s request'`, `"say "hi" now"` to `'say "hi" now'`), and a ` # comment` after
  the closing quote stays a comment (Dec 2026; before, the whole value was quoted, so the outer quotes became text).
  Otherwise the whole value is quoted, so it reads back as typed (`'strange test` to `'''strange test'`). **No fix is offered** for a value carried onto a second line, a block value (`|`, `>`), a nested
  map, a key given twice, a list item with no key above it, a line that isn't `key: value`, a key outside the subset,
  or a header whose `---` is never closed. Valid YAML outside the subset is reported too, on purpose: a folded value or
  a nested map is misread by the tools' single-line readers, two of which guard what may be shared. A file without a
  header has no problems.
- **`Repair`** re-writes each line `Check` has a fix for, keeping every other byte (line endings, a byte order mark),
  and checks the result again: `Fixed` is what it changed, `Left` what's still wrong. A value meant as a list but
  written badly (`[DRAFT] - not yet sent`) becomes one quoted string, which reads as it looked.
- **`Read`** gives each key's value unquoted (`''` as `'`, double-quoted escapes undone, a trailing comment left off),
  each list's items (a list's value is its items joined with `, `), the keys in order, and the body after the header.
  Keys match without regard to case; a key given twice keeps its last value. Lenient: a line that doesn't read gives
  its raw value; a file with no header, or one never closed, is all body.

**Tested against a real YAML parser** (YamlDotNet, in the test project only): for thousands of generated values and
lists, what `Value` and `List` write, YamlDotNet reads back the same; for 20,000 generated lines, whatever `Check`
passes, YamlDotNet parses to what `Read` returns, and whatever `Repair` fixes, it then parses. YamlDotNet reads `:`
straight after a quoted list item as a map's value, so a list item starting with `:` is always quoted. A corpus of
headers in a folder's shapes (made-up values) reads cleanly and as YAML does.

### Tiers

**v0.1 (10 Dec 2026).** An instruction file (a rules file, a prep prompt, a style) in up to three tiers beside the
owner's own, so a kit can ship base rules that its updates replace while the owner's file holds only their additions.

```csharp
using BackgroundTools.Tiers;

var tiers = Tiers.Read("config/rules/library.md");     // kit, layers, owner: each (Who, Path, Text)
var text = Tiers.ReadComposed("config/rules/library.md");
Tiers.KitPath("config/rules/library.md");              // config/rules/library.kit.md
```

| Tier | File | Whose |
|---|---|---|
| `kit` | `X.kit.md` | A kit's base, replaced when the kit updates |
| a layer's word | `X.<word>.md` (the word: lower-case letters, digits, hyphens), alphabetically | An organisation's layer |
| `owner` | `X.md` | The owner's additions: read last, and winning where they differ |

- **`Find(path)`** lists the tiers that exist, in that order, without reading them; **`Read(path)`** reads them and
  **succeeds when any one exists** (the owner's file alone, as before tiers; the kit's alone, when the owner has none),
  else throws `FileNotFoundException` naming the owner's file; **`TryRead`** returns null instead.
- **Never a tier:** a copy beside a file (`X.md.new`, `X.kit.md.local`), or a word that names one (`new`, `local`,
  `old`, `bak`, `pre-tiers`), or more than one word (`X.a.b.md`), or a word with a capital.
- **`Compose(tiers)`:** one tier is its text exactly as read (a byte order mark left off, line endings kept), so a file
  without tiers reads as it always did. More than one: each under its heading, `## The kit's base rules`,
  `## The organisation's rules`, `## The owner's rules: where they differ from anything above, these win. A base rule
  named under 'Not for me' doesn't apply.`, separated by a blank line, with LF line endings.
- **Who reads it:** right-hand (its `tiers` commands and `check`), and from its phase 2 the tools that read
  instruction files (meeting-preps, meeting-summaries, claude-headless), so all of them find and frame the tiers alike.

### Pause (v0.1, 11 Dec 2026)

**One switch for everything that acts.** `right-hand pause` writes one small file (`%EA_LOCAL%\pause.json`, named by the
top-level `pause_file` setting beside `journal_file`), and every tool's write door reads it before it writes or sends.
Reading, filing and drafting carry on; nothing acts in the owner's name. The reader is in `WinBackground.Portable`
(namespace `WinBackground`); the writer, `PauseFile`, is in `WinBackground` (it takes a `NamedLock`).

```csharp
var pause = Pause.Read(settings.PauseFile, log);           // never throws; null or no file: not paused
var gate  = pause.For("mail-triage", DateTimeOffset.Now);
if (gate.Holds(Actor.Auto)) { /* held: raise it, write nothing */ }
if (pause.WasPaused("mail-triage", received) is { } w) { /* arrived while paused: raise it, never act on it */ }

PauseFile.Pause(path, tools: null, now, until: leaveEnds, reason: "leave", hard: false);   // right-hand pause
PauseFile.Resume(path, tools: ["calendar-room-booking"], now);                            // right-hand resume --tool ...
```

| Member | What it does |
|---|---|
| `Actor.Auto`, `Actor.Hand` | Who's behind a write: the tool on its own, or a person who ran a command with `--yes`. `Name()` gives `auto`/`hand` (the journal's `by`); `ActorText.Parse` reads them |
| `Pause.Read(path, log)` | **Never throws.** Null, empty or no file: not paused. A file that's there but won't read (not JSON, not UTF-8, another version, a time with no offset) is `IsBroken`, logged once, and **holds every write, by hand too** (fail closed) |
| `pause.For(tool, now)` → `PauseGate` | The strongest pause in force over the tool (`all` or its own): hard over soft, then the later end. `Paused`, `Hard`, `Scope`, `Entry` (since, until, reason), `Problem` |
| `gate.Holds(actor)` | Soft: only `Auto` is held. Hard or broken: both |
| `gate.Note(actor, now, zone)` | The line to print: "Paused (all) since Wed 16 Dec 17:30, until Mon 4 Jan 09:00: leave: held, nothing sent."; "...: this goes because you ran it by hand."; hard: "... `right-hand resume` first."; broken: "The pause file can't read ...: nothing is written until it reads. `right-hand resume` rewrites it." `Describe` is the same without the outcome, for a log |
| `pause.WasPaused(tool, at)` → `PauseWindow?` | The window (in force, or in the 90-day history) that covered a past moment: for "arrived while paused" |
| `pause.Active(now)` | Every pause in force, for `pause status` |
| `PauseFile.Pause / Resume / Change` | Read, change, write under one lock (`Local\{folder}-{stem}`, `my-right-hand-pause`), replaced through `AtomicFile`. A scope already paused keeps its `since`. `Resume` with no tools ends `all` and every tool's own pause; each ended window goes into the history. A broken file is set aside (`pause.broken-<stamp>.json`) and rewritten. Returns `PauseChange(State, Scopes, WasBroken)` |
| `Pause.SettingName`, `FileName`, `Capability` | `pause_file`, `pause.json`, `pause` |

```json
{
  "version": 1,
  "all": {"since": "2026-12-16T17:30:00+00:00", "until": "2027-01-04T09:00:00+00:00", "reason": "leave", "hard": false},
  "tools": {"calendar-room-booking": {"since": "...", "until": null, "reason": "rooms wrong this week", "hard": false}},
  "history": [{"scope": "b-tool", "from": "...", "to": "...", "reason": null, "hard": true}]
}
```

- **Times keep their offset** (ISO 8601 to the second); an `until` passes by itself (the gate compares the time) and the
  next write moves it into the history at its `until`. Windows older than 90 days go. UTF-8, no byte order mark,
  indented two spaces, LF, a newline at the end; tools in name order. Readers take no lock.
- **Ask per write, not per run**, so a pause taken mid-run stops the next write. Never gate reads, local files, commits,
  the review queue or notifications. A pause never undoes anything already written.

### Outbound (v0.1, 11 Dec 2026)

**One check before anything leaves**, on the exact text and files about to be sent (namespace
`BackgroundTools.Outbound`). Everything found holds the send; there's no warn level. It names what it found by an alias
or a rule, never the term, and the owner may override one finding on one send, by hand, on the record.

```csharp
var guard = OutboundGuard.LoadFolder(configFolder, new GuardOptions { OrgDomains = ["example.org"], OwnerFolder = folder });
var verdict = guard.Check(new OutboundMessage
{
    Tool = "teams-post", Channel = "teams-chat", Destination = topic, Recipients = members,
    Subject = null, Body = markdown, Attachments = [new OutboundFile { Name = "pack.pdf", Path = pdf, Source = md }],
    By = Actor.Hand,
});
var allowed = Allowances.From(allowTerms /* --allow-term */, allow /* --allow */);
if (!verdict.Clear(allowed)) { /* print verdict.PreviewLines(allowed); log verdict.LogLines(allowed); exit 2 */ }
```

**The settings: three tiers** (`GuardTiers.Find(configFolder)`), merged in order:

```
config/outbound-guard-kit.toml   the kit's, replaced on update: lists and switches only; never a term. Required
config/outbound-guard-<word>.toml  an organisation's layer (lower-case word; not kit, new, local, old, bak): its terms, internal hosts
config/outbound-guard.toml       the owner's: terms with aliases, extra markers, which personal data checks run. Optional
```

```toml
[[term]]                              # layers and the owner only
alias = "code name A"                 # required: what every tool prints in its place; unique; must not itself match a term
term = "Example"                      # required: the right spelling (given to prompts)
heard = ["exsample", "eggs ample"]    # how transcripts mis-hear it (given to prompts, matched)
patterns = ['\bex-?\d+\b']            # optional: anything words can't say; matched, never given to a prompt
why = "Need-to-know (owner, date)"

[personnel]
phrases = ["disciplinary", "grievance", "capability process", "performance improvement plan", "sickness absence"]
paths = ["team/", "me/", "reviews/"]  # a file sent or attached (or a Source) from under these folders of the owner's
sensitivity = ["personnel", "need-to-know", "confidential", "nda", "restricted"]   # a data-sensitivity: line naming one
remove_phrases = []                   # a later tier takes a phrase out

[drafts]
markers = ["[owner]"]                 # literal, anywhere, case ignored
patterns = []                         # regexes

[personal_data]                       # all | external | off; a later tier wins per key
ni = "all"
bank = "all"
card = "all"
phone = "external"
dob = "external"

[external]
hosts = ['\bintranet\.example\.org\b']   # the organisation's internal host names, held for anyone outside
```

The kit's tier as shipped is `src/Outbound/outbound-guard-kit.toml`, embedded as `OutboundGuard.KitTierText` for the
kit to write out. Lists from every tier add up (case ignored, no repeats).

**Fails closed.** `Load`/`LoadFolder` throw `OutboundGuardException` for a missing kit tier, any tier that's there but
won't read, a key it doesn't know, a value of the wrong kind, a pattern that won't compile, a term with no alias or no
term, two terms with one alias, an alias that matches a term, or a term in the kit's tier. The message names the file
(and for a parse error the line), **never what's on it, nor an unknown key's name** (it could be a term typed as a key).
A missing owner or layer tier is fine.

**Matching.** `term` and `heard` are whole words (no letter, digit or underscore touching either end), case ignored;
spaces inside match any run of white space, a line break included; invisible format characters (zero-width spaces,
soft hyphens, direction marks) are taken out first, so a term can't hide behind one. `patterns` are regexes, case
ignored. Every regex runs with a 2-second limit; one that runs out is a `guard` finding, which can't be overridden.

**The profile comes from the recipients**, not the caller: `Internal` when every address is in (or under) one of
`OrgDomains`; `External` when anyone's outside, an address has no domain, or there are none (unknown). `CheckKit` is the
third, `Kit`: all of external, plus the kit's literal terms (`KitTerms`, built by right-hand from the settings and the
directory as `OutboundTerms` was), email addresses, GUIDs, Teams ids and mobiles, after example.com addresses and the kit's
fictional names (`KitTerms.Allowed`) are blanked out; an address whose value is a kit term is one finding, not two.

| Kind (`FindingKind`) | What holds | `Id` (the override's handle) |
|---|---|---|
| `need-to-know` | A term, heard form or pattern, in any profile | the alias: `--allow-term "code name A"` covers every match |
| `personnel` | A phrase; a `data-sensitivity:` line naming a sensitive word (any line, frontmatter or body); a file from a personnel folder | `personnel-1`, ... |
| `secret` | Private key blocks; `AccountKey=`/`Password=` and the like; SAS `sig=`; JWTs; `Bearer` tokens; GitHub, Anthropic, OpenAI, AWS, Slack shapes; an Azure secret beside `client_secret` | `secret-1`, ... |
| `draft` | `[DRAFT]` in the subject or the first heading; `status: draft` in frontmatter; a marker or draft pattern | `draft` (all of them) |
| `personal-data` | NI numbers, sort code with account, card numbers (Luhn-checked), phone numbers, dates of birth beside "DOB", by `[personal_data]` and the profile | `personal-data-1`, ... |
| `internal-host` | `[external] hosts`, outside only | `internal-host-1`, ... |
| `kit` | The kit profile's terms and shapes | `kit-1`, ... |
| `unread` | An attachment it can't read: anything but text, markdown, HTML, `.docx`, `.pptx` (a PDF needs `Source`), or one that fails to open | `unread:pack.pdf` |
| `guard` | A check that ran out of time | `guard-1`, never overridable |

Numbers run in the order found (fields: subject, body, sources, attachments; then by position), so the same message
gives the same ids at the preview and at `--yes`.

**What a finding says.** `Label` (kind, alias or id, rule, where) is the only text for logs, the journal, review items
and notifications. `Preview` is the line with **every** match on it masked (`"... the █████ rollout ..."`), for the
console only. `Matched` is null for need-to-know, secrets and personal data; it's set only for kit terms and addresses
(kit-candidates' `--show` and `accepted:`), personnel phrases and drafts.

**Verdict.** `IsClear`; `Clear(allowed)`; `Open`, `Overridden`, `Unused` (an `--allow` that matched nothing);
`PreviewLines(allowed)` (with the flag that overrides each, by hand); `LogLines(allowed)`; `Overrides(allowed)` (one
`OverrideRecord` per handle: kind, handle, label, destination with terms redacted, SHA-256); `Sha256` of subject, body and
each attachment; `Profile`; `Destination` (redacted). **Allowances count only when `By` is `Actor.Hand`.**

**What's read.** `Subject`; `Body` (`TextFormat.Html` read as text: scripts, styles and comments out, link targets,
image sources, alt text and titles kept); each `OutboundFile` by its name's extension: its `Text`, else its `Source`
(the markdown a PDF was made from), else its `Bytes` or `Path` (`TextOf`: text kinds as UTF-8, HTML, `.docx` body,
headers, footers, notes, comments and title; `.pptx` through `Decks`); and each of `Sources` (the files the body *is*)
for its frontmatter only and its place. Leave out a file the body was only derived from.

**For prompts and printing** (the drafting-sees-need-to-know amendment):

| Member | What it gives |
|---|---|
| `PromptBlock(PromptUse.Summary \| Shareable \| Prep)` | "**Need-to-know terms.** These are the owner's need-to-know code names, with how transcripts mis-hear them: code name A: *Example* (also heard as *exsample*); ... Refer to one by its alias wherever these rules say it mustn't be named." and the use's line. Empty when there are no terms. Term, heard forms and alias; never patterns. Append it after the house rules and the style block |
| `PromptBlockRedacted()` | `[need-to-know terms: code name A, code name B]`: what a console shows in the block's place |
| `Redact(text)` | Each term, heard form or pattern match becomes `[alias]`; the rest kept exactly. Run anything printed or logged that could carry a term through it (a model's reply in an error line, left-out bullets, a review item's title). Never throws: a pattern that runs out of time withholds the whole text |
| `FindTerms(text)` | `TermHit(Alias, Line)` for each match: a group prep's check, by alias only |
| `Covers(word)`, `CoversPattern(regex)` | Whether a need-to-know name kept in another tool's settings (a literal; meeting-summaries' `never_terms` regex) is one of the guard's terms: found by it (case ignored, a heard form or plain plural counting), or, for a regex, matching a term or heard form. Yes or no, never which: `right-hand check`'s line for terms not yet moved into the guard |
| `Aliases`, `TermCount`, `Summary` | Counts and aliases only: what `right-hand guard terms` may print |

**What it can't catch:** paraphrase, initials, a mis-hearing nobody has added; personnel detail in plain words;
commercial figures; images, zips, a sharing link's target; the right content to the wrong colleague; sends outside the
tools; an override (recorded, not prevented).

### WriteDoor (v0.1, 11 Dec 2026)

**The one call a writing tool makes at its write door, per write** (namespace `BackgroundTools.WriteDoor`): the pause
gate first, then, for anything that sends text, the outbound guard.

```csharp
var door = WriteDoor.Open(new DoorOptions
{
    Tool = "teams-post",
    PauseFile = settings.PauseFile,                 // pause_file; null: never paused
    GuardFolder = settings.ConfigFolder,            // the guard's tiers; null: a tool that sends no text (pause only)
    Guard = new GuardOptions { OrgDomains = settings.OrgDomains, OwnerFolder = settings.Folder },
    Journal = journal, Queue = review?.Open(), Log = log,
    RaiseOutboundHeld = true,                       // false: the tool raises its own item for a held send
});
```

| Member | What it does |
|---|---|
| `WriteDoor.Open(options)` | Reads the guard's tiers once. **Never throws** for them: `GuardProblem` says why, it's logged, and every send is held |
| `door.Check(message, allow, what)` | A send: the pause (re-read every call), then the guard. `what` is the write as a noun ("post", "forward", "invite answer"), for the held item's count |
| `door.Check(actor, what)` | A write with no text to check (a calendar entry, an approval, a delete): the pause only |
| `door.ArrivedWhilePaused(received)` | The pause window that covered an event's arrival, or null: raise such an event, never act on it, even after the pause ends |
| `door.Guard` | The guard, for `PromptBlock`, `Redact`, `FindTerms` (null with no guard folder, or when it didn't read) |
| `pass.Go`, `pass.ExitCode` | True and 0; or false and **2, nothing sent** (right-hand-web's ledger reads 2 as "refused") |
| `pass.Reason` | `None`, `Paused`, `PauseUnreadable`, `GuardUnreadable`, `Findings` |
| `pass.Lines`, `pass.Say(console)`, `pass.Refuse(console)` | What the person sees: why it's held (findings masked, the `--allow` flag for each, by hand), or the soft pause it goes through and what's overridden. `Refuse` prints them and returns the exit code |
| `pass.Sent()` | After the send (or a send that may have reached Microsoft): one journal line per override, once |
| `pass.Verdict`, `pass.Gate` | The guard's verdict and the pause gate, for a tool that wants more |
| `WriteDoor.Capabilities` | `["pause", "outbound-guard"]` |

What the door records on its own:

- **The log:** every hold and every soft-pause by-hand write, safe lines only (kinds, aliases, ids, where).
- **`pause/held`** (unattended pause holds): one item per tool, `counts` by `what` kept current, title "mail-triage: 4
  forwards and 2 invite answers held while paused", `since`.
- **`outbound/held`** (unattended guard holds, unless `RaiseOutboundHeld = false`): one item per message (the same
  message held again on the next pass is the same item), title "teams-post: a post to <destination> held: need-to-know
  code name A", `findings` (labels), `sha256`, `destination` (redacted). A guard that won't read: one item per tool.
- **The journal** (`Sent()`): `what = "override"`, `by = "hand"`, `rule` = kind and handle ("need-to-know code name
  A", "secret secret-1"), `why` = the label, `subject` = the destination (redacted), `item` = the SHA-256,
  `sensitivity = private`.
- A by-hand hold raises nothing: the person is there, and exit 2 tells them.

## Adding the gates to a tool

1. **References:** `src\WriteDoor\WriteDoor.csproj` (it brings `Outbound`, `WinBackground`, `ActivityJournal` and
   `ReviewQueue`). A tool that only needs to read the pause can reference `WinBackground` alone.
2. **Settings:** accept the top-level `pause_file` (usually from the base, like `journal_file`) and `org_domains` (a
   list); the guard's tiers are found in the tool's config folder (`--config`'s folder). A tool that checks its
   top-level keys must accept both.
3. **One door per run**, opened after the settings load. **One `Check` per write, right before it**, never once per run.
4. **Who:** `Actor.Hand` for a command run with `--yes` by a person; `Actor.Auto` for rules, watchers, schedules, `auto`
   modes, and a call from another tool that runs unattended (teams-post takes `--by auto|hand`, default `hand`).
5. **Overrides:** `--allow-term ALIAS` and `--allow ID`, each repeatable, only with `--yes`; pass them as
   `Allowances.From(...)`. Never from settings. The kit puts `*--allow*` in `.claude/settings.json`'s `ask` list.
6. **On a hold:** `return pass.Refuse(Console.Error);` (exit 2) by hand; unattended, skip the write and carry on with the
   run (the door has logged and raised it). **After a send:** `pass.Sent()`.
7. **Arrived while paused** (event tools): `door.ArrivedWhilePaused(received)` before acting on an event; raise it rather
   than act, even after the pause has ended. Quiet tidying that tells no one may go ahead on resume.
8. **Anything printed or logged that could carry a term** (a model's reply, a subject quoted in an error):
   `door.Guard?.Redact(text)`.
9. **Capabilities:** add `pause` (and `outbound-guard`, if it sends text through the guard) to the tool's entry in the
   kit's manifest from the version that adopts the door, and print `WriteDoor.Capabilities` from a `capabilities`
   command if the tool has one, so `right-hand pause status` can name the tools that don't honour it.
10. **Tests:** against the tool's fake Graph handler: paused, zero writes and the `pause/held` item; a by-hand `--yes`
    goes when soft and exits 2 when hard; a fixture term held with exit 2 and zero POSTs; an override sends once and
    journals; then search the tool's log, journal, review items and console for the fixture term: it must be absent.

```csharp
// teams-post, post: the whole of its door
var message = new OutboundMessage { Tool = "teams-post", Channel = "teams-chat", Destination = chat.Topic,
    Recipients = chat.Members, Body = text, Attachments = files, By = by };
var pass = door.Check(message, Allowances.From(o.AllowTerms, o.Allow), what: "post");
if (!pass.Go)
    return pass.Refuse(Console.Error);
pass.Say(Console.Out);
await graph.PostAsync(...);
pass.Sent();

// calendar-work-location: a write with no text worth guarding
if (!door.Check(Actor.Auto, what: "work-location entry").Go)
    continue;                                    // held: logged and counted; re-derived next run
```

## Using it from a tool

Tools reference these libraries as a **sibling checkout**: clone this repo next to the tool's repo, and add project references.

```
source/repos/
  background-tools-lib/   <- this repo
  my-tool/
    src/MyTool/MyTool.csproj
```

```xml
<ItemGroup>
  <ProjectReference Include="..\..\..\background-tools-lib\src\M365Graph\M365Graph.csproj" />
  <ProjectReference Include="..\..\..\background-tools-lib\src\WinBackground\WinBackground.csproj" />
</ItemGroup>
```

A project that references `WinBackground` has to target `net11.0-windows` too. In a GitHub workflow, check out both repositories side by side (`actions/checkout` with `path:`).

## Test temp space: `tests/Shared/TestTemp.cs`

**One source file every tool's test projects link, so their tests leave nothing in `%TEMP%` (7 Dec 2026).** Each run of a test assembly gets one folder, `%TEMP%\tool-tests\<test assembly name>\<yyyyMMdd-HHmmss>-<pid>\`; every folder and file a test asks for goes under it, and it's removed when the run ends. Not a library and not a package: nothing under `src\` uses it and no exe contains it.

**Adopting it is one line in the test project** (the tools' `Directory.Build.props` already set `$(BackgroundToolsLib)` to this checkout):

```xml
<ItemGroup>
  <Compile Include="$(BackgroundToolsLib)tests\Shared\TestTemp.cs" Link="TestTemp.cs" />
</ItemGroup>
```

The file brings its own xunit v3 assembly fixture and module initialiser, and a `global using` for its namespace (`BackgroundTools.Testing`), so there's nothing else to wire up. Then the project's own temp sites move to it, and one test checks they stay moved:

```csharp
public class TempUseTests
{
    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is() => TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);
}
```

| Member | What it does |
|---|---|
| `TestTemp.NewFolder(string label = "")` | A new, empty folder, created: `<run>\<label>-<12 hex>`. Keep the label short (an Edge profile in it has deep paths of its own) |
| `TestTemp.NewFile(string name)` | A path for a loose file, `<run>\files\<12 hex>-<name>`; its folder exists, the file isn't created |
| `TestTemp.RunFolder` | This run's folder, for a path that mustn't exist yet (`Path.Combine(TestTemp.RunFolder, "x-" + guid)`) or a pure path test |
| `TestTemp.Delete(string path)` | Deletes a folder or file: clears read-only (git's objects), removes a link or junction without following it, three tries (100 ms, 300 ms), then leaves it without an error for the end of the run. True when it's gone. Under `TOOL_TESTS_KEEP=1`, anything in the run's folder is kept |
| `TestTemp.RealTemp` | The real `%TEMP%`, captured before the redirect (for a test that checks nothing reaches it) |
| `TestTemp.Temp`, `TestTemp.ProcessTemp` | Where `TMP` and `TEMP` point (`<run>\temp`), and what the system says now |
| `TestTemp.AssertNoDirectTempUse(string testProjectFolder)` | Fails if any `.cs` in the project (bin and obj aside) other than `TestTemp.cs` calls `GetTempPath`, `CreateTempSubdirectory` or `GetTempFileName`, naming file and line |
| `TestTemp.ProjectFolder` | The test project's folder: the nearest above the test binary holding `<assembly name>.csproj` |

- **`TMP` and `TEMP` point at `<run>\temp`** from before the first test, so whatever the code under test or a child process (git, Edge, Python, a helper exe) asks the system's temp folder for is in the run's folder too, and goes with it.
- **The guard:** the assembly fixture deletes the run's folder after the last test and, if it can't within 10 s, throws, naming up to ten paths left. xunit v3 reports that as a Test Assembly Cleanup Failure and the run exits non-zero. Fix the test that leaves something held; don't delete by hand.
- **The end of the run waits up to 10 s for a held file** (8 Dec 2026), because after Edge closes its child processes hold `<guid>.tmp` files in the run's temp folder for a second or two, which failed runs whose tests had all passed. It tries again every 250 ms only while something is held (a clean run doesn't wait), and if that took over a second the run prints `TestTemp: the run's folder took 2.0 s to remove (9 tries): ...`. Tests that start Edge needn't add a wait of their own; one already in a repo is harmless and can go when the repo is next touched. `TestTemp.Delete` keeps its own quick three tries.
- **A killed run** leaves its folder; the first run of the same assembly more than 24 hours later deletes it. The sweep takes only folders directly in its own `tool-tests\<assembly name>\`, named `<yyyyMMdd-HHmmss>-<pid>`, not links, and not its own; a held one is left for the next run. It never touches anything else in `%TEMP%`, nor any other assembly's folder, nor an older layout.
- **`TOOL_TESTS_KEEP=1`** keeps the run's folder to look at: `TestTemp.Delete` does nothing inside it, the guard is skipped, the run prints where the folder is, and a run more than a day later sweeps it.
- **The pin.** A tool's CI checks this repo out at `BACKGROUND_TOOLS_LIB_REF`: a repo that links the file needs that at a commit that has it (this file's first commit, or later). Moving the pin also moves the library code the tool's exe is built from, so do it in a commit whose tests run against the newer library.
- **It's internal**, so two test assemblies that both link it, one referencing the other, don't clash. Don't name a namespace `TestTemp` (inside it, `TestTemp` would mean the namespace): this repo's own tests are `BackgroundTools.Testing.Tests` for that reason.
- **Its own tests** are `tests/TestTemp.Tests`, here once, not in each tool.

## Adopting quieter notifications (Dec 2026)

**What a tool gets just by being rebuilt**, with no change of its own: every notification recorded (`NotificationRecord`); Edge launches that wait up to 2 minutes for a profile in use, and closes that return once the profile is free; the token cache's lock, its second look before "No cached sign-in" and the log line saying what it found; People First's 45-second sign-in just after a wake, and `SignInTimedOutException`; named file errors from the review queue, the activity journal, the job queue and the token cache. **A tool's own test** that expects exactly `SignInNeededException` from People First for a timeout now gets `SignInTimedOutException` (use `Assert.ThrowsAnyAsync<SignInNeededException>`, or the new type).

**What takes a few lines** (`using WinBackground;`):

1. **The window, once, after reading the settings.** `settle_minutes` is a top-level setting, usually in the base config; a tool that checks its top-level keys must accept it.

   ```csharp
   Settling.Configure(rawSettings, configPath);   // the merged top-level TomlTable; absent is 5 minutes, 0 turns it off
   ```

2. **A scheduled job: wrap the work, add the note where it notifies.** The work must let its failure out (a catch that notifies inside it has to move outside `Settle`, or rethrow), and take its own locks (the run lock, the Edge profile) inside, so they're free while it waits.

   ```csharp
   try
   {
       await Settle.RunAsync(() => Runner.RunAsync(config, cancel), log, new SettleOptions { What = "sync" }, cancel);
       // or, synchronous: Settle.Run(() => Sync.Run(config), log, new SettleOptions { What = "sync" });
   }
   catch (Exception error)
   {
       log($"sync failed: {FailureText.Line(error)}{Settle.Note(error)}");
       Toast.Notify("my-tool: sync failed", [error.Message + Settle.Note(error)]);
   }
   ```

3. **A watcher: the same around each pass** (it then retries inside its loop while settling), or, to keep its loop as it is, hold the failure and let the next pass decide:

   ```csharp
   await Settle.RunAsync(() => PassAsync(cancel), log, new SettleOptions { What = "pass" }, cancel);

   catch (Exception error) when (Settle.Hold(error, log))
   {
       // held just after a wake: not notified, not counted towards the third-failure rule
   }
   ```

4. **A state file the tool replaces itself:** the replace retried and named.

   ```csharp
   AtomicFile.Write(path, bytes, "my-tool's record of kept mail");   // or AtomicFile.Replace(temp, path, what)
   ```

5. **The "run failed" log line:** `FailureText.Line(error)` instead of `$"{error.GetType().Name}: {error.Message}"`, so an access denied that names no file says which method it came from.

**In a tool's tests**, give `Settle` a fake clock and wake rather than the machine's: `new SettleOptions { Settling = new Settling(fakeWakes, () => now, TimeSpan.Zero), Delay = (wait, _) => { now += wait; return Task.CompletedTask; } }`, where `fakeWakes` is an `IWakeSource` returning the wake time. A held line in a tool's log ("settle: held, not notified: ... just after waking") is the retry working, not a fault.

## Building

Needs the .NET 11 SDK (`global.json` pins 11.0.100, rolling forward to later feature bands). Tests use xunit v3 on the Microsoft Testing Platform.

```
dotnet build -c Release
dotnet test -c Release
```

`tests/M365Graph.Tests` has one live test against the real Graph, skipped unless `M365GRAPH_LIVE_CACHE` names a token cache file (and `M365GRAPH_LIVE_TENANT` its tenant). It copies the file first and works on the copy, silently only, and reads only `/me`.

`tests/LockHelper` is a small console used by the lock, `Shell.Run`, `Shell.StartDetached` and Outlook-slot tests as another process (`outlook-slot <folder>` holds one of M365Graph's slots until told to release it or exit). CI also publishes it with Native AOT and runs `async` (the locks) and `aot-smoke` (the PyCompat, WinBackground and M365Graph additions of 13 Nov 2026, with a fake Graph handler and no network, ReviewQueue and ActivityJournal on a temporary folder, RepoCommit on a temporary repository, Decks on a deck built in memory, Frontmatter on a broken header (a quoted value's wrapper kept), `TaskChangeException`'s report, and the quieter-notifications pieces of Dec 2026: the System event log and the logon read through P/Invoke, `Settle` on a fake clock, `AtomicFile`, the notification record and the token cache's lock; and Graph's throttling of 3 Dec 2026: an hour's `Retry-After` waited a minute a try, then held by `Settle`; and the shared Outlook cap: a slot file held, refused when full, given back; and a `BatchGetAsync` of three messages on two slots, sent two then one; and a run that slept 85 minutes mid-retry settled from the wake, its guard counting time awake; and, of 7 Dec 2026, an address with a carriage return refused with nothing sent, and `AwakeClock.AsleepNote`; and, of 8 Dec 2026, `Shell.StartDetached` reporting a child that exits 2 at once; and, of 11 Dec 2026, the pause file written and read, the outbound guard on its tiers and the write door holding a send) under AOT.

`tests/PyCompat.Tests/MergedTests.cs` holds the ports' tests for the merged helpers and the checks against the Python-generated tables; one compares `PyPath.Resolve` with `pathlib` and is skipped where `python` isn't on the `PATH`.

`tests/EdgeHelper` is the same for Edge: the child process for the "Edge dies with the process that started it" test, and the Native AOT check of `EdgeDevTools` and `PeopleFirstClient`, which CI publishes and runs against Edge on a throwaway profile (`smoke`: a `data:` page only, no network). Its `people-first` command is the live read-only comparison with Python; it prints only names, statuses and counts.

`tests/EdgeDevTools.Tests` runs the real Edge, headless, on new empty profiles in the run's test temp folder (skipped where Edge isn't installed). `tests/PeopleFirstClient.Tests` has the Python library's 9 tests ported, the sign-in paths against a fake browser, `PostAsync`'s answers and failures (each sent once, never resent), and two tests against Python itself (lock names, including this machine's People First profile path, and the mutex held by each side in turn), skipped unless Python and checkouts of `people-first-client` and `win-background` are found (`PEOPLE_FIRST_PYTHON`, `PEOPLE_FIRST_CLIENT_SRC`, `WIN_BACKGROUND_SRC`, or the usual places). Native AOT publishing needs the Visual Studio C++ build tools; from Git Bash, put `C:\Program Files (x86)\Microsoft Visual Studio\Installer` on the `PATH` so the SDK can find them.

## Licence

None yet. Until there is one, all rights are reserved.
