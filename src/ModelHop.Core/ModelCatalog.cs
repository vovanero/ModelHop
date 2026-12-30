using System.Net;
using System.Text.Json;

namespace ModelHop.Core;

/// <summary>Context window and max output of a model, and where the numbers come from.</summary>
public sealed record ModelLimits(int? ContextWindow, int? MaxOutput, string Source, bool Approximate);

/// <summary>
/// The public models.dev catalog: context window and max output for the models of several hundred providers. It is the
/// fallback for providers whose own model list has no sizes (Z.ai, DeepSeek, Kimi ...). The whole catalog is downloaded
/// and searched locally, so the request says nothing about the provider or model in use.
/// </summary>
public sealed class ModelCatalog
{
    public const string Url = "https://models.dev/api.json";

    private sealed record Entry(string Host, string Id, int Context, int? Output);

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(15),
    }) { Timeout = TimeSpan.FromSeconds(45) };

    private sealed record Loaded(DateTime At, ModelCatalog Catalog);
    private static volatile Loaded? _cached; // one reference, so a request never reads a half-written pair
    private readonly List<Entry> _entries;

    private ModelCatalog(List<Entry> entries) => _entries = entries;

    public int Count => _entries.Count;

    /// <summary>Downloads the catalog; the result is kept for an hour.</summary>
    private static long _nextAttempt;
    private static int _loading;

    /// <summary>
    /// The catalog as last downloaded, without waiting: null until a download has ended. Reading it starts a download in
    /// the background when there is none or it is a day old, at most once in ten minutes.
    /// </summary>
    public static ModelCatalog? Latest
    {
        get
        {
            var cached = _cached;
            var now = DateTime.UtcNow;
            if ((cached is null || now - cached.At > TimeSpan.FromDays(1)) && now.Ticks >= Interlocked.Read(ref _nextAttempt) &&
                Interlocked.Exchange(ref _loading, 1) == 0)
            {
                Interlocked.Exchange(ref _nextAttempt, now.AddMinutes(10).Ticks);
                _ = Task.Run(async () =>
                {
                    try { await LoadAsync(); }
                    catch { /* offline: requests go out as they came */ }
                    finally { Volatile.Write(ref _loading, 0); }
                });
            }
            return cached?.Catalog;
        }
    }

    public static async Task<ModelCatalog> LoadAsync(CancellationToken ct = default)
    {
        if (_cached is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromHours(1)) return cached.Catalog;
        using var req = new HttpRequestMessage(HttpMethod.Get, Url);
        req.Headers.TryAddWithoutValidation("User-Agent", "ModelHop");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var catalog = Parse(await resp.Content.ReadAsStringAsync(ct));
        _cached = new Loaded(DateTime.UtcNow, catalog);
        return catalog;
    }

    /// <summary>Reads the catalog format: { provider: { api: url, models: { id: { limit: { context, output } } } } }.</summary>
    public static ModelCatalog Parse(string json)
    {
        var entries = new List<Entry>();
        using var doc = JsonDocument.Parse(json);
        foreach (var provider in doc.RootElement.EnumerateObject())
        {
            if (provider.Value.ValueKind != JsonValueKind.Object ||
                !provider.Value.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object) continue;
            var host = provider.Value.TryGetProperty("api", out var api) && api.ValueKind == JsonValueKind.String ? HostOf(api.GetString()!) : "";
            foreach (var model in models.EnumerateObject())
            {
                if (model.Value.ValueKind != JsonValueKind.Object ||
                    !model.Value.TryGetProperty("limit", out var limit) || limit.ValueKind != JsonValueKind.Object) continue;
                if (Positive(limit, "context") is int context) entries.Add(new Entry(host, model.Name, context, Positive(limit, "output")));
            }
        }
        return new ModelCatalog(entries);
    }

    /// <summary>
    /// Limits of <paramref name="model"/> for the provider at <paramref name="baseUrl"/>: from that provider's own
    /// listing (same API host) when the catalog has one, otherwise from the same model at other providers.
    /// </summary>
    public ModelLimits? Find(string baseUrl, string model)
    {
        var wanted = model.Trim();
        if (wanted.Length == 0) return null;

        var host = HostOf(baseUrl);
        var own = _entries.Where(e => host.Length > 0 && e.Host == host && string.Equals(e.Id, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (own.Count > 0)
            return new ModelLimits(own.Min(e => e.Context), MostCommon(own.Select(e => e.Output)), "models.dev, this provider's listing", false);

        // Resellers differ a little from each other, so the most common value is taken and marked as approximate.
        var tail = Tail(wanted);
        var same = _entries.Where(e => Tail(e.Id) == tail).ToList();
        if (same.Count == 0) return null;
        return new ModelLimits(MostCommon(same.Select(e => (int?)e.Context)), MostCommon(same.Select(e => e.Output)),
            $"models.dev, {same.Count} listings of this model at other providers", true);
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : "";

    /// <summary>"z-ai/GLM-5.3:free" and "glm-5.3" name the same model at different providers.</summary>
    private static string Tail(string id)
    {
        var name = id[(id.LastIndexOf('/') + 1)..];
        var colon = name.IndexOf(':');
        return (colon > 0 ? name[..colon] : name).ToLowerInvariant();
    }

    private static int? Positive(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0
            ? (int)Math.Min(n, int.MaxValue)
            : null;

    /// <summary>The value most listings agree on; on a tie the smaller one, which is the safe side for a limit.</summary>
    private static int? MostCommon(IEnumerable<int?> values) =>
        values.Where(v => v is > 0).GroupBy(v => v!.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => (int?)g.Key).FirstOrDefault();
}
