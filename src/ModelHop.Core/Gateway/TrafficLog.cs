using System.Text;
using System.Text.Json;

namespace ModelHop.Core.Gateway;

public sealed record RequestLogEntry(
    DateTime Time,
    string Route,
    string ProviderId,
    string ProviderName,
    string Method,
    string Path,
    string ModelIn,
    string ModelOut,
    int Status,
    long DurationMs,
    long InputTokens,
    long OutputTokens,
    bool Streamed,
    string? Note,
    string? Error)
{
    /// <summary>Error text of a request whose caller closed the connection, as Esc does in Claude Code.</summary>
    public const string ClientCancelled = "client cancelled";

    /// <summary>The request went wrong, and not because the caller walked away from it.</summary>
    public bool Failed => Status != 499 && (Status >= 400 || Error is not (null or ClientCancelled));
}

/// <summary>Last N gateway requests in memory, plus a one-line-per-request daily log file.</summary>
public sealed class TrafficLog
{
    private const int Capacity = 500;
    private readonly LinkedList<RequestLogEntry> _entries = new();
    private readonly object _gate = new();
    private readonly string _logsDir;

    public TrafficLog(PortablePaths paths) => _logsDir = paths.LogsDir;

    public event Action<RequestLogEntry>? EntryAdded;

    public void Add(RequestLogEntry e)
    {
        lock (_gate)
        {
            _entries.AddFirst(e);
            while (_entries.Count > Capacity) _entries.RemoveLast();
        }
        try
        {
            Directory.CreateDirectory(_logsDir);
            var line = $"{e.Time:yyyy-MM-dd HH:mm:ss} {e.Status} {e.DurationMs}ms {e.ProviderId} {e.Method} {e.Path} " +
                       $"{e.ModelIn}->{e.ModelOut} in={e.InputTokens} out={e.OutputTokens}" +
                       (e.Note is null ? "" : $" [{e.Note}]") + (e.Error is null ? "" : $" ERR {e.Error}");
            File.AppendAllText(Path.Combine(_logsDir, $"gateway-{e.Time:yyyyMMdd}.log"), line + Environment.NewLine);
        }
        catch { /* logging must never break a request */ }
        EntryAdded?.Invoke(e);
    }

    public IReadOnlyList<RequestLogEntry> Snapshot()
    {
        lock (_gate) return _entries.ToList();
    }

    public void Clear()
    {
        lock (_gate) _entries.Clear();
    }
}

public sealed class UsageCounter
{
    public long Requests { get; set; }
    public long Errors { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
}

/// <summary>Per-day, per-provider request and token totals, saved to data\modelhop\usage.json.</summary>
public sealed class UsageTracker : IDisposable
{
    private readonly string _file;
    private readonly object _gate = new();
    private readonly Timer _timer;
    private Dictionary<string, Dictionary<string, UsageCounter>> _days = new();
    private bool _dirty;

    public UsageTracker(PortablePaths paths)
    {
        _file = paths.UsageFile;
        try
        {
            _days = JsonUtil.ReadFile<Dictionary<string, Dictionary<string, UsageCounter>>>(_file) ?? new();
        }
        catch { _days = new(); }
        _timer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public void Record(RequestLogEntry e)
    {
        if (string.IsNullOrEmpty(e.ProviderId)) return;
        lock (_gate)
        {
            var day = e.Time.ToString("yyyy-MM-dd");
            if (!_days.TryGetValue(day, out var providers)) _days[day] = providers = new();
            if (!providers.TryGetValue(e.ProviderId, out var c)) providers[e.ProviderId] = c = new UsageCounter();
            c.Requests++;
            if (e.Failed) c.Errors++;
            c.InputTokens += e.InputTokens;
            c.OutputTokens += e.OutputTokens;
            _dirty = true;
        }
    }

    /// <summary>Totals per provider over the last <paramref name="days"/> days (1 = today).</summary>
    public Dictionary<string, UsageCounter> Totals(int days)
    {
        var from = DateTime.Today.AddDays(-(days - 1));
        var result = new Dictionary<string, UsageCounter>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var (day, providers) in _days)
            {
                if (!DateTime.TryParse(day, out var d) || d < from) continue;
                foreach (var (id, c) in providers)
                {
                    if (!result.TryGetValue(id, out var t)) result[id] = t = new UsageCounter();
                    t.Requests += c.Requests;
                    t.Errors += c.Errors;
                    t.InputTokens += c.InputTokens;
                    t.OutputTokens += c.OutputTokens;
                }
            }
        }
        return result;
    }

    public void Flush()
    {
        string json;
        lock (_gate)
        {
            if (!_dirty) return;
            var cutoff = DateTime.Today.AddDays(-120).ToString("yyyy-MM-dd");
            foreach (var old in _days.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToList()) _days.Remove(old);
            json = JsonSerializer.Serialize(_days, JsonUtil.Options);
            _dirty = false;
        }
        try { JsonUtil.WriteTextAtomic(_file, json); } catch { /* retried next tick */ }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Flush();
    }
}

/// <summary>Reads token usage out of a Messages API response while it streams past (SSE or plain JSON).</summary>
public sealed class UsageSniffer
{
    private const int MaxJsonBuffer = 2 * 1024 * 1024;
    private readonly bool _sse;
    private readonly MemoryStream _buffer = new();
    private readonly StringBuilder _line = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

    public UsageSniffer(bool sse) => _sse = sse;

    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }

    public void Feed(ReadOnlySpan<byte> chunk)
    {
        if (!_sse)
        {
            if (_buffer.Length + chunk.Length <= MaxJsonBuffer) _buffer.Write(chunk);
            return;
        }
        var chars = new char[_decoder.GetCharCount(chunk, flush: false)];
        _decoder.GetChars(chunk, chars, flush: false);
        foreach (var ch in chars)
        {
            if (ch == '\n')
            {
                HandleLine(_line.ToString().TrimEnd('\r'));
                _line.Clear();
            }
            else if (_line.Length < 1_000_000) _line.Append(ch);
        }
    }

    public void Complete()
    {
        if (_sse)
        {
            if (_line.Length > 0) HandleLine(_line.ToString());
            return;
        }
        if (_buffer.Length == 0) return;
        try
        {
            using var doc = JsonDocument.Parse(_buffer.ToArray());
            if (doc.RootElement.TryGetProperty("usage", out var usage)) ReadUsage(usage);
        }
        catch (JsonException) { /* not JSON, no usage */ }
    }

    private void HandleLine(string line)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal) || !line.Contains("usage", StringComparison.Ordinal)) return;
        try
        {
            using var doc = JsonDocument.Parse(line.AsMemory(5).ToString().Trim());
            var root = doc.RootElement;
            if (root.TryGetProperty("message", out var msg) && msg.TryGetProperty("usage", out var u1)) ReadUsage(u1);
            if (root.TryGetProperty("usage", out var u2)) ReadUsage(u2);
        }
        catch (JsonException) { /* partial or foreign event */ }
    }

    private void ReadUsage(JsonElement usage)
    {
        long input = 0;
        var sawInput = false;
        foreach (var name in new[] { "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
        {
            if (usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
            {
                input += v.GetInt64();
                sawInput = true;
            }
        }
        if (sawInput && input > InputTokens) InputTokens = input;
        if (usage.TryGetProperty("output_tokens", out var o) && o.ValueKind == JsonValueKind.Number && o.GetInt64() > OutputTokens)
            OutputTokens = o.GetInt64();
    }
}
