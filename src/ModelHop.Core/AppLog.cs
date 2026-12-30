namespace ModelHop.Core;

/// <summary>
/// What the app did and what went wrong, one line each, in a daily file: logs\modelhop-yyyyMMdd.log.
/// Every request is in the gateway log next to it; only the failed ones are repeated here.
/// </summary>
public sealed class AppLog
{
    /// <summary>How long log lines stay, unless the user keeps the logs.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(1);
    private readonly string _dir;
    private readonly object _gate = new();

    public AppLog(PortablePaths paths) => _dir = paths.LogsDir;

    /// <summary>Raised after a line was written, on the thread that wrote it.</summary>
    public event Action? Changed;

    public string TodayFile => FileFor(DateTime.Today);

    private string FileFor(DateTime day) => Path.Combine(_dir, $"modelhop-{day:yyyyMMdd}.log");

    public void Info(string source, string message) => Write("INFO", source, message);
    public void Warn(string source, string message) => Write("WARN", source, message);
    public void Error(string source, string message) => Write("ERROR", source, message);

    private void Write(string level, string source, string message)
    {
        var now = DateTime.Now;
        var text = string.Join(' ', message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); // one line per entry
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_dir);
                File.AppendAllText(FileFor(now), $"{now:yyyy-MM-dd HH:mm:ss} {level,-5} {source}: {text}{Environment.NewLine}");
            }
        }
        catch { /* logging must never break what is being logged */ }
        try { Changed?.Invoke(); }
        catch { /* nor must whoever is watching the log */ }
    }

    /// <summary>The newest lines, oldest first, going back to <paramref name="since"/> (a week unless given) until there are enough.</summary>
    public List<string> Tail(int max, bool problemsOnly = false, DateTime? since = null)
    {
        var from = since ?? DateTime.Today.AddDays(-6);
        var oldest = $"{from:yyyy-MM-dd HH:mm:ss}"; // every line starts with its time in this form
        var lines = new List<string>();
        lock (_gate)
        {
            for (var day = DateTime.Today; day >= from.Date && lines.Count < max; day = day.AddDays(-1))
            {
                var file = FileFor(day);
                if (!File.Exists(file)) continue;
                try
                {
                    var found = File.ReadAllLines(file)
                        .Where(l => l.Length > 0 && string.CompareOrdinal(l, oldest) >= 0 && (!problemsOnly || IsProblem(l))).ToList();
                    lines.InsertRange(0, found.Skip(Math.Max(0, found.Count - (max - lines.Count))));
                }
                catch (IOException) { /* open elsewhere: the other days still show */ }
            }
        }
        return lines;
    }

    /// <summary>INFO, WARN or ERROR; empty for a line this class did not write.</summary>
    public static string LevelOf(string line) => line.Length > 25 && line[19] == ' ' ? line[20..25].TrimEnd() : "";

    public static bool IsProblem(string line) => LevelOf(line) is "WARN" or "ERROR";

    /// <summary>Deletes the log files whose last line is older than <see cref="KeepFor"/>.</summary>
    public void Prune()
    {
        var oldest = DateTime.Now - KeepFor;
        try { Delete(file => File.GetLastWriteTime(file) < oldest); }
        catch { /* tried again in half an hour */ }
    }

    /// <summary>Deletes every log file now.</summary>
    public void Clear() => Delete(_ => true);

    /// <summary>This log, the request log and the request bodies a debugging setup writes. Usage totals are no log and stay.</summary>
    private void Delete(Func<string, bool> which)
    {
        var bodies = Path.Combine(_dir, "bodies");
        var files = Directory.EnumerateFiles(_dir, "*.log")
            .Concat(Directory.Exists(bodies) ? Directory.EnumerateFiles(bodies) : []).Where(which).ToList();
        if (files.Count == 0) return;
        Exception? failed = null;
        lock (_gate)
            foreach (var file in files)
                try { File.Delete(file); }
                catch (Exception ex) { failed = ex; } // in use: the others still go
        try { Changed?.Invoke(); }
        catch { /* see Write */ }
        if (failed is not null) throw failed;
    }
}
