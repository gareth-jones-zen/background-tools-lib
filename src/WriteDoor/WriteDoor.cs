using System.Text.Json.Nodes;
using ActivityJournal;
using BackgroundTools.Outbound;
using ReviewQueue;
using WinBackground;

namespace BackgroundTools.WriteDoor;

/// <summary>What the door needs from the tool's settings. Everything but the tool's name is optional.</summary>
public sealed record DoorOptions
{
    /// <summary>The tool's name, as its exe is called.</summary>
    public required string Tool { get; init; }

    /// <summary>The pause file (<c>pause_file</c>, usually from the base config). Null: no pause gate (never paused).</summary>
    public string? PauseFile { get; init; }

    /// <summary>The config folder holding the guard's tiers (<c>outbound-guard-kit.toml</c> and the rest). Null: the
    /// tool sends no text (a calendar write), and only the pause gate runs. Given but unreadable: every send is held.</summary>
    public string? GuardFolder { get; init; }

    /// <summary>The organisation's domains (<c>org_domains</c>) and the owner's folder, for the guard.</summary>
    public GuardOptions Guard { get; init; } = new();

    /// <summary>The activity journal (<c>journal_file</c>): each override is a line. Null: not journalled.</summary>
    public Journal? Journal { get; init; }

    /// <summary>The review queue (<c>[review]</c>): an unattended hold raises <c>pause/held</c> (one per tool, its count
    /// kept current) or <c>outbound/held</c> (one per message). Null: nothing raised.</summary>
    public QueueFile? Queue { get; init; }

    /// <summary>False when the tool raises its own item for a held send (meeting-summaries' <c>share/ask</c>,
    /// mail-triage's queue): the door then raises no <c>outbound/held</c>. <c>pause/held</c> is still raised.</summary>
    public bool RaiseOutboundHeld { get; init; } = true;

    /// <summary>The tool's log. Only safe lines reach it: kinds, aliases, rule ids, where; never a term or a secret.</summary>
    public Action<string>? Log { get; init; }

    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>The zone times are shown in; local by default.</summary>
    public TimeZoneInfo? Zone { get; init; }
}

/// <summary>Why a write was held.</summary>
public enum HoldReason
{
    None,

    /// <summary>A pause in force: an unattended write under a soft pause, or any write under a hard one.</summary>
    Paused,

    /// <summary>The pause file is there but won't read: every write is held.</summary>
    PauseUnreadable,

    /// <summary>The guard's tiers won't read (or the kit's is missing): every send is held.</summary>
    GuardUnreadable,

    /// <summary>The guard found something not overridden by hand.</summary>
    Findings,
}

/// <summary>
/// <b>The one call a writing tool makes at its write door, per write</b>: the pause gate first, then, for anything that
/// sends text, the outbound guard.
/// <code>
/// var door = WriteDoor.Open(new DoorOptions { Tool = "teams-post", PauseFile = s.PauseFile, GuardFolder = s.ConfigFolder,
///     Guard = new GuardOptions { OrgDomains = s.OrgDomains, OwnerFolder = s.Folder }, Journal = journal, Queue = queue, Log = log });
///
/// var pass = door.Check(new OutboundMessage { Tool = "teams-post", Recipients = members, Body = text, By = by }, allow, what: "post");
/// if (!pass.Go) return pass.Refuse(Console.Error);    // prints why, returns 2: nothing sent
/// pass.Say(Console.Out);                              // a soft pause going by hand, overrides
/// Send();
/// pass.Sent();                                        // journals the overrides
///
/// var write = door.Check(Actor.Auto, what: "work-location entry");   // a write with no text to check: the pause only
/// </code>
/// <para><b>Never throws</b> for the pause file or the guard's tiers: either one broken holds. A queue or journal that
/// fails is logged, never thrown: the hold has already been decided.</para>
/// </summary>
public sealed class WriteDoor
{
    /// <summary>The exit code of a held write: <b>2, nothing sent</b> (right-hand-web's ledger reads it as "refused").</summary>
    public const int ExitHeld = 2;

    /// <summary>The capabilities a tool on this door declares in the kit's manifest (by version) and prints from its
    /// <c>capabilities</c> command: <c>pause</c> and, if it sends text through <see cref="Check(OutboundMessage, Allowances?, string)"/>,
    /// <c>outbound-guard</c>.</summary>
    public static readonly IReadOnlyList<string> Capabilities = [Pause.Capability, OutboundGuard.Capability];

    public const string PauseSource = "pause";
    public const string OutboundSource = "outbound";
    public const string HeldType = "held";

    private readonly DoorOptions options;
    private readonly Func<DateTimeOffset> clock;

    private WriteDoor(DoorOptions options, OutboundGuard? guard, string? guardProblem)
    {
        this.options = options;
        clock = options.Clock ?? (() => DateTimeOffset.Now);
        Guard = guard;
        GuardProblem = guardProblem;
    }

    /// <summary>Opens the door: the guard's tiers are read once, here. Never throws for them: a problem is kept in
    /// <see cref="GuardProblem"/>, logged, and holds every send.</summary>
    public static WriteDoor Open(DoorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Tool);
        if (options.GuardFolder is null)
            return new WriteDoor(options, null, null);
        try
        {
            return new WriteDoor(options, OutboundGuard.LoadFolder(options.GuardFolder, options.Guard), null);
        }
        catch (OutboundGuardException error)
        {
            options.Log?.Invoke($"outbound guard: {error.Message}");
            return new WriteDoor(options, null, error.Message);
        }
    }

    public string Tool => options.Tool;

    /// <summary>The guard, for <c>PromptBlock</c>, <c>Redact</c> and <c>FindTerms</c>; null with no guard folder or when
    /// it couldn't be read.</summary>
    public OutboundGuard? Guard { get; }

    /// <summary>Why the guard couldn't be read (holds every send); null when it read or there's no guard folder.</summary>
    public string? GuardProblem { get; }

    /// <summary>The pause file as it is now (read afresh each call).</summary>
    public Pause ReadPause() => Pause.Read(options.PauseFile, options.Log);

    /// <summary>Whether something that arrived at <paramref name="received"/> came in while this tool was paused: the
    /// window, or null. An event tool raises such an item rather than acting on it, even once the pause has ended.</summary>
    public PauseWindow? ArrivedWhilePaused(DateTimeOffset received) => ReadPause().WasPaused(options.Tool, received);

    /// <summary>A write with no text to check (a calendar entry, an approval, a delete): the pause gate only.</summary>
    /// <param name="what">The write as a noun, for the held item's count ("forward", "invite answer").</param>
    public DoorPass Check(Actor by, string what = "write") => Pass(by, null, null, what);

    /// <summary>A send: the pause gate first, then the outbound guard on the message. Overrides count only by hand
    /// (<see cref="OutboundMessage.By"/>).</summary>
    public DoorPass Check(OutboundMessage message, Allowances? allow = null, string what = "send")
    {
        ArgumentNullException.ThrowIfNull(message);
        return Pass(message.By, message, allow, what);
    }

    private DoorPass Pass(Actor by, OutboundMessage? message, Allowances? allow, string what)
    {
        var now = clock();
        var gate = ReadPause().For(options.Tool, now);
        var lines = new List<string>();
        if (gate.Holds(by))
        {
            var note = gate.Note(by, now, options.Zone)!;
            lines.Add(note);
            Log($"{what}: held, nothing sent ({(gate.Problem is not null ? "the pause file can't be read" : gate.Describe(now, options.Zone))}; by {by.Name()})");
            if (by == Actor.Auto)
                RaisePaused(what, gate);
            return new DoorPass(this, false, gate.Problem is not null ? HoldReason.PauseUnreadable : HoldReason.Paused, lines, gate, null, allow);
        }
        if (gate.Paused && gate.Note(by, now, options.Zone) is { } going)
        {
            lines.Add(going);
            Log($"{what}: {gate.Describe(now, options.Zone)}: goes because it was run by hand");
        }
        if (message is null)
            return new DoorPass(this, true, HoldReason.None, lines, gate, null, allow);
        if (options.GuardFolder is not null && Guard is null)
        {
            lines.Add($"Held, nothing sent: {GuardProblem}.");
            Log($"{what}: held, nothing sent: {GuardProblem}");
            if (by == Actor.Auto && options.RaiseOutboundHeld)
                Raise(OutboundSource, new JsonObject
                {
                    ["tool"] = options.Tool,
                    ["title"] = $"{options.Tool}: sends held: the outbound guard can't read its settings",
                    ["reason"] = GuardProblem,
                });
            return new DoorPass(this, false, HoldReason.GuardUnreadable, lines, gate, null, allow);
        }
        if (Guard is null)
            return new DoorPass(this, true, HoldReason.None, lines, gate, null, allow);
        Verdict verdict;
        try
        {
            verdict = Guard.Check(message);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Fail closed: a check that didn't finish holds, naming only the error's type.
            lines.Add($"Held, nothing sent: the outbound guard failed ({error.GetType().Name}).");
            Log($"{what}: held, nothing sent: the outbound guard failed ({error.GetType().Name})");
            return new DoorPass(this, false, HoldReason.GuardUnreadable, lines, gate, null, allow);
        }
        lines.AddRange(verdict.PreviewLines(allow));
        foreach (var line in verdict.LogLines(allow))
            Log($"{what}: {line}");
        if (!verdict.Clear(allow))
        {
            if (by == Actor.Auto && options.RaiseOutboundHeld)
            {
                var open = verdict.Open(allow);
                var labels = new JsonArray();
                foreach (var f in open)
                    labels.Add((JsonNode)JsonValue.Create(f.Label));
                Raise(OutboundSource, new JsonObject
                {
                    ["tool"] = options.Tool,
                    ["title"] = $"{options.Tool}: a {what}{(verdict.Destination is { } d ? $" to {d}" : "")} held: "
                                + string.Join("; ", open.Take(3).Select(f => f.Kind == FindingKind.NeedToKnow ? $"need-to-know {f.Alias}" : $"{f.Id} ({f.Rule})"))
                                + (open.Count > 3 ? $" and {open.Count - 3} more" : ""),
                    ["destination"] = verdict.Destination,
                    ["findings"] = labels,
                    ["sha256"] = verdict.Sha256,
                });
            }
            return new DoorPass(this, false, HoldReason.Findings, lines, gate, verdict, allow);
        }
        return new DoorPass(this, true, HoldReason.None, lines, gate, verdict, allow);
    }

    // ---- what the door records ---------------------------------------------------------------------------------

    internal void Log(string line)
    {
        try
        {
            options.Log?.Invoke(line);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal void JournalOverrides(Verdict verdict, Allowances? allow)
    {
        foreach (var record in verdict.Overrides(allow))
        {
            Log($"outbound guard: sent with an override by hand: {record.Label}; sha256 {record.Sha256}");
            options.Journal?.TryWrite(new JournalEntry
            {
                Tool = options.Tool,
                What = "override",
                By = ActivityJournal.By.Hand,
                Subject = record.Destination,
                Rule = $"{record.Kind} {record.Handle}",
                Why = $"sent by hand with an override: {record.Label}",
                Item = record.Sha256,
                Sensitivity = Sensitivity.Private,
            }, problem: line => Log($"journal: {line}"));
        }
    }

    /// <summary><c>pause/held</c>: one item per tool, its counts by kind of write kept current ("mail-triage: 4 forwards
    /// and 2 invite answers held while paused").</summary>
    private void RaisePaused(string what, PauseGate gate)
    {
        if (options.Queue is not { } queue)
            return;
        try
        {
            var mine = queue.Items(PauseSource).FirstOrDefault(i => (string?)i["type"] == HeldType && (string?)i["tool"] == options.Tool);
            var counts = mine?["counts"] is JsonObject old ? (JsonObject)old.DeepClone() : [];
            counts[what] = ((int?)counts[what] ?? 0) + 1;
            var title = $"{options.Tool}: {string.Join(" and ", counts.Select(c => Plural((int)c.Value!, c.Key)))} held while paused"
                        + (gate.Problem is not null ? " (the pause file can't be read)" : "");
            if (mine is null)
                queue.Add(PauseSource, HeldType, new JsonObject
                {
                    ["tool"] = options.Tool,
                    ["title"] = title,
                    ["counts"] = counts,
                    ["since"] = gate.Entry?.Since.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
                });
            else
                queue.Update(PauseSource, new JsonObject { ["tool"] = options.Tool }, new JsonObject { ["title"] = title, ["counts"] = counts });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or InvalidDataException or System.Text.DecoderFallbackException)
        {
            Log($"review queue: couldn't raise the held item ({error.GetType().Name}: {error.Message})");
        }
    }

    private void Raise(string source, JsonObject fields)
    {
        if (options.Queue is not { } queue)
            return;
        try
        {
            queue.Add(source, HeldType, fields);   // the same message held again is the same item
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or InvalidDataException or System.Text.DecoderFallbackException)
        {
            Log($"review queue: couldn't raise the held item ({error.GetType().Name}: {error.Message})");
        }
    }

    /// <summary>"4 forwards", "1 invite answer", "2 replies".</summary>
    internal static string Plural(int n, string noun)
    {
        if (n == 1)
            return $"1 {noun}";
        string many;
        if (noun.EndsWith('y') && noun.Length > 1 && !"aeiou".Contains(noun[^2]))
            many = noun[..^1] + "ies";
        else if (noun.EndsWith('s') || noun.EndsWith('x') || noun.EndsWith("ch", StringComparison.Ordinal) || noun.EndsWith("sh", StringComparison.Ordinal))
            many = noun + "es";
        else
            many = noun + "s";
        return $"{n} {many}";
    }
}

/// <summary>The door's answer for one write.</summary>
public sealed class DoorPass
{
    private readonly WriteDoor door;
    private readonly Allowances? allow;
    private bool sent;

    internal DoorPass(WriteDoor door, bool go, HoldReason reason, IReadOnlyList<string> lines, PauseGate gate, Verdict? verdict, Allowances? allow)
    {
        this.door = door;
        Go = go;
        Reason = reason;
        Lines = lines;
        Gate = gate;
        Verdict = verdict;
        this.allow = allow;
    }

    /// <summary>It may be written or sent.</summary>
    public bool Go { get; }

    /// <summary>0, or <see cref="WriteDoor.ExitHeld"/> (2) when held.</summary>
    public int ExitCode => Go ? 0 : WriteDoor.ExitHeld;

    public HoldReason Reason { get; }

    /// <summary>What to show the person (the console): why it's held, with the guard's findings masked and the flag
    /// that overrides each; or the soft pause it goes through, and the overrides. Not for a log: the door has logged
    /// the safe version already.</summary>
    public IReadOnlyList<string> Lines { get; }

    public PauseGate Gate { get; }

    /// <summary>The guard's verdict, when it ran.</summary>
    public Verdict? Verdict { get; }

    /// <summary>Prints <see cref="Lines"/> and returns <see cref="ExitCode"/>: for a held write, <c>return pass.Refuse(Console.Error);</c>.</summary>
    public int Refuse(TextWriter console)
    {
        Say(console);
        return ExitCode;
    }

    /// <summary>Prints <see cref="Lines"/> (nothing when there are none).</summary>
    public void Say(TextWriter console)
    {
        ArgumentNullException.ThrowIfNull(console);
        foreach (var line in Lines)
            console.WriteLine(line);
    }

    /// <summary>After it has been sent (or may have been: Graph's answer lost): journals each override, once. Nothing
    /// to do without overrides.</summary>
    public void Sent()
    {
        if (!Go)
            throw new InvalidOperationException("A held write can't have been sent");
        if (sent || Verdict is null)
            return;
        sent = true;
        door.JournalOverrides(Verdict, allow);
    }
}
