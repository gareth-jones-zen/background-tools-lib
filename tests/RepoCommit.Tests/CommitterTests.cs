namespace RepoCommit.Tests;

public sealed class CommitterTests : IDisposable
{
    private readonly TempRepo repo = new();
    private readonly List<string> lines = [];

    public void Dispose() => repo.Dispose();

    private Committer Git(int lockRetries = 20, string? folder = null) =>
        new(folder ?? repo.Path, lines.Add, lockRetries: lockRetries, lockWait: TimeSpan.FromMilliseconds(100));

    [Fact]
    public void Only_the_given_paths_are_committed_and_everything_else_is_left_as_it_was()
    {
        repo.Write("notes/old.md", "old\n");
        repo.Write("other/tracked.md", "tracked\n");
        repo.Commit("Set-up", "notes/old.md", "other/tracked.md");
        repo.Write("other/tracked.md", "changed by someone else\n");   // modified, not staged
        repo.Write("other/staged.md", "staged by someone else\n");
        repo.Git("add", "other/staged.md");                            // staged by someone else
        repo.Write("other/new.md", "new, untracked\n");               // untracked
        repo.Write("notes/old.md", "the tool's change\n");
        repo.Write("notes/new.md", "the tool's new file\n");

        var result = Git().Commit("Ingest notes", ["notes/new.md", "notes/old.md"]);

        Assert.True(result.Committed, result.Error);
        Assert.Null(result.Error);
        Assert.Equal(["notes/old.md", "notes/new.md"], result.Paths);   // changed tracked files first, then new ones
        Assert.Equal(["M\tnotes/old.md", "A\tnotes/new.md"], repo.LastFiles.Order().Reverse().ToList());
        Assert.Equal("Ingest notes", repo.LastMessage);
        Assert.Equal(["A  other/staged.md", " M other/tracked.md", "?? other/new.md"], repo.Status);
        Assert.Equal(7, result.Commit!.Length);
        Assert.Equal([$"git: committed 2 path(s) as {result.Commit}"], lines);
    }

    [Fact]
    public void Full_paths_inside_the_repository_are_taken_too()
    {
        repo.Write("a.md", "a\n");
        var result = Git().Commit("A", [repo.File("a.md")]);
        Assert.True(result.Committed);
        Assert.Equal(["A\ta.md"], repo.LastFiles);
    }

    [Theory]
    [InlineData("..\\outside.md")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData(".git/config")]
    [InlineData(".")]
    public void A_path_outside_the_repository_refuses_the_whole_commit(string outside)
    {
        repo.Write("a.md", "a\n");
        var before = repo.Count;
        var result = Git().Commit("A", ["a.md", outside]);
        Assert.False(result.Committed);
        Assert.Contains("isn't inside the repository", result.Error);
        Assert.Equal(before, repo.Count);
        Assert.Equal(["?? a.md"], repo.Status);   // not even staged
    }

    [Fact]
    public void Nothing_changed_is_no_commit_and_no_error()
    {
        repo.Write("a.md", "a\n");
        repo.Commit("Set-up", "a.md");
        repo.Write("a.md", "a\n");   // written again, the same
        var before = repo.Count;
        var result = Git().Commit("A", ["a.md", "missing.md"]);
        Assert.Equal(CommitResult.Nothing, result);
        Assert.Equal(before, repo.Count);
        Assert.Equal(["git: nothing to commit"], lines);
    }

    [Fact]
    public void A_move_is_committed_as_a_rename_and_a_deletion_as_one()
    {
        repo.Write("preps/2026-10-01-x.md", "a prep\nwith some lines\n");
        repo.Write("gone.md", "gone\n");
        repo.Commit("Set-up", "preps/2026-10-01-x.md", "gone.md");
        Directory.CreateDirectory(repo.File("preps/archive/2026-10"));
        File.Move(repo.File("preps/2026-10-01-x.md"), repo.File("preps/archive/2026-10/2026-10-01-x.md"));
        File.Delete(repo.File("gone.md"));

        var result = Git().Commit("Archive 1 prep", [], [new Rename("preps/2026-10-01-x.md", "preps/archive/2026-10/2026-10-01-x.md")]);
        Assert.True(result.Committed, result.Error);
        Assert.Equal(["R100\tpreps/2026-10-01-x.md\tpreps/archive/2026-10/2026-10-01-x.md"], repo.LastFiles);
        Assert.Equal([" D gone.md"], repo.Status);   // not given: left alone

        Assert.True(Git().Commit("Delete", ["gone.md"]).Committed);
        Assert.Equal(["D\tgone.md"], repo.LastFiles);
    }

    [Fact]
    public void Trailers_end_the_message()
    {
        repo.Write("a.md", "a\n");
        Git().Commit("Ingest a\n\nFiled automatically.", ["a.md"], trailers: ["Co-Authored-By: Claude <noreply@anthropic.com>"]);
        Assert.Equal("Ingest a\n\nFiled automatically.\n\nCo-Authored-By: Claude <noreply@anthropic.com>", repo.LastMessage);
        Assert.Equal("S\n\nB\n\nX: 1\nY: 2", Committer.Message("S", "B", ["X: 1", "Y: 2"]));
        Assert.Equal("S", Committer.Message("S", "", []));
        Assert.Equal("S\n\nX: 1", Committer.Message("S", null, ["X: 1"]));
    }

    [Fact]
    public void Pathspecs_are_literal_and_names_can_be_anything_a_file_can_have()
    {
        repo.Write("[ab].md", "brackets\n");
        repo.Write("a.md", "a glob would match this\n");
        repo.Write("Zoë Example's notes.md", "non-ASCII\n");
        var result = Git().Commit("Odd names", ["[ab].md", "Zoë Example's notes.md"]);
        Assert.True(result.Committed, result.Error);
        Assert.Equal(["A\tZoë Example's notes.md", "A\t[ab].md"], repo.LastFiles);   // git's byte order: Z before [
        Assert.Equal(["?? a.md"], repo.Status);
    }

    [Fact]
    public void Changed_is_in_git_statuss_order_even_across_many_paths()
    {
        var names = Enumerable.Range(0, 250).Select(i => $"f/{i:000}.md").ToList();
        foreach (var name in names.Take(10))
            repo.Write(name, "x\n");
        repo.Commit("Set-up", [.. names.Take(10)]);
        foreach (var name in names)
            repo.Write(name, "y\n");
        var given = names.AsEnumerable().Reverse().Append("not/there.md").ToList();
        var changed = Git().Changed(given);
        Assert.Equal([.. names.Take(10), .. names.Skip(10)], changed);   // the 10 tracked first, then the new, each by path
        Assert.Equal(names.Take(10).ToHashSet(), Git().Tracked(given));

        var result = Git().Commit("Many", given);
        Assert.Equal(250, result.Paths.Count);
        Assert.Empty(repo.Status);
    }

    [Fact]
    public void A_folder_inside_the_repository_is_skipped_and_nothing_is_committed_into_the_outer_repository()
    {
        repo.Write("tools/settings.toml", "x\n");
        repo.Write("tools/a.md", "a\n");
        var before = repo.Count;
        var git = Git(folder: repo.File("tools"));
        Assert.Equal($"{repo.File("tools")} is inside the git repository at {repo.Path}, not its top; nothing is committed into it.", git.Skipped);
        var result = git.Commit("A", ["tools/a.md"]);
        Assert.False(result.Committed);
        Assert.Null(result.Error);
        Assert.Equal(git.Skipped, result.Skipped);
        Assert.Empty(git.Changed([repo.File("tools/a.md")]));
        Assert.Empty(git.Tracked([repo.File("tools/settings.toml")]));
        Assert.Throws<InvalidOperationException>(() => git.Top);
        Assert.Equal(before, repo.Count);
        Assert.Equal(["?? tools/a.md", "?? tools/settings.toml"], repo.Status);
        Assert.Equal([$"git: not committing: {git.Skipped}"], lines);   // once, however often it's asked
    }

    [Fact]
    public void The_top_given_with_a_trailing_separator_is_still_the_top()
    {
        repo.Write("a.md", "a\n");
        var git = Git(folder: repo.Path + Path.DirectorySeparatorChar);
        Assert.Null(git.Skipped);
        Assert.True(git.Commit("A", ["a.md"]).Committed);
    }

    [Fact]
    public void A_folder_that_isnt_a_repository_is_skipped_once_a_process_and_isnt_an_error()
    {
        var plain = Path.Combine(repo.Root, "plain");
        Directory.CreateDirectory(plain);
        File.WriteAllText(Path.Combine(plain, "a.md"), "a");
        var reason = $"{plain} isn't a git repository.";
        for (var run = 0; run < 3; run++)
        {
            var git = new Committer(plain, lines.Add);   // a new committer each time, as the tools make one per commit
            var result = git.Commit("A", ["a.md"], push: true);
            Assert.Equal(CommitResult.Skip(reason), result);
            Assert.Null(result.Error);
            Assert.Empty(git.Changed(["a.md"]));
            Assert.Empty(git.Tracked(["a.md"]));
            Assert.Equal(reason, git.Skipped);
        }
        Assert.Equal([$"git: not committing: {reason}"], lines);
        Assert.False(Directory.Exists(Path.Combine(plain, ".git")));   // never initialised
        Assert.Equal(CommitResult.Nothing, new Committer(plain, lines.Add).Commit("A", []));   // nothing given: nothing to say
    }

    [Fact]
    public void Git_not_installed_is_skipped_not_an_error()
    {
        repo.Write("a.md", "a\n");
        var before = repo.Count;
        var git = new Committer(repo.Path, lines.Add, program: Path.Combine(repo.Root, "no-git", "git.exe"));
        var result = git.Commit("A", ["a.md"]);
        Assert.Equal("git isn't installed (there's no git on the PATH).", result.Skipped);
        Assert.Null(result.Error);
        Assert.Empty(git.Changed(["a.md"]));
        Assert.Equal(before, repo.Count);
        Assert.Equal(["git: not committing: git isn't installed (there's no git on the PATH)."], lines);
    }

    [Fact]
    public void A_folder_that_doesnt_exist_is_an_error_not_a_skip()
    {
        var git = new Committer(Path.Combine(repo.Root, "missing"), lines.Add);
        var result = git.Commit("A", ["a.md"]);
        Assert.Null(result.Skipped);
        Assert.EndsWith("isn't a folder.", result.Error);
        Assert.Null(git.Skipped);
        Assert.Throws<InvalidOperationException>(() => git.Changed(["a.md"]));
    }

    [Fact]
    public void Another_gits_index_lock_is_waited_for()
    {
        repo.Write("a.md", "a\n");
        var lockFile = Path.Combine(repo.Path, ".git", "index.lock");
        File.WriteAllText(lockFile, "");
        // The other git finishes once the first try has been refused (whenever that is: a loaded machine is slow).
        var git = new Committer(repo.Path, line =>
        {
            lines.Add(line);
            if (line.Contains("index.lock", StringComparison.Ordinal))
                File.Delete(lockFile);
        }, lockWait: TimeSpan.FromMilliseconds(100));
        var result = git.Commit("A", ["a.md"]);
        Assert.True(result.Committed, result.Error);
        Assert.Contains("git: another git is using the index (index.lock); trying again", lines);
    }

    [Fact]
    public void An_index_lock_that_stays_is_an_error_and_nothing_is_committed()
    {
        repo.Write("a.md", "a\n");
        File.WriteAllText(Path.Combine(repo.Path, ".git", "index.lock"), "");
        var before = repo.Count;
        var result = Git(lockRetries: 2).Commit("A", ["a.md"]);
        File.Delete(Path.Combine(repo.Path, ".git", "index.lock"));
        Assert.False(result.Committed);
        Assert.StartsWith("git add failed: ", result.Error);
        Assert.Contains("index.lock", result.Error);
        Assert.Equal(before, repo.Count);
    }

    [Fact]
    public void A_push_goes_to_the_upstream_and_a_failed_push_keeps_the_commit()
    {
        var bare = Path.Combine(repo.Root, "remote.git");
        TempRepo.GitIn(repo.Root, "init", "-q", "--bare", "-b", "main", bare);
        repo.Git("remote", "add", "origin", bare);
        repo.Git("push", "-q", "-u", "origin", "main");

        repo.Write("a.md", "a\n");
        var pushed = Git().Commit("A", ["a.md"], push: true);
        Assert.True(pushed.Committed && pushed.Pushed, pushed.PushError);
        Assert.Equal(repo.Git("rev-parse", "HEAD"), TempRepo.GitIn(bare, "rev-parse", "main"));
        Assert.Contains("git: pushed", lines);

        repo.Git("remote", "set-url", "origin", Path.Combine(repo.Root, "no-such-remote.git"));
        repo.Write("b.md", "b\n");
        var failed = Git().Commit("B", ["b.md"], push: true);
        Assert.True(failed.Committed);
        Assert.False(failed.Pushed);
        Assert.NotNull(failed.PushError);
        Assert.Null(failed.Error);
        Assert.Equal("B", repo.LastMessage);
        Assert.Contains(lines, l => l.StartsWith("git: push failed: ", StringComparison.Ordinal));
    }

    [Fact]
    public void No_upstream_is_no_push_attempt_said_once()
    {
        for (var i = 0; i < 2; i++)
        {
            repo.Write($"{i}.md", "x\n");
            var result = Git().Commit($"C{i}", [$"{i}.md"], push: true);
            Assert.True(result.Committed, result.Error);
            Assert.False(result.Pushed);
            Assert.Null(result.PushError);
            Assert.Equal("the branch has no upstream to push to", result.PushSkipped);
        }
        Assert.Single(lines, l => l == "git: not pushing: the branch has no upstream to push to");
        Assert.DoesNotContain(lines, l => l.StartsWith("git: push failed", StringComparison.Ordinal));
    }

    [Fact]
    public void The_log_never_holds_file_contents_or_messages()
    {
        repo.Write("secret.md", "a personal mobile number\n");
        Git().Commit("Ingest someone's details", ["secret.md"], trailers: ["Co-Authored-By: X <x@example.com>"]);
        var joined = string.Join("\n", lines);
        Assert.DoesNotContain("mobile", joined);
        Assert.DoesNotContain("someone", joined);
    }

    [Fact]
    public void A_repository_a_sync_client_rolled_back_refuses_before_anything_is_staged()
    {
        repo.Write("a.md", "a\n");
        repo.Commit("A", "a.md");
        File.Copy(Path.Combine(repo.Path, ".git", "refs", "heads", "main"), Path.Combine(repo.Path, ".git", "refs", "heads", "main-LAPTOP-TEST01"));
        repo.Write("a.md", "the tool's change\n");
        repo.Write("b.md", "the tool's new file\n");
        var before = repo.Count;
        var status = repo.Status;

        var result = new Committer(repo.Path, lines.Add) { ComputerName = "LAPTOP-TEST01" }.Commit("Ingest", ["a.md", "b.md"]);

        Assert.False(result.Committed);
        Assert.StartsWith("not committing: this folder's git state looks rolled back by a sync client: refs/heads/main-LAPTOP-TEST01 is a conflict copy.", result.Error);
        Assert.Contains("never `git push --force`", result.Error);
        Assert.Equal(before, repo.Count);
        Assert.Equal(status, repo.Status);   // nothing staged, nothing changed
        Assert.Equal([$"git: {result.Error}"], lines);

        // Repaired (the copy gone), the same commit goes through.
        File.Delete(Path.Combine(repo.Path, ".git", "refs", "heads", "main-LAPTOP-TEST01"));
        Assert.True(new Committer(repo.Path, lines.Add) { ComputerName = "LAPTOP-TEST01" }.Commit("Ingest", ["a.md", "b.md"]).Committed);
    }
}
