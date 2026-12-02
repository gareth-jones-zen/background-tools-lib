using System.Diagnostics;
using System.Net.Http;
using System.Text;
using Microsoft.Identity.Client;
using WinBackground;

namespace M365Graph.Tests;

/// <summary>Fix 4 (Dec 2026): readers of the shared token cache wait while it's being written, look again before
/// saying there's no sign-in, and log what they found. On 30 Nov 2026 a watcher read the cache while another program
/// was rewriting it and notified "no cached sign-in" for nothing.</summary>
public class CacheWaitTests : Temp
{
    private string CachePath => Path.Combine(Folder, "msal-cache.json");

    [Fact]
    public void A_read_waits_for_a_write_in_progress_and_reads_it_whole()
    {
        File.WriteAllText(CachePath, "{\"v\": 1}");
        using var taken = new ManualResetEventSlim();
        var writer = new Thread(() =>
        {
            using var mutex = new Mutex(false, @"Local\" + TokenCacheFile.LockName(CachePath));
            mutex.WaitOne();
            File.WriteAllText(CachePath, "{\"v\": ");   // half-written, as a writer that didn't replace atomically would leave it
            taken.Set();
            Thread.Sleep(1000);
            File.WriteAllText(CachePath, "{\"v\": 2}");
            mutex.ReleaseMutex();
        });
        writer.Start();
        taken.Wait(TestContext.Current.CancellationToken);
        var clock = Stopwatch.StartNew();
        var read = TokenCacheFile.Read(CachePath);
        Assert.Equal("{\"v\": 2}", Encoding.UTF8.GetString(read!));
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(0.5), $"read after {clock.Elapsed}");
        writer.Join();
    }

    [Fact]
    public void A_write_takes_the_lock_and_leaves_it_free()
    {
        Assert.True(TokenCacheFile.Write(CachePath, "{\"v\": 3}"u8.ToArray()));
        using var mutex = new Mutex(false, @"Local\" + TokenCacheFile.LockName(CachePath));
        Assert.True(mutex.WaitOne(0));
        mutex.ReleaseMutex();
        Assert.StartsWith("m365-token-cache-", TokenCacheFile.LockName(CachePath));
        Assert.Equal(TokenCacheFile.LockName(CachePath), TokenCacheFile.LockName(CachePath.ToUpperInvariant()));
    }

    [Fact]
    public void Describe_says_what_the_file_holds_and_never_a_token()
    {
        Assert.Equal("cache file absent", TokenCacheFile.Describe(CachePath));
        File.WriteAllText(CachePath, "{\"Account\": {}, \"AccessToken\": {\"k\": {\"secret\": \"tok\"}}}");
        Assert.StartsWith("present, ", TokenCacheFile.Describe(CachePath));
        Assert.Contains("no accounts, written ", TokenCacheFile.Describe(CachePath));
        File.WriteAllText(CachePath, "{\"Account\": {\"a\": {}}}");
        Assert.Contains(", 1 account, written ", TokenCacheFile.Describe(CachePath));
        Assert.DoesNotContain("tok", TokenCacheFile.Describe(CachePath));
        File.WriteAllText(CachePath, "not json");
        Assert.Contains("unreadable (InvalidDataException)", TokenCacheFile.Describe(CachePath));
    }

    [Fact]
    public async Task An_account_missing_for_a_moment_is_found_on_the_second_look()
    {
        var msal = new FakeMsal { Cache = "present, 14 KB, no accounts, written 12:35:01" };
        msal.Silent.Enqueue(() => null);
        msal.Silent.Enqueue(() => Fake.Token("found"));
        var waits = new List<TimeSpan>();
        var log = new List<string>();
        var token = await Fake.SignIn(msal, waits).TokenAsync(new GraphClientOptions(), ["Mail.ReadWrite"], null, log.Add, CancellationToken.None);
        Assert.Equal("found", token);
        Assert.Equal([TimeSpan.FromSeconds(2)], waits);
        Assert.Equal(1, msal.Reloads);
        Assert.Equal("sign-in: no account in the token cache (present, 14 KB, no accounts, written 12:35:01); reading it again in 2 s", log[0]);
        Assert.Equal("sign-in: found the account on reading the token cache again, after 2 s", log[1]);
    }

    [Fact]
    public async Task A_cache_gone_throughout_is_no_sign_in_after_about_seven_seconds_saying_absent()
    {
        var msal = new FakeMsal { Cache = "cache file absent" };
        var waits = new List<TimeSpan>();
        var log = new List<string>();
        var error = await Assert.ThrowsAsync<SignInNeededException>(() =>
            Fake.SignIn(msal, waits).TokenAsync(new GraphClientOptions { SignInHint = "Sign in." }, ["Mail.ReadWrite"], null, log.Add, CancellationToken.None));
        Assert.StartsWith("No cached sign-in for Mail.ReadWrite", error.Message);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)], waits);
        Assert.Equal(3, msal.SilentCalls);
        Assert.Equal("sign-in: still no account in the token cache after 7 s (cache file absent)", log[^1]);
        Assert.True(Transient.Is(error));
    }

    [Fact]
    public async Task Someone_at_the_console_is_not_kept_waiting()
    {
        var msal = new FakeMsal { Interactive = () => Fake.Token("browser") };
        var waits = new List<TimeSpan>();
        Assert.Equal("browser", await Fake.SignIn(msal, waits, unattended: false).TokenAsync(new GraphClientOptions(), null, null, _ => { }, CancellationToken.None));
        Assert.Empty(waits);
        Assert.Equal(0, msal.Reloads);
    }

    [Fact]
    public void A_cache_file_that_vanishes_for_a_moment_is_waited_for()
    {
        File.WriteAllText(CachePath, "{\"v\": 1}");
        var sleeps = 0;
        var binding = new CacheBinding(CachePath, _ =>
        {
            if (++sleeps == 3)
                File.WriteAllText(CachePath, "{\"v\": 2}");
        });
        var cache = new FakeSerializer();
        binding.Load(cache);
        Assert.Equal(["{\"v\": 1}"], cache.Loaded);
        File.Delete(CachePath);   // mid-replace
        binding.Load(cache);
        Assert.Equal(3, sleeps);
        Assert.Equal(["{\"v\": 1}", "{\"v\": 2}"], cache.Loaded);
    }

    [Fact]
    public void A_cache_file_gone_for_good_keeps_what_was_read()
    {
        File.WriteAllText(CachePath, "{\"v\": 1}");
        var sleeps = 0;
        var binding = new CacheBinding(CachePath, _ => sleeps++);
        var cache = new FakeSerializer();
        binding.Load(cache);
        File.Delete(CachePath);
        binding.Load(cache);
        Assert.Equal(20, sleeps);   // 5 seconds, a quarter second at a time
        Assert.Single(cache.Loaded);
    }

    [Fact]
    public void A_cache_file_never_there_is_not_waited_for()
    {
        var sleeps = 0;
        new CacheBinding(CachePath, _ => sleeps++).Load(new FakeSerializer());
        Assert.Equal(0, sleeps);
    }

    [Fact]
    public void A_reload_reads_the_file_again_even_if_it_looks_the_same()
    {
        File.WriteAllText(CachePath, "{\"v\": 1}");
        var binding = new CacheBinding(CachePath, _ => { });
        var cache = new FakeSerializer();
        binding.Load(cache);
        binding.Load(cache);
        Assert.Single(cache.Loaded);
        binding.Reload();
        binding.Load(cache);
        Assert.Equal(2, cache.Loaded.Count);
    }

    [Fact]
    public void Sign_in_and_delivery_failures_are_marked_for_Settle()
    {
        Assert.Equal(TransientKind.SignIn, Transient.Kind(new SignInNeededException("No cached sign-in for Mail.ReadWrite")));
        Assert.False(Transient.Is(new GraphDeliveryUnknownException("POST", "/me/events", new HttpRequestException(HttpRequestError.ConnectionError, "reset"))));
    }

    /// <summary>MSAL's cache serializer stood in for: records what it was given.</summary>
    private sealed class FakeSerializer : ITokenCacheSerializer
    {
        public List<string> Loaded { get; } = [];

        public byte[] SerializeAdalV3() => [];

        public void DeserializeAdalV3(byte[] adalV3State)
        {
        }

        public byte[] SerializeMsalV2() => [];

        public void DeserializeMsalV2(byte[] msalV2State)
        {
        }

        public byte[] SerializeMsalV3() => [];

        public void DeserializeMsalV3(byte[] msalV3State, bool shouldClearExistingCache = false) =>
            Loaded.Add(Encoding.UTF8.GetString(msalV3State));
    }
}
