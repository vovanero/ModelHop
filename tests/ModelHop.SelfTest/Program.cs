using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelHop.Core;
using ModelHop.Core.Gateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

var failures = 0;
void Check(bool condition, string name, string? detail = null)
{
    Console.WriteLine($"{(condition ? "PASS" : "FAIL")}  {name}{(condition || detail is null ? "" : "  -> " + detail)}");
    if (!condition) failures++;
}

static int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    var port = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return port;
}

// ---------------- unit: model mapping ----------------
{
    var p = Presets.Find("zai")!.CreateProvider("zai");
    Check(ModelMapper.Map(p, "claude-opus-5-5") == "glm-4.6", "map opus slot");
    Check(ModelMapper.Map(p, "claude-haiku-4-5-20251001") == "glm-4.5-air", "map haiku by tier");
    Check(ModelMapper.Map(p, "claude-fable-5-2") == "glm-4.6", "fable uses opus slot");
    Check(ModelMapper.Map(p, "glm-4.5") == "glm-4.5", "native name passes through");
    p.Models.Overrides["claude-sonnet-5-5"] = "glm-special";
    Check(ModelMapper.Map(p, "claude-sonnet-5-5") == "glm-special", "exact override wins");
    var anthropic = Presets.Find("anthropic")!.CreateProvider("anthropic");
    Check(ModelMapper.Map(anthropic, "claude-opus-5-5") == "claude-opus-5-5", "anthropic passthrough");
}

// ---------------- unit: sanitizer ----------------
{
    var body = JsonNode.Parse("""
    {"model":"x","max_tokens":64000,"messages":[{"role":"assistant","content":[{"type":"thinking","thinking":"..","signature":"s"},{"type":"text","text":"hi","cache_control":{"type":"ephemeral"}}]}],
     "thinking":{"type":"enabled","budget_tokens":1000},"context_management":{"edits":[]},"output_config":{"effort":"high"},
     "tools":[{"name":"Bash","input_schema":{"type":"object"}},{"type":"web_search_20250305","name":"web_search"}],
     "tool_choice":{"type":"tool","name":"web_search"}}
    """)!.AsObject();
    var o = new SanitizeOptions { Thinking = ThinkingMode.Strip, StripCacheControl = true, MaxTokensCap = 32000 };
    var removed = RequestSanitizer.Apply(body, o);
    Check(body["context_management"] is null && body["output_config"] is null, "unknown fields removed", string.Join(",", removed));
    Check(body["thinking"] is null, "thinking removed");
    Check(body["tools"]!.AsArray().Count == 1 && body["tool_choice"] is null, "server tool + its tool_choice removed");
    Check(!body.ToJsonString().Contains("cache_control"), "cache_control removed");
    Check(body["max_tokens"]!.GetValue<int>() == 32000, "max_tokens capped");
    Check(!body.ToJsonString().Contains("\"thinking\""), "thinking blocks removed");

    var big = JsonNode.Parse("""{"model":"x","max_tokens":123072,"messages":[]}""")!.AsObject();
    Check(RequestSanitizer.CapMaxTokens(big, 98304) == "max_tokens 123072->98304" && big["max_tokens"]!.GetValue<int>() == 98304 &&
          RequestSanitizer.CapMaxTokens(big, 131072) is null, "max_tokens is lowered to a model's own limit and never raised");

    var withEffort = JsonNode.Parse("""{"model":"x","messages":[],"context_management":{"edits":[]},"output_config":{"effort":"high"}}""")!.AsObject();
    RequestSanitizer.Apply(withEffort, new SanitizeOptions { KeepEffort = true });
    Check(withEffort["output_config"]?["effort"]?.GetValue<string>() == "high" && withEffort["context_management"] is null,
        "the effort level is passed on where the provider takes it, other unknown fields still go");
}

// ---------------- integration ----------------
var root = Path.Combine(Path.GetTempPath(), "mhp-selftest-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
var paths = new PortablePaths(root);
var seen = new ConcurrentQueue<(string Path, Dictionary<string, string> Headers, string Body)>();

var mockPort = FreePort();
var mockBuilder = WebApplication.CreateSlimBuilder();
mockBuilder.Logging.ClearProviders();
mockBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, mockPort));
var mock = mockBuilder.Build();
mock.Run(async ctx =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var body = await reader.ReadToEndAsync();
    var headers = ctx.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
    seen.Enqueue((ctx.Request.Path.Value ?? "", headers, body));
    if (ctx.Request.Path.Value == "/v1/messages/count_tokens")
    {
        ctx.Response.StatusCode = 404;
        await ctx.Response.WriteAsync("{\"error\":{\"message\":\"not found\"}}");
        return;
    }
    if (ctx.Request.Path.Value == "/props")
    {
        await ctx.Response.WriteAsync("""{"default_generation_settings":{"n_ctx":131072,"params":{"n_predict":-1}},"total_slots":1}""");
        return;
    }
    if (ctx.Request.Path.Value == "/v1/models")
    {
        await ctx.Response.WriteAsJsonAsync(new { data = new[] { new { id = "glm-a" }, new { id = "glm-b" } } });
        return;
    }
    if (body.Contains("fail-with-500"))
    {
        ctx.Response.StatusCode = 500;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync("{\"error\":{\"code\":500,\"message\":\"" + new string('x', 600) +
                                      "\\n  Unexpected content part type demo_part\",\"type\":\"server_error\"}}");
        return;
    }
    var stream = body.Contains("\"stream\":true");
    if (!stream)
    {
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync("""{"id":"m2","type":"message","model":"glm-test","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":5,"output_tokens":3}}""");
        return;
    }
    ctx.Response.ContentType = "text/event-stream";
    var events = new[]
    {
        """{"type":"message_start","message":{"id":"m1","type":"message","role":"assistant","model":"glm-test","content":[],"usage":{"input_tokens":12,"output_tokens":1}}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hello"}}""",
        """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7}}""",
        """{"type":"message_stop"}""",
    };
    foreach (var e in events)
    {
        await ctx.Response.WriteAsync($"event: x\ndata: {e}\n\n");
        await ctx.Response.Body.FlushAsync();
        await Task.Delay(30);
    }
});
await mock.StartAsync();
var mockUrl = $"http://127.0.0.1:{mockPort}";

var core = new AppCore(paths);
core.Store.Load();
var gwPort = FreePort();
core.Store.Update(c => { c.Gateway.Port = gwPort; c.Gateway.AutoStart = false; });
core.Vault.Open();
var zai = core.AddProvider(Presets.Find("zai")!, "Z.ai test");
zai.BaseUrl = mockUrl;
core.SaveProvider(zai, "upstream-key-1");
var ds = core.AddProvider(Presets.Find("deepseek")!, "DeepSeek test");
ds.BaseUrl = mockUrl;
core.SaveProvider(ds, "upstream-key-2");
core.SetActiveProvider(zai.Id);
Check(await core.Gateway.StartAsync(gwPort), "gateway starts", core.Gateway.LastError);

var token = core.Store.LocalToken;
using var http = new HttpClient();
var entries = new ConcurrentQueue<RequestLogEntry>();
core.Traffic.EntryAdded += e => entries.Enqueue(e);

HttpRequestMessage Msg(string path, string body, bool auth = true, string? origin = null)
{
    var r = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{gwPort}{path}")
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };
    if (auth) r.Headers.Add("x-api-key", token);
    if (origin is not null) r.Headers.Add("Origin", origin);
    r.Headers.Add("anthropic-beta", "interleaved-thinking-2025-05-14");
    r.Headers.Add("anthropic-version", "2023-06-01");
    return r;
}

const string streamBody = """
{"model":"claude-sonnet-5-5","max_tokens":100,"stream":true,"messages":[{"role":"user","content":"hi"}],
 "context_management":{"edits":[]},
 "tools":[{"name":"Bash","input_schema":{"type":"object"}},{"type":"web_search_20250305","name":"web_search"}]}
""";

{
    using var r = await http.SendAsync(Msg("/v1/messages", streamBody, auth: false));
    Check(r.StatusCode == HttpStatusCode.Unauthorized, "no local token -> 401", r.StatusCode.ToString());
}
{
    using var r = await http.SendAsync(Msg("/v1/messages", streamBody, origin: "https://evil.example"));
    Check(r.StatusCode == HttpStatusCode.Forbidden, "browser Origin -> 403", r.StatusCode.ToString());
}
{
    seen.Clear();
    using var r = await http.SendAsync(Msg("/v1/messages", streamBody), HttpCompletionOption.ResponseHeadersRead);
    var text = await r.Content.ReadAsStringAsync();
    Check(r.IsSuccessStatusCode && text.Contains("hello") && text.Contains("message_stop"), "SSE stream passes through", $"{r.StatusCode} {text[..Math.Min(120, text.Length)]}");
    Check(r.Content.Headers.ContentType?.MediaType == "text/event-stream", "SSE content type kept");
    seen.TryDequeue(out var up);
    Check(up.Headers.GetValueOrDefault("authorization") == "Bearer upstream-key-1", "upstream gets provider key (Bearer)", up.Headers.GetValueOrDefault("authorization"));
    Check(!up.Headers.ContainsKey("x-api-key"), "local token not forwarded");
    Check(!up.Headers.ContainsKey("anthropic-beta"), "anthropic-beta stripped");
    var upBody = JsonNode.Parse(up.Body)!.AsObject();
    Check(upBody["model"]!.GetValue<string>() == "glm-4.6", "model mapped to provider", upBody["model"]?.ToString());
    Check(upBody["context_management"] is null, "unknown field stripped upstream");
    Check(upBody["tools"]!.AsArray().Count == 1, "server tool stripped upstream");
    await Task.Delay(200);
    var e = entries.LastOrDefault();
    Check(e is not null && e.InputTokens == 12 && e.OutputTokens == 7 && e.Streamed, "usage read from SSE", e is null ? "no entry" : $"{e.InputTokens}/{e.OutputTokens}");
}
{
    seen.Clear();
    using var r = await http.SendAsync(Msg($"/p/{ds.Id}/v1/messages", """{"model":"claude-opus-5-5","max_tokens":10,"messages":[{"role":"user","content":"x"}]}"""));
    var text = await r.Content.ReadAsStringAsync();
    Check(r.IsSuccessStatusCode && text.Contains("\"ok\""), "pinned route non-stream", text);
    seen.TryDequeue(out var up);
    Check(up.Headers.GetValueOrDefault("authorization") == "Bearer upstream-key-2", "pinned route uses its own key");
    Check(JsonNode.Parse(up.Body)!["model"]!.GetValue<string>() == "deepseek-v4-pro", "pinned route maps with its models");
    await Task.Delay(100);
    var e = entries.LastOrDefault();
    Check(e is not null && e.InputTokens == 5 && e.OutputTokens == 3, "usage read from JSON");
}
{
    var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{gwPort}/v1/models");
    req.Headers.Add("x-api-key", token);
    using var r = await http.SendAsync(req);
    var text = await r.Content.ReadAsStringAsync();
    using var doc = JsonDocument.Parse(text);
    var data = doc.RootElement.GetProperty("data");
    Check(data.GetArrayLength() == 3 && text.Contains(ClaudeSlots.Opus) && text.Contains("glm-4.6"), "model list uses Claude slot ids + real names", text);
}
{
    seen.Clear();
    const string countBody = """{"model":"claude-sonnet-5-5","messages":[{"role":"user","content":"hello world"}]}""";
    using var r = await http.SendAsync(Msg("/v1/messages/count_tokens", countBody));
    var text = await r.Content.ReadAsStringAsync();
    Check(r.IsSuccessStatusCode && text.Contains("input_tokens") && seen.Count == 1, "count_tokens: asks the provider, estimates on 404", text);
    using var r2 = await http.SendAsync(Msg("/v1/messages/count_tokens", countBody));
    Check(r2.IsSuccessStatusCode && seen.Count == 1, "count_tokens: remembers the provider has none");
}
{
    core.SetActiveProvider(ds.Id);
    seen.Clear();
    using var r = await http.SendAsync(Msg("/v1/messages", """{"model":"claude-haiku-5-5","max_tokens":10,"messages":[{"role":"user","content":"x"}]}"""));
    seen.TryDequeue(out var up);
    Check(r.IsSuccessStatusCode && up.Headers.GetValueOrDefault("authorization") == "Bearer upstream-key-2", "hot switch: /v1 follows new active provider");
}
{
    core.Vault.Close();
    using var r = await http.SendAsync(Msg("/v1/messages", """{"model":"claude-haiku-5-5","max_tokens":10,"messages":[]}"""));
    Check(r.StatusCode == HttpStatusCode.ServiceUnavailable, "closed vault -> 503", r.StatusCode.ToString());
    Check(core.Vault.Open() is null && core.GetApiKey(zai.Id) == "upstream-key-1", "vault reopens without a password and keeps the keys");
}
{
    var models = await ProviderClient.FetchModelsAsync(core.Store.SnapshotProvider(zai.Id)!, "upstream-key-1");
    Check(models.SequenceEqual(new[] { "glm-a", "glm-b" }), "fetch models from provider", string.Join(",", models));
    var test = await ProviderClient.TestAsync(core.Store.SnapshotProvider(zai.Id)!, "upstream-key-1");
    Check(test.Ok, "provider connection test", test.Message);
}

// ---------------- newer features ----------------
{
    using var r1 = await http.SendAsync(Msg("/messages", """{"model":"claude-haiku-5-5","max_tokens":10,"messages":[{"role":"user","content":"x"}]}"""));
    using var r2 = await http.SendAsync(Msg("/v1/v1/messages", """{"model":"claude-haiku-5-5","max_tokens":10,"messages":[{"role":"user","content":"x"}]}"""));
    Check(r1.IsSuccessStatusCode && r2.IsSuccessStatusCode, "gateway accepts /messages and /v1/v1/messages", $"{r1.StatusCode} {r2.StatusCode}");

    Check(AccountChecker.Classify(200, null) == AccountState.Ok, "account: 200 = ok");
    Check(AccountChecker.Classify(401, "invalid api key") == AccountState.InvalidKey, "account: 401 = key rejected");
    Check(AccountChecker.Classify(402, "") == AccountState.NoCredit, "account: 402 = out of credit");
    Check(AccountChecker.Classify(429, "Insufficient Balance") == AccountState.NoCredit, "account: balance text = out of credit");
    Check(AccountChecker.Classify(429, "rate limit reached") == AccountState.RateLimited, "account: 429 = rate limited");
    Check(core.Health(ds.Id) is { State: AccountState.Ok, Source: "traffic" }, "account: real traffic updates provider health", core.Health(ds.Id)?.ToString());

    var glm = ModelSuggester.Suggest(new[] { "glm-4.5-air", "glm-4.6", "glm-4.5", "embedding-3" }, Presets.Find("zai")!.CreateProvider("zai"));
    Check(glm is { Opus: "glm-4.6", Haiku: "glm-4.5-air" }, "suggest: GLM slots", glm?.ToString());
    var deepseek = ModelSuggester.Suggest(new[] { "deepseek-v4-flash", "deepseek-v4-pro", "deepseek-flash", "deepseek-v4-flash-vision-exp" },
        Presets.Find("deepseek")!.CreateProvider("deepseek"));
    Check(deepseek is { Opus: "deepseek-v4-pro", Haiku: "deepseek-v4-flash" or "deepseek-flash" }, "suggest: DeepSeek slots", deepseek?.ToString());
    var router = Presets.Find("openrouter")!.CreateProvider("openrouter");
    router.Models.Opus = router.Models.Sonnet = "";
    var mixed = ModelSuggester.Suggest(new[] { "openai/gpt-6.2-sol", "openai/gpt-6.2-sol-pro", "openai/gpt-6.2-mini", "google/gemini-4-flash:free" }, router);
    Check(mixed is not null && mixed.Opus.EndsWith("sol-pro") && mixed.Haiku == "openai/gpt-6.2-mini", "suggest: router slots", mixed?.ToString());

    core.Store.Update(c => { c.Cli.CommandOn = true; c.Cli.CommandModel = "sonnet"; });
    var shim = core.Cli.BuildShim(@"C:\Tools\claude.exe");
    Check(shim.Contains("call \"%~dp0claude-active.bat\" %SW_EXTRA% %*") &&
          shim.Contains("\"C:\\Tools\\claude.exe\" %*") && shim.Contains("--model sonnet"), "claude command: opens with the tray's provider unless another is chosen", shim);
    core.Store.Update(c => c.Cli.CommandSkipPermissions = true);
    var unattended = core.Cli.BuildShim(@"C:\Tools\claude.exe");
    core.Store.Update(c => c.Cli.CommandArgs = "--verbose --dangerously-skip-permissions");
    var typedToo = core.Cli.BuildShim(@"C:\Tools\claude.exe");
    Check(!shim.Contains("--dangerously-skip-permissions") &&
          unattended.Contains("set \"SW_EXTRA=--model sonnet --dangerously-skip-permissions\"") && unattended.Contains("\"C:\\Tools\\claude.exe\" %*") &&
          typedToo.Split("--dangerously-skip-permissions").Length == 2,
        "claude command: permission prompts go only when switched off, with one flag", unattended);
    core.Store.Update(c => { c.Cli.CommandSkipPermissions = false; c.Cli.CommandArgs = ""; });

    // The generated file is run for real, with stand-ins for Claude Code and for the launchers.
    var shimDir = Path.Combine(root, "shim-run");
    Directory.CreateDirectory(shimDir);
    foreach (var (file, says) in new[] { ("real.cmd", "REAL"), ("claude-active.bat", "TRAY"), ($"claude-{zai.Id}.bat", "KEY") })
        File.WriteAllText(Path.Combine(shimDir, file), $"@echo {says} %*\r\n");
    foreach (var (file, opensWith) in new[] { ("claude.cmd", ""), ("glm.cmd", zai.Id) })
    {
        core.Store.Update(c => c.Cli.OpensWith = opensWith);
        File.WriteAllText(Path.Combine(shimDir, file), core.Cli.BuildShim(Path.Combine(shimDir, "real.cmd")));
    }
    core.Store.Update(c => c.Cli.OpensWith = "");
    string RunShim(string? name = null, string? value = null, string file = "claude.cmd", string arguments = "--resume")
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /s /c \"\"{Path.Combine(shimDir, file)}\" {arguments}\"")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var set in new[] { "ANTHROPIC_BASE_URL", "NODE_EXTRA_CA_CERTS", "MODELHOP_SKIP" }) start.Environment.Remove(set);
        if (name is not null) start.Environment[name] = value;
        using var run = System.Diagnostics.Process.Start(start)!;
        var said = run.StandardOutput.ReadToEnd();
        run.WaitForExit(10_000);
        return string.Join(' ', said.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); // the launcher line may hold two spaces in a row
    }
    const string ToTray = "TRAY --model sonnet --resume", AsItIs = "REAL --resume";
    Check(RunShim() == ToTray && RunShim("ANTHROPIC_BASE_URL", $"http://127.0.0.1:{gwPort}/p/{zai.Id}") == ToTray &&
          RunShim("NODE_EXTRA_CA_CERTS", @"C:\Certs\company (root).pem") == ToTray,
        "claude command: opens its session when no other program chose where", RunShim());
    Check(RunShim(file: "glm.cmd") == "KEY --model sonnet --resume", "claude command: opens with the chosen provider", RunShim(file: "glm.cmd"));
    Check(RunShim(arguments: "-p hello") == "REAL -p hello" && RunShim(arguments: "mcp list") == "REAL mcp list" && RunShim(arguments: "auth status", file: "glm.cmd") == "REAL auth status",
        "claude command: script calls and commands without a session run Claude Code as it is", RunShim(arguments: "-p hello"));
    Check(RunShim("ANTHROPIC_BASE_URL", "http://localhost:3456/tc-acct/a%20b") == AsItIs &&
          RunShim("NODE_EXTRA_CA_CERTS", @"C:\Users\Alice\.config\teamclaude\teamclaude-ca.pem") == AsItIs &&
          RunShim("MODELHOP_SKIP", "1") == AsItIs &&
          RunShim("NODE_EXTRA_CA_CERTS", @"C:\Users\Alice\.config\teamclaude\teamclaude-ca.pem", "glm.cmd") == AsItIs &&
          RunShim("ANTHROPIC_BASE_URL", "http://localhost:3456", "glm.cmd") == AsItIs,
        "claude command: steps aside for a program that already points Claude Code somewhere",
        RunShim("NODE_EXTRA_CA_CERTS", @"C:\Users\Alice\.config\teamclaude\teamclaude-ca.pem"));

    // The command calls a provider's launcher, so one added while it is in use must get its launcher.
    Directory.CreateDirectory(core.Paths.LaunchersDir);
    File.WriteAllText(core.Cli.ShimPath, "rem stands for the installed claude command");
    var late = core.AddProvider(Presets.Find("custom")!, "Late provider");
    late.BaseUrl = mockUrl;
    core.SaveProvider(late, null);
    Check(File.Exists(core.Cli.BatPath(late)) && File.Exists(core.Cli.ActiveBatPath),
        "claude command: a provider added later gets its launcher");
    core.Store.Update(c => c.Cli.OpensWith = late.Id);
    core.DeleteProvider(late.Id);
    Check(!File.Exists(core.Cli.BatPath(late)) && !core.Cli.BuildShim(@"C:\Tools\claude.exe").Contains(late.Id) &&
          core.Cli.BuildShim(@"C:\Tools\claude.exe").Contains("claude-active.bat"), "claude command: opens with the tray's provider when its own was deleted");
    core.Store.Update(c => c.Cli.OpensWith = "");
    File.Delete(core.Cli.ShimPath);
    core.Store.Update(c => c.Cli.CommandOn = false);

    var outside = Path.Combine(root, "elsewhere", "my-glm.bat");
    var batOut = File.ReadAllText(core.Cli.GenerateBat(core.Store.SnapshotProvider(zai.Id)!, BatMode.Gateway, outside));
    Check(batOut.Contains($"set \"ROOT={root}\"") && batOut.Contains("ANTHROPIC_MODEL=glm-4.6"), "bat saved elsewhere: absolute root + real model names");
}

{
    var sys = JsonNode.Parse("""{"system":[{"type":"text","text":"Intro. You are powered by the model named Opus 5.5. The exact model ID is claude-opus-5-5. Rest."}]}""")!.AsObject();
    var fixedIdentity = RequestSanitizer.FixIdentity(sys, "glm-4.6", "Z.ai test");
    var sysText = sys.ToJsonString();
    Check(fixedIdentity && sysText.Contains("glm-4.6, served by Z.ai test") && !sysText.Contains("Opus 5.5") && sysText.Contains("Rest."), "identity line rewritten", sysText);

    var line = await http.GetStringAsync($"http://127.0.0.1:{gwPort}/modelhop/status?p={zai.Id}");
    Check(line.Contains("Z.ai test") && line.Contains("glm-4.6"), "status line endpoint", line);

    var all = core.Store.SnapshotProviders();
    // /model inside a session: the model's name can decide the provider. Routed is a session pinned to DeepSeek,
    // Followed one that follows the tray while DeepSeek is active.
    var dsHome = core.Store.SnapshotProvider(ds.Id)!;
    string Routed(string model, bool followsTray = false) { var (p, m) = ModelMapper.Route(dsHome, model, all, followsTray); return $"{p.Id}:{m}"; }
    string Followed(string model) => Routed(model, followsTray: true);
    Check(Routed("claude-sonnet-5-5") == $"{ds.Id}:deepseek-flash" && Routed("deepseek-v4-pro") == $"{ds.Id}:deepseek-v4-pro" &&
          Routed("deep") == $"{ds.Id}:deepseek-flash" && Routed("anthropic/claude-opus-4.1") == $"{ds.Id}:deepseek-v4-pro",
        "route: Claude names, the session's own models and a short name that fits them stay", Routed("deep"));
    Check(Routed("glm-4.5-air") == $"{zai.Id}:glm-4.5-air" && Routed("glm") == $"{zai.Id}:glm-4.6" && Routed("GLM-4.6") == $"{zai.Id}:glm-4.6" &&
          Routed(zai.Id) == $"{zai.Id}:glm-4.6" && Routed("Z.ai test") == $"{zai.Id}:glm-4.6",
        "route: another provider's model, its name or the start of a model name goes there", Routed("glm"));
    // glm-4.5 is not swapped for glm-4.5-air, and nobody lists glm-5.3-flash: the provider is never guessed.
    Check(Routed("unheard-of-model") == $"{ds.Id}:unheard-of-model" && Routed("gl") == $"{ds.Id}:gl" && Routed("deepseek-chat") == $"{ds.Id}:deepseek-chat" &&
          Routed("glm-4.5") == $"{ds.Id}:glm-4.5" && Routed("glm-5.3-flash") == $"{ds.Id}:glm-5.3-flash" && Followed("glm-4.5") == $"{ds.Id}:glm-4.5",
        "route: a name nobody has is passed on as it came", Routed("glm-4.5"));
    // A session that follows the tray started with the names of the provider that was active then (here Z.ai).
    Check(Followed("glm-4.5-air") == $"{ds.Id}:deepseek-flash" && Followed("glm-4.6") == $"{ds.Id}:deepseek-v4-pro" && Followed("GLM-4.6") == $"{ds.Id}:deepseek-v4-pro",
        "route: in a session that follows the tray another provider's model maps by slot", Followed("glm-4.5-air"));
    Check(Followed("glm") == $"{zai.Id}:glm-4.6" && Followed(zai.Id) == $"{zai.Id}:glm-4.6" && Followed("deep") == $"{ds.Id}:deepseek-flash",
        "route: a short name or a provider's name is a choice in a session that follows the tray too", Followed("glm"));

    seen.Clear();
    using (var hop = await http.SendAsync(Msg($"/p/{ds.Id}/v1/messages", """{"model":"glm","max_tokens":10,"messages":[{"role":"user","content":"x"}]}""")))
    {
        seen.TryDequeue(out var hopUp);
        await Task.Delay(100);
        var hopEntry = entries.LastOrDefault();
        Check(hop.IsSuccessStatusCode && hopUp.Headers.GetValueOrDefault("authorization") == "Bearer upstream-key-1" &&
              JsonNode.Parse(hopUp.Body)!["model"]!.GetValue<string>() == "glm-4.6" &&
              hopEntry is { ModelIn: "glm", ModelOut: "glm-4.6", Note: { } hopNote } && hopEntry.ProviderId == zai.Id && hopNote.StartsWith("by model name"),
            "route: a request for another provider's model is sent there with that provider's key", $"{hopEntry?.ProviderId} {hopEntry?.ModelOut} {hopEntry?.Note}");
    }
    seen.Clear();
    using (var kept = await http.SendAsync(Msg("/v1/messages", """{"model":"glm-4.5-air","max_tokens":10,"messages":[{"role":"user","content":"x"}]}""")))
    {
        seen.TryDequeue(out var keptUp);
        await Task.Delay(100);
        var keptEntry = entries.LastOrDefault();
        var keptLine = await (await http.PostAsync($"http://127.0.0.1:{gwPort}/modelhop/status",
            new StringContent("""{"model":{"id":"glm-4.5-air"}}""", Encoding.UTF8, "application/json"))).Content.ReadAsStringAsync();
        Check(kept.IsSuccessStatusCode && keptUp.Headers.GetValueOrDefault("authorization") == "Bearer upstream-key-2" &&
              JsonNode.Parse(keptUp.Body)!["model"]!.GetValue<string>() == "deepseek-flash" &&
              keptEntry is { ModelIn: "glm-4.5-air", ModelOut: "deepseek-flash" } && keptEntry.ProviderId == ds.Id && keptEntry.Note?.Contains("by model name") != true &&
              keptLine.Contains("DeepSeek test") && keptLine.Contains("deepseek-flash") && keptLine.Contains("follows the tray"),
            "route: after a tray switch a running session's old model names go to the provider active now", $"{keptEntry?.ProviderId} {keptEntry?.ModelOut} | {keptLine}");
    }
    using var hopStatus = await http.PostAsync($"http://127.0.0.1:{gwPort}/modelhop/status?p={ds.Id}",
        new StringContent("""{"model":{"id":"glm"}}""", Encoding.UTF8, "application/json"));
    var hopLine = await hopStatus.Content.ReadAsStringAsync();
    Check(hopLine.Contains("Z.ai test") && hopLine.Contains("glm-4.6") && hopLine.Contains("by model name"),
        "route: the status line names the provider that serves the model", hopLine);

    var keyless = core.AddProvider(Presets.Find("moonshot")!, "Keyless test");
    keyless.BaseUrl = mockUrl;
    core.SaveProvider(keyless, null);
    using (var noKey = await http.SendAsync(Msg($"/p/{ds.Id}/v1/messages", """{"model":"kimi","max_tokens":10,"messages":[{"role":"user","content":"x"}]}""")))
        Check((int)noKey.StatusCode == 503 && (await noKey.Content.ReadAsStringAsync()).Contains("Keyless test"),
            "route: a model of a provider without a key is refused with that provider's name", ((int)noKey.StatusCode).ToString());
    core.DeleteProvider(keyless.Id);

    // ---- the other providers in Claude Code's own /model list ----
    var viaRouter = new ProviderConfig { Id = "router", Name = "Router", Models = new ModelMap { Opus = "anthropic/claude-opus-5" } };
    Check(ModelMapper.Route(new ProviderConfig { Id = "anthropic" }, "anthropic/claude-opus-5", [viaRouter], false).Provider.Id == "router",
        "route: from Anthropic's API a router's name for a Claude model goes to the router");
    Check(ModelMapper.ShortName(dsHome, core.Store.SnapshotProvider(zai.Id)!, all, false) == "glm" && ModelMapper.ShortName(core.Store.SnapshotProvider(zai.Id)!, dsHome, all, false) == "deepseek" &&
          ModelMapper.ShortName(dsHome, new ProviderConfig { Id = "bare" }, all, false) is null, "route: short names for /model");
    var stored = core.Store.SnapshotProvider(zai.Id)!;
    stored.ContextWindow = 1_000_000;
    core.SaveProvider(stored, null);
    List<JsonObject> Picker(ProviderConfig? pinned) => JsonUtil.ReadObjectOrEmpty(core.Cli.WriteSettingsFile(pinned, statusLine: false, hops: true)!)["modelPicker"]?["options"]?.AsArray().Select(r => r!.AsObject()).ToList() ?? [];
    var fromDeepSeek = Picker(dsHome);
    var fromTray = Picker(null);
    Check(fromDeepSeek.Any(r => (string?)r["model"] == "glm" && (string?)r["label"] == "glm-4.6" && (string?)r["behavesAs"] == ClaudeSlots.Opus) &&
          fromDeepSeek.Any(r => (string?)r["model"] == "glm-4.5-air" && r["behavesAs"] is null) && fromDeepSeek.All(r => (string?)r["description"] != "DeepSeek test") &&
          fromTray.Select(r => (string?)r["model"]).SequenceEqual(["glm", "deepseek"]) && core.Cli.WriteSettingsFile(dsHome, statusLine: false, hops: false) is null,
        "launcher: the other providers' models are in the /model list", string.Join(" | ", fromDeepSeek.Concat(fromTray).Select(r => r.ToJsonString())));

    JsonObject Windows(ProviderConfig home) => JsonUtil.ReadObjectOrEmpty(core.Cli.WriteSettingsFile(home, statusLine: true, hops: true)!)["modelSettings"]?.AsObject() ?? new JsonObject();
    var small = dsHome.Clone();
    var smallMain = ModelMapper.OwnModels(small).First();
    small.ContextWindow = 131_072;
    core.SaveProvider(small, null);
    var fromSmall = Windows(small);
    var fromLarge = Windows(stored);
    small.AutoCompactWindow = 100_000;
    var usualOpus = small.Models.Opus;
    small.Models.Opus = "vendor/claude-opus-5"; // a router's name for one of Claude's own models
    core.SaveProvider(small, null);
    var fromClaude = Windows(new ProviderConfig { Id = "anthropic", Name = "Anthropic" });
    Check((int?)fromSmall[smallMain]?["autoCompactWindow"] == 120_000 && new[] { "deepseek", smallMain }.All(m => (int?)fromLarge[m]?["autoCompactWindow"] == 120_000) &&
          !fromSmall.Concat(fromLarge).Any(m => m.Key.StartsWith("glm")),
        "launcher: each model compacts at its own provider's size, one with a million tokens at Claude Code's", $"{fromSmall.ToJsonString()} | {fromLarge.ToJsonString()}");
    Check((int?)fromClaude[smallMain]?["autoCompactWindow"] == 100_000 && !fromClaude.Any(m => m.Key.Contains("claude")),
        "launcher: a router's name for a Claude model leaves that model's own size alone", fromClaude.ToJsonString());
    small.Models.Opus = usualOpus;
    small.ContextWindow = small.AutoCompactWindow = 0;
    core.SaveProvider(small, null);
    stored.ContextWindow = 0;
    core.SaveProvider(stored, null);

    // MCP tools come marked "load later". Anthropic's API handles that itself; another provider gets the ones that were asked for.
    const string Later = "\"defer_loading\":true,\"input_schema\":{\"type\":\"object\"}}";
    string WithTools(string history) => "{\"model\":\"glm-4.6\",\"max_tokens\":10,\"tools\":[{\"name\":\"ToolSearch\",\"input_schema\":{\"type\":\"object\"}}," +
        "{\"name\":\"mcp__mail__send\"," + Later + ",{\"name\":\"mcp__mail__find\"," + Later + ",{\"name\":\"mcp__disk__list\"," + Later + "],\"messages\":[{\"role\":\"user\",\"content\":\"x\"}" + history + "]}";
    const string Asked = ",{\"role\":\"assistant\",\"content\":[{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"ToolSearch\",\"input\":{}},{\"type\":\"tool_use\",\"id\":\"t0\",\"name\":\"mcp__disk__list\",\"input\":{}}]}," +
        "{\"role\":\"user\",\"content\":[{\"type\":\"tool_result\",\"tool_use_id\":\"t1\",\"content\":[{\"type\":\"tool_reference\",\"tool_name\":\"mcp__mail__find\"}]}]}";
    async Task<string> Sent(string body)
    {
        seen.Clear();
        using var answer = await http.SendAsync(Msg($"/p/{zai.Id}/v1/messages", body));
        return seen.TryDequeue(out var up) ? up.Body : "";
    }
    static string ToolNames(string body) => string.Join(",", JsonNode.Parse(body)!["tools"]!.AsArray().Select(t => (string?)t!["name"]));
    string before = await Sent(WithTools("")), after = await Sent(WithTools(Asked));
    Check(ToolNames(before) == "ToolSearch" && ToolNames(after) == "ToolSearch,mcp__mail__find,mcp__disk__list" && !after.Contains("defer_loading") &&
          !after.Contains("tool_reference") && after.Contains("The tool mcp__mail__find is loaded now"),
        "tools: a provider gets only the ones the model asked for or used", $"{ToolNames(before)} | {ToolNames(after)}");

    // The summary of a full conversation: the tools stay listed, and a model that is not Claude cannot call one in place of it.
    async Task<string> SentCompaction(string body)
    {
        seen.Clear();
        var msg = Msg($"/p/{zai.Id}/v1/messages", body);
        msg.Headers.Add("x-claude-code-request-class", "compaction");
        using var answer = await http.SendAsync(msg);
        return seen.TryDequeue(out var up) ? up.Body : "";
    }
    var summary = await SentCompaction(WithTools(Asked));
    var ordinary = await Sent(WithTools(Asked));
    Check((string?)JsonNode.Parse(summary)!["tool_choice"]?["type"] == "none" && ToolNames(summary) == ToolNames(ordinary) && JsonNode.Parse(ordinary)!["tool_choice"] is null &&
          !summary.Contains("x-claude-code") && core.Cli.BuildEnv(zai, BatMode.Gateway)["CLAUDE_CODE_GATEWAY_HINT_HEADERS"] == "1" &&
          core.Cli.BuildActiveEnv()["CLAUDE_CODE_GATEWAY_HINT_HEADERS"] == "1" && !core.Cli.BuildEnv(zai, BatMode.Direct).ContainsKey("CLAUDE_CODE_GATEWAY_HINT_HEADERS"),
        "summary: a provider cannot call a tool in place of the summary, and its tools still travel", summary);

    var withCtx = core.Store.SnapshotProvider(zai.Id)!;
    withCtx.ContextWindow = 400000;
    withCtx.MaxOutputTokens = 64000;
    var env = CliIntegration.ModelEnv(withCtx);
    Check(env["CLAUDE_CODE_MAX_CONTEXT_TOKENS"] == "400000" && env["CLAUDE_CODE_MAX_OUTPUT_TOKENS"] == "64000", "context + output limits in env");
    int? Compact(int context, int chosen = 0) => CliIntegration.AutoCompactWindow(new ProviderConfig { ContextWindow = context, AutoCompactWindow = chosen });
    Check(Compact(131072) == 120000 && Compact(111072) == 100000 && Compact(111071) is null && Compact(0) is null && Compact(131072, 100000) == 100000 && Compact(131072, 50000) == 100000,
        "auto-compact window: the provider's own value, else a bit below its context window and never under 100000");
    withCtx.AutoCompactWindow = 300000;
    Check(core.Cli.BuildEnv(withCtx.Clone(), BatMode.Direct)["CLAUDE_CODE_AUTO_COMPACT_WINDOW"] == "300000" && !core.Cli.BuildEnv(withCtx, BatMode.Gateway).ContainsKey("CLAUDE_CODE_AUTO_COMPACT_WINDOW"),
        "auto-compact window: one for the whole session without the gateway, per model with it");
    Check(env["CLAUDE_CODE_ATTRIBUTION_HEADER"] == "0" && !core.Cli.BuildEnv(withCtx, BatMode.Gateway).ContainsKey("ENABLE_TOOL_SEARCH") &&
          core.Cli.BuildEnv(withCtx, BatMode.Direct)["ENABLE_TOOL_SEARCH"] == "false",
        "a provider with its own models runs without the billing line, and without tool search when nothing translates it");
    var claudeModels = core.Store.SnapshotProvider(zai.Id)!;
    claudeModels.Models = new ModelMap();
    Check(claudeModels.Models.IsPassthrough && !CliIntegration.ModelEnv(claudeModels).ContainsKey("CLAUDE_CODE_ATTRIBUTION_HEADER") &&
          !core.Cli.BuildEnv(claudeModels, BatMode.Gateway).ContainsKey("ENABLE_TOOL_SEARCH"), "Claude models keep both");
    var batWithStatus = File.ReadAllText(core.Cli.GenerateBat(withCtx, BatMode.Gateway));
    var statusFile = core.Cli.StatusLineFile(withCtx.Id);
    Check(batWithStatus.Contains("--settings") && File.Exists(statusFile) && File.ReadAllText(statusFile).Contains("/modelhop/status?p="),
        "launcher shows the status line", batWithStatus);
    withCtx.DisabledPlugins = ["remember@claude-plugins-official"];
    core.Cli.GenerateBat(withCtx, BatMode.Gateway);
    var launcherSettings = JsonNode.Parse(File.ReadAllText(statusFile))!;
    Check(launcherSettings["enabledPlugins"]?["remember@claude-plugins-official"]?.GetValue<bool>() == false && launcherSettings["statusLine"] is not null,
        "launcher switches off the plugins the provider runs without", launcherSettings.ToJsonString());
    var claudeNames = withCtx.Clone();
    claudeNames.Models = new ModelMap();
    claudeNames.SkipWebFetchPreflight = true;
    var passThrough = JsonNode.Parse(File.ReadAllText(core.Cli.WriteSettingsFile(claudeNames, true, hops: false)!))!;
    withCtx.SkipWebFetchPreflight = true;
    core.Cli.GenerateBat(withCtx, BatMode.Gateway);
    var skipping = JsonNode.Parse(File.ReadAllText(statusFile))!;
    Check(launcherSettings["skipWebFetchPreflight"] is null && passThrough["skipWebFetchPreflight"] is null &&
          skipping["skipWebFetchPreflight"]?.GetValue<bool>() == true && skipping["enabledPlugins"] is not null,
        "launcher skips the WebFetch domain check only where it is switched on and the provider has its own models", skipping.ToJsonString());
    withCtx.SkipWebFetchPreflight = false;
    core.Cli.GenerateBat(withCtx, BatMode.Gateway);
}

// ---------------- 3P config + CLI files ----------------
{
    var desktopDir = Path.Combine(root, "data", "profiles", "3p", "desktop");
    var id = ThirdPartyConfigWriter.Write(desktopDir, null, core.Gateway.BaseUrl, token, new PrivacySettings(), "ModelHop", paths.BackupsDir);
    var cfg = JsonNode.Parse(File.ReadAllText(Path.Combine(desktopDir, "claude_desktop_config.json")))!;
    var meta = JsonNode.Parse(File.ReadAllText(Path.Combine(desktopDir, "configLibrary", "_meta.json")))!;
    var entry = JsonNode.Parse(File.ReadAllText(Path.Combine(desktopDir, "configLibrary", id + ".json")))!;
    Check(cfg["deploymentMode"]!.GetValue<string>() == "3p", "3P: deploymentMode");
    Check(meta["appliedId"]!.GetValue<string>() == id, "3P: appliedId");
    Check(entry["deploymentMode"]!.GetValue<string>() == "3p" && entry["disableDeploymentModeChooser"]!.GetValue<bool>(), "3P: entry pins 3P mode (no sign-in choice)");
    Check(entry["inferenceProvider"]!.GetValue<string>() == "gateway" &&
          entry["inferenceGatewayBaseUrl"]!.GetValue<string>() == core.Gateway.BaseUrl &&
          entry["inferenceModels"]!.AsArray().Count == 3, "3P: gateway entry");
    var id2 = ThirdPartyConfigWriter.Write(desktopDir, id, core.Gateway.BaseUrl, token, new PrivacySettings(), "ModelHop", paths.BackupsDir);
    Check(id2 == id && JsonNode.Parse(File.ReadAllText(Path.Combine(desktopDir, "configLibrary", "_meta.json")))!["entries"]!.AsArray().Count == 1, "3P: rewrite is idempotent");
    ThirdPartyConfigWriter.EnsureOfficial(desktopDir, paths.BackupsDir);
    Check(JsonNode.Parse(File.ReadAllText(Path.Combine(desktopDir, "claude_desktop_config.json")))!["deploymentMode"] is null, "official profile leaves 3P mode");
}
{
    var bat = File.ReadAllText(core.Cli.GenerateBat(core.Store.SnapshotProvider(zai.Id)!, BatMode.Gateway));
    Check(bat.Contains("--ensure-running") && bat.Contains($"/p/{zai.Id}") && !bat.Contains("upstream-key-1"), "gateway bat has no real key");
    core.SaveProvider(core.Store.SnapshotProvider(zai.Id)!, "key%with%percent");
    var direct = File.ReadAllText(core.Cli.GenerateBat(core.Store.SnapshotProvider(zai.Id)!, BatMode.Direct));
    Check(direct.Contains("key%%with%%percent") && direct.Contains("ANTHROPIC_DEFAULT_SONNET_MODEL=glm-4.6"), "direct bat escapes % and sets models");
    var settings = Path.Combine(root, "settings-test.json");
    File.WriteAllText(settings, """{"theme":"dark","env":{"KEEP_ME":"1"}}""");
    core.Cli.WriteSettingsEnv(core.Store.SnapshotProvider(zai.Id)!, BatMode.Gateway, settings);
    var s = JsonNode.Parse(File.ReadAllText(settings))!;
    Check(s["theme"]!.GetValue<string>() == "dark" && s["env"]!["KEEP_ME"] is not null && s["env"]!["ANTHROPIC_BASE_URL"] is not null, "settings.json env merged, other keys kept");
    core.Cli.ClearSettingsEnv(settings);
    s = JsonNode.Parse(File.ReadAllText(settings))!;
    Check(s["env"]!["ANTHROPIC_BASE_URL"] is null && s["env"]!["KEEP_ME"] is not null, "settings.json env cleared selectively");
}

// ---------------- rules (CLAUDE.md block) ----------------
{
    const string rules = "# Code language\n- English only.";
    var fresh = ClaudeRules.Merge(null, rules);
    Check(fresh.StartsWith(ClaudeRules.StartMarker) && fresh.Contains("- English only.") && ClaudeRules.ReadBlock(fresh) == rules,
        "rules: new file gets the block");
    Check(ClaudeRules.Merge(fresh, rules) == fresh, "rules: merge is idempotent");

    var mine = "# My notes\r\nKeep this.\r\n";
    var withBlock = ClaudeRules.Merge(mine, rules);
    Check(withBlock.StartsWith("# My notes\r\nKeep this.") && ClaudeRules.ReadBlock(withBlock) == rules && !withBlock.Contains("\r\r"),
        "rules: user text kept, block appended");
    var changed = ClaudeRules.Merge(withBlock, "- Other rule");
    Check(changed.Contains("Keep this.") && ClaudeRules.ReadBlock(changed) == "- Other rule" && !changed.Contains("English only"),
        "rules: block replaced in place");
    var removed = ClaudeRules.Merge(withBlock, "");
    Check(removed == "# My notes\r\nKeep this.\r\n", "rules: empty rules remove only the block", removed);
    Check(ClaudeRules.Merge(mine, "") == mine, "rules: no block and no rules leaves the file alone");
    Check(ClaudeRules.Merge(fresh, "  ") == "", "rules: file with only the block becomes empty");

    var folder = Path.Combine(root, "rules-test");
    Check(ClaudeRules.ApplyTo(folder, rules) && ClaudeRules.IsUpToDate(folder, rules), "rules: written to a folder");
    Check(!ClaudeRules.ApplyTo(folder, rules), "rules: unchanged file is not rewritten");
    Check(ClaudeRules.ApplyTo(folder, null) && !File.Exists(Path.Combine(folder, ClaudeRules.FileName)), "rules: removing deletes a file we created");

    var longRules = string.Join("\n", Enumerable.Range(1, 400).Select(i => $"- rule number {i}"));
    var chat = ClaudeRules.ForDesktopChat(longRules)!;
    Check(chat.Length <= ClaudeRules.DesktopChatLimit &&
          System.Text.RegularExpressions.Regex.IsMatch(chat.Split('\n')[^1], @"^- rule number \d+$"),
        "rules: Desktop chat text cut at a line break", chat.Length.ToString());

    var desktopDir = Path.Combine(root, "data", "profiles", "rules3p", "desktop");
    var rid = ThirdPartyConfigWriter.Write(desktopDir, null, core.Gateway.BaseUrl, token, new PrivacySettings(), "ModelHop", paths.BackupsDir, rules);
    var rentry = JsonNode.Parse(File.ReadAllText(Path.Combine(desktopDir, "configLibrary", rid + ".json")))!;
    Check(rentry["organizationInstructions"]?.GetValue<string>() == rules, "rules: 3P entry gets organization instructions");
    ThirdPartyConfigWriter.Write(desktopDir, rid, core.Gateway.BaseUrl, token, new PrivacySettings(), "ModelHop", paths.BackupsDir);
    rentry = JsonNode.Parse(File.ReadAllText(Path.Combine(desktopDir, "configLibrary", rid + ".json")))!;
    Check(rentry["organizationInstructions"] is null, "rules: organization instructions removed when off");

    core.Store.Update(c => c.Rules.Text = rules);
    var problems = core.ApplyRules();
    Check(problems.Count == 0 && ClaudeRules.IsUpToDate(core.Cli.CliConfigDir, rules), "rules: ApplyRules writes ModelHop's config folder",
        string.Join("; ", problems));
    Check(core.RulesTargets().All(t => !t.Folder.StartsWith(AppCore.UserClaudeFolder, StringComparison.OrdinalIgnoreCase)),
        "rules: user folder is not a target by default");
    core.Store.Update(c => c.Rules.Text = "");
    core.ApplyRules();
    Check(!File.Exists(Path.Combine(core.Cli.CliConfigDir, ClaudeRules.FileName)), "rules: cleared rules remove the file");
}

// ---------------- plugins (shared plugins folder) ----------------
{
    var shared = Path.Combine(root, "shared-plugins");
    var settings = Path.Combine(root, "plugins-test", "settings.json");
    Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
    File.WriteAllText(settings, """{"theme":"dark","env":{"KEEP_ME":"1"},"enabledPlugins":{"mine@local":true}}""");
    var both = new JsonObject { ["a@official"] = true, ["b@official"] = false };
    Check(ClaudePlugins.Apply(settings, shared, both, Array.Empty<string>(), paths.BackupsDir), "plugins: settings.json updated");
    var s = JsonNode.Parse(File.ReadAllText(settings))!;
    Check(s["env"]![ClaudePlugins.FolderVariable]!.GetValue<string>() == shared && s["env"]!["KEEP_ME"] is not null &&
          s["theme"]!.GetValue<string>() == "dark", "plugins: folder variable set, other settings kept");
    Check(s["enabledPlugins"]!["a@official"]!.GetValue<bool>() && !s["enabledPlugins"]!["b@official"]!.GetValue<bool>() &&
          s["enabledPlugins"]!["mine@local"]!.GetValue<bool>(), "plugins: enabled map copied, own entries kept");
    Check(ClaudePlugins.ReadEnabled(settings).Count == 3, "plugins: enabled map read back");
    Check(!ClaudePlugins.Apply(settings, shared, both, new[] { "a@official", "b@official" }, paths.BackupsDir), "plugins: unchanged settings are not rewritten");

    ClaudePlugins.Apply(settings, shared, new JsonObject { ["a@official"] = true }, new[] { "a@official", "b@official" }, paths.BackupsDir);
    s = JsonNode.Parse(File.ReadAllText(settings))!;
    Check(s["enabledPlugins"]!["b@official"] is null && s["enabledPlugins"]!["a@official"] is not null && s["enabledPlugins"]!["mine@local"] is not null,
        "plugins: a plugin removed at the source is removed here");

    ClaudePlugins.Apply(settings, null, new JsonObject(), new[] { "a@official" }, paths.BackupsDir);
    s = JsonNode.Parse(File.ReadAllText(settings))!;
    Check(s["env"]![ClaudePlugins.FolderVariable] is null && s["env"]!["KEEP_ME"] is not null &&
          s["enabledPlugins"]!["a@official"] is null && s["enabledPlugins"]!["mine@local"] is not null && s["theme"] is not null,
        "plugins: turning off removes only what was written");

    var absent = Path.Combine(root, "plugins-test", "absent", "settings.json");
    Check(!ClaudePlugins.Apply(absent, null, new JsonObject(), Array.Empty<string>(), paths.BackupsDir) && !File.Exists(absent),
        "plugins: nothing to write creates no file");
    Check(!core.Store.Config.Plugins.ShareUserPlugins && core.ApplyPlugins().Count == 0 && core.Store.Config.Plugins.Synced.Count == 0,
        "plugins: sharing is off by default and changes nothing");
}

// ---------------- setup (install, move an existing setup, uninstall) ----------------
{
    var area = Path.Combine(root, "setup");
    var prefix = $@"Software\ModelHop.SelfTest\{Guid.NewGuid():N}\";
    var places = new InstallPlaces(Path.Combine(area, "start menu"), Path.Combine(area, "desktop"), prefix);
    Directory.CreateDirectory(places.StartMenuFolder);
    Directory.CreateDirectory(places.DesktopFolder);
    try
    {
        var source = Path.Combine(area, "download", "ModelHop-Setup.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, new byte[2048]);
        var folder = Path.Combine(area, "installed app");
        var startLink = Path.Combine(places.StartMenuFolder, "ModelHop.lnk");
        var desktopLink = Path.Combine(places.DesktopFolder, "ModelHop.lnk");

        Check(AppInstaller.CheckFolder(folder) is null, "setup: a new folder is accepted");
        Check(AppInstaller.CheckFolder(Path.GetDirectoryName(source)!) is not null, "setup: a folder with other files is refused");
        Check(AppInstaller.CheckFolder(Path.GetPathRoot(folder)!) is not null && AppInstaller.CheckFolder("relative") is not null,
            "setup: a whole drive or a relative path is refused");
        Check(AppInstaller.InstalledFolder(places) is null, "setup: not installed at first");

        var exe = AppInstaller.Install(source, new InstallOptions(folder, DesktopShortcut: true, StartWithWindows: true), places, "1.2.3");
        Check(exe == Path.Combine(folder, "ModelHop.exe") && new FileInfo(exe).Length == 2048, "setup: exe copied under its installed name");
        Check(File.Exists(startLink) && File.Exists(desktopLink), "setup: Start menu and desktop shortcuts created");
        using (var key = Registry.CurrentUser.OpenSubKey(prefix + @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ModelHop"))
            Check(key?.GetValue("UninstallString") as string == $"\"{exe}\" --uninstall" && key?.GetValue("DisplayVersion") as string == "1.2.3",
                "setup: installed-apps entry written");
        Check(AppInstaller.IsInstalledAt(folder + "\\", places) && AppInstaller.StartsWithWindows(places),
            "setup: install folder and start at sign-in recorded");
        Check(AppInstaller.CheckFolder(folder) is null, "setup: the installed folder is accepted again for an update");

        AppInstaller.Install(source, new InstallOptions(folder, DesktopShortcut: false, StartWithWindows: false), places, "1.2.4");
        Check(File.Exists(startLink) && !File.Exists(desktopLink) && !AppInstaller.StartsWithWindows(places),
            "setup: an update removes the shortcut and autostart that were turned off");

        // Two real programs stand for two versions of the app.
        var versionA = Path.Combine(area, "version a.exe"); // copied first: in its own folder Windows reads the version from a language file
        File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), versionA);
        var versionB = Environment.ProcessPath!;
        string a = AppInstaller.VersionOf(versionA)!, b = AppInstaller.VersionOf(versionB)!;
        var kept = Path.Combine(area, "kept versions");
        var keepOptions = new InstallOptions(kept, DesktopShortcut: true, StartWithWindows: true);
        AppInstaller.Install(versionA, keepOptions, places, a);
        var atFirst = AppInstaller.KeptVersions(kept).Count;
        AppInstaller.Install(versionB, keepOptions, places, b);
        AppInstaller.Install(versionB, keepOptions, places, b);
        var afterUpdate = AppInstaller.KeptVersions(kept);
        var replaced = afterUpdate[0];
        Check(atFirst == 0 && afterUpdate.Count == 1 && replaced.Version == a && replaced.File.EndsWith($"ModelHop-Setup-{a}.exe") &&
              File.ReadAllBytes(replaced.File).SequenceEqual(File.ReadAllBytes(versionA)) && AppInstaller.VersionOf(Path.Combine(kept, "ModelHop.exe")) == b,
            "versions: an update keeps the exe it replaces, under a name that installs it again", string.Join(",", AppInstaller.KeptVersions(kept)));
        AppInstaller.Install(replaced.File, keepOptions, places, a);
        Check(AppInstaller.VersionOf(Path.Combine(kept, "ModelHop.exe")) == a && AppInstaller.KeptVersions(kept).Select(v => v.Version).Order().SequenceEqual(new[] { a, b }.Order()),
            "versions: going back works and keeps the newer one too", string.Join(",", AppInstaller.KeptVersions(kept).Select(v => v.Version)));
        foreach (var v in new[] { "0.1.0", "0.2.0", "0.3.0", "0.10.0", "0.4.0" }) File.Copy(versionA, Path.Combine(kept, "versions", $"ModelHop-Setup-{v}.exe"));
        AppInstaller.Install(versionB, keepOptions, places, b);
        Check(AppInstaller.KeptVersions(kept).Select(v => v.Version) is var five && five.Count() == 5 && five.Contains("0.10.0") && !five.Contains("0.1.0") && !five.Contains("0.2.0"),
            "versions: the newest five are kept", string.Join(",", AppInstaller.KeptVersions(kept).Select(v => v.Version)));
        Check(AppInstaller.SwitchArguments(kept, places).SequenceEqual(["--install", "--silent", "--dir", kept, "--desktop-shortcut", "--start-with-windows"]),
            "versions: switching leaves the shortcut and the start with Windows as they are", string.Join(" ", AppInstaller.SwitchArguments(kept, places)));
        AppInstaller.Install(source, new InstallOptions(folder, DesktopShortcut: false, StartWithWindows: false), places, "1.2.4");
        Check(AppInstaller.SwitchArguments(folder, places).SequenceEqual(["--install", "--silent", "--dir", folder, "--no-desktop-shortcut"]), "versions: also when both are off");

        var old = Path.Combine(area, "portable");
        Directory.CreateDirectory(Path.Combine(old, "data", "modelhop"));
        File.WriteAllText(Path.Combine(old, "data", "modelhop", "config.json"), "{}");
        Directory.CreateDirectory(Path.Combine(old, "app"));
        File.WriteAllText(Path.Combine(old, "app", "Claude.exe"), "x");
        Directory.CreateDirectory(Path.Combine(old, "launchers"));
        Check(AppInstaller.HasData(old) && !AppInstaller.HasData(folder), "setup: an existing setup is recognised");
        var moved = AppInstaller.MoveSetup(old, folder);
        Check(moved.SequenceEqual(new[] { "data", "app", "launchers" }) && AppInstaller.HasData(folder) &&
              File.Exists(Path.Combine(folder, "app", "Claude.exe")) && !Directory.Exists(Path.Combine(old, "data")),
            "setup: existing setup moved into the install folder", string.Join(",", moved));

        var other = Path.Combine(area, "other");
        Directory.CreateDirectory(Path.Combine(other, "data", "modelhop"));
        File.WriteAllText(Path.Combine(other, "data", "modelhop", "config.json"), "{}");
        var refused = false;
        try { AppInstaller.MoveSetup(other, folder); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused && AppInstaller.HasData(other), "setup: a setup already in the install folder is never overwritten");
        Check(AppInstaller.CheckFolder(other) is null, "setup: a folder with data kept by an earlier uninstall is accepted");

        var keep = AppInstaller.RemovalCommand(folder, deleteData: false);
        var wipe = AppInstaller.RemovalCommand(folder, deleteData: true);
        Check(keep.Contains($"del /f /q \"{exe}\"") && keep.Contains($"rmdir /s /q \"{Path.Combine(folder, "app")}\"") &&
              !keep.Contains(Path.Combine(folder, "data")) && !keep.Contains($"rmdir /s /q \"{folder}\""),
            "uninstall: data is kept and the folder is never removed together with its content");
        Check(wipe.Contains($"rmdir /s /q \"{Path.Combine(folder, "data")}\"") && wipe.Contains($"rmdir \"{folder}\""),
            "uninstall: data is removed only when asked");

        var relocated = Path.Combine(area, "relocated app");
        Directory.Move(folder, relocated);
        Check(AppInstaller.RetargetShortcuts(folder, relocated, new[] { places.StartMenuFolder }) == 1 &&
              AppInstaller.RetargetShortcuts(folder, relocated, new[] { places.StartMenuFolder }) == 0,
            "moved folder: a shortcut into the old folder follows the move, once");

        AppInstaller.Unregister(places);
        Check(!File.Exists(startLink) && AppInstaller.InstalledFolder(places) is null && File.Exists(Path.Combine(relocated, "ModelHop.exe")),
            "uninstall: shortcuts and entries removed, files left to the removal step");
    }
    finally { Registry.CurrentUser.DeleteSubKeyTree(@"Software\ModelHop.SelfTest", throwOnMissingSubKey: false); }

    // Normal mode: the repair must not put this temporary folder on the real user PATH.
    core.Store.Update(c => { c.Cli.CommandOn = false; c.LastRoot = Path.Combine(root, "moved-away"); });
    core.RepairAfterMove();
    Check(core.Store.Config.LastRoot == paths.Root, "moved folder: the new location is recorded");

    // A moved setup keeps each profile's link pointing into the old folder, which is gone; launching has to replace it.
    var movedProfile = new DesktopProfile { Id = "moved", Mode = DesktopMode.ThirdParty, DesktopDir = @"data\profiles\moved\desktop" };
    var staleLink = Path.Combine(core.Desktop.PrivateLocalAppData(movedProfile), "Claude-3p");
    var oldTarget = Path.Combine(root, "old place", "desktop");
    Directory.CreateDirectory(oldTarget);
    Directory.CreateDirectory(Path.GetDirectoryName(staleLink)!);
    using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{staleLink}\" \"{oldTarget}\"")
               { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        mklink.WaitForExit();
    Directory.Delete(oldTarget);
    core.Desktop.EnsurePrivateThirdPartyRoot(movedProfile);
    var linkTarget = new DirectoryInfo(staleLink).LinkTarget ?? "";
    Check(AppInstaller.SamePath(linkTarget.StartsWith(@"\??\") ? linkTarget[4..] : linkTarget, core.Desktop.DesktopDir(movedProfile)),
        "moved folder: a profile link into the old folder is replaced at launch", linkTarget);
}

// ---------------- model limits (provider list, public catalog), pasted addresses, router model lists ----------------
{
    var catalog = ModelCatalog.Parse("""
        {
          "zai":        { "api": "https://api.z.ai/api/paas/v4", "models": { "glm-5.3": { "limit": { "context": 1000000, "output": 131072 } } } },
          "zai-plan":   { "api": "https://api.z.ai/api/coding/paas/v4", "models": { "glm-5.3": { "limit": { "context": 1000000, "output": 131072 } } } },
          "reseller-a": { "api": "https://a.example/v1", "models": {
              "z-ai/glm-5.3":      { "limit": { "context": 1048576, "output": 64000 } },
              "z-ai/glm-5.3:free": { "limit": { "context": 1048576, "output": 64000 } } } },
          "reseller-b": { "models": {
              "GLM-5.3":  { "limit": { "context": 1048576, "output": 64000 } },
              "broken":   { "limit": { "context": 0, "output": 0 } },
              "no-limit": {} } },
          "not-a-provider": 5
        }
        """);
    Check(catalog.Count == 5, "catalog: entries with a context size are read", catalog.Count.ToString());
    Check(catalog.Find("https://api.z.ai/api/anthropic", "glm-5.3") is { ContextWindow: 1000000, MaxOutput: 131072, Approximate: false },
        "catalog: the provider's own listing wins (same API host)");
    Check(catalog.Find("https://unknown.example/anthropic", "glm-5.3") is { ContextWindow: 1048576, MaxOutput: 64000, Approximate: true },
        "catalog: otherwise the most common value at other providers, marked approximate");
    Check(catalog.Find("https://a.example", "z-ai/glm-5.3") is { ContextWindow: 1048576, Approximate: false },
        "catalog: prefixed ids match exactly on their own host");
    Check(catalog.Find("https://api.z.ai/api/anthropic", "no-such-model") is null && catalog.Find("https://api.z.ai", "broken") is null,
        "catalog: unknown models and zero sizes give nothing");

    var local = new ProviderConfig { Id = "local", BaseUrl = "http://127.0.0.1:9" };
    var known = new[] { new ProviderClient.ModelInfo("big-model", 400000, 32000), new ProviderClient.ModelInfo("plain-model", null, null) };
    Check(await ProviderClient.DetectLimitsAsync(local, "big-model", key: null, known) is { ContextWindow: 400000, MaxOutput: 32000, Approximate: false },
        "limits: the provider's own model list is used first");
    Check(await ProviderClient.DetectLimitsAsync(local, "plain-model", key: null, known) is null,
        "limits: a local endpoint never asks the public catalog");
    var llama = new ProviderConfig { Id = "llama", BaseUrl = $"http://127.0.0.1:{mockPort}" };
    Check(await ProviderClient.DetectLimitsAsync(llama, "plain-model", key: null, known) is { ContextWindow: 131072, MaxOutput: null, Approximate: false },
        "limits: a llama.cpp server is asked for the context it was started with");

    Check(ProviderClient.NormalizeBaseUrl(" https://api.orcarouter.ai/v1/chat/completions ") == "https://api.orcarouter.ai" &&
          ProviderClient.NormalizeBaseUrl("https://openrouter.ai/api/v1/") == "https://openrouter.ai/api" &&
          ProviderClient.NormalizeBaseUrl("https://host/v1/messages") == "https://host" &&
          ProviderClient.NormalizeBaseUrl("https://api.z.ai/api/anthropic") == "https://api.z.ai/api/anthropic",
        "base URL: a pasted endpoint address is reduced to the API root");

    using var llamaList = JsonDocument.Parse("""{"data":[{"id":"groundgui","meta":{"n_ctx":8192,"n_ctx_train":262144,"n_vocab":1000}}]}""");
    Check(ProviderClient.ParseModels(llamaList.RootElement.GetProperty("data")) is [{ ContextWindow: 8192, MaxOutput: null }],
        "model list: a llama.cpp server's running context is read, not the size the model was trained with");
    using var routerList = JsonDocument.Parse(
        """{"data":[{"id":"a","supported_endpoint_types":["openai","anthropic"]},{"id":"b","supported_endpoint_types":["openai"]},{"id":"c"}]}""");
    var offered = ProviderClient.ParseModels(routerList.RootElement.GetProperty("data")).Select(m => m.Id).ToList();
    Check(offered.SequenceEqual(new[] { "a", "c" }), "model list: models a router does not offer in the Anthropic format are left out", string.Join(",", offered));
    Check(Presets.Find("orcarouter") is { BaseUrl: "https://api.orcarouter.ai" }, "presets: OrcaRouter is available");
}

// ---------------- import from text: notes in whatever layout they were written ----------------
{
    var notes = ProviderImport.Parse("""
        OrcaRouter
        site: https://orcarouter.ai
        api: https://api.orcarouter.ai/v1/chat/completions
        key: sk-test-AbCd1234EfGh5678IjKl
        model: anthropic/claude-opus-5
        """);
    Check(notes is [{ Name: "OrcaRouter", PresetId: "orcarouter", BaseUrl: "https://api.orcarouter.ai", ApiKey: "sk-test-AbCd1234EfGh5678IjKl",
              Opus: "anthropic/claude-opus-5", Haiku: "anthropic/claude-opus-5" }],
        "import: labelled notes; the API address wins over the website link", Describe(notes));

    var env = ProviderImport.Parse("""
        export ANTHROPIC_BASE_URL="https://api.z.ai/api/anthropic"
        export ANTHROPIC_AUTH_TOKEN="0123456789abcdef0123456789abcdef.AbCdEfGh12345678"
        export ANTHROPIC_DEFAULT_OPUS_MODEL=glm-5.3
        export ANTHROPIC_DEFAULT_SONNET_MODEL=glm-5.3-flashx
        export ANTHROPIC_DEFAULT_HAIKU_MODEL=glm-5.3-flash
        """);
    Check(env is [{ Name: "Z.ai GLM", PresetId: "zai", ApiKey: "0123456789abcdef0123456789abcdef.AbCdEfGh12345678",
              Opus: "glm-5.3", Sonnet: "glm-5.3-flashx", Haiku: "glm-5.3-flash" }],
        "import: environment variables", Describe(env));

    var claudeSettings = ProviderImport.Parse("""
        {
          "env": {
            "CLAUDE_CODE_MAX_CONTEXT_TOKENS": "131072",
            "ANTHROPIC_BASE_URL": "https://quiet-river-example.trycloudflare.com",
            "ANTHROPIC_AUTH_TOKEN": "sk-test-AbCd1234EfGh5678IjKl",
            "ANTHROPIC_MODEL": "qwen4",
            "CLAUDE_CODE_MAX_OUTPUT_TOKENS": "32000",
            "CLAUDE_CODE_AUTO_COMPACT_WINDOW": "100000"
          }
        }
        """);
    Check(claudeSettings is [{ Name: "Qwen4", BaseUrl: "https://quiet-river-example.trycloudflare.com", ApiKey: "sk-test-AbCd1234EfGh5678IjKl", Opus: "qwen4",
              ContextWindow: 131072, MaxOutputTokens: 32000, AutoCompactWindow: 100000 }],
        "import: a Claude Code settings file brings its limits along", Describe(claudeSettings));
    var keyed = ProviderImport.Parse("{\n  \"DeepSeek\": {\n    \"api_key\": \"sk-live-1a2b3c4d5e6f7a8b9c0d1e2f\"\n  }\n}");
    Check(keyed is [{ Name: "DeepSeek", PresetId: "deepseek" }], "import: a JSON object is named by its key", Describe(keyed));

    var curl = ProviderImport.Parse("""
        curl https://api.deepseek.com/v1/chat/completions \
          -H "Authorization: Bearer sk-live-1a2b3c4d5e6f7a8b9c0d1e2f" \
          -H "Content-Type: application/json" \
          -d '{"model": "deepseek-chat", "messages": [{"role": "user", "content": "Hello"}]}'
        """);
    Check(curl is [{ Name: "DeepSeek", BaseUrl: "https://api.deepseek.com/anthropic", ApiKey: "sk-live-1a2b3c4d5e6f7a8b9c0d1e2f", Opus: "deepseek-chat" }],
        "import: a curl example; a known provider gets its Anthropic-format address", Describe(curl));

    var table = ProviderImport.Parse("""
        MyProxy https://llm.example.net/v1 sk-proxy-9f8e7d6c5b4a39281706 gpt-5 gpt-5-mini
        openrouter sk-or-v1-0a1b2c3d4e5f60718293a4b5c6d7e8f9
        deepseek: sk-ds-0f1e2d3c4b5a69788796a5b4
        """);
    Check(table is [{ Name: "MyProxy", PresetId: "custom", BaseUrl: "https://llm.example.net", Opus: "gpt-5", Haiku: "gpt-5-mini" },
              { PresetId: "openrouter", BaseUrl: "https://openrouter.ai/api", HasModels: false },
              { Name: "DeepSeek", PresetId: "deepseek", ApiKey: "sk-ds-0f1e2d3c4b5a69788796a5b4" }],
        "import: one provider per line, values recognised by their shape", Describe(table));

    var json = ProviderImport.Parse("""
        [
          {"models": ["kimi-k3", "kimi-k3-turbo"], "name": "Kimi", "base_url": "https://api.moonshot.cn/v1", "api_key": "sk-kimi-A1b2C3d4E5f6G7h8I9j0"},
          {"models": ["qwen3-coder"], "name": "Local", "base_url": "http://localhost:11434", "api_key": "ollama-local-key-000111222"}
        ]
        """);
    Check(json is [{ Name: "Kimi", PresetId: "moonshot", BaseUrl: "https://api.moonshot.cn/anthropic", Opus: "kimi-k3", Haiku: "kimi-k3-turbo" },
              { Name: "Local", PresetId: "ollama", BaseUrl: "http://localhost:11434", Opus: "qwen3-coder" }],
        "import: a JSON list; a regional host keeps its host", Describe(json));

    var accounts = ProviderImport.Parse("""
        ZAI_API_KEY=aaaaaaaa11111111bbbbbbbb22222222.Key1Key1Key1Key1
        ZAI_API_KEY=cccccccc33333333dddddddd44444444.Key2Key2Key2Key2
        """);
    Check(accounts is [{ Name: "Z.ai GLM" }, { Name: "Z.ai GLM 2" }] && accounts[0].ApiKey != accounts[1].ApiKey,
        "import: two keys for one provider become two providers", Describe(accounts));

    var nothing = ProviderImport.Parse("""
        Meeting notes: remember to renew the domain
        Model to try later: claude-sonnet-4-5-20250929
        See https://example.com/docs for details
        Authorization: Bearer $OPENROUTER_API_KEY
        key: sk-xxxxxxxxxxxxxxxxxxxxxxxx
        """);
    Check(nothing.Count == 0, "import: ordinary notes, a dated model id and placeholders are not mistaken for providers", Describe(nothing));
    Check(notes[0].MaskedKey == "sk-t…IjKl", "import: keys are shown masked", notes[0].MaskedKey);

    var bare = ProviderImport.Parse("""
        https://quiet-river-example.trycloudflare.com
        sk-fake-9f8e7d6c5b4a3f2e1d0c
        qwen4

        groundgui
        https://second-tunnel-example.trycloudflare.com
        abc123
        """);
    Check(bare is [{ Name: "Qwen4", PresetId: "custom", BaseUrl: "https://quiet-river-example.trycloudflare.com",
                     ApiKey: "sk-fake-9f8e7d6c5b4a3f2e1d0c", Opus: "qwen4" },
              { Name: "Groundgui", ApiKey: "abc123", Opus: "groundgui", Haiku: "groundgui" }],
        "import: bare lines; a tunnel is named after its model and a short key is told from the model", Describe(bare));

    var plain = ProviderImport.Parse("Qwen4\nURL https://q.example.net/v1\nKEY sk-fake-1111wwww2222eeee\nMODEL qwen4\n\n" +
                                     "Base URL\thttps://sheet.example.com/v1\nAPI Key\t12345\nModel\tsheetmodel");
    Check(plain is [{ Name: "Qwen4", BaseUrl: "https://q.example.net", ApiKey: "sk-fake-1111wwww2222eeee", Opus: "qwen4" },
              { BaseUrl: "https://sheet.example.com", ApiKey: "12345", Opus: "sheetmodel" }],
        "import: labels without a colon and tab-separated labels; a labelled key may be short", Describe(plain));

    var rows = ProviderImport.Parse("""
        1) https://x1.example.org  key=Fake1x9Lm3Qp7Rt2Vw8Yz4  model=m-one
        2) https://x2.example.org  key=Fake2h5Nd8Js1Fg4Ua7Xe3  model=m-two
        https://b.example.com/v1;sk-fake-3333eeee4444ffff;llama
        Qwen4: https://q2.example.com - sk-fake-aaaa1111bbbb2222 - qwen4
        """);
    Check(rows is [{ BaseUrl: "https://x1.example.org", ApiKey: "Fake1x9Lm3Qp7Rt2Vw8Yz4", Opus: "m-one" },
              { BaseUrl: "https://x2.example.org", ApiKey: "Fake2h5Nd8Js1Fg4Ua7Xe3", Opus: "m-two" },
              { BaseUrl: "https://b.example.com", ApiKey: "sk-fake-3333eeee4444ffff", Opus: "llama" },
              { Name: "Qwen4", BaseUrl: "https://q2.example.com", ApiKey: "sk-fake-aaaa1111bbbb2222", Opus: "qwen4" }],
        "import: numbered rows with key=... pairs, a plain word as the model, a name before a colon", Describe(rows));

    var csv = ProviderImport.Parse("""
        endpoint,key,model
        https://c1.example.com,sk-fake-c1c1aaaa1111bbbb,model-a
        https://c2.example.com,sk-fake-c2c2aaaa1111bbbb,model-b
        """);
    Check(csv is [{ BaseUrl: "https://c1.example.com", ApiKey: "sk-fake-c1c1aaaa1111bbbb", Opus: "model-a" },
              { BaseUrl: "https://c2.example.com", ApiKey: "sk-fake-c2c2aaaa1111bbbb", Opus: "model-b" }],
        "import: a table with a header row; the header is not a provider", Describe(csv));

    var oneLine = ProviderImport.Parse("""
        curl https://cc.example.com/v1/chat/completions -H "Authorization: Bearer sk-fake-1111dddd2222eeee" -H "Content-Type: application/json" -d '{"model":"cc-model","messages":[]}'
        """);
    Check(oneLine is [{ BaseUrl: "https://cc.example.com", ApiKey: "sk-fake-1111dddd2222eeee", Opus: "cc-model", Haiku: "cc-model" }],
        "import: a curl command on one line", Describe(oneLine));

    var local = ProviderImport.Parse("""
        base_url=http://192.168.1.20:8080
        api_key=none
        model=qwen2.5-coder:32b

        API: https://api.example.net/v1/chat/completions
        Token: Bearer fakeEFGH1234ijklMNOP5678
        Models: alpha-large, alpha-small
        """);
    Check(local is [{ BaseUrl: "http://192.168.1.20:8080", ApiKey: null, Opus: "qwen2.5-coder:32b" },
              { BaseUrl: "https://api.example.net", ApiKey: "fakeEFGH1234ijklMNOP5678", Opus: "alpha-large", Haiku: "alpha-small" }],
        "import: a local address with a model and no key; a list of models", Describe(local));

    var dense = ProviderImport.Parse("""
        https://one-example.trycloudflare.com
        groundgui
        https://two-example.trycloudflare.com
        12345
        qwen4
        url: https://i1.example.com/v1, key: abc123, model: inline-one
        """);
    Check(dense is [{ Name: "Groundgui", ApiKey: null, Opus: "groundgui" }, { Name: "Qwen4", ApiKey: "12345", Opus: "qwen4" },
              { BaseUrl: "https://i1.example.com", ApiKey: "abc123", Opus: "inline-one" }],
        "import: providers without blank lines between them; a number as the key; labelled values on one line", Describe(dense));

    var windows = ProviderImport.Parse("""
        set ANTHROPIC_BASE_URL=https://win.example.com/v1
        set ANTHROPIC_AUTH_TOKEN=sk-fake-1a2b3c4d5e6f7a8b9c0d
        set ANTHROPIC_MODEL=winmodel
        """);
    Check(windows is [{ BaseUrl: "https://win.example.com", ApiKey: "sk-fake-1a2b3c4d5e6f7a8b9c0d", Opus: "winmodel" }],
        "import: Windows set lines", Describe(windows));

    var prose = ProviderImport.Parse("""
        Docs
        https://example.com/docs

        docs https://example.com/docs
        Model works fine on the new laptop
        Key points: none
        Token expired yesterday, see https://example.com/account
        URL, Key, Model
        """);
    Check(prose.Count == 0, "import: headings, links and words such as key or model in plain notes are not providers", Describe(prose));

    var limitedId = core.ImportProvider(claudeSettings[0]);
    Check(core.Store.SnapshotProvider(limitedId) is { ContextWindow: 131072, MaxOutputTokens: 32000, AutoCompactWindow: 100000 }, "import: the limits are saved with the provider");
    core.DeleteProvider(limitedId);
    var count = core.Store.Config.Providers.Count;
    var proxyId = core.ImportProvider(table[0]);
    Check(core.Store.Config.Providers.Count == count + 1 && core.GetApiKey(proxyId) == table[0].ApiKey &&
          core.Store.SnapshotProvider(proxyId)!.Models.Haiku == "gpt-5-mini", "import: a new provider is added with its key and models");
    table[0].ApiKey = "sk-proxy-rotated-112233445566778899";
    Check(core.FindImportTarget(table[0])?.Id == proxyId && core.ImportProvider(table[0]) == proxyId &&
          core.Store.Config.Providers.Count == count + 1 && core.GetApiKey(proxyId) == table[0].ApiKey,
        "import: importing again updates the same provider");
    core.DeleteProvider(proxyId);

    static string Describe(List<ImportedProvider> items) =>
        string.Join(" | ", items.Select(i => $"{i.Name} [{i.PresetId}] {i.BaseUrl} key={(i.ApiKey is null ? "none" : "yes")} {i.Opus}/{i.Sonnet}/{i.Haiku}"));
}

// ---------------- live lookups (opt-in, they need the network): set MODELHOP_LIVE_TESTS=1 ----------------
if (Environment.GetEnvironmentVariable("MODELHOP_LIVE_TESTS") == "1")
{
    var live = await ModelCatalog.LoadAsync();
    foreach (var (url, model) in new[]
             {
                 ("https://api.z.ai/api/anthropic", "glm-5.3"), ("https://api.z.ai/api/anthropic", "glm-5.3-flashx"),
                 ("https://api.orcarouter.ai", "anthropic/claude-opus-5"), ("https://api.deepseek.com/anthropic", "deepseek-chat"),
             })
    {
        var found = live.Find(url, model);
        Console.WriteLine($"LIVE  {model} at {new Uri(url).Host}: context {found?.ContextWindow:N0}, max output {found?.MaxOutput:N0}, " +
                          $"{found?.Source}{(found?.Approximate == true ? " (approximate)" : "")}");
    }
    Check(live.Count > 1000 && live.Find("https://api.z.ai/api/anthropic", "glm-5.3") is { ContextWindow: > 0 },
        "live: the public catalog answers and knows a current model", live.Count.ToString());
}

// ---------------- key vault: never asks for a password ----------------
{
    var vp = new PortablePaths(Path.Combine(root, "vault-test"));
    Directory.CreateDirectory(Path.GetDirectoryName(vp.VaultFile)!);
    var first = new Vault(vp);
    Check(first.Open() is null && first.IsOpen && File.Exists(vp.VaultFile), "vault: created on first use, nothing asked");
    first.Set("k", "secret-1");
    Check(!File.ReadAllText(vp.VaultFile).Contains("secret-1"), "vault: secrets are not stored in plain text");
    var again = new Vault(vp);
    Check(again.Open() is null && again.Get("k") == "secret-1", "vault: opens again without a password");

    // A vault from the version that had a master password, remembered on this PC: the key sat in its own file.
    var legacy = JsonNode.Parse(File.ReadAllText(vp.VaultFile))!.AsObject();
    var protectedKey = (string)legacy["machineKey"]!;
    File.WriteAllText(vp.VaultRememberFile, protectedKey);
    legacy.Remove("machineKey");
    legacy["mode"] = "password";
    File.WriteAllText(vp.VaultFile, legacy.ToJsonString());
    var converted = new Vault(vp);
    Check(converted.Open() is null && converted.Get("k") == "secret-1" && !File.Exists(vp.VaultRememberFile),
        "vault: a remembered master password is converted away, keys kept");
    Check(new Vault(vp) is var reopened && reopened.Open() is null && reopened.Get("k") == "secret-1", "vault: the converted vault opens on its own");

    // Not remembered (or made by another Windows user or PC): nothing can open it, and that must not block the app.
    legacy["salt"] = "AAAA";
    var unreadable = legacy.ToJsonString();
    File.WriteAllText(vp.VaultFile, unreadable);
    var replaced = new Vault(vp);
    var kept = replaced.Open();
    Check(kept is not null && File.ReadAllText(kept) == unreadable && replaced.IsOpen && replaced.Get("k") is null,
        "vault: a forgotten password leaves a backup and an empty vault", kept);

    var foreign = JsonNode.Parse(File.ReadAllText(vp.VaultFile))!.AsObject();
    foreign["machineKey"] = "AAAA" + protectedKey;
    File.WriteAllText(vp.VaultFile, foreign.ToJsonString());
    var moved = new Vault(vp);
    Check(moved.Open() is { } keptForeign && keptForeign != kept && moved.IsOpen, "vault: a key from another PC leaves a backup and an empty vault");
}

// ---------------- logs: what went wrong is kept in full ----------------
{
    Check(GatewayServer.ErrorText("{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"bad\\n  input\"}}") == "invalid_request_error: bad input",
        "error text: type and message of a JSON error on one line");
    Check(GatewayServer.ErrorText("{\"error\":\"plain reason\"}") == "plain reason" && GatewayServer.ErrorText("{\"detail\":\"nope\"}") == "nope",
        "error text: other JSON shapes");
    Check(GatewayServer.ErrorText("upstream connect error\r\n  reset") == "upstream connect error reset", "error text: anything else as it came, on one line");
    Check(GatewayServer.ErrorText("<!DOCTYPE html> <!--[if lt IE 7]> <html class=\"no-js\"> <![endif]--> <html><head>\n<title>example.com | 502: Bad gateway</title></head><body><h1>x</h1></body></html>") == "example.com | 502: Bad gateway" &&
          GatewayServer.ErrorText("<html><body><h1>503 Service &amp; Temporarily Unavailable</h1><script>var a = 1;</script></body></html>") == "503 Service & Temporarily Unavailable",
        "error text: an HTML error page gives its title or its text, not markup");
    var echoed = GatewayServer.ErrorText("{\"error\":{\"message\":\"Incorrect key: example-key-0123456789. See task-description-of-the-request.\"}}", "example-key-0123456789");
    Check(!echoed.Contains("example-key") && echoed.Contains("***") && echoed.Contains("task-description-of-the-request"),
        "error text: the provider's key is masked where the provider repeats it, other words stay", echoed);
    var shaped = GatewayServer.ErrorText("bad header Authorization: Bearer abcdefghijklmnop0123 or sk-exampleexample0123");
    Check(shaped.StartsWith("bad header") && !shaped.Contains("abcdefghijklmnop0123") && !shaped.Contains("exampleexample0123"),
        "error text: anything shaped like a key is masked", shaped);
    Check(GatewayServer.ErrorText("<html><title>" + new string('<', 200_000)).Length < 1300, "error text: an oversized page is cut before it is read");
    var longText = GatewayServer.ErrorText(new string('a', 2000) + " the reason");
    Check(longText.Length < 1300 && longText.EndsWith("the reason"), "error text: a very long message keeps its end", longText.Length.ToString());

    using var r = await http.SendAsync(Msg($"/p/{zai.Id}/v1/messages", """{"model":"claude-haiku-5-5","max_tokens":10,"messages":[{"role":"user","content":"fail-with-500"}]}"""));
    await Task.Delay(200);
    var failed = entries.LastOrDefault();
    Check((int)r.StatusCode == 500 && failed is { Status: 500, Error: not null } && failed.Error.StartsWith("server_error: xxx") && failed.Error.EndsWith("type demo_part"),
        "log: a failed request keeps the provider's whole reason", failed?.Error);
    var problems = core.Log.Tail(50, problemsOnly: true);
    Check(problems.Any(l => AppLog.LevelOf(l) == "ERROR" && l.Contains("Z.ai test: HTTP 500 on POST /v1/messages") && l.EndsWith("type demo_part")),
        "log: the failed request is written to the app log", problems.LastOrDefault());
    Check(core.Health(zai.Id) is { IsProblem: true, Summary.Length: < 300 }, "log: the provider's health line stays short", core.Health(zai.Id)?.Summary);

    using var none = await http.SendAsync(Msg("/p/missing/v1/messages", "{}"));
    Check(core.Log.Tail(5, problemsOnly: true).Any(l => l.Contains("HTTP 503") && l.Contains("no provider named 'missing'")),
        "log: requests the gateway turns away are logged too");
    using var hello = await http.GetAsync($"http://127.0.0.1:{gwPort}/p/{zai.Id}/api/hello");
    using var stray = await http.GetAsync($"http://127.0.0.1:{gwPort}/p/{zai.Id}/api/other");
    var turnedAway = core.Log.Tail(5, problemsOnly: true);
    Check((int)hello.StatusCode == 404 && !turnedAway.Any(l => l.Contains("/api/hello")) && turnedAway.Any(l => l.Contains("/api/other")),
        "log: Claude Code's start-up probe is answered without a line in the log", string.Join(" | ", turnedAway));

    // Esc in Claude Code ends a reply midway: the request log keeps the line, and nothing counts it as a failure.
    var cut = new RequestLogEntry(DateTime.Now, "active", ds.Id, ds.Name, "POST", "/v1/messages", "claude-sonnet-5-5", "deepseek-flash",
        200, 1200, 40, 9, true, null, RequestLogEntry.ClientCancelled);
    Check(!cut.Failed && !(cut with { Status = 499 }).Failed && !(cut with { Error = null }).Failed &&
          (cut with { Status = 500 }).Failed && (cut with { Error = "timed out" }).Failed,
        "log: a reply the client cut short is no failure; an error status or a timeout is");
    var countedBefore = core.Usage.Totals(1).GetValueOrDefault(ds.Id)?.Errors ?? 0;
    core.Usage.Record(cut);
    core.Traffic.Add(cut);
    Check(!core.Log.Tail(50, problemsOnly: true).Any(l => l.Contains(RequestLogEntry.ClientCancelled)) &&
          core.Usage.Totals(1)[ds.Id].Errors == countedBefore,
        "log: a reply the client cut short leaves no error line and no failed count", core.Log.Tail(3, problemsOnly: true).LastOrDefault());

    var lp = new PortablePaths(Path.Combine(root, "log-test"));
    var log = new AppLog(lp);
    var raised = 0;
    log.Changed += () => raised++;
    log.Info("app", "started");
    log.Warn("gateway", "first line\r\n   second line");
    log.Error("gateway", "boom");
    var all = log.Tail(10);
    Check(all.Count == 3 && raised == 3 && all[1].EndsWith("WARN  gateway: first line second line") && AppLog.LevelOf(all[2]) == "ERROR",
        "log: one line per entry, oldest first", string.Join(" | ", all));
    Check(log.Tail(10, problemsOnly: true).Count == 2 && log.Tail(1).Single().EndsWith("boom"), "log: problems filter and newest-lines limit");
    var yesterday = DateTime.Today.AddDays(-1);
    var yesterdayFile = Path.Combine(lp.LogsDir, $"modelhop-{yesterday:yyyyMMdd}.log");
    File.WriteAllText(yesterdayFile, $"{yesterday:yyyy-MM-dd} 23:59:59 WARN  app: yesterday{Environment.NewLine}");
    Check(log.Tail(10).First().EndsWith("yesterday") && log.Tail(3).All(l => !l.EndsWith("yesterday")),
        "log: earlier days come first, and only when there is room");
    var old = Path.Combine(lp.LogsDir, "gateway-20200101.log");
    File.WriteAllText(old, "old");
    File.SetLastWriteTime(old, DateTime.Now.AddHours(-25));
    File.SetLastWriteTime(yesterdayFile, DateTime.Now.AddHours(-23));
    log.Prune();
    Check(!File.Exists(old) && File.Exists(yesterdayFile) && File.Exists(log.TodayFile), "log: a file whose last line is older than a day is deleted");
    var expired = DateTime.Now.AddHours(-25);
    File.AppendAllText(Path.Combine(lp.LogsDir, $"modelhop-{expired:yyyyMMdd}.log"), $"{expired:yyyy-MM-dd HH:mm:ss} ERROR app: expired{Environment.NewLine}");
    Check(log.Tail(10).Any(l => l.EndsWith("expired")) && log.Tail(10, since: DateTime.Now - AppLog.KeepFor) is var day &&
          !day.Any(l => l.EndsWith("expired")) && day.Any(l => l.EndsWith("yesterday")), "log: only the last day is shown when logs are not kept");
    var body = Path.Combine(lp.LogsDir, "bodies", "20200101-000000-00001-request.json");
    Directory.CreateDirectory(Path.GetDirectoryName(body)!);
    File.WriteAllText(body, "{}");
    File.WriteAllText(Path.Combine(lp.StateDir, "usage.json"), "{}");
    log.Clear();
    Check(!Directory.EnumerateFiles(lp.LogsDir, "*", SearchOption.AllDirectories).Any() && File.Exists(Path.Combine(lp.StateDir, "usage.json")) &&
          log.Tail(10).Count == 0, "log: Clear deletes every log file and leaves the usage totals");
    log.Info("app", "after clearing");
    Check(log.Tail(10).Single().EndsWith("after clearing"), "log: writing goes on after Clear");
}

// ---------------- the portable Claude Desktop copy follows the installed one ----------------
{
    var up = new PortablePaths(Path.Combine(root, "update-test"));
    Directory.CreateDirectory(up.AppDir);
    File.WriteAllText(Path.Combine(up.AppDir, "old.txt"), "old copy");
    var source = Path.Combine(root, "installed-claude");
    Directory.CreateDirectory(Path.Combine(source, "app", "resources"));
    File.WriteAllText(Path.Combine(source, "app", "Claude.exe"), "not a real exe");
    File.WriteAllText(Path.Combine(source, "app", "resources", "app.asar"), "new files");
    var steps = new List<string>();
    await ClaudeInstallation.ImportAsync(new InstalledClaude("Claude_9.9.9.0_x64__test", new Version(9, 9, 9, 0), source), up, new Progress<string>(steps.Add));
    Check(File.Exists(Path.Combine(up.AppDir, "resources", "app.asar")) && !File.Exists(Path.Combine(up.AppDir, "old.txt")) &&
          File.ReadAllText(Path.Combine(up.Root, "app.prev", "old.txt")) == "old copy" && ClaudeInstallation.CanRollback(up),
        "desktop update: new files are in place and the old copy is kept for rollback");
    Check(ClaudeInstallation.StopPortableApp(up, 1000) && !ClaudeInstallation.IsPortableAppRunning(up), "desktop update: nothing to close when the copy is not running");
    Check(ClaudeInstallation.IsNewer(new Version(20, 3155, 2), new Version(6, 28899, 6)) && !ClaudeInstallation.IsNewer(new Version(6, 1), new Version(6, 1)) &&
          ClaudeInstallation.IsNewer(new Version(1, 0), null), "desktop update: newer means a higher version, or no copy yet");
}

// ---------------- environment facts (informational) ----------------
var installed = ClaudeInstallation.FindInstalled();
Console.WriteLine($"INFO  installed MSIX: {(installed is null ? "none" : installed.Version + " at " + installed.RootFolder)}");
var dist = new PortablePaths(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "dist", "ModelHopPortable"));
Console.WriteLine($"INFO  portable copy version: {ClaudeInstallation.PortableVersion(dist)?.ToString() ?? "none"}");
Console.WriteLine($"INFO  newest engine in portable profiles: {ClaudeInstallation.FindNewestEngine(new[] { Path.Combine(dist.DataDir, "desktop") }) ?? "none yet"}");

await core.DisposeAsync();
await mock.StopAsync();
try { Directory.Delete(root, recursive: true); } catch { }
Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILED");
return failures;
