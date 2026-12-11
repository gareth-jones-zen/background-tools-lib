using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinBackground;

/// <summary>One pause: since when, until when (null: until resumed), why, and whether it's hard (by-hand writes held
/// too). The times keep their offset, so a pause taken in winter reads the same in summer.</summary>
public sealed record PauseEntry(DateTimeOffset Since, DateTimeOffset? Until, string? Reason, bool Hard)
{
    /// <summary>In force at that moment: no end, or an end still to come. (Since is when it was taken; a clock that
    /// went back a little doesn't make a pause not yet started.)</summary>
    public bool ActiveAt(DateTimeOffset at) => Until is not { } until || at < until;
}

/// <summary>A window a pause covered: <c>all</c> or one tool's name, from when to when (To null while it's still in
/// force), and why. The history keeps the last 90 days of them, for <see cref="Pause.WasPaused"/>.</summary>
public sealed record PauseWindow(string Scope, DateTimeOffset From, DateTimeOffset? To, string? Reason, bool Hard)
{
    public bool Covers(DateTimeOffset at) => at >= From && (To is not { } to || at < to);
}

/// <summary>
/// The pause file's contents (<c>%EA_LOCAL%\pause.json</c>, named by <c>pause_file</c>): a pause of everything, pauses
/// of single tools, and the windows that have ended.
/// <code>
/// {
///   "version": 1,
///   "all": {"since": "2026-12-16T17:30:00+00:00", "until": "2027-01-04T09:00:00+00:00", "reason": "leave", "hard": false},
///   "tools": {"calendar-room-booking": {"since": "...", "until": null, "reason": "rooms wrong this week", "hard": false}},
///   "history": [{"scope": "all", "from": "...", "to": "...", "reason": "...", "hard": false}]
/// }
/// </code>
/// Immutable: <see cref="With"/>, <see cref="Without"/> and <see cref="Tidy"/> return a new state. Written by
/// <c>PauseFile</c> (WinBackground: under a lock, replaced atomically); read by <see cref="Pause.Read"/>.
/// </summary>
public sealed record PauseState
{
    public const int CurrentVersion = 1;
    public const string AllScope = "all";

    /// <summary>How long ended windows are kept: 90 days.</summary>
    public static readonly TimeSpan KeepHistory = TimeSpan.FromDays(90);

    public static PauseState Empty { get; } = new();

    public PauseEntry? All { get; init; }

    public IReadOnlyDictionary<string, PauseEntry> Tools { get; init; } = new Dictionary<string, PauseEntry>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<PauseWindow> History { get; init; } = [];

    /// <summary>The entry for a scope (<c>all</c> or a tool's name), or null.</summary>
    public PauseEntry? Entry(string scope) =>
        IsAll(scope) ? All : Tools.TryGetValue(scope, out var entry) ? entry : null;

    /// <summary>Pauses a scope. A scope already paused and still in force keeps its <c>since</c> and takes the new
    /// end, reason and strength; otherwise a new pause starts at <paramref name="now"/>.</summary>
    public PauseState With(string scope, DateTimeOffset now, DateTimeOffset? until, string? reason, bool hard)
    {
        CheckScope(scope);
        var tidy = Tidy(now);
        var since = tidy.Entry(scope) is { } current && current.ActiveAt(now) ? current.Since : now;
        var entry = new PauseEntry(since, until, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), hard);
        if (IsAll(scope))
            return tidy with { All = entry };
        var tools = new Dictionary<string, PauseEntry>(tidy.Tools, StringComparer.OrdinalIgnoreCase) { [scope] = entry };
        return tidy with { Tools = tools };
    }

    /// <summary>Ends a scope's pause now: its window goes into the history. Nothing paused there: the same state (tidied).</summary>
    public PauseState Without(string scope, DateTimeOffset now)
    {
        CheckScope(scope);
        var tidy = Tidy(now);
        if (tidy.Entry(scope) is not { } entry)
            return tidy;
        var history = tidy.History.Append(new PauseWindow(IsAll(scope) ? AllScope : Key(tidy, scope), entry.Since, now, entry.Reason, entry.Hard)).ToList();
        if (IsAll(scope))
            return tidy with { All = null, History = history };
        var tools = new Dictionary<string, PauseEntry>(tidy.Tools, StringComparer.OrdinalIgnoreCase);
        tools.Remove(scope);
        return tidy with { Tools = tools, History = history };
    }

    /// <summary>Pauses whose end has passed move into the history (ending at their <c>until</c>), and windows that
    /// ended more than 90 days before <paramref name="now"/> go.</summary>
    public PauseState Tidy(DateTimeOffset now)
    {
        var history = History.ToList();
        var all = All;
        if (all is { Until: { } allUntil } && !all.ActiveAt(now))
        {
            history.Add(new PauseWindow(AllScope, all.Since, allUntil, all.Reason, all.Hard));
            all = null;
        }
        var tools = new Dictionary<string, PauseEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, entry) in Tools)
        {
            if (entry is { Until: { } until } && !entry.ActiveAt(now))
                history.Add(new PauseWindow(name, entry.Since, until, entry.Reason, entry.Hard));
            else
                tools[name] = entry;
        }
        history.RemoveAll(w => w.To is { } to && to < now - KeepHistory);
        return this with { All = all, Tools = tools, History = history };
    }

    public static bool IsAll(string scope) => string.Equals(scope, AllScope, StringComparison.OrdinalIgnoreCase);

    private static string Key(PauseState state, string scope) => state.Tools.Keys.First(k => string.Equals(k, scope, StringComparison.OrdinalIgnoreCase));

    private static void CheckScope(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        if (scope.Trim() != scope)
            throw new ArgumentException($"A tool's name has no spaces at its ends: '{scope}'", nameof(scope));
    }

    // ---- the file ----------------------------------------------------------------------------------------------

    /// <summary>The file's bytes: UTF-8 with no byte order mark, indented two spaces, LF line ends, a newline at the
    /// end; times as ISO 8601 to the second with their offset; tools in name order.</summary>
    public byte[] ToBytes()
    {
        var root = new JsonObject
        {
            ["version"] = CurrentVersion,
            ["all"] = All is null ? null : EntryJson(All),
        };
        var tools = new JsonObject();
        foreach (var (name, entry) in Tools.OrderBy(t => t.Key, StringComparer.Ordinal))
            tools[name] = EntryJson(entry);
        root["tools"] = tools;
        var history = new JsonArray();
        foreach (var w in History)
            history.Add((JsonNode)new JsonObject
            {
                ["scope"] = w.Scope,
                ["from"] = Time(w.From),
                ["to"] = w.To is { } to ? Time(to) : null,
                ["reason"] = w.Reason,
                ["hard"] = w.Hard,
            });
        root["history"] = history;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            root.WriteTo(writer);
        stream.WriteByte((byte)'\n');
        return stream.ToArray();
    }

    /// <summary>Reads the file's bytes. Anything that isn't a pause file of a version this code knows is a
    /// FormatException (or a JsonException), which <see cref="Pause.Read"/> turns into "holds every write".</summary>
    public static PauseState Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var text = new UTF8Encoding(false, true).GetString(bytes);
        if (text.Length > 0 && text[0] == '﻿')
            text = text[1..];
        if (JsonNode.Parse(text) is not JsonObject root)
            throw new FormatException("it isn't a JSON object");
        if (root["version"] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || v.GetValue<double>() != CurrentVersion)
            throw new FormatException($"its version isn't {CurrentVersion}");
        var state = new PauseState
        {
            All = root["all"] is { } all ? ReadEntry(all, "all") : null,
        };
        var tools = new Dictionary<string, PauseEntry>(StringComparer.OrdinalIgnoreCase);
        if (root["tools"] is { } t)
        {
            if (t is not JsonObject to)
                throw new FormatException("tools isn't an object");
            foreach (var (name, node) in to)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new FormatException("a tool with no name");
                if (node is not null && !tools.TryAdd(name, ReadEntry(node, $"tools.{name}")))
                    throw new FormatException($"tools.{name} is there twice");
            }
        }
        var history = new List<PauseWindow>();
        if (root["history"] is { } h)
        {
            if (h is not JsonArray ha)
                throw new FormatException("history isn't a list");
            foreach (var node in ha)
            {
                if (node is not JsonObject w)
                    throw new FormatException("a history window isn't an object");
                history.Add(new PauseWindow(
                    Text(w, "scope", "history") ?? throw new FormatException("a history window has no scope"),
                    Required(w, "from", "history"),
                    OptionalTime(w, "to", "history"),
                    Text(w, "reason", "history"),
                    Bool(w, "hard", "history")));
            }
        }
        return state with { Tools = tools, History = history };
    }

    private static JsonObject EntryJson(PauseEntry e) => new()
    {
        ["since"] = Time(e.Since),
        ["until"] = e.Until is { } until ? Time(until) : null,
        ["reason"] = e.Reason,
        ["hard"] = e.Hard,
    };

    private static string Time(DateTimeOffset t) => t.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static PauseEntry ReadEntry(JsonNode node, string where)
    {
        if (node is not JsonObject o)
            throw new FormatException($"{where} isn't an object");
        return new PauseEntry(Required(o, "since", where), OptionalTime(o, "until", where), Text(o, "reason", where), Bool(o, "hard", where));
    }

    private static string? Text(JsonObject o, string key, string where) => o[key] switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => throw new FormatException($"{where}: {key} isn't text"),
    };

    private static bool Bool(JsonObject o, string key, string where) => o[key] switch
    {
        null => false,
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => v.GetValue<bool>(),
        _ => throw new FormatException($"{where}: {key} isn't true or false"),
    };

    private static DateTimeOffset Required(JsonObject o, string key, string where) =>
        OptionalTime(o, key, where) ?? throw new FormatException($"{where} has no {key}");

    private static DateTimeOffset? OptionalTime(JsonObject o, string key, string where)
    {
        if (Text(o, key, where) is not { } text)
            return null;
        // The offset is required: a time without one would be read in whatever zone the reader is in.
        if (!DateTimeOffset.TryParseExact(text, ["yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var at))
            throw new FormatException($"{where}: {key} isn't a time with its offset");
        return at;
    }
}

/// <summary>
/// The pause gate: whether a tool may write now. <b>Read the file, then ask at the write door, per write</b>, so a
/// pause taken mid-run stops the next write:
/// <code>
/// var pause = Pause.Read(settings.PauseFile, log);          // never throws
/// var gate  = pause.For("mail-triage", DateTimeOffset.Now);
/// if (gate.Holds(Actor.Auto)) { /* hold: record it, raise it, write nothing */ }
/// if (pause.WasPaused("mail-triage", received) is { } window) { /* arrived while paused: raise, don't act */ }
/// </code>
/// <para><b>A missing file (or no <c>pause_file</c> setting) means not paused. A file that's there but won't read holds
/// every write, by hand too</b> (fail closed): a broken pause file is never the thing that starts sending again.
/// <c>right-hand resume</c> rewrites it.</para>
/// <para>Reads, local files, commits, the review queue and notifications are never gated: only writes and sends to
/// Microsoft 365 (or anywhere else outside the machine).</para>
/// </summary>
public sealed class Pause
{
    /// <summary>The top-level setting naming the file, usually in base-config.toml beside <c>journal_file</c>.</summary>
    public const string SettingName = "pause_file";

    /// <summary>The file's name by convention: <c>%EA_LOCAL%\pause.json</c>.</summary>
    public const string FileName = "pause.json";

    /// <summary>The capability a tool that honours the pause declares (the kit's manifest, by version).</summary>
    public const string Capability = "pause";

    private Pause(string? path, PauseState state, string? problem)
    {
        Path = path;
        State = state;
        Problem = problem;
    }

    /// <summary>Nothing paused: no file, or no setting.</summary>
    public static Pause NotPaused { get; } = new(null, PauseState.Empty, null);

    /// <summary>The file read, or null with no setting.</summary>
    public string? Path { get; }

    /// <summary>What the file says (empty when it's missing or broken).</summary>
    public PauseState State { get; }

    /// <summary>Why the file couldn't be read; null when it read (or isn't there). Non-null holds every write.</summary>
    public string? Problem { get; }

    public bool IsBroken => Problem is not null;

    /// <summary>A gate over a state already in hand (tests, a writer that has just written it).</summary>
    public static Pause From(PauseState state, string? path = null) => new(path, state ?? throw new ArgumentNullException(nameof(state)), null);

    /// <summary>Reads the pause file. <b>Never throws.</b> A null or empty path, or no file, is not paused; a file that
    /// can't be read or isn't a pause file holds every write, and says so once through <paramref name="log"/>.
    /// A moment's sharing lock (the writer's replace) is tried again three times.</summary>
    public static Pause Read(string? path, Action<string>? log = null, Action<TimeSpan>? sleep = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return NotPaused;
        sleep ??= Thread.Sleep;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (!File.Exists(path))
                    return new Pause(path, PauseState.Empty, null);
                byte[] bytes;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var copy = new MemoryStream())
                {
                    stream.CopyTo(copy);
                    bytes = copy.ToArray();
                }
                return new Pause(path, PauseState.Parse(bytes), null);
            }
            catch (FileNotFoundException)
            {
                return new Pause(path, PauseState.Empty, null);   // removed between the look and the open
            }
            catch (DirectoryNotFoundException)
            {
                return new Pause(path, PauseState.Empty, null);
            }
            catch (Exception error) when (Transient.IsFileLock(error) && attempt < 3)
            {
                sleep(TimeSpan.FromMilliseconds(100 * (attempt + 1)));
            }
            catch (Exception error)
            {
                var why = error switch
                {
                    JsonException or FormatException or DecoderFallbackException => $"it isn't a pause file: {Short(error)}",
                    _ => FailureText.Line(error),
                };
                var problem = $"can't read {path} ({why})";
                log?.Invoke($"pause: {problem}: every write is held until it reads; `right-hand resume` rewrites it");
                return new Pause(path, PauseState.Empty, problem);
            }
        }
    }

    private static string Short(Exception error)
    {
        var message = error.Message.Split('\n')[0].Trim();
        return message.Length > 120 ? message[..120] + "…" : message;
    }

    /// <summary>The gate for one tool at a moment: the strongest pause in force over it (its own or <c>all</c>;
    /// hard over soft, then the later end).</summary>
    public PauseGate For(string tool, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        if (Problem is not null)
            return new PauseGate(tool, true, true, null, null, Problem);
        var candidates = new List<(string Scope, PauseEntry Entry)>();
        if (State.All is { } all && all.ActiveAt(now))
            candidates.Add((PauseState.AllScope, all));
        if (State.Tools.TryGetValue(tool, out var own) && own.ActiveAt(now))
            candidates.Add((tool, own));
        if (candidates.Count == 0)
            return new PauseGate(tool, false, false, null, null, null);
        var (scope, entry) = candidates
            .OrderByDescending(c => c.Entry.Hard)
            .ThenByDescending(c => c.Entry.Until ?? DateTimeOffset.MaxValue)
            .First();
        return new PauseGate(tool, true, entry.Hard, scope, entry, null);
    }

    /// <summary>Whether the tool was paused at a past moment (when an email arrived, say): the window that covered it
    /// (a pause still in force, or one in the history), or null. A broken file says null: its gate already holds
    /// every write.</summary>
    public PauseWindow? WasPaused(string tool, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        var windows = new List<PauseWindow>();
        if (State.All is { } all)
            windows.Add(new PauseWindow(PauseState.AllScope, all.Since, all.Until, all.Reason, all.Hard));
        if (State.Tools.TryGetValue(tool, out var own))
            windows.Add(new PauseWindow(tool, own.Since, own.Until, own.Reason, own.Hard));
        windows.AddRange(State.History.Where(w => PauseState.IsAll(w.Scope) || string.Equals(w.Scope, tool, StringComparison.OrdinalIgnoreCase)));
        return windows.Where(w => w.Covers(at)).OrderBy(w => w.From).FirstOrDefault();
    }

    /// <summary>Every pause in force now: <c>all</c> first, then tools by name.</summary>
    public IReadOnlyList<(string Scope, PauseEntry Entry)> Active(DateTimeOffset now)
    {
        var list = new List<(string, PauseEntry)>();
        if (State.All is { } all && all.ActiveAt(now))
            list.Add((PauseState.AllScope, all));
        list.AddRange(State.Tools.Where(t => t.Value.ActiveAt(now)).OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (t.Key, t.Value)));
        return list;
    }
}

/// <summary>The pause gate's answer for one tool at one moment.</summary>
/// <param name="Paused">A pause is in force over the tool (or the file is broken).</param>
/// <param name="Hard">By-hand writes are held too (always, for a broken file).</param>
/// <param name="Scope"><c>all</c> or the tool's name: which pause it is. Null when not paused or broken.</param>
/// <param name="Problem">The pause file couldn't be read: every write is held.</param>
public sealed record PauseGate(string Tool, bool Paused, bool Hard, string? Scope, PauseEntry? Entry, string? Problem)
{
    /// <summary>Whether a write by this actor is held: everything when the file is broken or the pause is hard;
    /// only unattended writes (<see cref="Actor.Auto"/>) when it's soft.</summary>
    public bool Holds(Actor by) => Problem is not null || (Paused && (Hard || by == Actor.Auto));

    /// <summary>The pause in words, for a log or a console line: "paused (all) since Wed 16 Dec 17:30, until Mon 4 Jan
    /// 09:00: leave"; "paused hard (mail-triage) since 14:02, until resumed". Times in <paramref name="zone"/> (local by
    /// default). Null when not paused.</summary>
    public string? Describe(DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        if (Problem is not null)
            return $"the pause file {Problem}";
        if (!Paused || Entry is null)
            return null;
        zone ??= TimeZoneInfo.Local;
        var until = Entry.Until is { } u ? $"until {When(u, now, zone)}" : "until resumed";
        return $"paused{(Hard ? " hard" : "")} ({Scope}) since {When(Entry.Since, now, zone)}, {until}{(Entry.Reason is { } r ? $": {r}" : "")}";
    }

    /// <summary>The line a tool prints (and logs) at its write door, or null when nothing is paused:
    /// held ("paused (all) since ..., until ...: leave: held, nothing sent"), held hard ("... `right-hand resume`
    /// first"), going by hand under a soft pause ("... this goes because you ran it by hand"), or the broken file.</summary>
    public string? Note(Actor by, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        if (Problem is not null)
            return $"The pause file {Problem}: nothing is written until it reads. `right-hand resume` rewrites it.";
        if (Describe(now, zone) is not { } said)
            return null;
        var line = char.ToUpperInvariant(said[0]) + said[1..];
        if (Hard)
            return $"{line}: held, nothing sent. `right-hand resume` first.";
        return by == Actor.Auto ? $"{line}: held, nothing sent." : $"{line}: this goes because you ran it by hand.";
    }

    /// <summary>"14:02" today, else "Wed 16 Dec 17:30" ("Mon 4 Jan" at midnight); with the year when it isn't this year's.</summary>
    public static string When(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone);
        if (local.Date == today.Date)
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        var day = local.ToString(local.Year == today.Year ? "ddd d MMM" : "ddd d MMM yyyy", CultureInfo.InvariantCulture);
        return local.TimeOfDay == TimeSpan.Zero ? day : $"{day} {local:HH:mm}";
    }
}
