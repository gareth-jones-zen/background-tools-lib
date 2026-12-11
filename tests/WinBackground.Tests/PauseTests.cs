using System.Text;
using WinBackground;

namespace WinBackground.Tests;

public class PauseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 17, 30, 0, TimeSpan.Zero);

    private static string NewPath() => Path.Combine(TestTemp.NewFolder("pause"), "pause.json");

    [Fact]
    public void No_setting_or_no_file_is_not_paused()
    {
        foreach (var pause in new[] { Pause.Read(null), Pause.Read(""), Pause.Read(NewPath()) })
        {
            var gate = pause.For("mail-triage", Now);
            Assert.False(gate.Paused);
            Assert.False(gate.Holds(Actor.Auto));
            Assert.False(gate.Holds(Actor.Hand));
            Assert.Null(gate.Note(Actor.Auto, Now));
            Assert.Null(pause.WasPaused("mail-triage", Now));
        }
    }

    [Fact]
    public void Soft_holds_unattended_writes_only_and_hard_holds_both()
    {
        var path = NewPath();
        PauseFile.Pause(path, null, Now, until: Now.AddDays(19), reason: "leave");
        var soft = Pause.Read(path).For("mail-triage", Now.AddHours(1));
        Assert.True(soft.Paused);
        Assert.Equal("all", soft.Scope);
        Assert.True(soft.Holds(Actor.Auto));
        Assert.False(soft.Holds(Actor.Hand));
        PauseFile.Pause(path, null, Now.AddHours(2), hard: true);
        var hard = Pause.Read(path).For("mail-triage", Now.AddHours(3));
        Assert.True(hard.Holds(Actor.Auto));
        Assert.True(hard.Holds(Actor.Hand));
        Assert.Equal(Now, hard.Entry!.Since);                     // a pause changed keeps its start
        Assert.Null(hard.Entry.Until);
    }

    [Fact]
    public void A_pause_ends_by_itself_at_its_until_and_stays_in_the_history()
    {
        var path = NewPath();
        var until = new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero);
        PauseFile.Pause(path, null, Now, until: until, reason: "leave");
        var pause = Pause.Read(path);
        Assert.True(pause.For("x", until.AddSeconds(-1)).Paused);
        Assert.False(pause.For("x", until).Paused);
        Assert.Equal("leave", pause.WasPaused("x", Now.AddDays(3))!.Reason);
        Assert.Null(pause.WasPaused("x", until));
        Assert.Null(pause.WasPaused("x", Now.AddSeconds(-1)));
        // The next write moves it into the history, ending at its until.
        PauseFile.Pause(path, ["other-tool"], until.AddDays(1));
        var after = Pause.Read(path);
        Assert.Null(after.State.All);
        var window = Assert.Single(after.State.History);
        Assert.Equal(("all", Now, (DateTimeOffset?)until), (window.Scope, window.From, window.To));
        Assert.Equal("leave", after.WasPaused("x", Now.AddDays(3))!.Reason);
    }

    [Fact]
    public void A_tools_own_pause_holds_only_that_tool()
    {
        var path = NewPath();
        PauseFile.Pause(path, ["calendar-room-booking"], Now, reason: "rooms wrong this week");
        var pause = Pause.Read(path);
        Assert.True(pause.For("Calendar-Room-Booking", Now).Holds(Actor.Auto));
        Assert.Equal("calendar-room-booking", pause.For("calendar-room-booking", Now).Scope);
        Assert.False(pause.For("mail-triage", Now).Paused);
        Assert.Null(pause.WasPaused("mail-triage", Now.AddMinutes(1)));
        Assert.NotNull(pause.WasPaused("calendar-room-booking", Now.AddMinutes(1)));
    }

    [Fact]
    public void The_strongest_pause_wins_hard_first_then_the_later_end()
    {
        var state = PauseState.Empty
            .With("all", Now, Now.AddDays(2), "leave", hard: false)
            .With("mail-triage", Now, Now.AddDays(1), "incident", hard: true);
        var gate = Pause.From(state).For("mail-triage", Now.AddHours(1));
        Assert.Equal(("mail-triage", true), (gate.Scope, gate.Hard));
        var later = PauseState.Empty.With("all", Now, Now.AddDays(2), "a", false).With("t", Now, null, "b", false);
        Assert.Equal("t", Pause.From(later).For("t", Now).Scope);
    }

    [Fact]
    public void Resume_ends_the_pauses_into_the_history()
    {
        var path = NewPath();
        PauseFile.Pause(path, null, Now, reason: "leave");
        PauseFile.Pause(path, ["a-tool", "b-tool"], Now);
        var one = PauseFile.Resume(path, ["a-tool", "not-paused"], Now.AddHours(1));
        Assert.Equal(["a-tool"], one.Scopes);
        Assert.True(Pause.Read(path).For("b-tool", Now.AddHours(2)).Paused);
        var all = PauseFile.Resume(path, null, Now.AddHours(2));
        Assert.Equal(["all", "b-tool"], all.Scopes);
        var pause = Pause.Read(path);
        Assert.False(pause.For("b-tool", Now.AddHours(3)).Paused);
        Assert.Equal(3, pause.State.History.Count);
        Assert.NotNull(pause.WasPaused("c-tool", Now.AddMinutes(30)));
        Assert.Null(pause.WasPaused("c-tool", Now.AddHours(2)));
    }

    [Fact]
    public void History_older_than_90_days_goes()
    {
        var state = PauseState.Empty.With("all", Now, null, null, false).Without("all", Now.AddDays(1));
        Assert.Single(state.Tidy(Now.AddDays(90)).History);
        Assert.Empty(state.Tidy(Now.AddDays(92)).History);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[1, 2]")]
    [InlineData("{\"version\": 2}")]
    [InlineData("{\"version\": 1, \"all\": {\"since\": \"2026-12-16T17:30:00\"}}")]
    [InlineData("{\"version\": 1, \"all\": {\"since\": \"2026-12-16T17:30:00+00:00\", \"hard\": \"yes\"}}")]
    [InlineData("{\"version\": 1, \"tools\": []}")]
    public void A_file_that_wont_read_holds_every_write_by_hand_too(string text)
    {
        var path = NewPath();
        File.WriteAllText(path, text);
        var logged = new List<string>();
        var pause = Pause.Read(path, logged.Add);
        Assert.True(pause.IsBroken);
        var gate = pause.For("anything", Now);
        Assert.True(gate.Holds(Actor.Auto));
        Assert.True(gate.Holds(Actor.Hand));
        Assert.Contains("`right-hand resume` rewrites it", gate.Note(Actor.Hand, Now));
        var line = Assert.Single(logged);
        Assert.Contains("every write is held", line);
    }

    [Fact]
    public void Not_utf8_is_broken_too()
    {
        var path = NewPath();
        File.WriteAllBytes(path, [0x7B, 0xFF, 0xFE, 0x7D]);
        Assert.True(Pause.Read(path).IsBroken);
    }

    [Fact]
    public void Resume_rewrites_a_broken_file_and_keeps_a_copy()
    {
        var path = NewPath();
        File.WriteAllText(path, "garbage");
        var change = PauseFile.Resume(path, null, Now);
        Assert.True(change.WasBroken);
        Assert.False(Pause.Read(path).IsBroken);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, "pause.broken-*.json"));
    }

    [Fact]
    public void The_files_bytes()
    {
        var path = NewPath();
        var plus = TimeSpan.FromHours(1);
        PauseFile.Pause(path, null, new DateTimeOffset(2026, 12, 16, 17, 30, 0, TimeSpan.Zero), until: new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero), reason: "leave");
        PauseFile.Pause(path, ["b-tool"], new DateTimeOffset(2026, 12, 16, 18, 0, 0, plus), hard: true);
        PauseFile.Resume(path, ["b-tool"], new DateTimeOffset(2026, 12, 16, 19, 0, 0, plus));
        const string expected = """
            {
              "version": 1,
              "all": {
                "since": "2026-12-16T17:30:00+00:00",
                "until": "2027-01-04T09:00:00+00:00",
                "reason": "leave",
                "hard": false
              },
              "tools": {},
              "history": [
                {
                  "scope": "b-tool",
                  "from": "2026-12-16T18:00:00+01:00",
                  "to": "2026-12-16T19:00:00+01:00",
                  "reason": null,
                  "hard": true
                }
              ]
            }

            """;
        Assert.Equal(expected.Replace("\r\n", "\n"), Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]);
        Assert.Equal(PauseState.Parse(File.ReadAllBytes(path)).ToBytes(), File.ReadAllBytes(path));
    }

    [Fact]
    public void Writers_at_the_same_moment_never_lose_a_change()
    {
        var path = NewPath();
        var tools = Enumerable.Range(1, 12).Select(i => $"tool-{i}").ToList();
        Parallel.ForEach(tools, new ParallelOptions { MaxDegreeOfParallelism = 6 }, t => PauseFile.Pause(path, [t], Now));
        Assert.Equal(tools.Order(StringComparer.Ordinal), Pause.Read(path).State.Tools.Keys.Order(StringComparer.Ordinal));
        Parallel.ForEach(tools, new ParallelOptions { MaxDegreeOfParallelism = 6 }, t => PauseFile.Resume(path, [t], Now.AddHours(1)));
        var after = Pause.Read(path).State;
        Assert.Empty(after.Tools);
        Assert.Equal(12, after.History.Count);
    }

    [Fact]
    public void An_until_in_the_past_is_refused()
    {
        Assert.Throws<ArgumentException>(() => PauseFile.Pause(NewPath(), null, Now, until: Now.AddMinutes(-1)));
    }

    [Fact]
    public void The_notes_say_what_happens()
    {
        var zone = TimeZoneInfo.Utc;
        var state = PauseState.Empty.With("all", Now, new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero), "leave", false);
        var gate = Pause.From(state).For("mail-triage", Now.AddHours(1));
        var later = Now.AddHours(1);
        Assert.Equal("paused (all) since 17:30, until Mon 4 Jan 2027 09:00: leave", gate.Describe(later, zone));
        Assert.Equal("Paused (all) since 17:30, until Mon 4 Jan 2027 09:00: leave: held, nothing sent.", gate.Note(Actor.Auto, later, zone));
        Assert.Equal("Paused (all) since 17:30, until Mon 4 Jan 2027 09:00: leave: this goes because you ran it by hand.", gate.Note(Actor.Hand, later, zone));
        var hard = Pause.From(PauseState.Empty.With("mail-triage", Now, null, null, true)).For("mail-triage", Now.AddDays(1));
        Assert.Equal("Paused hard (mail-triage) since Wed 16 Dec 17:30, until resumed: held, nothing sent. `right-hand resume` first.",
            hard.Note(Actor.Hand, Now.AddDays(1), zone));
        Assert.Equal("Mon 4 Jan", PauseGate.When(new DateTimeOffset(2027, 1, 4, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), zone));
    }

    [Fact]
    public void The_lock_is_named_from_the_folder_and_file()
    {
        Assert.Equal("my-right-hand-pause", PauseFile.LockName(@"C:\Users\x\AppData\Local\My-Right-Hand\pause.json"));
    }

    [Fact]
    public void Actor_names_are_the_journals()
    {
        Assert.Equal("auto", Actor.Auto.Name());
        Assert.Equal("hand", Actor.Hand.Name());
        Assert.Equal(Actor.Hand, ActorText.Parse(" Hand "));
        Assert.Throws<FormatException>(() => ActorText.Parse("someone"));
    }
}
