using WinBackground;

// LockHelper hold <name>   take the lock, print "held" or "busy", then on a line from stdin:
//                          "release" releases it and prints "released"; "exit" ends the process still holding it
// LockHelper outlook-slot <folder>  take one of M365Graph's Outlook slots there: "held" or "busy", then as hold
// LockHelper try <name>    exit 0 if the lock could be taken (and releases it), 1 if not
// LockHelper async <name>  take it, hop threads with await, release, and check it's free: prints "ok" or why not
// LockHelper echo          for Shell.Run's tests: the working folder and stdin back, odd bytes, exit 7
// LockHelper sleep         for Shell.Run's timeout test: sleeps a minute
switch (args)
{
    case ["hold", var name]:
    {
        var held = new NamedLock(name);
        if (!held.Acquire(0))
        {
            Console.WriteLine("busy");
            return 1;
        }
        Console.WriteLine("held");
        switch (Console.ReadLine())
        {
            case "release":
                held.Release();
                Console.WriteLine("released");
                return 0;
            default:
                Environment.Exit(3);   // still holding it: Windows abandons the mutex as the process ends
                return 3;
        }
    }
    case ["outlook-slot", var folder]:
    {
        // M365Graph's Outlook cap from another process: take a slot (3 in the folder), print "held" or "busy", then
        // on a line from stdin: "release" gives it back and prints "released"; anything else ends the process holding it.
        var limiter = new M365Graph.OutlookLimiter(folder) { MaxWait = TimeSpan.Zero };
        var slot = await limiter.EnterAsync("helper");
        Console.WriteLine(slot is null ? "busy" : "held");
        if (slot is null)
            return 1;
        if (Console.ReadLine() == "release")
        {
            slot.Dispose();
            Console.WriteLine("released");
            return 0;
        }
        Environment.Exit(3);
        return 3;
    }
    case ["try", var name]:
    {
        using var attempt = new NamedLock(name);
        return attempt.Acquire(0) ? 0 : 1;
    }
    case ["async", var name]:
        return await AsyncRoundTrip(name);
    case ["echo"]:
    {
        // For Shell.Run's tests: the working folder, then stdin's bytes as they came, then a byte that isn't
        // UTF-8, a CRLF and a lone CR, all on stdout; "err" on stderr.
        using var input = new MemoryStream();
        Console.OpenStandardInput().CopyTo(input);
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(System.Text.Encoding.UTF8.GetBytes("cwd=" + Environment.CurrentDirectory + "\n"));
        stdout.Write(input.ToArray());
        stdout.Write([0xFF, (byte)'\r', (byte)'\n', (byte)'x', (byte)'\r']);
        Console.Error.Write("err");
        return 7;
    }
    case ["sleep"]:
        Thread.Sleep(TimeSpan.FromMinutes(1));
        return 0;
    case ["aot-smoke"]:
        return await AotSmoke.Run();
    default:
        Console.Error.WriteLine("usage: LockHelper hold|try|async <name>, outlook-slot <folder>, or echo, sleep or aot-smoke");
        return 2;
}

static async Task<int> AsyncRoundTrip(string name)
{
    var first = new NamedLock(name);
    if (!await first.AcquireAsync(5))
    {
        Console.WriteLine("couldn't take it");
        return 1;
    }
    var acquiredOn = Environment.CurrentManagedThreadId;
    for (var i = 0; i < 50 && Environment.CurrentManagedThreadId == acquiredOn; i++)
        await Task.Delay(10).ConfigureAwait(false);
    first.Release();
    var free = false;
    var thread = new Thread(() =>
    {
        using var second = new NamedLock(name);
        free = second.Acquire(0);
    });
    thread.Start();
    thread.Join();
    Console.WriteLine(free ? "ok" : "still held after release");
    return free ? 0 : 1;
}
