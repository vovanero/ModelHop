namespace ModelHop.Core;

/// <summary>A ready-made provider template. Model ids are starting points; "Fetch models" lists the live ones.</summary>
public sealed record ProviderPreset(
    string Id,
    string Name,
    string BaseUrl,
    AuthScheme Auth,
    string Opus,
    string Sonnet,
    string Haiku,
    bool IsAnthropic,
    string KeyPage,
    string Notes)
{
    public ProviderConfig CreateProvider(string id)
    {
        return new ProviderConfig
        {
            Id = id,
            Name = Name,
            PresetId = Id,
            BaseUrl = BaseUrl,
            Auth = Auth,
            Models = new ModelMap { Opus = Opus, Sonnet = Sonnet, Haiku = Haiku },
            Sanitize = IsAnthropic ? SanitizeOptions.None() : new SanitizeOptions(),
            Notes = Notes,
        };
    }

    public override string ToString() => Name;
}

public static class Presets
{
    public static readonly IReadOnlyList<ProviderPreset> All = new List<ProviderPreset>
    {
        new("anthropic", "Anthropic API (official)", "https://api.anthropic.com", AuthScheme.XApiKey,
            "", "", "", true, "https://console.anthropic.com",
            "Claude models pass through unchanged; request sanitizing is off."),

        new("zai", "Z.ai GLM", "https://api.z.ai/api/anthropic", AuthScheme.Bearer,
            "glm-4.6", "glm-4.6", "glm-4.5-air", false, "https://z.ai",
            "Anthropic-compatible endpoint. Check model names in the provider console."),

        new("deepseek", "DeepSeek", "https://api.deepseek.com/anthropic", AuthScheme.Bearer,
            "deepseek-v4-pro", "deepseek-flash", "deepseek-flash", false, "https://platform.deepseek.com",
            "Anthropic-compatible endpoint."),

        new("moonshot", "Moonshot Kimi", "https://api.moonshot.ai/anthropic", AuthScheme.Bearer,
            "kimi-k2-0905-preview", "kimi-k2-0905-preview", "kimi-k2-turbo-preview", false, "https://platform.moonshot.ai",
            "For China-region keys use https://api.moonshot.cn/anthropic."),

        new("minimax", "MiniMax", "https://api.minimax.io/anthropic", AuthScheme.Bearer,
            "MiniMax-M2", "MiniMax-M2", "MiniMax-M2", false, "https://www.minimax.io",
            "Anthropic-compatible endpoint."),

        new("qwen", "Alibaba Qwen (DashScope)", "https://dashscope-intl.aliyuncs.com/apps/anthropic", AuthScheme.Bearer,
            "qwen3-coder-plus", "qwen3-coder-plus", "qwen3-coder-flash", false, "https://dashscope.console.aliyun.com",
            "Check the endpoint and model names in the DashScope docs."),

        new("openrouter", "OpenRouter", "https://openrouter.ai/api", AuthScheme.Bearer,
            "openai/gpt-5", "google/gemini-2.5-pro", "google/gemini-2.5-flash", false, "https://openrouter.ai/keys",
            "GPT, Gemini and other models through the Anthropic format. Model names are examples."),

        new("orcarouter", "OrcaRouter", "https://api.orcarouter.ai", AuthScheme.Both,
            "anthropic/claude-opus-5.5", "anthropic/claude-sonnet-5.5", "anthropic/claude-haiku-4.5", false, "https://orcarouter.ai",
            "Many models behind one key. Only the models OrcaRouter offers in the Anthropic format work here; Fetch models lists them."),

        new("ollama", "Ollama (local)", "http://localhost:11434", AuthScheme.Bearer,
            "qwen3-coder", "qwen3-coder", "qwen3-coder", false, "",
            "Needs an Ollama version with Anthropic API support. Any value works as the key."),

        new("custom", "Custom (Anthropic-compatible)", "", AuthScheme.Bearer,
            "", "", "", false, "",
            "Any endpoint or gateway that speaks the Anthropic Messages API."),
    };

    public static ProviderPreset? Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}
