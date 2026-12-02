using System.Diagnostics;

namespace EdgeDevTools.Tests;

/// <summary>Fix 3 (Dec 2026): a launch waits for a profile another Edge has open, rather than giving up at once, and a
/// close returns only once the profile is free. Edge's lockfile is held here as Edge holds it (open for writing,
/// shared for reading only); the browser itself is a fake transport.</summary>
public sealed class ProfileWaitTests : IDisposable
{
    private readonly string profile = Directory.CreateTempSubdirectory("edge-wait-test-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string LockFile => Path.Combine(profile, "lockfile");

    public void Dispose()
    {
        try
        {
            Directory.Delete(profile, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private FileStream HoldLockFile() => new(LockFile, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);

    [Fact]
    public async Task A_launch_waits_for_a_profile_held_for_three_seconds_then_starts()
    {
        var log = new List<string>();
        var held = HoldLockFile();
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            await held.DisposeAsync();
        }, Cancel);
        var clock = Stopwatch.StartNew();
        await using var browser = await EdgeBrowser.LaunchAsync(new EdgeLaunchOptions
        {
            UserDataDir = profile,
            TransportFactory = (_, _) => new FakeTransport(),
            ProfilePoll = TimeSpan.FromMilliseconds(200),
            Log = log.Add,
        }, Cancel);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(30));
        Assert.Equal("edge: the profile is in use; waiting up to 2 minutes", log[0]);
        Assert.StartsWith("edge: the profile is free after ", log[1]);
    }

    [Fact]
    public async Task A_profile_held_past_the_wait_fails_as_before()
    {
        using var held = HoldLockFile();
        var created = false;
        var error = await Assert.ThrowsAsync<EdgeLaunchException>(() => EdgeBrowser.LaunchAsync(new EdgeLaunchOptions
        {
            UserDataDir = profile,
            TransportFactory = (_, _) =>
            {
                created = true;
                return new FakeTransport();
            },
            ProfileWait = TimeSpan.FromSeconds(1),
            ProfilePoll = TimeSpan.FromMilliseconds(200),
        }, Cancel));
        Assert.Contains("already open in another Edge", error.Message);
        Assert.Contains("still after 1 seconds", error.Message);
        Assert.False(created);
        Assert.True(WinBackground.Transient.Is(error));
    }

    [Fact]
    public async Task No_wait_fails_at_once()
    {
        using var held = HoldLockFile();
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<EdgeLaunchException>(() => EdgeBrowser.LaunchAsync(new EdgeLaunchOptions
        {
            UserDataDir = profile,
            TransportFactory = (_, _) => new FakeTransport(),
            ProfileWait = TimeSpan.Zero,
        }, Cancel));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task A_close_after_a_kill_waits_for_the_lockfile()
    {
        var browser = await EdgeBrowser.LaunchAsync(new EdgeLaunchOptions
        {
            UserDataDir = profile,
            TransportFactory = (_, _) => new FakeTransport { Answer = (method, _, _) => method == "Browser.close" ? null : "{}" },
        }, Cancel);
        // Edge's children still hold the profile for a moment after the browser process has gone.
        var held = HoldLockFile();
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            await held.DisposeAsync();
        }, Cancel);
        var clock = Stopwatch.StartNew();
        await browser.CloseAsync();
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1.2), $"closed after {clock.Elapsed}");
        Assert.False(EdgeProfile.IsOpen(profile));
    }
}
