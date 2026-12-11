using System.Text.Json.Nodes;
using ActivityJournal;
using BackgroundTools.Outbound;
using BackgroundTools.WriteDoor;
using ReviewQueue;
using WinBackground;

namespace WriteDoor.Tests;

/// <summary>Fictional terms and addresses only.</summary>
public class WriteDoorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 17, 30, 0, TimeSpan.Zero);
    private const string Owner = "[[term]]\nalias = \"code name A\"\nterm = \"Bluebell\"\nheard = [\"blue bell\"]\n";

    private readonly string dir = TestTemp.NewFolder("door");
    private readonly List<string> log = [];

    private string PausePath => Path.Combine(dir, "pause.json");
    private QueueFile Queue => new(Path.Combine(dir, "review.json"), "write-door-tests-" + Path.GetFileName(dir));
    private Journal Journal => new(Path.Combine(dir, "journal.jsonl"), "write-door-tests-j-" + Path.GetFileName(dir));

    private BackgroundTools.WriteDoor.WriteDoor Door(bool guard = true, bool kitTier = true, bool raise = true)
    {
        var config = Path.Combine(dir, "config");
        Directory.CreateDirectory(config);
        if (kitTier)
            File.WriteAllText(Path.Combine(config, "outbound-guard-kit.toml"), OutboundGuard.KitTierText);
        File.WriteAllText(Path.Combine(config, "outbound-guard.toml"), Owner);
        return BackgroundTools.WriteDoor.WriteDoor.Open(new DoorOptions
        {
            Tool = "teams-post", PauseFile = PausePath, GuardFolder = guard ? config : null,
            Guard = new GuardOptions { OrgDomains = ["example.org"] }, Queue = Queue, Journal = Journal, Log = log.Add,
            Clock = () => Now, Zone = TimeZoneInfo.Utc, RaiseOutboundHeld = raise,
        });
    }

    private static OutboundMessage Message(string body, Actor by) => new()
    {
        Tool = "teams-post", Recipients = ["ann@example.org"], Body = body, By = by, Destination = "Project chat",
    };

    private void AllText(Action<string> check)
    {
        foreach (var line in log)
            check(line);
        if (File.Exists(Path.Combine(dir, "review.json")))
            check(File.ReadAllText(Path.Combine(dir, "review.json")));
        if (File.Exists(Path.Combine(dir, "journal.jsonl")))
            check(File.ReadAllText(Path.Combine(dir, "journal.jsonl")));
    }

    [Fact]
    public void Not_paused_and_nothing_found_goes()
    {
        var pass = Door().Check(Message("All fine.", Actor.Auto));
        Assert.True(pass.Go);
        Assert.Equal(0, pass.ExitCode);
        Assert.Empty(pass.Lines);
    }

    [Fact]
    public void A_soft_pause_holds_unattended_writes_and_counts_them_in_one_item()
    {
        PauseFile.Pause(PausePath, null, Now.AddHours(-1), reason: "leave");
        var door = Door();
        var first = door.Check(Message("hello", Actor.Auto), what: "post");
        Assert.False(first.Go);
        Assert.Equal(2, first.ExitCode);
        Assert.Equal(HoldReason.Paused, first.Reason);
        door.Check(Message("again", Actor.Auto), what: "post");
        door.Check(Actor.Auto, what: "reply");
        var item = Assert.Single(Queue.Items("pause"));
        Assert.Equal("teams-post: 2 posts and 1 reply held while paused", (string?)item["title"]);
        Assert.Equal(2, (int?)item["counts"]!["post"]);
        Assert.Contains(log, l => l.Contains("held, nothing sent"));
    }

    [Fact]
    public void A_soft_pause_lets_a_by_hand_send_go_and_says_so()
    {
        PauseFile.Pause(PausePath, null, Now.AddHours(-1), reason: "leave");
        var pass = Door().Check(Message("hello", Actor.Hand));
        Assert.True(pass.Go);
        Assert.Equal("Paused (all) since 16:30, until resumed: leave: this goes because you ran it by hand.", Assert.Single(pass.Lines));
        Assert.Empty(Queue.Items());
    }

    [Fact]
    public void A_hard_pause_refuses_by_hand_with_exit_2_and_raises_nothing()
    {
        PauseFile.Pause(PausePath, ["teams-post"], Now.AddHours(-1), hard: true);
        var pass = Door().Check(Message("hello", Actor.Hand));
        Assert.False(pass.Go);
        var console = new StringWriter();
        Assert.Equal(2, pass.Refuse(console));
        Assert.Contains("`right-hand resume` first", console.ToString());
        Assert.Empty(Queue.Items());
    }

    [Fact]
    public void Another_tools_pause_doesnt_hold_this_one()
    {
        PauseFile.Pause(PausePath, ["mail-triage"], Now.AddHours(-1));
        Assert.True(Door().Check(Actor.Auto).Go);
    }

    [Fact]
    public void A_broken_pause_file_holds_every_write()
    {
        File.WriteAllText(PausePath, "{ broken");
        var pass = Door().Check(Message("hello", Actor.Hand));
        Assert.False(pass.Go);
        Assert.Equal(HoldReason.PauseUnreadable, pass.Reason);
    }

    [Fact]
    public void A_guard_that_wont_load_holds_every_send_but_not_a_write_with_no_text()
    {
        var door = Door(kitTier: false);
        Assert.NotNull(door.GuardProblem);
        var pass = door.Check(Message("hello", Actor.Hand));
        Assert.False(pass.Go);
        Assert.Equal(HoldReason.GuardUnreadable, pass.Reason);
        Assert.True(door.Check(Actor.Auto, "calendar entry").Go);
        door.Check(Message("one", Actor.Auto));
        door.Check(Message("two", Actor.Auto));
        Assert.Single(Queue.Items("outbound"));
    }

    [Fact]
    public void An_unattended_send_with_a_term_is_held_and_raised_by_alias_once()
    {
        var door = Door();
        var pass = door.Check(Message("The Bluebell plan", Actor.Auto), what: "post");
        Assert.False(pass.Go);
        Assert.Equal(HoldReason.Findings, pass.Reason);
        door.Check(Message("The Bluebell plan", Actor.Auto), what: "post");     // a watcher's next pass: the same item
        var item = Assert.Single(Queue.Items("outbound"));
        Assert.Equal("teams-post: a post to Project chat held: need-to-know code name A", (string?)item["title"]);
        AllText(t => Assert.DoesNotContain("bluebell", t, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pass.Lines, l => l.Contains("Bluebell"));
    }

    [Fact]
    public void A_tool_that_raises_its_own_item_gets_none_from_the_door()
    {
        Door(raise: false).Check(Message("The Bluebell plan", Actor.Auto));
        Assert.Empty(Queue.Items());
    }

    [Fact]
    public void A_by_hand_override_sends_and_is_journalled_by_alias_with_the_hash()
    {
        var door = Door();
        var held = door.Check(Message("The Bluebell plan", Actor.Hand));
        Assert.False(held.Go);
        Assert.Contains(held.Lines, l => l.Contains("--allow-term \"code name A\""));
        var pass = door.Check(Message("The Bluebell plan", Actor.Hand), Allowances.From(["code name A"], null));
        Assert.True(pass.Go);
        pass.Sent();
        pass.Sent();   // once only
        var line = Assert.Single(Journal.Read(since: Now.AddYears(-1)));
        Assert.Equal(("teams-post", "override", "hand", "need-to-know code name A"), (line.Tool, line.What, line.By, line.Rule));
        Assert.Equal(pass.Verdict!.Sha256, line.Item);
        Assert.Equal("Project chat", line.Subject);
        AllText(t => Assert.DoesNotContain("bluebell", t, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Queue.Items());
    }

    [Fact]
    public void Without_a_guard_folder_only_the_pause_runs()
    {
        var door = Door(guard: false);
        Assert.Null(door.Guard);
        Assert.True(door.Check(Message("The Bluebell plan", Actor.Auto)).Go);
    }

    [Fact]
    public void A_pause_is_read_afresh_at_each_write()
    {
        var door = Door();
        Assert.True(door.Check(Actor.Auto).Go);
        PauseFile.Pause(PausePath, null, Now.AddMinutes(-1));
        Assert.False(door.Check(Actor.Auto).Go);
    }

    [Fact]
    public void Arrived_while_paused_reads_the_history()
    {
        PauseFile.Pause(PausePath, null, Now.AddDays(-3), reason: "leave");
        PauseFile.Resume(PausePath, null, Now.AddDays(-1));
        var door = Door();
        Assert.Equal("leave", door.ArrivedWhilePaused(Now.AddDays(-2))!.Reason);
        Assert.Null(door.ArrivedWhilePaused(Now));
        Assert.True(door.Check(Actor.Auto).Go);
    }

    [Fact]
    public void Plurals()
    {
        Assert.Equal("1 forward", BackgroundTools.WriteDoor.WriteDoor.Plural(1, "forward"));
        Assert.Equal("2 replies", BackgroundTools.WriteDoor.WriteDoor.Plural(2, "reply"));
        Assert.Equal("3 days", BackgroundTools.WriteDoor.WriteDoor.Plural(3, "day"));
        Assert.Equal("2 boxes", BackgroundTools.WriteDoor.WriteDoor.Plural(2, "box"));
        Assert.Equal("2 invite answers", BackgroundTools.WriteDoor.WriteDoor.Plural(2, "invite answer"));
        Assert.Equal(["pause", "outbound-guard"], BackgroundTools.WriteDoor.WriteDoor.Capabilities);
    }

    [Fact]
    public void A_held_pass_cant_be_marked_sent()
    {
        PauseFile.Pause(PausePath, null, Now.AddHours(-1));
        Assert.Throws<InvalidOperationException>(() => Door().Check(Actor.Auto).Sent());
        _ = new JsonObject();
    }
}
