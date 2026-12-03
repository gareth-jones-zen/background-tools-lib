using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PyCompat;
using WinBackground;

namespace ReviewQueue;

/// <summary>
/// A source the person can't read (a SharePoint folder, a Teams channel, a OneNote notebook they aren't given access
/// to): <b>a logged skip and one review item per source, never a failure, a notification or a watchdog alarm</b>.
/// <list type="bullet">
/// <item><see cref="Refused"/>: the first time, a log line and one <c>access/refused</c> item (queue source
/// <c>access</c>, type <c>refused</c>, so one guide in a review-queue's settings covers every tool's); later calls
/// only log, at most hourly, even if the person has cleared the item: it's raised once until the source reads
/// again.</item>
/// <item><see cref="Readable"/>: after a source is read, its item is cleared and it's forgotten, so a later refusal
/// raises a new one.</item>
/// <item><see cref="Retain"/>: sources no longer in the settings are forgotten and their items cleared.</item>
/// </list>
/// What it remembers is a small JSON file of the tool's own (beside its state file). <b>It never throws</b> for the
/// queue or its own file: a problem with either is logged, and the item is tried again next time. Tools decide what
/// counts as refused (M365Graph's <c>AccessRefusal.Reason</c> for a Graph call; a notebook missing from the list of
/// those shared with you), and keep doing the rest of their run as usual: the caller still writes its "checked" stamp.
/// </summary>
public sealed class AccessRefusals
{
    /// <summary>The queue source every tool's access items go under.</summary>
    public const string QueueSource = "access";

    /// <summary>The items' type: an item reads as <c>access/refused</c>.</summary>
    public const string QueueType = "refused";

    /// <summary>A refusal already raised is logged again at most this often.</summary>
    public static readonly TimeSpan RepeatLogEvery = TimeSpan.FromHours(1);

    private readonly string tool;
    private readonly string path;
    private readonly QueueFile? queue;
    private readonly Action<string> log;
    private readonly Func<DateTime> clock;

    /// <param name="tool">The tool's name, as its exe is called ("sharepoint-files"): in each item and its title.</param>
    /// <param name="stateFile">Where it remembers what's refused (<see cref="Beside"/> gives the usual place).</param>
    /// <param name="queue">The tool's review queue (its [review] file); null when it has none: refusals are then only
    /// logged.</param>
    /// <param name="log">The tool's log.</param>
    /// <param name="clock">Local "now"; DateTime.Now by default.</param>
    public AccessRefusals(string tool, string stateFile, QueueFile? queue, Action<string> log, Func<DateTime>? clock = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(tool);
        ArgumentException.ThrowIfNullOrEmpty(stateFile);
        ArgumentNullException.ThrowIfNull(log);
        this.tool = tool;
        path = Path.GetFullPath(stateFile);
        this.queue = queue;
        this.log = log;
        this.clock = clock ?? (() => DateTime.Now);
    }

    /// <summary><c>{tool}-access-refused.json</c> in the folder of the tool's state file. The tool's name is in it
    /// because tools often share one state folder (the right-hand kit's %EA_LOCAL%).</summary>
    public static string Beside(string toolStateFile, string tool)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolStateFile);
        ArgumentException.ThrowIfNullOrEmpty(tool);
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(toolStateFile)) ?? ".", $"{tool}-access-refused.json");
    }

    /// <summary>The file it remembers refusals in.</summary>
    public string StateFile => path;

    /// <summary>The sources refused now, by name.</summary>
    public IReadOnlyList<string> Names => Load().Select(pair => pair.Key).ToList();

    /// <summary>Whether <paramref name="name"/> is remembered as refused.</summary>
    public bool IsRefused(string name) => Load().ContainsKey(name);

    /// <summary>The source <paramref name="name"/> was refused: log it and, the first time, raise its item.
    /// <paramref name="what"/> names it for a person ("the ExCo notes channel"; default the name); <paramref name="fix"/>
    /// replaces the item's usual fix. Returns true when this is a new refusal.</summary>
    public bool Refused(string name, string reason, string? what = null, string? fix = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(reason);
        var now = clock();
        var state = Load();
        var known = state[name] as JsonObject;
        var fresh = known is null;
        if (known is null)
        {
            known = new JsonObject
            {
                ["since"] = Stamp(now),
                ["reason"] = reason,
                ["what"] = what ?? name,
                ["raised"] = false,
                ["logged"] = Stamp(now),
            };
            state[name] = known;
            log($"{name}: access refused, skipped: {reason}");
        }
        else if (Since(Str(known["logged"])) is not { } last || now - last >= RepeatLogEvery)
        {
            known["logged"] = Stamp(now);
            log($"{name}: still refused (since {Str(known["since"])}), skipped: {reason}");
        }
        if (!(known["raised"] is JsonValue raised && raised.TryGetValue<bool>(out var done) && done))
            known["raised"] = Raise(name, reason, Str(known["what"]) ?? name, Str(known["since"]) ?? Stamp(now), fix);
        Save(state);
        return fresh;
    }

    /// <summary>The source <paramref name="name"/> was read: if it was refused, clear its item and forget it.</summary>
    public void Readable(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var state = Load();
        if (state[name] is not JsonObject known)
            return;
        state.Remove(name);
        var cleared = Clear(name);
        log($"{name}: readable again (refused since {Str(known["since"])}){(cleared > 0 ? "; its access item cleared" : "")}");
        Save(state);
    }

    /// <summary>Forget the refused sources not among <paramref name="names"/> (taken out of the settings, or switched
    /// off), clearing their items.</summary>
    public void Retain(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var keep = names.ToHashSet(StringComparer.Ordinal);
        var state = Load();
        var gone = state.Select(pair => pair.Key).Where(name => !keep.Contains(name)).ToList();
        if (gone.Count == 0)
            return;
        foreach (var name in gone)
        {
            state.Remove(name);
            Clear(name);
            log($"{name}: no longer in the settings, so its access item is cleared");
        }
        Save(state);
    }

    private bool Raise(string name, string reason, string what, string since, string? fix)
    {
        if (queue is null)
            return true;   // nowhere to raise it: the log line is all there is
        var fields = new JsonObject
        {
            ["title"] = $"{tool}: can't read {what}",
            ["tool"] = tool,
            ["name"] = name,
            ["reason"] = reason,
            ["since"] = since,
            ["fix"] = fix ?? "It's skipped until it can be read, and this item clears itself when it can. If you should have "
                + "access, ask whoever owns it; if you shouldn't, switch the source off in the tool's settings.",
        };
        try
        {
            queue.Add(QueueSource, QueueType, fields);
            return true;
        }
        catch (Exception error) when (Expected(error))
        {
            log($"{name}: couldn't raise its access item (tried again next time): {error.Message}");
            return false;
        }
    }

    private int Clear(string name)
    {
        if (queue is null)
            return 0;
        try
        {
            var ids = queue.Items(QueueSource)
                .Where(item => Str(item["tool"]) == tool && Str(item["name"]) == name)
                .Select(item => Str(item["id"]))
                .OfType<string>()
                .ToList();
            return ids.Count == 0 ? 0 : queue.Done(ids);
        }
        catch (Exception error) when (Expected(error))
        {
            log($"{name}: couldn't clear its access item: {error.Message}");
            return 0;
        }
    }

    private static bool Expected(Exception error) =>
        error is IOException or UnauthorizedAccessException or TimeoutException or InvalidDataException
            or DecoderFallbackException or JsonException or InvalidOperationException;

    private JsonObject Load()
    {
        try
        {
            if (!File.Exists(path))
                return [];
            var refused = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject top && top["refused"] is JsonObject r ? r : null;
            if (refused is null)
                return [];
            // Only well-formed entries: anything else (a hand edit gone wrong) is dropped, not thrown.
            var clean = new JsonObject();
            foreach (var (name, entry) in refused)
                if (entry is JsonObject e && e["since"] is JsonValue s && s.TryGetValue<string>(out _))
                    clean[name] = e.DeepClone();
            return clean;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            log($"access: couldn't read {path}, so starting afresh: {error.Message}");
            return [];
        }
    }

    private void Save(JsonObject refused)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var text = new JsonObject { ["refused"] = refused.DeepClone() }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            AtomicFile.Write(path, Encoding.UTF8.GetBytes(text + "\n"), $"{tool}'s record of sources it can't read");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            log($"access: couldn't write {path}: {error.Message}");
        }
    }

    private static string Stamp(DateTime when) => PyTime.Iso(when, "seconds");

    private static string? Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static DateTime? Since(string? stamp) =>
        stamp is not null && DateTime.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var when) ? when : null;
}
