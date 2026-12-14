namespace RepoCommit.Tests;

/// <summary>SyncRollback: a sync client's stale copy of a repository's git state, found before it's committed. Each
/// "rollback" here is made the way a sync client makes one: a file in .git (or the working tree) copied at one moment
/// and put back later.</summary>
public sealed class SyncRollbackTests : IDisposable
{
    private const string Computer = "LAPTOP-TEST01";
    private readonly TempRepo repo = new();

    public void Dispose() => repo.Dispose();

    private RollbackReport Check(bool weak = true, DateTimeOffset? now = null) => SyncRollback.Check(repo.Path, Computer, weak, now: now);

    private string GitFile(string relative) => Path.Combine(repo.Path, ".git", relative.Replace('/', '\\'));

    /// <summary>The working files' times moved on, as files written after the index was copied have: otherwise, on a
    /// fast machine, a file rewritten within the second at the same size matches the stale index's stat data, and git
    /// trusts it unread.</summary>
    private void Touch(params string[] files)
    {
        foreach (var file in files)
            File.SetLastWriteTimeUtc(repo.File(file), DateTime.UtcNow.AddSeconds(10));
    }

    private void Commits(int count, params string[] files)
    {
        for (var i = 0; i < count; i++)
        {
            foreach (var file in files)
                repo.Write(file, $"{file} {Guid.NewGuid()}\n");
            repo.Commit($"Change {i}", files);
        }
    }

    [Fact]
    public void A_clean_repository_has_nothing_to_say()
    {
        Commits(3, "a.md", "b.md");
        repo.Write("c.md", "untracked\n");
        repo.Write("a.md", "edited, not committed\n");
        var report = Check();
        Assert.True(report.Clean, report.Summary + report.Error);
        Assert.False(report.Blocks);
        Assert.Equal("", report.Summary);
    }

    // ---- S1 -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("refs/heads/main-LAPTOP-TEST01")]
    [InlineData("refs/heads/main-laptop-test01")]
    [InlineData("index-LAPTOP-TEST01")]
    [InlineData("packed-refs-LAPTOP-TEST01")]
    [InlineData("refs/heads/main (1)")]
    [InlineData("index (Alex Morgan's conflicted copy 2026-12-12)")]
    [InlineData("logs/refs/heads/main-LAPTOP-TEST01-2")]
    public void A_conflict_copy_in_git_is_strong(string copy)
    {
        var file = GitFile(copy);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.Copy(copy.StartsWith("index", StringComparison.Ordinal) ? GitFile("index") : GitFile("refs/heads/main"), file);
        var report = Check();
        var signal = Assert.Single(report.Signals, s => s.Kind == SyncRollback.ConflictCopy);
        Assert.True(signal.Strong);
        Assert.Equal([copy], signal.Paths);
        Assert.Equal($"{copy} is a conflict copy", signal.Reason);
        Assert.True(report.Blocks);
    }

    [Fact]
    public void Git_own_names_and_a_branch_with_a_number_are_not_conflict_copies()
    {
        repo.Git("branch", "release");
        repo.Git("branch", "release-2");
        repo.Git("branch", "alex-morgan/fix-1");
        Directory.CreateDirectory(GitFile("dotnet-projectdata"));
        Directory.CreateDirectory(GitFile("subtree-cache"));
        File.WriteAllText(GitFile("index.lock-ish.lock"), "");
        repo.Git("gc", "-q");
        Assert.True(Check().Clean);
    }

    [Fact]
    public void A_copy_ahead_of_its_branch_is_said_beside_it()
    {
        Commits(2, "a.md");
        repo.Git("branch", "main-LAPTOP-TEST01");   // the true tip, kept as a conflict copy
        repo.Git("update-ref", "-m", "the sync client's older ref", "refs/heads/main", "HEAD~2");
        repo.Git("reset", "-q", "--soft", "HEAD");   // HEAD's log matches again, so only the copy and its lead are left
        var report = Check();
        Assert.Contains(report.Signals, s => s.Kind == SyncRollback.ConflictCopy && s.Strong);
        var ahead = Assert.Single(report.Signals, s => s.Kind == SyncRollback.AheadCopy);
        Assert.False(ahead.Strong);
        Assert.Equal("main-LAPTOP-TEST01 is 2 commits ahead of main", ahead.Reason);
        Assert.Equal("refs/heads/main", SyncRollback.OriginalOf("refs/heads/main-LAPTOP-TEST01", Computer));
        Assert.Equal("refs/heads/main", SyncRollback.OriginalOf("refs/heads/main (1)", Computer));
        Assert.Null(SyncRollback.OriginalOf("refs/heads/main", Computer));
    }

    // ---- S2 -------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_reflog_put_back_from_before_two_commits_is_a_break_at_its_tip()
    {
        var saved = File.ReadAllBytes(GitFile("logs/HEAD"));
        var then = repo.Git("rev-parse", "HEAD").Trim();
        Commits(2, "a.md");
        File.WriteAllBytes(GitFile("logs/HEAD"), saved);
        var now = repo.Git("rev-parse", "HEAD").Trim();
        var report = Check();
        var signal = Assert.Single(report.Signals);
        Assert.Equal(SyncRollback.ReflogBreak, signal.Kind);
        Assert.True(signal.Strong);
        Assert.Equal($".git/logs/HEAD ends at {then[..7]} but HEAD is {now[..7]}", signal.Reason);

        // A commit after it: the tip matches again, and the break is in the middle.
        Commits(1, "b.md");
        signal = Assert.Single(Check().Signals);
        Assert.StartsWith($".git/logs/HEAD breaks after {then[..7]} (the next line starts from {now[..7]})", signal.Reason);
    }

    [Fact]
    public void A_branch_log_put_back_is_a_break_too()
    {
        var saved = File.ReadAllBytes(GitFile("logs/refs/heads/main"));
        Commits(1, "a.md");
        File.WriteAllBytes(GitFile("logs/refs/heads/main"), saved);
        var signal = Assert.Single(Check().Signals);
        Assert.StartsWith(".git/logs/refs/heads/main ends at", signal.Reason);
        Assert.EndsWith($"but main is {repo.Git("rev-parse", "--short=7", "HEAD").Trim()}", signal.Reason);
    }

    [Fact]
    public void Checkout_rebase_reset_amend_gc_and_branch_force_leave_no_break()
    {
        Commits(2, "a.md");
        repo.Git("checkout", "-q", "-b", "side");
        Commits(2, "b.md");
        repo.Git("checkout", "-q", "main");
        Commits(1, "c.md");
        repo.Git("checkout", "-q", "side");
        repo.Git("rebase", "-q", "main");
        repo.Git("checkout", "-q", "main");
        repo.Git("reset", "-q", "--hard", "HEAD~1");
        Commits(1, "d.md");
        repo.Git("commit", "-q", "--amend", "-m", "Amended");
        repo.Git("branch", "-f", "side", "HEAD~1");
        repo.Git("merge", "-q", "--ff-only", "side");   // nothing to do: side is behind
        repo.Git("gc", "-q");
        repo.Git("stash", "list");
        Assert.True(Check().Clean, Check().Summary);
    }

    [Fact]
    public void A_break_older_than_30_days_is_left_to_gc_and_logAllRefUpdates_off_skips_the_check()
    {
        var saved = File.ReadAllBytes(GitFile("logs/HEAD"));
        Commits(2, "a.md");
        File.WriteAllBytes(GitFile("logs/HEAD"), saved);
        Commits(1, "b.md");                       // the break is now mid-log
        Assert.Contains(Check().Signals, s => s.Kind == SyncRollback.ReflogBreak);
        Assert.DoesNotContain(Check(now: DateTimeOffset.Now.AddDays(31)).Signals, s => s.Kind == SyncRollback.ReflogBreak);

        File.WriteAllBytes(GitFile("logs/HEAD"), saved);   // and at the tip
        repo.Git("config", "core.logAllRefUpdates", "false");
        Assert.True(Check().Clean);
    }

    // ---- S3 -------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_index_put_back_from_before_two_commits_is_strong_with_its_count()
    {
        Commits(1, "a.md", "b.md", "c.md");
        var saved = File.ReadAllBytes(GitFile("index"));
        Commits(2, "a.md", "b.md", "c.md");
        repo.Write("d.md", "added after the copy\n");
        repo.Commit("Add d", "d.md");
        Touch("a.md", "b.md", "c.md");
        File.WriteAllBytes(GitFile("index"), saved);
        var report = Check();
        var signal = Assert.Single(report.Signals);
        Assert.Equal(SyncRollback.StaleIndex, signal.Kind);
        Assert.True(signal.Strong);
        Assert.Equal("4 staged changes the working files don't have", signal.Reason);
        Assert.Equal(["a.md", "b.md", "c.md", "d.md"], signal.Paths);
    }

    [Fact]
    public void A_file_the_stale_index_still_has_but_HEAD_deleted_counts()
    {
        repo.Write("gone.md", "soon gone\n");
        repo.Commit("Add gone", "gone.md");
        var saved = File.ReadAllBytes(GitFile("index"));
        repo.Git("rm", "-q", "gone.md");
        repo.Git("commit", "-q", "-m", "Remove gone");
        File.WriteAllBytes(GitFile("index"), saved);
        var signal = Assert.Single(Check().Signals);
        Assert.Equal(["gone.md"], signal.Paths);
        Assert.False(signal.Strong);
    }

    [Fact]
    public void A_normal_add_is_nothing_and_two_stale_paths_warn_while_three_refuse()
    {
        repo.Write("a.md", "new\n");
        repo.Git("add", "a.md");
        Assert.True(Check().Clean);

        Commits(1, "x.md", "y.md", "z.md");
        var saved = File.ReadAllBytes(GitFile("index"));
        Commits(1, "x.md", "y.md");
        Touch("x.md", "y.md");
        File.WriteAllBytes(GitFile("index"), saved);
        var signal = Assert.Single(Check().Signals, s => s.Kind == SyncRollback.StaleIndex);
        Assert.False(signal.Strong);
        Assert.Equal("2 staged changes the working files don't have (x.md, y.md)", signal.Reason);
        Assert.False(Check().Blocks);
    }

    // ---- S4, S5, S6 -----------------------------------------------------------------------------------------------

    [Fact]
    public void Three_files_put_back_to_older_versions_refuse_and_one_warns()
    {
        repo.Write("a.md", "a one\n");
        repo.Write("b.md", "b one\n");
        repo.Write("c.md", "c one\n");
        repo.Commit("One", "a.md", "b.md", "c.md");
        Commits(2, "a.md", "b.md", "c.md");
        repo.Write("a.md", "a one\n");
        var one = Assert.Single(Check().Signals);
        Assert.Equal(SyncRollback.OldVersions, one.Kind);
        Assert.False(one.Strong);
        Assert.Equal("1 changed file matches an older committed version, not HEAD's (a.md)", one.Reason);

        repo.Write("b.md", "b one\n");
        repo.Write("c.md", "c one\n");
        repo.Write("d.md", "a real edit\n");
        var three = Assert.Single(Check().Signals);
        Assert.True(three.Strong);
        Assert.Equal(["a.md", "b.md", "c.md"], three.Paths);
        Assert.Equal("3 changed files match an older committed version, not HEAD's", three.Reason);
    }

    [Fact]
    public void Old_versions_staged_by_a_whole_index_add_count_too()
    {
        repo.Write("a.md", "a one\n");
        repo.Write("b.md", "b one\n");
        repo.Write("c.md", "c one\n");
        repo.Commit("One", "a.md", "b.md", "c.md");
        Commits(1, "a.md", "b.md", "c.md");
        repo.Write("a.md", "a one\n");
        repo.Write("b.md", "b one\n");
        repo.Write("c.md", "c one\n");
        repo.Git("add", "-A");   // a session's whole-index add, before its commit
        var signal = Assert.Single(Check().Signals);
        Assert.Equal(SyncRollback.OldVersions, signal.Kind);
        Assert.True(signal.Strong);
    }

    [Fact]
    public void With_autocrlf_a_CRLF_checkout_of_an_older_LF_version_matches()
    {
        repo.Git("config", "core.autocrlf", "true");
        repo.Write("a.md", "line one\nline two\n");
        repo.Commit("One", "a.md");
        repo.Write("a.md", "line one\nline two changed\n");
        repo.Commit("Two", "a.md");
        repo.Write("a.md", "line one\r\nline two\r\n");
        var signal = Assert.Single(Check().Signals);
        Assert.Equal(SyncRollback.OldVersions, signal.Kind);
        Assert.Equal(["a.md"], signal.Paths);
    }

    [Fact]
    public void A_file_back_from_history_and_a_conflict_copy_in_the_working_tree_warn()
    {
        repo.Write("notes/old.md", "old\n");
        repo.Commit("Add old", "notes/old.md");
        repo.Git("rm", "-q", "notes/old.md");
        repo.Git("commit", "-q", "-m", "Remove old");
        repo.Write("notes/old.md", "old\n");
        repo.Write("notes/plan-LAPTOP-TEST01.md", "a sync conflict\n");
        repo.Write("notes/plan (Alex Morgan's conflicted copy).md", "another\n");
        var report = Check();
        Assert.False(report.Blocks);
        var back = Assert.Single(report.Signals, s => s.Kind == SyncRollback.BackFromHistory);
        Assert.Equal("1 file git deleted or moved is back (notes/old.md)", back.Reason);
        var copies = Assert.Single(report.Signals, s => s.Kind == SyncRollback.WorkingConflictCopy);
        Assert.Equal(2, copies.Paths.Count);
        Assert.StartsWith("worth a look: ", report.Summary);
        Assert.True(SyncRollback.Check(repo.Path, Computer, weak: false).Clean);   // a tool's check doesn't look
    }

    [Fact]
    public void Numbered_names_a_person_saved_are_not_conflict_copies()
    {
        // Windows Explorer and browsers number a repeat save: eight photos saved by hand into a folder.
        repo.Write("events/workshop/Image.jpg", "photo 0\n");
        for (var i = 1; i <= 7; i++)
            repo.Write($"events/workshop/Image ({i}).jpg", $"photo {i}\n");
        var report = Check();
        Assert.True(report.Clean, report.Summary + report.Error);
    }

    [Fact]
    public void A_numbered_copy_of_a_tracked_file_is_still_a_conflict_copy()
    {
        repo.Write("notes/plan.md", "the plan\n");
        repo.Commit("Add the plan", "notes/plan.md");
        repo.Write("notes/plan (1).md", "the plan, a sync client's copy\n");
        repo.Write("notes/other (1).md", "nothing tracked called other.md\n");
        repo.Write("README (2).md", "a copy of a tracked file at the top\n");
        var report = Check();
        Assert.False(report.Blocks);
        var copies = Assert.Single(report.Signals, s => s.Kind == SyncRollback.WorkingConflictCopy);
        Assert.Equal(["README (2).md", "notes/plan (1).md"], copies.Paths);
        Assert.Equal("2 conflict copies in the working tree (README (2).md, notes/plan (1).md)", copies.Reason);
    }

    [Theory]
    [InlineData("notes/plan-LAPTOP-TEST01.md")]
    [InlineData("notes/plan-laptop-test01-2.md")]
    [InlineData("notes/untracked-LAPTOP-TEST01")]
    [InlineData("notes/Image (Alex Morgan's conflicted copy 2026-12-12).jpg")]
    public void A_sync_clients_own_mark_counts_whether_or_not_the_original_is_tracked(string copy)
    {
        repo.Write(copy, "a sync conflict\n");
        var copies = Assert.Single(Check().Signals, s => s.Kind == SyncRollback.WorkingConflictCopy);
        Assert.Equal([copy], copies.Paths);
    }

    [Fact]
    public void Numbered_names_in_git_still_count_as_conflict_copies()
    {
        // Inside .git nobody saves by hand: a numbered name there is a sync client's, tracked or not.
        File.WriteAllText(GitFile("index (1)"), "copy\n");
        var signal = Assert.Single(Check().Signals, s => s.Kind == SyncRollback.ConflictCopy);
        Assert.True(signal.Strong);
        Assert.Equal(["index (1)"], signal.Paths);
    }

    // ---- the report -----------------------------------------------------------------------------------------------

    [Fact]
    public void The_message_names_the_reasons_the_saved_files_and_never_forcing_a_push()
    {
        File.Copy(GitFile("refs/heads/main"), GitFile("refs/heads/main-LAPTOP-TEST01"));
        var report = Check();
        Assert.Equal("this folder's git state looks rolled back by a sync client: refs/heads/main-LAPTOP-TEST01 is a conflict copy", report.Summary);
        var message = report.Message("Next: fix it.");
        Assert.StartsWith("git: this folder's git state looks rolled back", message);
        Assert.Contains("Nothing committed: a commit now could undo recent work. Your files are saved. Next: fix it.", message);
        Assert.EndsWith("Never `git push --force`.", message);
        Assert.Contains("right-hand repair-git", report.Message());
    }

    [Theory]
    [InlineData(@"C:\Users\alex.morgan\OneDrive - Example Ltd\notes", "OneDrive")]
    [InlineData(@"C:\Users\alex.morgan\Dropbox\notes", "Dropbox")]
    [InlineData(@"G:\My Drive\notes", "Google Drive")]
    [InlineData(@"C:\source\notes", null)]
    public void The_sync_client_is_named_from_the_path(string folder, string? client) => Assert.Equal(client, SyncRollback.ClientOf(folder));

    [Fact]
    public void Not_a_repository_is_an_error_not_a_signal()
    {
        var folder = TestTemp.NewFolder("plain");
        var report = SyncRollback.Check(folder, Computer);
        Assert.False(report.Blocks);
        Assert.NotNull(report.Error);
    }

    [Fact]
    public void A_repository_with_no_commits_is_checked_for_copies_only()
    {
        var folder = TestTemp.NewFolder("empty");
        TempRepo.GitIn(folder, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(folder, "a.md"), "a\n");
        Assert.True(SyncRollback.Check(folder, Computer).Clean);
        File.WriteAllText(Path.Combine(folder, ".git", "HEAD-LAPTOP-TEST01"), "ref: refs/heads/main\n");
        Assert.True(SyncRollback.Check(folder, Computer).Blocks);
    }
}
