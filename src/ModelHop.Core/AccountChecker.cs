using System.Globalization;
using System.Net;
using System.Text.Json;

namespace ModelHop.Core;

public enum AccountState { Unknown, Ok, InvalidKey, NoCredit, RateLimited, Error, Unreachable }

/// <param name="Source">"check" (button or timer) or "traffic" (seen on a real gateway request).</param>
public sealed record AccountStatus(AccountState State, string Summary, string? Balance, DateTime CheckedAt, string Source)
{
    public bool IsProblem => State is AccountState.InvalidKey or AccountState.NoCredit or AccountState.RateLimited
        or AccountState.Error or AccountState.Unreachable;

    public string ShortLabel => State switch
    {
        AccountState.Ok => "OK",
        AccountState.InvalidKey => "key rejected",
        AccountState.NoCredit => "out of credit",
        AccountState.RateLimited => "rate limited",
        AccountState.Unreachable => "unreachable",
        AccountState.Error => "error",
        _ => "not checked",
    };
}

/// <summary>Key test + balance lookup for providers that expose one (DeepSeek, OpenRouter, Moonshot Kimi).</summary>
public static class AccountChecker
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
    }) { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly string[] CreditWords =
    {
        "insufficient", "balance", "credit", "quota", "billing", "payment", "arrears", "top up", "recharge",
        "余额", "欠费", "额度",
    };

    public static AccountState Classify(int status, string? text)
    {
        if (status is >= 200 and < 300) return AccountState.Ok;
        var t = (text ?? "").ToLowerInvariant();
        if (status == 402 || (status >= 400 && CreditWords.Any(w => t.Contains(w)))) return AccountState.NoCredit;
        if (status is 401 or 403) return AccountState.InvalidKey;
        if (status == 429) return AccountState.RateLimited;
        if (status is 0 or 502 or 503 or 504) return AccountState.Unreachable;
        return AccountState.Error;
    }

    public static string Describe(AccountState state) => state switch
    {
        AccountState.Ok => "Key works",
        AccountState.InvalidKey => "Key rejected (invalid, revoked or no access)",
        AccountState.NoCredit => "Out of credit or quota - top up at the provider",
        AccountState.RateLimited => "Rate limited right now",
        AccountState.Unreachable => "Provider unreachable",
        AccountState.Error => "Request failed",
        _ => "Not checked yet",
    };

    /// <param name="sendTestRequest">Also send a tiny Messages request (costs a few tokens).</param>
    public static async Task<AccountStatus> CheckAsync(ProviderConfig p, string key, bool sendTestRequest, CancellationToken ct = default)
    {
        string? balance = null;
        bool? empty = null;
        try { (balance, empty) = await TryBalanceAsync(p, key, ct); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            balance = "Balance check failed: " + ex.GetBaseException().Message;
        }

        if (!sendTestRequest)
        {
            var s = empty == true ? AccountState.NoCredit : AccountState.Unknown;
            return new AccountStatus(s, empty == true ? Describe(s) : "Balance refreshed", balance, DateTime.Now, "check");
        }

        var test = await ProviderClient.TestAsync(p, key, ct);
        var state = Classify(test.Status, test.Message);
        if (state == AccountState.Ok && empty == true) state = AccountState.NoCredit;
        var summary = state == AccountState.Ok ? $"Key works ({test.Milliseconds} ms)" : $"{Describe(state)}: {test.Message}";
        return new AccountStatus(state, summary, balance, DateTime.Now, "check");
    }

    /// <returns>(display text, true when the balance is zero or the account is not usable). (null, null) = no balance API.</returns>
    public static async Task<(string? Text, bool? Empty)> TryBalanceAsync(ProviderConfig p, string key, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri)) return (null, null);
        var host = uri.Host.ToLowerInvariant();

        if (host == "api.deepseek.com")
        {
            using var doc = await GetJsonAsync("https://api.deepseek.com/user/balance", key, ct);
            var root = doc.RootElement;
            var available = root.TryGetProperty("is_available", out var a) && a.ValueKind == JsonValueKind.True;
            var parts = new List<string>();
            decimal total = 0;
            if (root.TryGetProperty("balance_infos", out var infos) && infos.ValueKind == JsonValueKind.Array)
            {
                foreach (var info in infos.EnumerateArray())
                {
                    var amount = ReadDecimal(info, "total_balance");
                    var currency = info.TryGetProperty("currency", out var c) ? c.GetString() : "";
                    parts.Add($"{amount.ToString("0.##", CultureInfo.InvariantCulture)} {currency}");
                    total += amount;
                }
            }
            return ($"Balance: {(parts.Count == 0 ? "?" : string.Join(" + ", parts))}", !available || total <= 0);
        }

        if (host == "openrouter.ai")
        {
            using var doc = await GetJsonAsync("https://openrouter.ai/api/v1/credits", key, ct);
            var data = doc.RootElement.GetProperty("data");
            var credits = ReadDecimal(data, "total_credits");
            var usage = ReadDecimal(data, "total_usage");
            var left = credits - usage;
            return ($"Credits left: ${left.ToString("0.00", CultureInfo.InvariantCulture)} of ${credits.ToString("0.00", CultureInfo.InvariantCulture)}", left <= 0);
        }

        if (host is "api.moonshot.ai" or "api.moonshot.cn")
        {
            using var doc = await GetJsonAsync($"https://{host}/v1/users/me/balance", key, ct);
            var data = doc.RootElement.GetProperty("data");
            var available = ReadDecimal(data, "available_balance");
            return ($"Balance: {available.ToString("0.00", CultureInfo.InvariantCulture)}", available <= 0);
        }

        return (null, null);
    }

    public static bool HasBalanceApi(ProviderConfig p) =>
        Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var u) &&
        u.Host.ToLowerInvariant() is "api.deepseek.com" or "openrouter.ai" or "api.moonshot.ai" or "api.moonshot.cn";

    private static decimal ReadDecimal(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDecimal(),
            JsonValueKind.String when decimal.TryParse(v.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) => d,
            _ => 0,
        };
    }

    private static async Task<JsonDocument> GetJsonAsync(string url, string key, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");
        return JsonDocument.Parse(text);
    }
}
