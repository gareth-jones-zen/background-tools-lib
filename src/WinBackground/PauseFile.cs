using PyCompat;

namespace WinBackground;

/// <summary>What a pause or resume changed: the state now in the file, and the scopes it started, changed or ended.</summary>
public sealed record PauseChange(PauseState State, IReadOnlyList<string> Scopes, bool WasBroken);

/// <summary>
/// Writing the pause file (right-hand's <c>pause</c> and <c>resume</c>): read, change, write, all under one lock between
/// processes (<see cref="NamedLock"/>, <c>Local\{folder}-{name}</c>: <c>...\my-right-hand\pause.json</c> is
/// <c>my-right-hand-pause</c>), the file replaced atomically (<see cref="AtomicFile"/>), so two writers at the same
/// moment never lose each other's change and a reader never sees half a file. Readers take no lock
/// (<see cref="Pause.Read"/>).
/// <para><b>A file that won't read is set aside</b> (renamed <c>pause.broken-yyyyMMdd-HHmmss.json</c> beside it) and the
/// change starts from nothing paused, so <c>resume</c> is the fix for a broken file, as the gate's message says.</para>
/// </summary>
public static class PauseFile
{
    public static string LockName(string path)
    {
        var full = Path.GetFullPath(path);
        var folder = Path.GetFileName(Path.GetDirectoryName(full)) ?? "";
        var stem = Path.GetFileNameWithoutExtension(full);
        return PyStr.Lower(folder.Length > 0 ? $"{folder}-{stem}" : stem);
    }

    /// <summary>Pause everything (<paramref name="tools"/> empty or null) or each named tool, until a time (null: until
    /// resumed). A scope already paused keeps its start and takes the new end, reason and strength.</summary>
    public static PauseChange Pause(string path, IReadOnlyCollection<string>? tools, DateTimeOffset now, DateTimeOffset? until = null,
        string? reason = null, bool hard = false, double lockTimeoutSeconds = 30)
    {
        if (until is { } u && u <= now)
            throw new ArgumentException("The pause would end before it starts: --until is in the past", nameof(until));
        var scopes = tools is { Count: > 0 } ? tools.Distinct(StringComparer.OrdinalIgnoreCase).ToList() : [PauseState.AllScope];
        return Change(path, now, lockTimeoutSeconds, state =>
        {
            foreach (var scope in scopes)
                state = state.With(scope, now, until, reason, hard);
            return (state, scopes);
        });
    }

    /// <summary>Resume everything (<paramref name="tools"/> empty or null: <c>all</c> and every tool's own pause) or each
    /// named tool's own pause. Each pause ended goes into the history. Scopes lists what was actually ended.</summary>
    public static PauseChange Resume(string path, IReadOnlyCollection<string>? tools, DateTimeOffset now, double lockTimeoutSeconds = 30) =>
        Change(path, now, lockTimeoutSeconds, state =>
        {
            var tidy = state.Tidy(now);
            var scopes = tools is { Count: > 0 }
                ? tools.Where(t => tidy.Entry(t) is not null).ToList()
                : (tidy.All is null ? [] : new List<string> { PauseState.AllScope }).Concat(tidy.Tools.Keys.Order(StringComparer.Ordinal)).ToList();
            foreach (var scope in scopes)
                tidy = tidy.Without(scope, now);
            return (tidy, scopes);
        });

    /// <summary>Any other change, under the same lock: the function gets the current state (tidied) and returns the
    /// new one and the scopes it touched.</summary>
    public static PauseChange Change(string path, DateTimeOffset now, double lockTimeoutSeconds,
        Func<PauseState, (PauseState State, IReadOnlyList<string> Scopes)> change)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(change);
        using var held = new NamedLock(LockName(path));
        if (!held.Acquire(lockTimeoutSeconds))
            throw new TimeoutException($"Couldn't change {Path.GetFullPath(path)} (the pause file): another pause or resume held it for {lockTimeoutSeconds:0} s");
        var current = WinBackground.Pause.Read(path);
        var broken = current.IsBroken;
        if (broken)
            SetAside(path, now);
        var (state, scopes) = change(current.State.Tidy(now));
        AtomicFile.Write(path, state.Tidy(now).ToBytes(), "the pause file");
        return new PauseChange(state.Tidy(now), scopes, broken);
    }

    private static void SetAside(string path, DateTimeOffset now)
    {
        var full = Path.GetFullPath(path);
        var aside = Path.Combine(Path.GetDirectoryName(full)!,
            $"{Path.GetFileNameWithoutExtension(full)}.broken-{now.LocalDateTime:yyyyMMdd-HHmmss}{Path.GetExtension(full)}");
        try
        {
            File.Move(full, aside, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Can't keep a copy: the replace below still rewrites it.
        }
    }
}
