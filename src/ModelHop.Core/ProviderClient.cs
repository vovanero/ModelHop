using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using ModelHop.Core.Gateway;

namespace ModelHop.Core;

public sealed record ProviderTestResult(bool Ok, int Status, long Milliseconds, string Message);

/// <summary>Direct calls to a provider from the settings window: connection test and model listing.</summary>
public static class ProviderClient
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
    }) { Timeout = TimeSpan.FromSeconds(60) };

    public static void ApplyAuth(HttpRequestMessage req, ProviderConfig p, string key, bool anthropicVersion = true)
    {
        if (p.Auth is AuthScheme.Bearer or AuthScheme.Both) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        if (p.Auth is AuthScheme.XApiKey or AuthScheme.Both) req.Headers.TryAddWithoutValidation("x-api-key", key);
        if (anthropicVersion) req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        foreach (var (name, value) in p.ExtraHeaders)
        {
            req.Headers.Remove(name);
            req.Headers.TryAddWithoutValidation(name, value);
        }
    }

    /// <summary>Sends a tiny Messages request (max_tokens 8) using the Haiku slot's model.</summary>
    public static async Task<ProviderTestResult> TestAsync(ProviderConfig p, string key, CancellationToken ct = default)
    {
        var model = ModelMapper.SlotTarget(p, ModelTier.Haiku);
        if (string.IsNullOrWhiteSpace(model)) model = ClaudeSlots.Haiku;
        var payload = JsonSerializer.Serialize(new
        {
            model,
            max_tokens = 8,
            messages = new[] { new { role = "user", content = "ping" } },
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, p.BaseUrl.TrimEnd('/') + "/v1/messages")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        ApplyAuth(req, p, key);
        var sw = Stopwatch.StartNew();
        try
        {
            using var resp = await Http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();
            if (resp.IsSuccessStatusCode)
            {
                var echoed = TryRead(text, "model") ?? model;
                return new ProviderTestResult(true, (int)resp.StatusCode, sw.ElapsedMilliseconds, $"Connection OK. Model: {echoed}");
            }
            var err = TryReadError(text) ?? Short(text);
            return new ProviderTestResult(false, (int)resp.StatusCode, sw.ElapsedMilliseconds, $"HTTP {(int)resp.StatusCode}: {err}");
        }
        catch (Exception ex)
        {
            return new ProviderTestResult(false, 0, sw.ElapsedMilliseconds, "Could not connect: " + ex.GetBaseException().Message);
        }
    }

    public sealed record ModelInfo(string Id, int? ContextWindow, int? MaxOutput);

    /// <summary>Lists model ids from {base}/v1/models, then from the provider's OpenAI-style /models.</summary>
    public static async Task<List<string>> FetchModelsAsync(ProviderConfig p, string key, CancellationToken ct = default) =>
        (await FetchModelInfosAsync(p, key, ct)).Select(m => m.Id).ToList();

    /// <summary>Model ids plus context window / max output where the provider's list includes them.</summary>
    public static async Task<List<ModelInfo>> FetchModelInfosAsync(ProviderConfig p, string key, CancellationToken ct = default)
    {
        var baseUrl = p.BaseUrl.TrimEnd('/');
        var candidates = new List<string> { baseUrl + "/v1/models" };
        foreach (var suffix in new[] { "/api/anthropic", "/apps/anthropic", "/anthropic" })
        {
            if (!baseUrl.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            var root = baseUrl[..^suffix.Length];
            candidates.Add(root + "/v1/models");
            candidates.Add(root + "/models");
            if (suffix == "/api/anthropic") candidates.Add(root + "/api/paas/v4/models");
            break;
        }

        string? lastError = null;
        var attempts = candidates.Distinct().SelectMany(u => new[] { (Url: u, Anthropic: false), (Url: u, Anthropic: true) });
        foreach (var (url, anthropicHeader) in attempts)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                ApplyAuth(req, p, key, anthropicHeader);
                using var resp = await Http.SendAsync(req, ct);
                var text = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode) { lastError = $"{url}: HTTP {(int)resp.StatusCode}"; continue; }
                using var doc = JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) continue;
                var infos = ParseModels(data);
                if (infos.Count > 0) return infos;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                lastError = $"{url}: {ex.GetBaseException().Message}";
            }
        }
        throw new InvalidOperationException("Could not get the model list. " + (lastError ?? ""));
    }

    /// <summary>
    /// The models of an OpenAI-style list. Where the list names endpoint types per model (OrcaRouter and other
    /// multi-format routers), only models offered in the Anthropic format are kept: the gateway speaks no other.
    /// </summary>
    public static List<ModelInfo> ParseModels(JsonElement data) =>
        data.EnumerateArray()
            .Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("id", out var id) &&
                        id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
            .Where(m => !m.TryGetProperty("supported_endpoint_types", out var types) || types.ValueKind != JsonValueKind.Array ||
                        types.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String &&
                                                        string.Equals(t.GetString(), "anthropic", StringComparison.OrdinalIgnoreCase)))
            .Select(m => new ModelInfo(m.GetProperty("id").GetString()!,
                FindInt(m, "context_length", "context_window", "max_context_length", "max_input_tokens", "input_token_limit", "max_model_len", "n_ctx"),
                FindInt(m, "max_output_tokens", "max_completion_tokens", "output_token_limit")))
            .GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Context window and max output of <paramref name="model"/>: from the provider's own model list when it has them,
    /// then from a llama.cpp server's own settings, otherwise from the public models.dev catalog. Null when none knows it.
    /// </summary>
    /// <param name="known">A model list fetched earlier; without one the list is fetched when a key is given.</param>
    public static async Task<ModelLimits?> DetectLimitsAsync(ProviderConfig p, string model, string? key,
        IReadOnlyCollection<ModelInfo>? known = null, CancellationToken ct = default)
    {
        var list = known;
        if ((list is null || list.Count == 0) && !string.IsNullOrEmpty(key))
        {
            try { list = await FetchModelInfosAsync(p, key, ct); }
            catch (InvalidOperationException) { /* no list: the catalog may still know the model */ }
        }
        bool Is(ModelInfo m, string id) => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase);
        var own = list?.FirstOrDefault(m => Is(m, model)) ?? list?.FirstOrDefault(m => Is(m, model + "[1m]"));
        if (own?.ContextWindow is not null) return new ModelLimits(own.ContextWindow, own.MaxOutput, "your provider's model list", false);
        if (await ServerContextAsync(p, key, ct) is int served)
            return new ModelLimits(served, own?.MaxOutput, "the server's own settings (llama.cpp)", false);

        // A local endpoint (Ollama, a private gateway) is in no public catalog, and its sizes depend on the local setup.
        if (Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri) && uri.IsLoopback) return null;
        try
        {
            var found = (await ModelCatalog.LoadAsync(ct)).Find(p.BaseUrl, model);
            return found is not null && own?.MaxOutput is not null ? found with { MaxOutput = own.MaxOutput } : found;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            throw new InvalidOperationException("The public model catalog (models.dev) could not be reached: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// The context a llama.cpp server was started with (GET /props): its model list names only the size the model was
    /// trained with. Null from any other server.
    /// </summary>
    private static async Task<int?> ServerContextAsync(ProviderConfig p, string? key, CancellationToken ct)
    {
        if (!Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out _)) return null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, p.BaseUrl.TrimEnd('/') + "/props");
            if (!string.IsNullOrEmpty(key)) ApplyAuth(req, p, key, anthropicVersion: false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await Http.SendAsync(req, limit.Token);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(limit.Token));
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("default_generation_settings", out var settings) &&
                   settings.ValueKind == JsonValueKind.Object
                ? FindInt(settings, "n_ctx")
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException) { return null; }
    }

    /// <summary>
    /// The API root that /v1/messages is appended to. A pasted endpoint address such as
    /// https://host/v1/chat/completions loses its /v1, /messages, /chat/completions or /models tail.
    /// </summary>
    public static string NormalizeBaseUrl(string url)
    {
        var root = url.Trim().TrimEnd('/');
        foreach (var tail in new[] { "/chat/completions", "/messages", "/models" })
        {
            if (!root.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) continue;
            root = root[..^tail.Length];
            break;
        }
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) root = root[..^3];
        return root.TrimEnd('/');
    }

    /// <summary>First integer found under any of the names, also inside top_provider / limits objects.</summary>
    private static int? FindInt(JsonElement model, params string[] names)
    {
        foreach (var scope in new[] { model }.Concat(new[] { "top_provider", "limits", "capabilities", "meta" }
                     .Where(n => model.TryGetProperty(n, out var s) && s.ValueKind == JsonValueKind.Object)
                     .Select(n => model.GetProperty(n))))
        {
            foreach (var name in names)
            {
                if (!scope.TryGetProperty(name, out var v)) continue;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0) return (int)Math.Min(n, int.MaxValue);
                if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s) && s > 0) return s;
            }
        }
        return null;
    }

    private static string? TryRead(string json, string prop)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(prop, out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    private static string? TryReadError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                if (e.ValueKind == JsonValueKind.String) return e.GetString();
                if (e.TryGetProperty("message", out var m)) return m.GetString();
            }
            if (doc.RootElement.TryGetProperty("message", out var msg)) return msg.GetString();
        }
        catch { /* not JSON */ }
        return null;
    }

    private static string Short(string s)
    {
        s = s.Replace('\n', ' ').Trim();
        return s.Length > 200 ? s[..200] + "…" : (s.Length == 0 ? "(empty response)" : s);
    }
}
