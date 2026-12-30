using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace ModelHop.Core.Gateway;

public static class SecretNames
{
    public static string Provider(string providerId) => "provider:" + providerId;
}

/// <summary>
/// Local Anthropic-compatible endpoint on 127.0.0.1.
///   /v1/...            -> the active provider (tray selection, switches instantly)
///   /p/{providerId}/v1/... -> always that provider (pinned launchers / profiles)
/// Clients authenticate with the local token; the real API key is added here from the vault.
/// </summary>
public sealed class GatewayServer : IAsyncDisposable
{
    private static readonly HashSet<string> SkipRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Authorization", "x-api-key", "Connection", "Keep-Alive",
        "Transfer-Encoding", "Upgrade", "Expect", "Accept-Encoding", "Origin", "Referer", "Cookie",
        "Proxy-Authorization", "Proxy-Connection", "TE", "Trailer",
    };

    private static readonly HashSet<string> SkipResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Transfer-Encoding", "Connection", "Keep-Alive", "Upgrade", "Proxy-Connection", "Content-Length",
        "Set-Cookie", "Server", "Alt-Svc", "Trailer",
    };

    private readonly ConfigStore _store;
    private readonly Vault _vault;
    private readonly TrafficLog _log;
    private readonly UsageTracker _usage;
    private readonly PortablePaths _paths;
    private readonly HttpClient _http;
    private WebApplication? _app;
    private long _counter;

    public GatewayServer(ConfigStore store, Vault vault, TrafficLog log, UsageTracker usage, PortablePaths paths)
    {
        _store = store;
        _vault = vault;
        _log = log;
        _usage = usage;
        _paths = paths;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            UseCookies = false,
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public event EventHandler? StateChanged;

    /// <summary>A request the gateway answered with an error of its own: the HTTP status and the message it sent.</summary>
    public event Action<int, string>? Refused;

    public bool IsRunning => _app is not null;
    public int Port { get; private set; }
    public string? LastError { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public string RouteUrl(string? providerId) =>
        providerId is null ? BaseUrl : $"{BaseUrl}/p/{Uri.EscapeDataString(providerId)}";

    public async Task<bool> StartAsync(int port)
    {
        await StopAsync();
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ApplicationName = "ModelHop.Gateway",
                ContentRootPath = _paths.StateDir,
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = 200L * 1024 * 1024;
                k.Listen(IPAddress.Loopback, port);
            });
            var app = builder.Build();
            app.Run(HandleAsync);
            await app.StartAsync();
            _app = app;
            // Asked for ahead of the first request so that one is capped too. A setup with local providers only never asks.
            if (_store.SnapshotProviders().Any(UsesCatalog)) _ = ModelCatalog.Latest;
            Port = port;
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex is IOException ? $"Port {port} is in use or could not be opened: {ex.Message}" : ex.Message;
            _app = null;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
        return _app is not null;
    }

    /// <summary>True for a provider with its own models on a public host: the public catalog may know their limits.</summary>
    private static bool UsesCatalog(ProviderConfig p) =>
        !p.Models.IsPassthrough && Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri) && !uri.IsLoopback;

    public async Task StopAsync()
    {
        var app = _app;
        _app = null;
        if (app is null) return;
        try
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(stopCts.Token);
            await app.DisposeAsync();
        }
        catch { /* shutting down anyway */ }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _http.Dispose();
    }

    private async Task HandleAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/";

        if (path.Equals("/modelhop/health", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                ok = true, app = "ModelHop", locked = !_vault.IsOpen,
            }));
            return;
        }

        if (path.Equals("/modelhop/status", StringComparison.OrdinalIgnoreCase))
        {
            await WriteStatusLineAsync(ctx);
            return;
        }

        string? pinned = null;
        string apiPath;
        if (path.StartsWith("/p/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = path[3..];
            var slash = rest.IndexOf('/');
            if (slash <= 0) { await Refuse(ctx, 404, "not_found_error", "Invalid path."); return; }
            pinned = Uri.UnescapeDataString(rest[..slash]);
            apiPath = rest[slash..];
        }
        else apiPath = path;

        // Clients differ in how they join base URL and path: accept "/v1/v1/messages" and "/messages" too.
        while (apiPath.StartsWith("/v1/v1/", StringComparison.OrdinalIgnoreCase)) apiPath = apiPath[3..];
        if (apiPath.StartsWith("/messages", StringComparison.OrdinalIgnoreCase) ||
            apiPath.StartsWith("/models", StringComparison.OrdinalIgnoreCase))
            apiPath = "/v1" + apiPath;

        if (!apiPath.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase))
        {
            var unknown = $"ModelHop: unknown path {path}";
            // Claude Code asks for /api/hello at every start and carries on whatever the answer: not a problem to log.
            if (apiPath.Equals("/api/hello", StringComparison.OrdinalIgnoreCase)) await WriteError(ctx, 404, "not_found_error", unknown);
            else await Refuse(ctx, 404, "not_found_error", unknown);
            return;
        }

        if (ctx.Request.Headers.ContainsKey("Origin"))
        {
            await Refuse(ctx, 403, "permission_error", "Requests from browsers are not accepted.");
            return;
        }
        if (!HostIsLocal(ctx.Request.Host.Host))
        {
            await Refuse(ctx, 403, "permission_error", "Only 127.0.0.1 / localhost is allowed.");
            return;
        }
        if (!IsAuthorized(ctx.Request))
        {
            await Refuse(ctx, 401, "authentication_error", "ModelHop local token is missing or wrong.");
            return;
        }

        var provider = pinned is null ? _store.SnapshotActiveProvider() : _store.SnapshotProvider(pinned);
        if (provider is null)
        {
            await Refuse(ctx, 503, "api_error", pinned is null
                ? "ModelHop: no active provider selected."
                : $"ModelHop: there is no provider named '{pinned}'.");
            return;
        }
        if (!_vault.IsOpen)
        {
            await Refuse(ctx, 503, "api_error", "ModelHop could not open its key vault. Restart ModelHop.");
            return;
        }
        var apiKey = _vault.Get(SecretNames.Provider(provider.Id));
        if (string.IsNullOrEmpty(apiKey))
        {
            await Refuse(ctx, 503, "api_error", $"ModelHop: no API key set for '{provider.Name}'.");
            return;
        }

        await ProxyAsync(ctx, provider, apiKey, apiPath, pinned is null ? "active" : $"/p/{pinned}", followsTray: pinned is null);
    }

    private async Task ProxyAsync(HttpContext ctx, ProviderConfig provider, string apiKey, string apiPath, string route, bool followsTray)
    {
        var sw = Stopwatch.StartNew();
        var method = ctx.Request.Method;
        var id = Interlocked.Increment(ref _counter);
        string modelIn = "", modelOut = "";
        string? note = null;

        // Model list: answer with the Claude slot names Desktop accepts, showing the real model as display name.
        if (HttpMethods.IsGet(method) && apiPath.StartsWith("/v1/models", StringComparison.OrdinalIgnoreCase) &&
            !provider.Models.IsPassthrough)
        {
            await WriteModelList(ctx, provider, apiPath);
            Log(route, provider, method, apiPath, "", "", ctx.Response.StatusCode, sw, 0, 0, false, "local model list", null);
            return;
        }

        byte[] body;
        using (var ms = new MemoryStream())
        {
            await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
            body = ms.ToArray();
        }

        JsonObject? json = null;
        if (body.Length > 0)
        {
            try { json = JsonNode.Parse(body) as JsonObject; } catch (JsonException) { json = null; }
        }

        if (json is not null)
        {
            modelIn = json["model"]?.GetValue<string>() ?? "";
            // The model can decide the provider: /model inside a running session can name another provider.
            (var served, modelOut) = ModelMapper.Route(provider, modelIn, _store.SnapshotProviders(), followsTray);
            var elsewhere = !string.Equals(served.Id, provider.Id, StringComparison.OrdinalIgnoreCase);
            if (elsewhere)
            {
                var servedKey = _vault.Get(SecretNames.Provider(served.Id));
                if (string.IsNullOrEmpty(servedKey))
                {
                    await Refuse(ctx, 503, "api_error", $"ModelHop: model '{modelIn}' is served by '{served.Name}', which has no API key set.");
                    return;
                }
                (provider, apiKey) = (served, servedKey);
            }
            if (modelOut.Length > 0) json["model"] = modelOut;
            var removed = RequestSanitizer.Apply(json, provider.Sanitize);
            if (!provider.Models.IsPassthrough && RequestSanitizer.ResolveDeferredTools(json) is > 0 and var later) removed.Add($"{later} tools not asked for");
            // Claude Code wants the summary of a full conversation as plain text and says so. Some models call a tool all the
            // same; then there is no summary, and the session is stuck with "summarization produced empty response".
            if (!provider.Models.IsPassthrough && ctx.Request.Headers["x-claude-code-request-class"] == "compaction" && json["tools"] is not null)
            {
                json["tool_choice"] = new JsonObject { ["type"] = "none" };
                removed.Add("tool calls, for the summary");
            }
            if (provider.Sanitize.FixIdentity && RequestSanitizer.FixIdentity(json, modelOut, provider.Name)) removed.Add("identity");
            // Claude Code is given one output limit for the whole provider. A smaller model of the same provider allows
            // less and turns the request down, so each request is held to its own model's limit.
            if (UsesCatalog(provider) && ModelCatalog.Latest?.Find(provider.BaseUrl, modelOut) is { Approximate: false, MaxOutput: int modelMax } &&
                RequestSanitizer.CapMaxTokens(json, modelMax) is { } capped) removed.Add(capped);
            // The session carries the output limit of the provider it started with; this one may allow less.
            if (elsewhere && provider.MaxOutputTokens > 0 && RequestSanitizer.CapMaxTokens(json, provider.MaxOutputTokens) is { } held) removed.Add(held);
            if (removed.Count > 0) note = "sanitized: " + string.Join(", ", removed);
            if (elsewhere) note = note is null ? "by model name" : "by model name; " + note;

            if (apiPath.Equals("/v1/messages/count_tokens", StringComparison.OrdinalIgnoreCase) && provider.Sanitize.EmulateCountTokens &&
                _noCountTokens.TryGetValue(provider.Id, out var skipUntil) && skipUntil > DateTime.UtcNow)
            {
                var estimate = RequestSanitizer.EstimateTokens(json);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { input_tokens = estimate }));
                Log(route, provider, method, apiPath, modelIn, modelOut, 200, sw, estimate, 0, false, "count_tokens estimate", null);
                return;
            }
            body = JsonSerializer.SerializeToUtf8Bytes(json);
        }

        var target = provider.BaseUrl.TrimEnd('/') + apiPath + ctx.Request.QueryString.Value;
        using var request = new HttpRequestMessage(new HttpMethod(method), target);
        if (body.Length > 0 || HttpMethods.IsPost(method))
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.TryAddWithoutValidation("Content-Type", ctx.Request.ContentType ?? "application/json");
        }

        foreach (var (name, values) in ctx.Request.Headers)
        {
            if (SkipRequestHeaders.Contains(name)) continue;
            if (provider.Sanitize.StripBetaHeaders && name.Equals("anthropic-beta", StringComparison.OrdinalIgnoreCase)) continue;
            // These are Claude Code's own routing hints, for the gateway; a provider that is not Anthropic has no use for them.
            if (!provider.Models.IsPassthrough && name.StartsWith("x-claude-code-", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("x-modelhop", StringComparison.OrdinalIgnoreCase)) continue;
            if (!request.Headers.TryAddWithoutValidation(name, values.ToArray()))
                request.Content?.Headers.TryAddWithoutValidation(name, values.ToArray());
        }
        if (!request.Headers.Contains("anthropic-version"))
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        if (provider.Auth is AuthScheme.Bearer or AuthScheme.Both)
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        if (provider.Auth is AuthScheme.XApiKey or AuthScheme.Both)
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        foreach (var (name, value) in provider.ExtraHeaders)
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }

        var logBodies = _store.Config.Gateway.LogBodies;
        if (logBodies) WriteBodyLog(id, "req.json", body);

        if (json is not null && apiPath.Equals("/v1/messages/count_tokens", StringComparison.OrdinalIgnoreCase))
        {
            await CountTokensAsync(ctx, request, provider, json, route, method, apiPath, modelIn, modelOut, sw, note, apiKey);
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(provider.TimeoutSeconds));

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            Log(route, provider, method, apiPath, modelIn, modelOut, 499, sw, 0, 0, false, note, RequestLogEntry.ClientCancelled);
            return;
        }
        catch (Exception ex)
        {
            var msg = ex is OperationCanceledException ? "timed out" : ex.GetBaseException().Message;
            await WriteError(ctx, 502, "api_error", $"ModelHop: could not reach {provider.Name} ({msg}).");
            Log(route, provider, method, apiPath, modelIn, modelOut, 502, sw, 0, 0, false, note, msg);
            return;
        }

        using (response)
        {
            ctx.Response.StatusCode = (int)response.StatusCode;
            foreach (var h in response.Headers)
                if (!SkipResponseHeaders.Contains(h.Key)) ctx.Response.Headers[h.Key] = new StringValues(h.Value.ToArray());
            foreach (var h in response.Content.Headers)
                if (!SkipResponseHeaders.Contains(h.Key)) ctx.Response.Headers[h.Key] = new StringValues(h.Value.ToArray());

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            var sse = mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase);
            if (sse) ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            var sniffer = new UsageSniffer(sse);
            var errorBody = (int)response.StatusCode >= 400 ? new MemoryStream() : null;
            MemoryStream? bodyLog = logBodies ? new MemoryStream() : null;
            string? error = null;
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                await using var upstream = await response.Content.ReadAsStreamAsync(cts.Token);
                int n;
                while ((n = await upstream.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token)) > 0)
                {
                    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), ctx.RequestAborted);
                    if (sse) await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    sniffer.Feed(buffer.AsSpan(0, n));
                    if (errorBody is not null && errorBody.Length < 8192) errorBody.Write(buffer, 0, n);
                    if (bodyLog is not null && bodyLog.Length < 512 * 1024) bodyLog.Write(buffer, 0, n);
                }
            }
            catch (OperationCanceledException)
            {
                error = ctx.RequestAborted.IsCancellationRequested ? RequestLogEntry.ClientCancelled : "timed out";
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            sniffer.Complete();
            if (errorBody is not null && error is null)
                error = ErrorText(Encoding.UTF8.GetString(errorBody.ToArray()), apiKey);
            if (bodyLog is not null) WriteBodyLog(id, "resp.txt", bodyLog.ToArray());

            Log(route, provider, method, apiPath, modelIn, modelOut, (int)response.StatusCode, sw,
                sniffer.InputTokens, sniffer.OutputTokens, sse, note, error);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _noCountTokens = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Real token counts from the provider when it has count_tokens; otherwise a local estimate (remembered for an hour).</summary>
    private async Task CountTokensAsync(HttpContext ctx, HttpRequestMessage request, ProviderConfig provider, JsonObject json,
        string route, string method, string apiPath, string modelIn, string modelOut, Stopwatch sw, string? note, string? apiKey)
    {
        int status;
        string text;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await _http.SendAsync(request, cts.Token);
            status = (int)resp.StatusCode;
            text = await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch (Exception ex)
        {
            status = 0;
            text = ex.GetBaseException().Message;
        }

        var unsupported = status is 404 or 405 or 501 ||
                          (status == 400 && (text.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                                             text.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                                             text.Contains("not support", StringComparison.OrdinalIgnoreCase)));
        if (status is >= 200 and < 300)
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(text);
            long counted = 0;
            try { using var doc = JsonDocument.Parse(text); counted = doc.RootElement.GetProperty("input_tokens").GetInt64(); } catch { }
            Log(route, provider, method, apiPath, modelIn, modelOut, status, sw, counted, 0, false, "count_tokens from provider", null);
            return;
        }
        if (provider.Sanitize.EmulateCountTokens && (unsupported || status == 0))
        {
            _noCountTokens[provider.Id] = DateTime.UtcNow.AddHours(1);
            var estimate = RequestSanitizer.EstimateTokens(json);
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { input_tokens = estimate }));
            Log(route, provider, method, apiPath, modelIn, modelOut, 200, sw, estimate, 0, false,
                $"count_tokens estimate (provider answered {status})", null);
            return;
        }
        ctx.Response.StatusCode = status == 0 ? 502 : status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(status == 0
            ? JsonSerializer.Serialize(new { type = "error", error = new { type = "api_error", message = text } })
            : text);
        Log(route, provider, method, apiPath, modelIn, modelOut, ctx.Response.StatusCode, sw, 0, 0, false, note, ErrorText(text, apiKey));
    }

    /// <summary>
    /// One line for the Claude Code status line: which provider and real model this session uses.
    /// ?p=provider for pinned launchers; the POST body is the status-line JSON from Claude Code (model.id).
    /// </summary>
    private async Task WriteStatusLineAsync(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("Origin") || !HostIsLocal(ctx.Request.Host.Host))
        {
            ctx.Response.StatusCode = 403;
            return;
        }
        var pinned = ctx.Request.Query["p"].ToString();
        var provider = string.IsNullOrEmpty(pinned) ? _store.SnapshotActiveProvider() : _store.SnapshotProvider(pinned);
        string? clientModel = null;
        if (HttpMethods.IsPost(ctx.Request.Method))
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.Object &&
                    m.TryGetProperty("id", out var mid))
                    clientModel = mid.GetString();
            }
            catch (JsonException) { /* no or partial body */ }
        }
        string line;
        if (provider is null) line = "ModelHop: no active provider";
        else if (!_vault.IsOpen) line = "ModelHop: key vault unavailable - restart ModelHop";
        else
        {
            var (served, real) = ModelMapper.Route(provider, clientModel ?? ClaudeSlots.Opus, _store.SnapshotProviders(), string.IsNullOrEmpty(pinned));
            var elsewhere = !string.Equals(served.Id, provider.Id, StringComparison.OrdinalIgnoreCase);
            line = $"⇄ {served.Name} · {real}" +
                   (elsewhere ? "  (by model name)" : string.IsNullOrEmpty(pinned) ? "  (follows the tray)" : "");
        }
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(line);
    }

    private static async Task WriteModelList(HttpContext ctx, ProviderConfig provider, string apiPath)
    {
        var models = ClaudeSlots.All.Select(s => new Dictionary<string, object>
        {
            ["type"] = "model",
            ["id"] = s.Id,
            ["display_name"] = $"{ModelMapper.SlotTarget(provider, s.Tier)} · {provider.Name}",
            ["created_at"] = "2026-01-01T00:00:00Z",
            ["anthropic_family_tier"] = s.Tier.ToString().ToLowerInvariant(),
        }).ToList();

        ctx.Response.ContentType = "application/json";
        var single = apiPath.Length > "/v1/models/".Length
            ? models.FirstOrDefault(m => string.Equals((string)m["id"], apiPath["/v1/models/".Length..], StringComparison.OrdinalIgnoreCase))
            : null;
        if (single is not null)
        {
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(single));
            return;
        }
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            data = models,
            has_more = false,
            first_id = ClaudeSlots.All[0].Id,
            last_id = ClaudeSlots.All[^1].Id,
        }));
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var token = _store.LocalToken;
        var presented = request.Headers["x-api-key"].ToString();
        if (presented.Length == 0)
        {
            var auth = request.Headers.Authorization.ToString();
            if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) presented = auth[7..].Trim();
        }
        return presented.Length > 0 &&
               CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), Encoding.UTF8.GetBytes(token));
    }

    private static bool HostIsLocal(string host) =>
        host is "127.0.0.1" or "localhost" or "[::1]" or "::1" || host.Length == 0;

    private void Log(string route, ProviderConfig p, string method, string path, string modelIn, string modelOut,
        int status, Stopwatch sw, long inTok, long outTok, bool sse, string? note, string? error)
    {
        var entry = new RequestLogEntry(DateTime.Now, route, p.Id, p.Name, method, path, modelIn, modelOut, status,
            sw.ElapsedMilliseconds, inTok, outTok, sse, note, error);
        _usage.Record(entry);
        _log.Add(entry);
    }

    private void WriteBodyLog(long id, string suffix, byte[] content)
    {
        try
        {
            var dir = Path.Combine(_paths.LogsDir, "bodies");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{id:D5}-{suffix}"), content);
        }
        catch { /* debug only */ }
    }

    /// <summary>
    /// A provider's error body on one line: the type and message of a JSON error when it has them, else the text as it
    /// came. A very long one keeps its start and its end: servers put the actual reason last.
    /// </summary>
    public static string ErrorText(string body, string? secret = null)
    {
        if (body.Length > 8192) body = body[..8192]; // whatever the caller read, the work below stays small
        var text = body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var inner) ? inner : root;
            if (error.ValueKind == JsonValueKind.String) text = error.GetString()!;
            else if (error.ValueKind == JsonValueKind.Object && Text(error, "message", "detail", "msg") is { } message)
                text = Text(error, "type", "code") is { } kind ? $"{kind}: {message}" : message;
        }
        catch (JsonException) { /* not JSON, or cut off: keep the text as it came */ }
        if (text.Contains("<html", StringComparison.OrdinalIgnoreCase) || text.Contains("<body", StringComparison.OrdinalIgnoreCase))
            text = HtmlSummary(text);
        text = Redact(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), secret);
        return text.Length > 1200 ? text[..800] + " … " + text[^400..] : text;

        static string? Text(JsonElement obj, params string[] names) =>
            names.Select(n => obj.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
    }

    // Error text is at most 8 KB by now, so no pattern runs long. The limit is for the input nobody thought of.
    private static readonly TimeSpan RegexLimit = TimeSpan.FromMilliseconds(250);

    // What a key looks like when a provider repeats it in an error: "sk-...", a bearer token, or "<hex>.<rest>".
    private static readonly Regex SecretLike = new(
        @"\bsk-[A-Za-z0-9._-]{12,}|\bBearer\s+[A-Za-z0-9._-]{12,}|\b[0-9a-f]{16,}\.[A-Za-z0-9._-]{8,}",
        RegexOptions.IgnoreCase, RegexLimit);

    /// <summary>
    /// The text with the provider's key, and anything shaped like a key, masked: a provider may repeat either in an
    /// error, and the text goes to the log.
    /// </summary>
    public static string Redact(string text, string? secret)
    {
        if (secret is { Length: >= 8 }) text = text.Replace(secret, "***");
        try { return SecretLike.Replace(text, "***"); }
        catch (RegexMatchTimeoutException) { return "(error text left out: it could not be checked for keys)"; }
    }

    /// <summary>An error page from a tunnel or proxy in front of the provider: its title, else its text without the markup.</summary>
    private static string HtmlSummary(string html)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.Singleline;
        try
        {
            var title = Regex.Match(html, "<title[^>]*>(.*?)</title>", options, RegexLimit).Groups[1].Value.Trim();
            return WebUtility.HtmlDecode(title.Length > 0 ? title
                : Regex.Replace(html, @"<!--.*?-->|<(script|style)\b.*?</\1>|<[^>]*>", " ", options, RegexLimit));
        }
        catch (RegexMatchTimeoutException) { return "an HTML error page"; }
    }

    /// <summary>Answers a request the gateway turns away itself (no provider, no key, wrong token) and reports it.</summary>
    private Task Refuse(HttpContext ctx, int status, string type, string message)
    {
        Refused?.Invoke(status, message);
        return WriteError(ctx, status, type, message);
    }

    private static async Task WriteError(HttpContext ctx, int status, string type, string message)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { type = "error", error = new { type, message } }));
    }
}
