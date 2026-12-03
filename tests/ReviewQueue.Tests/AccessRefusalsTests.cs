namespace ReviewQueue.Tests;

public class AccessRefusalsTests
{
    private sealed class Clock
    {
        public DateTime Now = new(2026, 12, 3, 7, 45, 0);
    }

    private static (AccessRefusals Refusals, QueueFile Queue, List<string> Log, Clock Clock) Make(TempFolder folder, bool withQueue = true)
    {
        var clock = new Clock();
        var queue = new QueueFile(folder.File("review.json"), QueueFileTests.UniqueLock(), 30, () => clock.Now);
        var log = new List<string>();
        var refusals = new AccessRefusals("sharepoint-files", AccessRefusals.Beside(folder.File("state.json"), "sharepoint-files"), withQueue ? queue : null, log.Add, () => clock.Now);
        return (refusals, queue, log, clock);
    }

    [Fact]
    public void A_refusal_is_logged_and_raised_once_as_one_access_item()
    {
        using var folder = new TempFolder();
        var (refusals, queue, log, clock) = Make(folder);
        Assert.True(refusals.Refused("strategic-priorities", "not found, or not shared with you (404 itemNotFound)", "the PMO's folders"));
        var item = Assert.Single(queue.Items());
        Assert.Equal("access", (string?)item["source"]);
        Assert.Equal("refused", (string?)item["type"]);
        Assert.Equal("sharepoint-files: can't read the PMO's folders", (string?)item["title"]);
        Assert.Equal("sharepoint-files", (string?)item["tool"]);
        Assert.Equal("strategic-priorities", (string?)item["name"]);
        Assert.Equal("2026-12-03T07:45:00", (string?)item["since"]);
        Assert.Equal("strategic-priorities: access refused, skipped: not found, or not shared with you (404 itemNotFound)", Assert.Single(log));

        // The next runs: no second item, and a line at most hourly.
        clock.Now = clock.Now.AddMinutes(15);
        Assert.False(refusals.Refused("strategic-priorities", "refused with 403 accessDenied"));
        Assert.Single(log);
        clock.Now = clock.Now.AddMinutes(50);
        Assert.False(refusals.Refused("strategic-priorities", "refused with 403 accessDenied"));
        Assert.Equal(2, log.Count);
        Assert.StartsWith("strategic-priorities: still refused (since 2026-12-03T07:45:00), skipped", log[1]);
        Assert.Single(queue.Items());
        Assert.True(refusals.IsRefused("strategic-priorities"));
        Assert.Equal(["strategic-priorities"], refusals.Names);
    }

    [Fact]
    public void Cleared_by_the_person_while_still_refused_it_is_not_raised_again()
    {
        using var folder = new TempFolder();
        var (refusals, queue, _, _) = Make(folder);
        refusals.Refused("exco", "refused with 403");
        queue.Done(["access"]);
        refusals.Refused("exco", "refused with 403");
        Assert.Empty(queue.Items());
    }

    [Fact]
    public void Readable_again_clears_the_item_and_a_later_refusal_raises_a_new_one()
    {
        using var folder = new TempFolder();
        var (refusals, queue, log, clock) = Make(folder);
        queue.Add("other-tool", "note", new System.Text.Json.Nodes.JsonObject { ["title"] = "kept" });
        refusals.Refused("exco", "refused with 403", "the ExCo notes channel");
        refusals.Refused("smt", "the notebook isn't shared with you");
        Assert.Equal(3, queue.Items().Count);
        refusals.Readable("exco");
        Assert.Equal(["kept", "sharepoint-files: can't read smt"], queue.Items().Select(i => (string?)i["title"]));
        Assert.Equal("exco: readable again (refused since 2026-12-03T07:45:00); its access item cleared", log[^1]);
        Assert.False(refusals.IsRefused("exco"));
        var lines = log.Count;
        refusals.Readable("exco");   // nothing remembered: nothing logged
        Assert.Equal(lines, log.Count);
        clock.Now = clock.Now.AddDays(1);
        Assert.True(refusals.Refused("exco", "refused with 403", "the ExCo notes channel"));
        Assert.Equal("2026-12-04T07:45:00", (string?)queue.Items("access").Single(i => (string?)i["name"] == "exco")["since"]);
    }

    [Fact]
    public void Sources_taken_out_of_the_settings_are_forgotten_and_their_items_cleared()
    {
        using var folder = new TempFolder();
        var (refusals, queue, log, _) = Make(folder);
        refusals.Refused("a", "refused with 403");
        refusals.Refused("b", "refused with 403");
        refusals.Retain(["b", "c"]);
        Assert.Equal(["b"], refusals.Names);
        Assert.Equal("b", (string?)Assert.Single(queue.Items())["name"]);
        Assert.Equal("a: no longer in the settings, so its access item is cleared", log[^1]);
    }

    [Fact]
    public void Another_tools_item_for_a_source_of_the_same_name_is_left_alone()
    {
        using var folder = new TempFolder();
        var (refusals, queue, _, clock) = Make(folder);
        var other = new AccessRefusals("teams-channel-sync", folder.File("tcs-access.json"), queue, _ => { }, () => clock.Now);
        refusals.Refused("x", "refused with 403");
        other.Refused("x", "refused with 403");
        refusals.Readable("x");
        Assert.Equal("teams-channel-sync", (string?)Assert.Single(queue.Items())["tool"]);
    }

    [Fact]
    public void With_no_queue_it_only_logs_and_remembers()
    {
        using var folder = new TempFolder();
        var (refusals, queue, log, _) = Make(folder, withQueue: false);
        Assert.True(refusals.Refused("x", "refused with 403"));
        Assert.Single(log);
        Assert.Empty(queue.Items());
        Assert.True(refusals.IsRefused("x"));
    }

    [Fact]
    public void A_queue_it_cannot_write_is_logged_and_the_item_tried_again_next_time()
    {
        using var folder = new TempFolder();
        var (refusals, queue, log, _) = Make(folder);
        File.WriteAllText(queue.Path, """{"items": "not a list"}""");   // JSON that isn't a queue: refused, nothing written
        Assert.True(refusals.Refused("x", "refused with 403"));
        Assert.Contains(log, line => line.StartsWith("x: couldn't raise its access item (tried again next time)", StringComparison.Ordinal));
        File.Delete(queue.Path);
        Assert.False(refusals.Refused("x", "refused with 403"));
        Assert.Single(queue.Items());
    }

    [Fact]
    public void A_damaged_record_starts_afresh_without_throwing()
    {
        using var folder = new TempFolder();
        var (refusals, queue, log, _) = Make(folder);
        File.WriteAllText(refusals.StateFile, "{not json");
        Assert.Empty(refusals.Names);
        Assert.True(refusals.Refused("x", "refused with 403"));
        Assert.Single(queue.Items());
        File.WriteAllText(refusals.StateFile, """{"refused": {"x": {"since": 5}, "y": {"since": "2026-12-01T09:00:00", "raised": "yes"}}}""");
        Assert.Equal(["y"], refusals.Names);   // x dropped; y kept and, its raised flag unreadable, raised
        refusals.Refused("y", "refused with 403");
        Assert.Equal(2, queue.Items().Count);
        Assert.Contains(log, line => line.StartsWith("access: couldn't read", StringComparison.Ordinal));
    }

    [Fact]
    public void The_record_sits_beside_the_tools_state_file() =>
        Assert.Equal(Path.Combine(Path.GetTempPath(), "x", "onenote-sync-access-refused.json"),
            AccessRefusals.Beside(Path.Combine(Path.GetTempPath(), "x", "state.json"), "onenote-sync"));
}
