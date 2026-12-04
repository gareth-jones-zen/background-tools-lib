using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace M365Graph;

/// <summary>At most <see cref="DefaultSlots"/> Outlook requests (mail, calendar, contacts, mailbox settings) in
/// flight at once, across every tool's process for this Windows user.
/// <para>Why (3 Dec 2026): every tool signs in as one app and reads one mailbox, and Exchange Online allows about four
/// concurrent requests per app per mailbox. Nine tools woke together at 07:52 and calendar-bank-holidays got
/// <c>429 ApplicationThrottled</c> on its calendar reads. Teams, Drive, SharePoint, the directory and OneNote aren't
/// Exchange, so they aren't capped.</para>
/// <para>How: a slot is a lock file (slot-1.lock, slot-2.lock, ...) in <see cref="DefaultFolder"/>, opened with no
/// sharing for as long as the request is on the wire. Windows closes the handle when its process ends, however it
/// ends, so a run stopped at its time limit never keeps a slot (a named semaphore would). A request that finds every
/// slot taken looks again every 100-250 ms; one that waited more than <see cref="LogAfter"/> says so in the log, and
/// after <see cref="MaxWait"/> it logs and goes ahead without a slot rather than hang a run. A folder it can't use is
/// logged once and the cap is off for the process.</para>
/// <para>The cap: <c>M365GRAPH_OUTLOOK_SLOTS</c> overrides 3 for the machine-wide limiter (0 turns it off).</para></summary>
public sealed class OutlookLimiter
{
    /// <summary>Requests in flight at once: one under Exchange's four, for the person's own Outlook and anything
    /// else signed in as the same app.</summary>
    public const int DefaultSlots = 3;

    /// <summary>Overrides <see cref="DefaultSlots"/> for <see cref="Machine"/>; 0 turns the cap off.</summary>
    public const string SlotsVariable = "M365GRAPH_OUTLOOK_SLOTS";

    private static readonly Lazy<OutlookLimiter> MachineLimiter = new(() => new OutlookLimiter(DefaultFolder, SlotsFromEnvironment()));

    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private int folderState;   // 0 not made yet, 1 made, 2 unusable (logged)

    /// <param name="folder">Where the slot files live; null for no cap.</param>
    /// <param name="slots">How many requests may be in flight; 0 or fewer for no cap.</param>
    /// <param name="delay">The wait between looks (tests).</param>
    public OutlookLimiter(string? folder, int slots = DefaultSlots, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Folder = folder;
        Slots = folder is null ? 0 : Math.Max(0, slots);
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>The one every tool shares: <see cref="DefaultFolder"/>, <see cref="DefaultSlots"/> (or
    /// <see cref="SlotsVariable"/>). A GraphClient made without a handler uses it unless its options name another.</summary>
    public static OutlookLimiter Machine => MachineLimiter.Value;

    /// <summary>No cap.</summary>
    public static OutlookLimiter None { get; } = new(null, 0);

    /// <summary>%LOCALAPPDATA%\m365-graph\outlook-slots, beside the default token cache: per Windows user.</summary>
    public static string DefaultFolder => Path.Combine(Path.GetDirectoryName(Graph.DefaultCachePath)!, "outlook-slots");

    public string? Folder { get; }

    public int Slots { get; }

    /// <summary>How long a request waits for a slot before going ahead without one. Default 2 minutes.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>A wait longer than this is logged when the slot comes. Default 5 seconds.</summary>
    public TimeSpan LogAfter { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The shortest and longest pause between looks; each pause is picked between them.</summary>
    public (TimeSpan Min, TimeSpan Max) Poll { get; init; } = (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(250));

    /// <summary>A slot for one request: dispose it when the reply has been read. Null when no slot is needed (no
    /// cap), the folder can't be used, or none came free within <see cref="MaxWait"/> (logged).</summary>
    /// <param name="what">The request, for the log ("GET /me/calendarView").</param>
    public async Task<IDisposable?> EnterAsync(string what, Action<string>? log = null, CancellationToken cancel = default)
    {
        if (Slots <= 0)
            return null;
        var started = Stopwatch.StartNew();
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var slot = TryEnter(log, out var unusable);
            if (unusable)
                return null;
            if (slot is not null)
            {
                if (started.Elapsed > LogAfter)
                    log?.Invoke($"Graph: waited {started.Elapsed.TotalSeconds:0}s for an Outlook slot ({Slots} in flight across the tools): {what}");
                return slot;
            }
            if (started.Elapsed >= MaxWait)
            {
                log?.Invoke($"Graph: no Outlook slot came free in {started.Elapsed.TotalSeconds:0}s ({Slots} in flight across the tools); "
                            + $"going ahead without one: {what}");
                return null;
            }
            var (min, max) = Poll;
            var pause = min >= max ? min : TimeSpan.FromMilliseconds(Random.Shared.Next((int)min.TotalMilliseconds, (int)max.TotalMilliseconds + 1));
            await delay(pause, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Up to <paramref name="most"/> slots at once, for a batch whose Outlook requests each count as one (4 Dec
    /// 2026): waits for the first as <see cref="EnterAsync"/> does, then takes whichever others are free at that moment,
    /// without waiting for more, so two batches never hold some slots while waiting for the rest. Dispose it when the
    /// reply has been read. Null as for EnterAsync (no cap, a folder it can't use, or none free within
    /// <see cref="MaxWait"/>); otherwise <see cref="OutlookSlots.Count"/> is between 1 and the smaller of most and
    /// <see cref="Slots"/>.</summary>
    public async Task<OutlookSlots?> EnterManyAsync(string what, int most, Action<string>? log = null, CancellationToken cancel = default)
    {
        if (Slots <= 0 || most <= 0)
            return null;
        var first = await EnterAsync(what, log, cancel).ConfigureAwait(false);
        if (first is null)
            return null;
        var held = new List<IDisposable> { first };
        try
        {
            while (held.Count < Math.Min(most, Slots) && TryEnter(log, out _) is { } more)
                held.Add(more);
        }
        catch
        {
            held.ForEach(slot => slot.Dispose());
            throw;
        }
        return new OutlookSlots(held);
    }

    /// <summary>One look at every slot, in a random order: the first free one, or null when all are taken.
    /// unusable is true when no slot could be opened for any reason but another process holding it (logged once).</summary>
    internal IDisposable? TryEnter(Action<string>? log, out bool unusable)
    {
        unusable = false;
        if (Slots <= 0 || Volatile.Read(ref folderState) == 2)
        {
            unusable = Slots > 0;
            return null;
        }
        if (Volatile.Read(ref folderState) == 0)
        {
            try
            {
                Directory.CreateDirectory(Folder!);
                Volatile.Write(ref folderState, 1);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Unusable(log, error);
                unusable = true;
                return null;
            }
        }

        var first = Random.Shared.Next(Slots);
        Exception? other = null;
        var busy = 0;
        for (var i = 0; i < Slots; i++)
        {
            var path = Path.Combine(Folder!, $"slot-{(first + i) % Slots + 1}.lock");
            try
            {
                return new Slot(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
            }
            catch (IOException error) when (IsSharingViolation(error))
            {
                busy++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Access denied can be a scanner's moment on a new file; it's only fatal when no slot opens at all.
                other = error;
            }
        }
        if (busy == 0 && other is not null)
        {
            Unusable(log, other);
            unusable = true;
        }
        return null;
    }

    private void Unusable(Action<string>? log, Exception error)
    {
        if (Interlocked.Exchange(ref folderState, 2) != 2)
            log?.Invoke($"Graph: can't use the Outlook slots in {Folder} ({error.GetType().Name}: {error.Message}); "
                        + "Outlook requests aren't capped in this run");
    }

    /// <summary>ERROR_SHARING_VIOLATION (32) or ERROR_LOCK_VIOLATION (33): another handle has the file.</summary>
    private static bool IsSharingViolation(IOException error) => (error.HResult & 0xFFFF) is 32 or 33;

    private static int SlotsFromEnvironment() =>
        int.TryParse(Environment.GetEnvironmentVariable(SlotsVariable), out var slots) && slots >= 0 ? slots : DefaultSlots;

    private sealed class Slot(FileStream file) : IDisposable
    {
        private FileStream? file = file;

        public void Dispose() => Interlocked.Exchange(ref file, null)?.Dispose();
    }

    // ---- Which requests are Outlook's --------------------------------------------------------------------

    /// <summary>A mailbox's own items, under /me or /users/{id}: mail, calendars and events, contacts, mailbox
    /// settings, Outlook's categories and the calendar functions (getSchedule sits under /calendar).</summary>
    private static readonly HashSet<string> UserOutlook = new(StringComparer.OrdinalIgnoreCase)
    {
        "messages", "mailFolders", "sendMail", "getMailTips", "inferenceClassification", "mailboxSettings", "outlook",
        "events", "calendar", "calendars", "calendarGroups", "calendarView", "findMeetingTimes", "reminderView",
        "contacts", "contactFolders",
    };

    /// <summary>A group's mailbox: its calendar and its conversations.</summary>
    private static readonly HashSet<string> GroupOutlook = new(StringComparer.OrdinalIgnoreCase)
    {
        "events", "calendar", "calendarView", "conversations", "threads",
    };

    /// <summary>Whether a request goes to a mailbox (Exchange), and so takes an Outlook slot. url is relative to the
    /// Graph root ("/me/events") or full (an @odata.nextLink, v1.0 or beta); its query is ignored. A /$batch counts
    /// when any request in its body would (pass the body).
    /// <para>Capped: /me/... and /users/{id or ('id')}/... followed by messages, mailFolders, sendMail, getMailTips,
    /// inferenceClassification, mailboxSettings, outlook, events, calendar (getSchedule and the rest under it),
    /// calendars, calendarGroups, calendarView, findMeetingTimes, reminderView, contacts or contactFolders; and
    /// /groups/{id}/ events, calendar, calendarView, conversations or threads. Not capped: everything else (/me itself,
    /// chats, teams, drives, sites, onenote, the directory, places, subscriptions, presence).</para></summary>
    public static bool IsOutlook(string url, string? batchBody = null)
    {
        var segments = Segments(url);
        if (segments is null || segments.Count == 0)
            return false;
        if (segments.Count == 1 && segments[0] == "$batch")
            return batchBody is not null && BatchIsOutlook(batchBody);

        var (root, keyed) = Split(segments[0]);
        int at;
        HashSet<string> resources;
        switch (root.ToLowerInvariant())
        {
            case "me":
                at = 1;
                resources = UserOutlook;
                break;
            case "users":
                at = keyed ? 1 : 2;
                resources = UserOutlook;
                break;
            case "groups":
                at = keyed ? 1 : 2;
                resources = GroupOutlook;
                break;
            default:
                return false;
        }
        if (segments.Count <= at)
            return false;
        var resource = Split(segments[at]).Name;
        if (resource.StartsWith("microsoft.graph.", StringComparison.OrdinalIgnoreCase))
            resource = resource["microsoft.graph.".Length..];
        return resources.Contains(resource);
    }

    /// <summary>Whether a url is Graph's /$batch.</summary>
    public static bool IsBatch(string url) => Segments(url) is [ "$batch" ];

    /// <summary>The path's segments after the version (v1.0 or beta), query and fragment left off; null when the
    /// url isn't a Graph one.</summary>
    private static List<string>? Segments(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        string path;
        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return null;
            path = uri.AbsolutePath;
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (parts.Count == 0 || !IsVersion(parts[0]))
                return null;
            parts.RemoveAt(0);
            return parts;
        }
        path = url;
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
            path = path[..cut];
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (segments.Count > 0 && IsVersion(segments[0]))
            segments.RemoveAt(0);
        return segments;
    }

    private static bool IsVersion(string segment) =>
        segment.Equals("v1.0", StringComparison.OrdinalIgnoreCase) || segment.Equals("beta", StringComparison.OrdinalIgnoreCase);

    /// <summary>"users('a@b')" is ("users", keyed); "events" is ("events", not keyed).</summary>
    private static (string Name, bool Keyed) Split(string segment)
    {
        var paren = segment.IndexOf('(');
        return paren < 0 ? (segment, false) : (segment[..paren], true);
    }

    private static bool BatchIsOutlook(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is not JsonObject { } batch || batch["requests"] is not JsonArray requests)
                return false;
            foreach (var request in requests)
            {
                if (request is JsonObject item && item["url"] is JsonValue value && value.TryGetValue<string>(out var inner)
                    && !IsBatch(inner) && IsOutlook(inner))
                    return true;
            }
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>Several Outlook slots held together (<see cref="OutlookLimiter.EnterManyAsync"/>): disposing it gives every
/// one back.</summary>
public sealed class OutlookSlots : IDisposable
{
    private List<IDisposable>? held;

    internal OutlookSlots(List<IDisposable> held)
    {
        this.held = held;
        Count = held.Count;
    }

    /// <summary>How many slots are held: how many Outlook requests may go in one call.</summary>
    public int Count { get; }

    public void Dispose() => Interlocked.Exchange(ref held, null)?.ForEach(slot => slot.Dispose());
}
