using System.Diagnostics;
using M365Graph;

namespace WinBackground.Tests;

/// <summary>M365Graph's Outlook cap across processes (3 Dec 2026), here because LockHelper (a Windows exe) is the other
/// process: three tools holding the three slots keep a fourth waiting; a tool killed while holding one (a scheduled
/// run stopped at its time limit) gives it back as its process ends; a slot released by its tool is free at once.</summary>
public sealed class OutlookSlotProcessTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly string folder = Path.Combine(Path.GetTempPath(), "outlook-slots-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> helpers = [];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private OutlookLimiter Here(TimeSpan maxWait) =>
        new(folder) { MaxWait = maxWait, Poll = (TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40)) };

    [Fact]
    public async Task Three_other_processes_holding_slots_keep_a_fourth_waiting_until_one_lets_go()
    {
        var holders = new List<Process>();
        for (var i = 0; i < 3; i++)
        {
            var holder = StartHelper();
            Assert.Equal("held", await ReadLine(holder));
            holders.Add(holder);
        }

        // A fourth process can't have one, and nor can this one.
        var fourth = StartHelper();
        Assert.Equal("busy", await ReadLine(fourth));
        var log = new List<string>();
        Assert.Null(await Here(TimeSpan.FromMilliseconds(300)).EnterAsync("GET /me/events", log.Add));
        Assert.Contains(log, line => line.Contains("going ahead without one", StringComparison.Ordinal));

        // One tool releases its slot: a waiter here gets it.
        var waiting = Here(Patience).EnterAsync("GET /me/events");
        await holders[0].StandardInput.WriteLineAsync("release");
        Assert.Equal("released", await ReadLine(holders[0]));
        using var got = await waiting.WaitAsync(Patience, Cancel);
        Assert.NotNull(got);
    }

    [Fact]
    public async Task A_process_killed_while_holding_a_slot_gives_it_back()
    {
        var holders = new List<Process>();
        for (var i = 0; i < 3; i++)
        {
            var holder = StartHelper();
            Assert.Equal("held", await ReadLine(holder));
            holders.Add(holder);
        }
        var waiting = Here(Patience).EnterAsync("GET /me/calendarView");
        await Task.Delay(200, Cancel);
        Assert.False(waiting.IsCompleted);

        // As Task Scheduler stops a run at its time limit: no clean-up of its own.
        holders[1].Kill();
        await holders[1].WaitForExitAsync(Cancel).WaitAsync(Patience, Cancel);
        using var got = await waiting.WaitAsync(Patience, Cancel);
        Assert.NotNull(got);

        // And one that exits on its own while holding one, the same.
        await holders[2].StandardInput.WriteLineAsync("exit");
        await holders[2].WaitForExitAsync(Cancel).WaitAsync(Patience, Cancel);
        var again = StartHelper();
        Assert.Equal("held", await ReadLine(again));
    }

    private Process StartHelper()
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "LockHelper.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        info.ArgumentList.Add("outlook-slot");
        info.ArgumentList.Add(folder);
        var process = Process.Start(info) ?? throw new InvalidOperationException("Couldn't start LockHelper.");
        helpers.Add(process);
        return process;
    }

    private static async Task<string?> ReadLine(Process process) =>
        await process.StandardOutput.ReadLineAsync(Cancel).AsTask().WaitAsync(Patience, Cancel);

    public void Dispose()
    {
        foreach (var helper in helpers)
        {
            try
            {
                if (!helper.HasExited)
                    helper.Kill();
                helper.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
            }
            helper.Dispose();
        }
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }
}
