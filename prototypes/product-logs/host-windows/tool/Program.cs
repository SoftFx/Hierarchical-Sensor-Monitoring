// Throw-away helper for the Windows host prototype of product logs (step 0, #2035).
// Commands:
//   write  <path> <share> <lines> <intervalMs> [rollEvery] [roll=rename|delete] [holdSecs] [pauseAt] [pauseSecs]
//          Appends numbered lines through a FileStream opened with the given FileShare, the way
//          .NET loggers keep their current file open. Every rollEvery lines it closes the file and
//          renames (or deletes) it, then starts a new one, reporting whether the rollover succeeded.
//          After the last line it keeps the handle open for holdSecs.
//   delete <path>                    Tries File.Delete and prints the result.
//   rename <path> <newPath>          Tries File.Move and prints the result.
//   event  <source> <count> <tag>    Writes count Information events (id 4242) to the Application log.
//   sources                          Lists a few event sources registered under Application (read-only).
using System.Diagnostics;

static FileShare ParseShare(string s) => s switch
{
    "Read" => FileShare.Read,
    "ReadWrite" => FileShare.ReadWrite,
    "ReadWriteDelete" => FileShare.ReadWrite | FileShare.Delete,
    "None" => FileShare.None,
    _ => throw new ArgumentException("share must be Read|ReadWrite|ReadWriteDelete|None"),
};

static string Now() => DateTime.UtcNow.ToString("HH:mm:ss.fff");

switch (args.Length > 0 ? args[0] : "")
{
    case "write":
    {
        var path = args[1];
        var shareName = args[2];
        var share = ParseShare(shareName);
        var lines = int.Parse(args[3]);
        var interval = int.Parse(args[4]);
        var rollEvery = args.Length > 5 ? int.Parse(args[5]) : 0;
        var rollMode = args.Length > 6 ? args[6] : "rename";
        var hold = args.Length > 7 ? int.Parse(args[7]) : 0;
        var pauseAt = args.Length > 8 ? int.Parse(args[8]) : 0;
        var pauseSecs = args.Length > 9 ? int.Parse(args[9]) : 0;
        var generation = 0;
        // The run id and the folder name go into every line, so no two files start with the same
        // first line: Vector's default fingerprint is a checksum of the first line, and files
        // with identical first lines are treated as one file.
        var runId = DateTime.UtcNow.ToString("HHmmssfff");
        var tag = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(path)));

        FileStream Open() => new(path, FileMode.Append, FileAccess.Write, share);
        var fs = Open();
        var w = new StreamWriter(fs) { AutoFlush = true };
        Console.WriteLine($"{Now()} writer opened {path} share={shareName}");
        for (var i = 1; i <= lines; i++)
        {
            w.WriteLine($"{{\"run\":\"{runId}\",\"app\":\"{tag}\",\"seq\":{i},\"share\":\"{shareName}\",\"gen\":{generation},\"msg\":\"line {i} written with FileShare.{shareName}\"}}");
            if (rollEvery > 0 && i % rollEvery == 0 && i < lines)
            {
                w.Dispose();
                var target = $"{path}.{generation}";
                try
                {
                    if (rollMode == "delete") File.Delete(path); else File.Move(path, target);
                    Console.WriteLine($"{Now()} rollover {rollMode} OK at seq={i} -> {(rollMode == "delete" ? "(deleted)" : target)}");
                }
                catch (Exception e)
                {
                    Console.WriteLine($"{Now()} rollover {rollMode} FAILED at seq={i}: {e.GetType().Name}: {e.Message}");
                }
                generation++;
                fs = Open();
                w = new StreamWriter(fs) { AutoFlush = true };
            }
            if (i == pauseAt)
            {
                Console.WriteLine($"{Now()} writer pauses {pauseSecs}s after seq={i}, handle still open");
                Thread.Sleep(pauseSecs * 1000);
                Console.WriteLine($"{Now()} writer resumes; file exists on disk = {File.Exists(path)}");
            }
            Thread.Sleep(interval);
        }
        Console.WriteLine($"{Now()} writer wrote {lines} lines; holding the handle for {hold}s");
        Thread.Sleep(hold * 1000);
        Console.WriteLine($"{Now()} writer: file exists on disk before close = {File.Exists(path)}");
        w.Dispose();
        Console.WriteLine($"{Now()} writer closed");
        break;
    }
    case "delete":
        try { File.Delete(args[1]); Console.WriteLine($"{Now()} delete OK, exists afterwards={File.Exists(args[1])}"); }
        catch (Exception e) { Console.WriteLine($"{Now()} delete FAILED: {e.GetType().Name}: {e.Message}"); }
        break;
    case "probe":
        // Opening for read while refusing to share Write fails if any process holds the file
        // open for writing: a way for the agent to tell "still being written" without asking
        // the writer. Vector's own read handle does not block it.
        try
        {
            using var probe = new FileStream(args[1], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            Console.WriteLine($"{Now()} probe: no writer holds the file open");
        }
        catch (IOException e) { Console.WriteLine($"{Now()} probe: held open for writing ({e.Message.Split('.')[0]})"); }
        break;
    case "rename":
        try { File.Move(args[1], args[2]); Console.WriteLine($"{Now()} rename OK"); }
        catch (Exception e) { Console.WriteLine($"{Now()} rename FAILED: {e.GetType().Name}: {e.Message}"); }
        break;
    case "event":
    {
        var source = args[1];
        var count = int.Parse(args[2]);
        var tag = args[3];
        for (var i = 1; i <= count; i++)
        {
            try
            {
                EventLog.WriteEntry(source, $"hsm-prototype {tag} seq={i}", EventLogEntryType.Information, 4242);
            }
            catch (Exception e)
            {
                Console.WriteLine($"{Now()} event FAILED at seq={i}: {e.GetType().Name}: {e.Message}");
                return 1;
            }
        }
        Console.WriteLine($"{Now()} wrote {count} events source={source} tag={tag}");
        break;
    }
    case "sources":
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\EventLog\Application");
        foreach (var name in key!.GetSubKeyNames().Take(400)) Console.WriteLine(name);
        break;
    }
    default:
        Console.Error.WriteLine("usage: write|delete|rename|event|sources ...");
        return 2;
}
return 0;
