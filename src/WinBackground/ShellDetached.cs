using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace WinBackground;

/// <summary>What <see cref="Shell.StartDetached"/> saw of the program it started, in its first moments.</summary>
/// <param name="ProcessId">The program's process id.</param>
/// <param name="ExitCode">Its exit code if it had already exited when the check ended; null while it runs on.</param>
/// <param name="Output">What it wrote to its output and error during the check (UTF-8, "\r\n" as "\n"), at most
/// 64 KB.</param>
public sealed record DetachedStart(int ProcessId, int? ExitCode, string Output)
{
    /// <summary>It exited during the check with an exit code other than 0: it failed at start, and the caller should
    /// say so in its own log, as the program may have had none open yet.</summary>
    public bool FailedAtStart => ExitCode is int code && code != 0;

    /// <summary>For the caller's log: "exited 2 at start: No settings file: C:\x.toml" (its output's lines joined
    /// with " | ", up to 500 characters), "exited 2 at start, saying nothing", "started (pid 4120) and finished at
    /// once", or "started (pid 4120)".</summary>
    public string Describe()
    {
        if (ExitCode is not int code)
            return $"started (pid {ProcessId})";
        if (code == 0)
            return $"started (pid {ProcessId}) and finished at once";
        var shown = code < 0 ? $"{code} (0x{code:X8})" : code.ToString(CultureInfo.InvariantCulture);
        var said = string.Join(" | ", Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
        if (said.Length > 500)
            said = said[..497] + "...";
        return said.Length > 0 ? $"exited {shown} at start: {said}" : $"exited {shown} at start, saying nothing";
    }
}

public static partial class Shell
{
    /// <summary>How long <see cref="StartDetached"/> watches a program before returning, unless it exits sooner.</summary>
    public static readonly TimeSpan DetachedCheck = TimeSpan.FromSeconds(2);

    private const int DetachedOutputLimit = 64 * 1024;

    /// <summary>Start a program in the background, windowless (CREATE_NO_WINDOW), <b>inheriting none of this
    /// process's handles</b>, and return once it has run for <paramref name="check"/> (default 2 seconds) or exited,
    /// whichever is first. Never waits for it beyond that.
    /// <para>Why (8 Dec 2026): <see cref="Process.Start(ProcessStartInfo)"/> always lets the child inherit every
    /// inheritable handle, and the standard handles even when nothing is redirected. A tool run as a hook by
    /// <see cref="Run"/> (as doc-filer runs its after_run list) has its output pipes inheritable, so a runner it
    /// started with Process.Start kept them open, and Run, reading them to the end, waited for the whole runner (4-5
    /// minutes behind a summary draft). Here the child is given, through CreateProcessW's handle list, exactly two
    /// handles: the NUL device for its input, and a pipe of this call's own for its output and error.</para>
    /// <para>The check: a program that fails before it opens its own log (a bad command line, a missing settings
    /// file) leaves no trace, so this watches it briefly. If it exits in that time the result has its exit code and
    /// what it wrote (<see cref="DetachedStart.FailedAtStart"/>, <see cref="DetachedStart.Describe"/>), for the
    /// caller to log. After the check the pipe is closed: what the program writes to its output from then on is
    /// lost (a write fails as a closed pipe, which .NET's Console ignores; a program that would stop on that must not
    /// write to its output once started).</para>
    /// <para><paramref name="program"/> should be a full path (<see cref="SystemProgram"/> for System32): it is
    /// never looked for on the PATH. Throws Win32Exception if it can't be started (<see cref="WinErrorText"/>).
    /// Its arguments are joined by the C runtime's rules (<see cref="ListToCommandLine"/>), as Process.Start's
    /// ArgumentList does.</para></summary>
    public static unsafe DetachedStart StartDetached(string program, IEnumerable<string> args, string? workingDirectory = null,
        TimeSpan? check = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(program);
        var application = Path.GetFullPath(program);
        var line = (ListToCommandLine([application, .. args]) + "\0").ToCharArray();
        var wait = check ?? DetachedCheck;

        var plain = new Native.SECURITY_ATTRIBUTES { nLength = (uint)sizeof(Native.SECURITY_ATTRIBUTES) };
        if (!Native.CreatePipe(out var read, out var write, ref plain, DetachedOutputLimit))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        nint nul = 0, attributes = 0;
        var info = default(Native.PROCESS_INFORMATION);
        var started = false;
        try
        {
            // The handle list takes only inheritable handles: the pipe's write end is made so, and NUL opened so.
            if (!Native.SetHandleInformation(write, Native.HANDLE_FLAG_INHERIT, Native.HANDLE_FLAG_INHERIT))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            var inherit = new Native.SECURITY_ATTRIBUTES { nLength = (uint)sizeof(Native.SECURITY_ATTRIBUTES), bInheritHandle = 1 };
            nul = Native.CreateFileW("NUL", Native.GENERIC_READ, Native.FILE_SHARE_READ_WRITE, ref inherit, Native.OPEN_EXISTING, 0, 0);
            if (nul is 0 or -1)
            {
                nul = 0;
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            nuint size = 0;
            Native.InitializeProcThreadAttributeList(0, 1, 0, ref size);   // asks for the size: fails by design
            attributes = Marshal.AllocHGlobal((nint)size);
            if (!Native.InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
            {
                Marshal.FreeHGlobal(attributes);
                attributes = 0;
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            var handles = stackalloc nint[2];
            handles[0] = nul;
            handles[1] = write;
            if (!Native.UpdateProcThreadAttribute(attributes, 0, Native.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles,
                    (nuint)(2 * sizeof(nint)), 0, 0))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            var startup = new Native.STARTUPINFOEXW
            {
                StartupInfo = new Native.STARTUPINFOW
                {
                    cb = (uint)sizeof(Native.STARTUPINFOEXW),
                    dwFlags = Native.STARTF_USESTDHANDLES,
                    hStdInput = nul,
                    hStdOutput = write,
                    hStdError = write,
                },
                lpAttributeList = attributes,
            };
            fixed (char* command = line)
                started = Native.CreateProcessW(application, command, 0, 0, 1,
                    Native.CREATE_NO_WINDOW | Native.EXTENDED_STARTUPINFO_PRESENT, 0, workingDirectory, ref startup, out info);
            if (!started)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        catch
        {
            Native.CloseHandle(read);
            throw;
        }
        finally
        {
            if (attributes != 0)
            {
                Native.DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            if (nul != 0)
                Native.CloseHandle(nul);
            Native.CloseHandle(write);   // the child has its own; this one would keep the pipe open after it exits
            if (started)
                Native.CloseHandle(info.hThread);
        }

        try
        {
            using var output = new MemoryStream();
            var buffer = new byte[4096];
            var clock = Stopwatch.StartNew();
            int? exitCode = null;
            while (true)
            {
                Drain(read, output, buffer);
                var left = wait - clock.Elapsed;
                var slice = left <= TimeSpan.Zero ? 0u : (uint)Math.Min(50, Math.Ceiling(left.TotalMilliseconds));
                if (Native.WaitForSingleObject(info.hProcess, slice) == Native.WAIT_OBJECT_0)
                {
                    Drain(read, output, buffer);
                    if (Native.GetExitCodeProcess(info.hProcess, out var code))
                        exitCode = unchecked((int)code);
                    break;
                }
                if (clock.Elapsed >= wait)
                    break;
            }
            var text = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length).Replace("\r\n", "\n");
            return new DetachedStart((int)info.dwProcessId, exitCode, text);
        }
        finally
        {
            Native.CloseHandle(read);
            Native.CloseHandle(info.hProcess);
        }
    }

    /// <summary>Reads what's waiting in the pipe without blocking: anything past the limit is read and dropped, so
    /// the program is never held up writing during the check.</summary>
    private static unsafe void Drain(nint pipe, MemoryStream output, byte[] buffer)
    {
        while (Native.PeekNamedPipe(pipe, 0, 0, 0, out var available, 0) && available > 0)
        {
            uint got;
            fixed (byte* into = buffer)
                if (!Native.ReadFile(pipe, into, (uint)Math.Min(available, (uint)buffer.Length), out got, 0) || got == 0)
                    return;
            var keep = (int)Math.Min(got, (uint)Math.Max(0, DetachedOutputLimit - output.Length));
            if (keep > 0)
                output.Write(buffer, 0, keep);
        }
    }
}
