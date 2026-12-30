using System.Text.RegularExpressions;

namespace ModelHop.Core.Gateway;

/// <summary>
/// Picks sensible models for the Opus / Sonnet / Haiku slots from a provider's live model list:
/// largest or "pro" model for Opus, a balanced one for Sonnet, a small/fast one for Haiku.
/// It is a heuristic; the UI shows the picks so they can be changed before saving.
/// </summary>
public static class ModelSuggester
{
    private static readonly string[] Small = { "haiku", "flash", "mini", "small", "lite", "air", "nano", "fast", "turbo", "tiny", "instant" };
    private static readonly string[] Large = { "opus", "pro", "max", "ultra", "large", "plus", "reasoner", "thinking" };
    private static readonly string[] Unstable = { "preview", "exp", "beta", "alpha", "test", "dev" };

    public sealed record Suggestion(string Opus, string Sonnet, string Haiku);

    public static Suggestion? Suggest(IReadOnlyList<string> ids, ProviderConfig current)
    {
        var candidates = ids.Select(i => i.Trim()).Where(i => i.Length > 0 && !IsNonChat(i)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (candidates.Count == 0) return null;

        // Stay in the vendor family already chosen (e.g. "openai/" on OpenRouter) when that family has models.
        var family = Family(current.Models.Opus) ?? Family(current.Models.Sonnet);
        var pool = family is null ? candidates : candidates.Where(c => Family(c) == family).ToList();
        if (pool.Count == 0) pool = candidates;

        var isRouter = current.BaseUrl.Contains("router", StringComparison.OrdinalIgnoreCase); // OpenRouter, OrcaRouter
        string Pick(ModelTier tier, params string[] exclude) =>
            pool.Where(c => !exclude.Contains(c, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(c => Score(c, tier, isRouter))
                .ThenBy(c => c.Length)
                .FirstOrDefault() ?? pool[0];

        var opus = Pick(ModelTier.Opus);
        var haiku = Pick(ModelTier.Haiku, opus);
        var sonnet = Pick(ModelTier.Sonnet, opus, haiku);
        // Small lists: reuse rather than fall back to an odd model.
        if (Score(sonnet, ModelTier.Sonnet, isRouter) < Score(opus, ModelTier.Sonnet, isRouter) - 3) sonnet = opus;
        return new Suggestion(opus, sonnet, haiku);
    }

    private static bool IsNonChat(string id)
    {
        var s = id.ToLowerInvariant();
        return s.Contains("embed") || s.Contains("whisper") || s.Contains("tts") || s.Contains("image") ||
               s.Contains("dall-e") || s.Contains("moderation") || s.Contains("rerank") || s.Contains("audio") || s.Contains("vision-only");
    }

    private static string? Family(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var clean = id.Replace("[1m]", "", StringComparison.OrdinalIgnoreCase);
        var slash = clean.LastIndexOf('/');
        return slash > 0 ? clean[..slash].ToLowerInvariant() : null;
    }

    private static double Score(string id, ModelTier tier, bool preferClaude)
    {
        var s = id.ToLowerInvariant();
        var name = s.Contains('/') ? s[(s.LastIndexOf('/') + 1)..] : s;
        var small = Small.Any(w => name.Contains(w));
        var large = Large.Any(w => name.Contains(w));
        double score = tier switch
        {
            ModelTier.Haiku => (small ? 6 : 0) - (large ? 5 : 0),
            ModelTier.Opus => (large ? 6 : 0) - (small ? 6 : 0),
            _ => (name.Contains("sonnet") ? 6 : 0) + (!small && !large ? 3 : 0) - (small ? 2 : 0),
        };
        if (s.Contains(":free")) score -= 4;
        if (Unstable.Any(w => name.Contains(w))) score -= 1.5;
        if (s.Contains("[1m]")) score -= 0.5;
        if (preferClaude && name.Contains("claude"))
            score += name.Contains(tier.ToString().ToLowerInvariant()) ? 4 : -2;

        // Newer versions win: "gpt-6.2" > "gpt-5", "glm-4.6" > "glm-4.5".
        var m = Regex.Match(name, @"(\d+)(?:[.\-](\d+))?");
        if (m.Success)
        {
            score += Math.Min(int.Parse(m.Groups[1].Value), 50) * 0.4;
            if (m.Groups[2].Success) score += Math.Min(int.Parse(m.Groups[2].Value), 99) * 0.04;
        }
        return score;
    }
}
