using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ActivityJournal;
using BackgroundTools.Frontmatter;
using Decks;
using M365Graph;
using PyCompat;
using RepoCommit;
using ReviewQueue;
using WinBackground;

/// <summary>LockHelper aot-smoke: the 13 Nov 2026 additions run once each under Native AOT (the regex interpreter,
/// the kernel32 imports behind PyPath.Resolve, the generated entity table, a raw Graph call over a fake handler,
/// Shell.Run with UTF-8 stdin), and ReviewQueue, ActivityJournal, RepoCommit (git on the PATH) Decks (a deck built in memory, its picture pulled out) and Frontmatter (a header repaired and read), and the quieter-notifications pieces (the event log and logon P/Invoke, Settle, AtomicFile, the notification record, the token cache's lock), and Graph's throttling (a capped Retry-After, held by Settle), the shared Outlook cap, a batch of GETs on two slots, and a run that slept mid-retry settled from the wake, and the pause file, the outbound guard and the write door (11 Dec 2026). Prints "ok", or what went wrong and exits 1. No network: the handler is fake.</summary>
internal static class AotSmoke
{
    public static async Task<int> Run()
    {
        var problems = new List<string>();
        void Check(bool good, string what)
        {
            if (!good)
                problems.Add(what);
        }

        Check(PyRegex.IsMatch(@"\bsprint (\d+)\b", "Sprint 4 plan", ignoreCase: true), "PyRegex");
        Check(PyHtml.Unescape("&pound;5 &notit;") == (char)0xA3 + "5 " + (char)0xAC + "it;", "PyHtml");
        Check(PyTime.IsoFormat(PyTime.FromIsoFormat("2026-11-12T24:00", PyTime.Zone("Europe/London"))) == "2026-11-13T00:00:00+00:00", "PyTime");
        Check(PyJson.Dump(new JsonObject { ["b"] = 1, ["a"] = true }, sortKeys: true) == "{\"a\": true, \"b\": 1}", "PyJson");
        Check(string.Join("|", UnifiedDiff.Lines(["a"], ["b"], "x", "y")) == "--- x|+++ y|@@ -1 +1 @@|-a|+b", "UnifiedDiff");
        Check(PyStr.Lower("ABC") == "abc" && PyStr.Int(" 4_2 ") == 42, "PyStr");
        Check(PyPath.Resolve(Path.GetTempPath()).Length > 3, "PyPath.Resolve");
        // v0.3: the generated Unicode tables, named groups, emoji as one character, Python's IGNORECASE, str.format.
        var emoji = char.ConvertFromUtf32(0x1F600);
        Check(PyStr.Lower("İΣAΣ") == "i̇σaς" && PyStr.CaseFold("Straße") == "strasse", "PyStr v0.3");
        Check(PyRegex.Get("(?P<who>[A-Z]{2}) catch-?up").Find("AM catch-up")?.Group("who") == "AM", "PyRegex groups");
        Check(PyRegex.Get(".").FindAll("a" + emoji).Count == 2 && PyRegex.IsMatch("lis", "LİS", true), "PyRegex v0.3");
        Check(PyFormat.Format("{who} {date:%Y-%m}", new Dictionary<string, object?> { ["who"] = "AM", ["date"] = new DateOnly(2026, 11, 2) }) == "AM 2026-11", "PyFormat");
        Check(Py.ReprString("a b") == "'a\\xa0b'" && Locks.Key("a.md") == "fecccc97532467ad", "ReprString and Locks.Key");

        var echo = Shell.Run(Environment.ProcessPath!, ["echo"], TimeSpan.FromSeconds(30), stdin: "x\n", utf8: true);
        Check(echo.ExitCode == 7 && echo.StandardOutput.Contains("x\n", StringComparison.Ordinal), "Shell.Run");
        // 8 Dec 2026: StartDetached's CreateProcessW with a handle list, and its early-exit check.
        var failed = Shell.StartDetached(Environment.ProcessPath!, ["fail-fast", "a b"]);
        Check(failed.FailedAtStart && failed.ExitCode == 2 && failed.Describe().StartsWith(@"exited 2 at start: usage: tool", StringComparison.Ordinal)
              && failed.Output.Contains("arg=a b\n", StringComparison.Ordinal), "Shell.StartDetached");

        // WinBackground v0.7: the folder, ownership, a read-only status of a made-up task in a made-up folder, and the
        // guard refusing a change before anything runs.
        Check(TaskFolder.For(null, "Test User") == @"\right-hand\Test User\" && TaskFolder.Resolve(@"\a\b", "x") == (@"\a\", "b")
              && TaskOwnership.Of(Environment.ProcessPath, AppContext.BaseDirectory) == TaskOwner.ThisCopy, "TaskFolder");
        var madeUp = new ScheduledTask($@"\background-tools-lib-aot-{Guid.NewGuid():N}\x");
        Check(madeUp.Status() is null, "ScheduledTask.Status");
        var guard = Environment.GetEnvironmentVariable(TaskFolder.GuardVariable);
        Environment.SetEnvironmentVariable(TaskFolder.GuardVariable, "off");
        try
        {
            var refused = new ScheduledTask(madeUp.Name) { Log = _ => { } };
            Check(!refused.Disable() && refused.Enable(@"C:\x\x.exe", ["run"], null).StartsWith("not registered", StringComparison.Ordinal), "the RIGHT_HAND_TASKS guard");
        }
        finally
        {
            Environment.SetEnvironmentVariable(TaskFolder.GuardVariable, guard);
        }
        // Dec 2026: one exception type for a refused change, and its one-line report.
        var report = new StringWriter();
        Check(TaskChangeException.Report(new TaskOwnedElsewhereException("x", @"\", @"C:\y\y.exe", "Not this copy's.", "run-queue"), report) == 1
              && report.ToString().Trim() == "Not this copy's."
              && TaskChangeException.Line(new TaskChangeException("Busy", retry: true)) == "Busy. Run `autostart on` again in a minute.", "TaskChangeException");

        var graph = new GraphClient(new GraphClientOptions { Log = _ => { } }, new Fake(),
            token: (_, _) => Task.FromResult("t"), delay: (_, _) => Task.CompletedTask);
        var reply = await graph.SendRawAsync(HttpMethod.Post, "/x", Encoding.UTF8.GetBytes("<p/>"), "text/html", GraphRetryPolicy.Write);
        Check(reply.Status == HttpStatusCode.Created && reply.Body.Length == 3, "SendRawAsync");
        Check((string?)(await graph.GetAsync("/me"))["id"] == "1", "GetAsync");

        // ReviewQueue: an id as Python's, a write through the lock, and the file read back.
        var folder = Directory.CreateTempSubdirectory("aot-review-").FullName;
        try
        {
            var queue = new QueueFile(Path.Combine(folder, "queue.json"), "aot-review-" + Environment.ProcessId);
            queue.Replace("ev", [new ReviewItem("question", new JsonObject { ["title"] = "Thu 26 Nov: Travel block says EV but work plan says remote. Book EV?" })]);
            var added = queue.Add("s", "t", new JsonObject { ["title"] = "é" });
            Check(queue.Items("ev").Single()["id"]!.GetValue<string>() == "a0d27046" && queue.Items().Count == 2
                  && queue.Update("s", new JsonObject { ["title"] = "é" }, new JsonObject { ["seen"] = true }) == 1
                  && queue.Done([added]) == 1, "ReviewQueue");

            // AccessRefusals: raised once, its record written and read back, cleared when readable again.
            var refusals = new AccessRefusals("aot", AccessRefusals.Beside(Path.Combine(folder, "state.json"), "aot"), queue, _ => { });
            var reason = AccessRefusal.Reason(new GraphRequestException(HttpStatusCode.NotFound, "GET", "/shares/x", "{}")) ?? "";
            Check(refusals.Refused("src", reason) && !refusals.Refused("src", reason) && queue.Items("access").Count == 1
                  && refusals.IsRefused("src"), "AccessRefusals");
            refusals.Readable("src");
            Check(queue.Items("access").Count == 0 && !refusals.IsRefused("src"), "AccessRefusals cleared");
        }
        finally
        {
            Directory.Delete(folder, true);
        }

        // ActivityJournal: a line written through the lock and read back, filtered by tool.
        var journalFolder = Directory.CreateTempSubdirectory("aot-journal-").FullName;
        try
        {
            var journal = new Journal(Path.Combine(journalFolder, "journal.jsonl"), "aot-journal-" + Environment.ProcessId);
            var line = journal.Write(new JournalEntry { Tool = "t", What = "delete", Subject = "é", Sensitivity = Sensitivity.Private, Undo = "t restore 1" });
            Check(journal.Read(tool: "t").SingleOrDefault() == line && journal.Read(tool: "other").Count == 0, "ActivityJournal");
        }
        finally
        {
            Directory.Delete(journalFolder, true);
        }

        // RepoCommit: [git] read from JSON, and one file committed in a new repository (git on the PATH, as on CI).
        var repo = Directory.CreateTempSubdirectory("aot-git-").FullName;
        try
        {
            var settings = GitSettings.Read(JsonNode.Parse("{\"repo\": \".\", \"trailers\": [\"Co-Authored-By: X <x@example.com>\"]}"),
                "x.json", p => Path.Combine(repo, p), "\"git\"");
            foreach (var args in new[] { "init -q -b main", "config user.name T", "config user.email t@example.com", "config commit.gpgsign false" })
                Shell.Run("git", args.Split(' '), TimeSpan.FromSeconds(60), workingDirectory: repo);
            File.WriteAllText(Path.Combine(repo, "a.md"), "a");
            File.WriteAllText(Path.Combine(repo, "b.md"), "b");
            var committed = settings.Open().Commit("A", ["a.md"], trailers: settings.Trailers);
            Check(committed.Committed && committed.Paths.SequenceEqual(["a.md"])
                  && settings.Open().Changed(["a.md", "b.md"]).SequenceEqual(["b.md"]), "RepoCommit");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(repo, true);
        }

        // Decks: a one-slide deck built in memory (XML parts and a PNG), read with its picture pulled out and written.
        var deck = Deck.Read(SmokeDeck(), new DeckOptions { Pictures = true });
        Check(deck.Pictures.SingleOrDefault()?.Name == "slide-01-1.png"
              && DeckMarkdown.Write(deck, new DeckMarkdownOptions { PicturesFolder = "d-assets" })
                 == "## Slide 1: Smoke\n\nHello\n\n![Slide 1, picture 1](d-assets/slide-01-1.png)\n", "Decks");

        // Frontmatter: a value written, a broken header checked and repaired, and read back.
        var broken = "---\nsource: a \"FW: b\", received c\nnote: 'it''s'\nstatus: 'built GJ's request' # kept\n---\nbody\n";
        var repaired = Frontmatter.Repair(broken);
        Check(Frontmatter.Line("status", "On the list: No.3") == "status: 'On the list: No.3'"
              && Frontmatter.Check(broken).First().Line == 2 && repaired.Left.Count == 0
              && repaired.Text.Contains("status: 'built GJ''s request' # kept\n", StringComparison.Ordinal)
              && Frontmatter.Read(repaired.Text).Get("source") == "a \"FW: b\", received c"
              && Frontmatter.Read(repaired.Text).Get("note") == "it's", "Frontmatter");

        // The pause gate and the outbound guard (11 Dec 2026): the pause file written under its lock and read, the
        // guard's tiers (TOML, the embedded kit tier), its regexes with timeouts, a Word document read, and the door.
        var gatesDir = Path.Combine(Path.GetTempPath(), "lockhelper-gates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(gatesDir);
        try
        {
            var pauseFile = Path.Combine(gatesDir, "pause.json");
            var t0 = DateTimeOffset.Now;
            PauseFile.Pause(pauseFile, ["smoke-tool"], t0, reason: "smoke");
            var pause = Pause.Read(pauseFile);
            Check(pause.For("smoke-tool", t0).Holds(Actor.Auto) && !pause.For("smoke-tool", t0).Holds(Actor.Hand)
                  && !pause.For("other", t0).Paused && PauseFile.Resume(pauseFile, null, t0.AddMinutes(1)).Scopes.Count == 1
                  && Pause.Read(pauseFile).WasPaused("smoke-tool", t0.AddSeconds(30)) is not null, "Pause");
            File.WriteAllText(Path.Combine(gatesDir, "outbound-guard-kit.toml"), BackgroundTools.Outbound.OutboundGuard.KitTierText);
            File.WriteAllText(Path.Combine(gatesDir, "outbound-guard.toml"), "[[term]]\nalias = \"code name A\"\nterm = \"Bluebell\"\nheard = [\"blue bell\"]\n");
            var door = BackgroundTools.WriteDoor.WriteDoor.Open(new BackgroundTools.WriteDoor.DoorOptions
            {
                Tool = "smoke-tool", PauseFile = pauseFile, GuardFolder = gatesDir,
                Guard = new BackgroundTools.Outbound.GuardOptions { OrgDomains = ["example.org"] },
            });
            var held = door.Check(new BackgroundTools.Outbound.OutboundMessage
            {
                Tool = "smoke-tool", Recipients = ["a@example.org"], By = Actor.Hand,
                Body = "The blue bell plan, ghp_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789, card 4111 1111 1111 1111",
            });
            Check(!held.Go && held.ExitCode == 2 && held.Verdict!.Findings.Count == 3 && door.Guard!.Redact("Bluebell") == "[code name A]"
                  && door.Guard.PromptBlock(BackgroundTools.Outbound.PromptUse.Shareable).Contains("*Bluebell*", StringComparison.Ordinal)
                  && BackgroundTools.Outbound.TextOf.Html("<p>a&amp;b</p>") == "\na&b\n", "Outbound and WriteDoor");
        }
        finally
        {
            Directory.Delete(gatesDir, recursive: true);
        }

        // Quieter notifications (Dec 2026): the System event log and the session's logon read through P/Invoke (either
        // may be unknown on a build machine, and an unreadable log may throw IOException), Settle on a fake clock,
        // Transient, AtomicFile, the notification record, and the token cache's lock and description.
        var realWakes = new SystemWakeSource();
        try
        {
            Check(realWakes.LastWakeUtc() is not { } woke || woke < DateTime.UtcNow.AddMinutes(1), "SystemWakeSource wake");
        }
        catch (IOException)
        {
        }
        Check(realWakes.LogonUtc() is not { } logon || logon < DateTime.UtcNow.AddMinutes(1), "SystemWakeSource logon");
        var wake = new DateTime(2026, 12, 2, 8, 44, 0, DateTimeKind.Utc);
        var now = wake.AddSeconds(40);
        var settling = new Settling(new SmokeWakes(wake), () => now, TimeSpan.Zero);
        var tries = 0;
        var settled = Settle.Run(() => ++tries == 1 ? throw new HttpRequestException(HttpRequestError.NameResolutionError, "no DNS") : "ok", null,
            new SettleOptions { Settling = settling, Window = TimeSpan.FromMinutes(5), Delay = (w, _) => { now += w; return Task.CompletedTask; } });
        Check(settled == "ok" && tries == 2 && settling.Within(TimeSpan.FromMinutes(5)) && !Transient.Is(new FormatException()), "Settle");
        // 4 Dec 2026: a run that slept 85 minutes in its wait is settled from the wake, its guard counting time awake.
        var mono = TimeSpan.Zero;
        using var awake = new AwakeClock(() => mono, TimeSpan.Zero, TimeSpan.FromMinutes(1));
        var slept = false;
        tries = 0;
        var sleptRun = Settle.Run(() => ++tries <= 2 ? throw new HttpRequestException(HttpRequestError.NameResolutionError, "no DNS") : "ok", null,
            SettleOptions.ForRun(TimeSpan.FromMinutes(5), "run", () => awake.Elapsed, settling, (w, _) =>
            {
                if (!slept)
                {
                    slept = true;
                    now += TimeSpan.FromMinutes(85);
                    mono += TimeSpan.FromMinutes(85);
                }
                now += w;
                mono += w;
                return Task.CompletedTask;
            }));
        Check(sleptRun == "ok" && tries == 3 && awake.Sleeps == 1 && awake.Elapsed < TimeSpan.FromMinutes(2), "Settle after sleeping");
        // 3 Dec 2026: Graph's throttling. A 429 with an hour's Retry-After is waited a minute a try, then thrown as a
        // throttle, which Settle holds just after the wake and retries.
        var waits = new List<TimeSpan>();
        var throttled = new GraphClient(new GraphClientOptions { Log = _ => { } }, new Throttling(),
            token: (_, _) => Task.FromResult("t"), delay: (w, _) => { waits.Add(w); return Task.CompletedTask; });
        GraphRequestException? throttle = null;
        try
        {
            await throttled.GetAsync("/me/calendarView");
        }
        catch (GraphRequestException error)
        {
            throttle = error;
        }
        now = wake.AddSeconds(20);
        tries = 0;
        var heldThrottle = Settle.Run(() => ++tries == 1 ? throw throttle! : "ok", null,
            new SettleOptions { Settling = settling, Window = TimeSpan.FromMinutes(5), Delay = (w, _) => { now += w; return Task.CompletedTask; } });
        Check(throttle is { Throttled: true, RetryAfter.TotalSeconds: 3600 } && waits.Count == 2 && waits.All(w => w == Graph.MaxRetryAfter)
              && Transient.Kind(throttle) == TransientKind.Throttled && Transient.Describe(TransientKind.Throttled) == "throttled"
              && heldThrottle == "ok" && tries == 2, "Graph throttling");
        // 3 Dec 2026: the shared Outlook cap: which calls it covers, a slot file held and given back, a full set refused.
        var slotsFolder = Directory.CreateTempSubdirectory("aot-slots-").FullName;
        try
        {
            var slots = new OutlookLimiter(slotsFolder, 1) { MaxWait = TimeSpan.Zero };
            var first = await slots.EnterAsync("smoke");
            var second = await slots.EnterAsync("smoke");
            first?.Dispose();
            var third = await slots.EnterAsync("smoke");
            third?.Dispose();
            Check(first is not null && second is null && third is not null && OutlookLimiter.IsOutlook("/me/calendarView?x=1")
                  && !OutlookLimiter.IsOutlook("/teams/x/channels") && OutlookLimiter.IsOutlook("/$batch", "{\"requests\":[{\"url\":\"/me/events\"}]}"),
                "OutlookLimiter");
            // 4 Dec 2026: a batch of GETs, each Outlook request one slot: two slots, so three messages go 2 then 1, in order.
            var many = new OutlookLimiter(slotsFolder, 2) { MaxWait = TimeSpan.FromSeconds(5) };
            var batchHandler = new Batching();
            var batcher = new GraphClient(new GraphClientOptions { Log = _ => { }, OutlookLimiter = many }, batchHandler,
                token: (_, _) => Task.FromResult("t"), delay: (_, _) => Task.CompletedTask);
            var answers = await batcher.BatchGetAsync(["/me/messages/a", "/me/messages/b", "/me/messages/c"]);
            Check(batchHandler.Sizes.SequenceEqual([2, 1]) && answers.Count == 3 && answers.All(a => a.IsSuccess)
                  && (string?)answers[2].Json()["id"] == "/me/messages/c", "Graph batch");
        }
        finally
        {
            Directory.Delete(slotsFolder, true);
        }
        // 7 Dec 2026: an address with a control character is refused before anything is sent, and the asleep note.
        var guarded = new Fake();
        var addressGuard = new GraphClient(new GraphClientOptions { Log = _ => { } }, guarded, token: (_, _) => Task.FromResult("t"), delay: (_, _) => Task.CompletedTask);
        string refusedAddress;
        try
        {
            await addressGuard.RequestAsync("/me/messages/AAMk\r", HttpMethod.Patch, new System.Text.Json.Nodes.JsonObject());
            refusedAddress = "sent";
        }
        catch (ArgumentException error)
        {
            refusedAddress = error.Message;
        }
        Check(refusedAddress.Contains("(U+000D) at position 17: nothing was sent", StringComparison.Ordinal), "Graph address guard");
        // 11 Dec 2026: Safe Links unwrapped, and an Office file made a PDF through OneDrive (upload, ?format=pdf, delete).
        Check(SafeLinks.In("<https://eur01.safelinks.protection.outlook.com/?url=https%3A%2F%2Fa.example%2Fb&data=1>.") is [{ Url: "https://a.example/b", WasSafeLink: true }],
            "SafeLinks");
        var pdfFolder = Directory.CreateTempSubdirectory("aot-pdf-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(pdfFolder, "deck.pptx"), [1, 2, 3]);
            var pdfGraph = new GraphClient(new GraphClientOptions { Log = _ => { } }, new Converting(), token: (_, _) => Task.FromResult("t"), delay: (_, _) => Task.CompletedTask);
            Check(Encoding.ASCII.GetString(new OfficePdf(pdfGraph, ["Files.ReadWrite.All"]).Convert(Path.Combine(pdfFolder, "deck.pptx"))) == "%PDF-1.7", "OfficePdf");
        }
        finally
        {
            Directory.Delete(pdfFolder, true);
        }
        var napMono = TimeSpan.Zero;
        using var napped = new AwakeClock(() => napMono, TimeSpan.Zero);
        var noNap = napped.AsleepNote();
        napMono += new TimeSpan(35, 31, 20) + AwakeClock.DefaultMaxStep;
        Check(noNap.Length == 0 && napped.AsleepNote() == ", plus 35 h 31 min asleep" && napped.Elapsed == AwakeClock.DefaultMaxStep, "AwakeClock.AsleepNote");
        var quietFolder = Directory.CreateTempSubdirectory("aot-quiet-").FullName;
        try
        {
            var target = Path.Combine(quietFolder, "state.json");
            AtomicFile.Write(target, "{}"u8.ToArray(), "a smoke file");
            var record = Path.Combine(quietFolder, "notifications.jsonl");
            Check(File.ReadAllText(target) == "{}" && NotificationRecord.TryAppend(record, "smoke", "é")
                  && NotificationRecord.Read(record).SingleOrDefault()?.Title == "é", "AtomicFile and NotificationRecord");
            var cache = Path.Combine(quietFolder, "msal-cache.json");
            Check(TokenCacheFile.Write(cache, "{\"Account\": {\"a\": {}}}"u8.ToArray()) && TokenCacheFile.Read(cache) is { Length: > 0 }
                  && TokenCacheFile.Describe(cache).Contains("1 account", StringComparison.Ordinal), "TokenCacheFile lock");
        }
        finally
        {
            Directory.Delete(quietFolder, true);
        }

        if (problems.Count == 0)
        {
            Console.WriteLine("ok");
            return 0;
        }
        Console.WriteLine("failed: " + string.Join(", ", problems));
        return 1;
    }

    private static byte[] SmokeDeck()
    {
        const string ns = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";
        const string rels = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">";
        const string type = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, byte[] bytes)
            {
                using var s = zip.CreateEntry(path).Open();
                s.Write(bytes);
            }
            Add("ppt/presentation.xml", Encoding.UTF8.GetBytes($"<p:presentation {ns}><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>"));
            Add("ppt/_rels/presentation.xml.rels", Encoding.UTF8.GetBytes($"{rels}<Relationship Id=\"rId1\" Type=\"{type}slide\" Target=\"slides/slide1.xml\"/></Relationships>"));
            Add("ppt/slides/slide1.xml", Encoding.UTF8.GetBytes($"<p:sld {ns}><p:cSld><p:spTree>"
                + "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"T\"/><p:cNvSpPr/><p:nvPr><p:ph type=\"title\"/></p:nvPr></p:nvSpPr><p:spPr/><p:txBody><a:p><a:r><a:t>Smoke</a:t></a:r></a:p></p:txBody></p:sp>"
                + "<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"B\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr><p:spPr><a:xfrm><a:off x=\"0\" y=\"100\"/></a:xfrm></p:spPr><p:txBody><a:p><a:r><a:t>Hello</a:t></a:r></a:p></p:txBody></p:sp>"
                + "<p:pic><p:nvPicPr><p:cNvPr id=\"4\" name=\"P\"/><p:cNvPicPr/><p:nvPr/></p:nvPicPr><p:blipFill><a:blip r:embed=\"rId2\"/></p:blipFill><p:spPr><a:xfrm><a:off x=\"0\" y=\"200\"/></a:xfrm></p:spPr></p:pic>"
                + "</p:spTree></p:cSld></p:sld>"));
            Add("ppt/slides/_rels/slide1.xml.rels", Encoding.UTF8.GetBytes($"{rels}<Relationship Id=\"rId2\" Type=\"{type}image\" Target=\"../media/image1.png\"/></Relationships>"));
            Add("ppt/media/image1.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 1, 0, 0, 0, 1, 0, 8, 2, 0, 0, 0]);
        }
        return memory.ToArray();
    }

    private sealed class SmokeWakes(DateTime wake) : IWakeSource
    {
        public DateTime? LastWakeUtc() => wake;

        public DateTime? LogonUtc() => null;
    }

    private sealed class Fake : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([1, 2, 3]) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\": \"1\"}") });
    }

    /// <summary>OneDrive taking an upload (its id "1"), converting it ("%PDF-1.7") and deleting it.</summary>
    private sealed class Converting : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(request.Method == HttpMethod.Put ? new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"id\": \"1\"}") }
                : request.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("%PDF-1.7"u8.ToArray()) }
                : new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new ByteArrayContent([]) });
    }

    /// <summary>Graph's /$batch answering each request with its own url as its id; the size of each call recorded.</summary>
    private sealed class Batching : HttpMessageHandler
    {
        public List<int> Sizes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var requests = System.Text.Json.Nodes.JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancel))!["requests"]!.AsArray();
            Sizes.Add(requests.Count);
            var responses = new System.Text.Json.Nodes.JsonArray();
            foreach (var item in requests)
                responses.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                {
                    ["id"] = (string?)item!["id"],
                    ["status"] = 200,
                    ["body"] = new System.Text.Json.Nodes.JsonObject { ["id"] = (string?)item["url"] },
                });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new System.Text.Json.Nodes.JsonObject { ["responses"] = responses }.ToJsonString()),
            };
        }
    }

    /// <summary>Graph throttling every request, asking for an hour.</summary>
    private sealed class Throttling : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var reply = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("{\"error\":{\"code\":\"ApplicationThrottled\"}}"),
            };
            reply.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return Task.FromResult(reply);
        }
    }
}
