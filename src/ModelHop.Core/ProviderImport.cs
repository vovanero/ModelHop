using System.Text.RegularExpressions;
using ModelHop.Core.Gateway;

namespace ModelHop.Core;

/// <summary>A provider found in imported text, ready to be added.</summary>
public sealed class ImportedProvider
{
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string PresetId { get; set; } = "custom";
    public string? ApiKey { get; set; }
    public string Opus { get; set; } = "";
    public string Sonnet { get; set; } = "";
    public string Haiku { get; set; } = "";
    public string Default { get; set; } = "";
    /// <summary>Limits from Claude Code's own variables; 0 when the text does not name them.</summary>
    public int ContextWindow { get; set; }
    public int MaxOutputTokens { get; set; }
    public int AutoCompactWindow { get; set; }

    /// <summary>False when the text named no model; the provider's template models are used then.</summary>
    public bool HasModels => Opus.Length + Sonnet.Length + Haiku.Length + Default.Length > 0;

    /// <summary>The key with its middle hidden, for showing on screen.</summary>
    public string MaskedKey => ApiKey is not { Length: > 0 } key ? "" : key.Length < 12 ? "…" : $"{key[..4]}…{key[^4..]}";
}

/// <summary>
/// Finds providers in free-form text: notes with labelled lines, environment variables, curl examples, JSON, tables,
/// or one provider per line. A value is recognised by its label when it has one (url, key, model ...) and by its shape
/// otherwise (an address, a long secret-looking token, a model id). Such notes hold little besides an address, a key
/// and a model, so a plain word beside an address is read as one of the last two. Everything happens locally.
/// </summary>
public static class ProviderImport
{
    private static readonly Regex JsonPair = new("\"([A-Za-z_][\\w .\\-]*)\"\\s*:\\s*\"([^\"]*)\"", RegexOptions.Compiled);
    private static readonly Regex JsonList = new("\"([A-Za-z_][\\w .\\-]*)\"\\s*:\\s*\\[([^\\]]*)\\]", RegexOptions.Compiled);
    private static readonly Regex JsonOpener = new("^\"([^\"]+)\"\\s*:\\s*[\\[{]$", RegexOptions.Compiled);
    private static readonly Regex Labelled = new(@"^([A-Za-z][\w .\-]{0,40}?)\s*[:=\t]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex Pair = new(@"^([A-Za-z_][\w\-]{1,30})([=:])(.+)$", RegexOptions.Compiled);
    private static readonly Regex Separator = new(@"^[-=*_~#]{3,}$", RegexOptions.Compiled);
    private static readonly Regex LinePrefix = new(
        @"^(?:export\s+|setx?\s+|\$env:|-H\s+|--header\s+|-d\s+|--data(?:-raw)?\s+|[-*]\s+|\d{1,3}[.)]\s+|#+\s*|//\s*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CurlFlag = new(@"\s+(?=(?:-H|--header|-d|--data(?:-raw)?)\s)", RegexOptions.Compiled);
    private static readonly Regex HeaderCell = new(@"^[A-Za-z][A-Za-z _\-]{0,29}$", RegexOptions.Compiled);
    private static readonly Regex KeyPrefix = new(@"^(sk-|sk_|pk-|rk-|gsk_|xai-|key-|AIza|eyJ)", RegexOptions.Compiled);
    private static readonly Regex KeyValue = new(@"^[\w\-.:+/=~]{16,}$", RegexOptions.Compiled);
    private static readonly Regex KeyChars = new(@"^[\w\-.:+/=~]+$", RegexOptions.Compiled);
    private static readonly Regex ModelId = new(@"^[A-Za-z0-9][\w.\-:/\[\]@]{3,79}$", RegexOptions.Compiled);
    private static readonly Regex Word = new(@"^[A-Za-z0-9][\w.\-:]{1,79}$", RegexOptions.Compiled);
    private static readonly Regex HostOnly = new(@"^[\w\-]+(\.[\w\-]+)+(:\d+)?(/\S*)?$", RegexOptions.Compiled);

    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "curl", "bearer", "authorization", "post", "get", "put", "export", "set",
    };

    /// <summary>Labels that are understood without a colon ("URL https://host") and after one inside a row ("key:abc").</summary>
    private static readonly HashSet<string> BareLabels = new()
    {
        "url", "baseurl", "endpoint", "key", "apikey", "xapikey", "token", "model", "models", "modelname",
    };

    private static readonly HashSet<string> NotAKey = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "null", "nil", "empty", "na", "n/a", "no", "-", "todo", "tbd", "changeme", "xxx", "here", "key", "token",
    };

    private static readonly string[] Families =
    {
        "claude", "gpt", "glm", "gemini", "deepseek", "qwen", "kimi", "minimax", "llama", "mistral", "grok",
    };

    private static readonly string[] Tunnels =
    {
        "trycloudflare.com", "ngrok.io", "ngrok.app", "ngrok-free.app", "ngrok.dev", "loca.lt", "devtunnels.ms",
    };

    /// <summary>Words in a host name, a provider name or a variable name that identify a template.</summary>
    private static readonly (string Word, string Preset)[] Keywords =
    {
        ("openrouter", "openrouter"), ("orcarouter", "orcarouter"), ("deepseek", "deepseek"), ("moonshot", "moonshot"),
        ("kimi", "moonshot"), ("minimax", "minimax"), ("dashscope", "qwen"), ("qwen", "qwen"), ("z.ai", "zai"), ("zai", "zai"),
        ("bigmodel", "zai"), ("zhipu", "zai"), ("glm", "zai"), ("ollama", "ollama"), ("anthropic", "anthropic"),
    };

    public static List<ImportedProvider> Parse(string text)
    {
        var reader = new Reader();
        foreach (var line in text.Replace("\r", "").Split('\n')) reader.Line(line);
        reader.Flush();

        var items = reader.Blocks.Select(Resolve).OfType<ImportedProvider>()
            .GroupBy(i => (i.BaseUrl.ToLowerInvariant(), i.ApiKey)).Select(g => g.First()) // the same entry written twice
            .ToList();
        // A stray link to a provider that is also listed with its key is not a second provider.
        items.RemoveAll(i => i.ApiKey is null && items.Any(o => o.ApiKey is not null &&
                                                                string.Equals(o.BaseUrl, i.BaseUrl, StringComparison.OrdinalIgnoreCase)));
        // Providers need different names: two accounts at one address would replace each other, and two hosts named
        // alike cannot be told apart in a menu.
        foreach (var group in items.GroupBy(i => i.Name.ToLowerInvariant()))
        {
            var n = 1;
            foreach (var item in group.Skip(1)) item.Name = $"{item.Name} {++n}";
        }
        return items;
    }

    // ----- reading: lines into blocks, one block per provider -----

    private sealed class Block
    {
        public string? Name, Label, Number, Url, Key, Opus, Sonnet, Haiku, Default;
        public bool NameMayBeModel; // the name is one word from a heading, not from a "name:" label
        public string Hint = "";
        public readonly List<string> Models = new(), Loose = new(); // named by a label / recognised by their shape
        public readonly Dictionary<string, int> Limits = new();

        public bool HasModel => Models.Count + Loose.Count > 0 || (Opus ?? Sonnet ?? Haiku ?? Default) is not null;
        public bool IsEmpty => Name is null && Url is null && Key is null && !HasModel;
    }

    private sealed class Reader
    {
        public readonly List<Block> Blocks = new();
        private Block _cur = new();
        private (char Delimiter, string[] Labels)? _table;

        public void Flush()
        {
            if (!_cur.IsEmpty) Blocks.Add(_cur);
            _cur = new Block();
        }

        public void Line(string raw)
        {
            var line = raw.Trim().TrimEnd('\\', ',', ';', ':').Trim();
            if (line.Length == 0 || Separator.IsMatch(line)) { Flush(); _table = null; return; }
            if (TableRow(raw.Trim())) return;

            // A curl command written on one line reads like the same command spread over several.
            var parts = CurlFlag.Split(line);
            if (parts.Length > 1 && line.Contains("curl", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var part in parts) Line(part);
                return;
            }

            // In a JSON list every object is one provider, whatever order its fields come in.
            if (line.StartsWith('{') && (_cur.Url is not null || _cur.Key is not null)) Flush();

            // JSON pairs are read before any quotes are stripped; a curl -d '{...}' body is found the same way.
            var pairs = JsonList.Matches(line).Select(m => (m.Index, Label: m.Groups[1].Value, Value: m.Groups[2].Value.Replace('"', ' ')))
                .Concat(JsonPair.Matches(line).Select(m => (m.Index, Label: m.Groups[1].Value, Value: m.Groups[2].Value)))
                .OrderBy(p => p.Index).ToList();
            foreach (var pair in pairs) Field(pair.Label, pair.Value);
            if (pairs.Count > 0) return;
            if (JsonOpener.Match(line) is { Success: true } opener)
            {
                if (opener.Groups[1].Value == "env") return; // Claude Code's settings file: a group of variables, not a provider
                line = opener.Groups[1].Value;
            }

            line = Unquote(LinePrefix.Replace(line, "").Trim());
            var words = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return;

            // "URL https://host", "API KEY sk-...", "setx OPENAI_API_KEY sk-...": a label without a colon, then its one value.
            if (words.Length is 2 or 3 && IsBareLabel(string.Concat(words[..^1]), words[^1]))
            {
                Field(string.Concat(words[..^1]), words[^1]);
                return;
            }

            // "key=abc https://host model=m" is a row of its own, not one labelled value.
            var row = words.Length > 1 && InlinePair(words[0]) is not null;
            var labelled = Labelled.Match(line);
            if (!row && labelled.Success && !labelled.Groups[2].Value.StartsWith("//", StringComparison.Ordinal))
            {
                var (label, value) = (labelled.Groups[1].Value, labelled.Groups[2].Value);
                if (Field(label, value)) return;
                // "DeepSeek: sk-..." and "Qwen4: https://host - sk-... - qwen4" have a name where a label would be: it
                // helps to find the template, and it names a row that holds more than one value.
                if (!Tokens(value).Any(t => IsUrl(t) || IsKey(t))) return;
                if (Row(value, title: false) > 1 || IsModel(label)) _cur.Label = label;
                _cur.Hint += " " + label;
                return;
            }
            Row(line, title: true);
        }

        /// <summary>A header line names the columns of the rows under it: "name,url,key,model", also with ; | or tabs.</summary>
        private bool TableRow(string line)
        {
            foreach (var delimiter in new[] { '\t', '|', ';', ',' })
            {
                var cells = line.Trim('|').Split(delimiter).Select(c => c.Trim()).ToArray();
                if (cells.Length < 2) continue;
                if (cells.All(c => HeaderCell.IsMatch(c)) && cells.Select(c => Kind(Normalise(c))).Where(k => k is not null).Distinct().Count() > 1)
                {
                    _table = (delimiter, cells);
                    return true;
                }
                if (_table is not { } table || table.Delimiter != delimiter || table.Labels.Length != cells.Length) continue;
                if (cells.All(c => c.Trim('-', ':').Length == 0)) return true; // the rule under a Markdown header
                Flush();
                for (var i = 0; i < cells.Length; i++) Field(table.Labels[i], cells[i]);
                Flush();
                return true;
            }
            _table = null;
            return false;
        }

        /// <summary>A labelled value. False when the label means nothing here.</summary>
        private bool Field(string label, string rawValue)
        {
            var key = Normalise(label);
            var kind = Kind(key);
            if (kind is null) return false;
            var value = Unquote(rawValue.Trim().TrimEnd(',', ';').Trim());
            if (value.Length == 0) return true;
            var hint = key.StartsWith("anthropic", StringComparison.Ordinal) ? "" : key; // Claude Code's variable names fit any provider
            // "url: https://host key: abc model: m": what follows the first value has labels of its own.
            var items = Items(Tokens(value).ToList()).ToList();
            var tokens = items.TakeWhile(i => i.Label is null).Select(i => i.Value).ToList();
            var first = tokens.FirstOrDefault() ?? "";
            switch (kind)
            {
                case "opus": _cur.Opus ??= first; break;
                case "sonnet": _cur.Sonnet ??= first; break;
                case "haiku": _cur.Haiku ??= first; break;
                case "default": _cur.Default ??= first; break;
                case "limit": if (int.TryParse(first, out var limit) && limit > 0) _cur.Limits[key] = limit; break;
                case "models":
                    // A plain list keeps every id; in a remark ("glm-5.3 (1M context)") only model-like words count.
                    var list = value.Split(',', ';', '|').All(part => Tokens(part).Count() < 2);
                    _cur.Models.AddRange(tokens.Count == 1 ? tokens : tokens.Where(t => list ? ModelId.IsMatch(t) : IsModel(t)));
                    break;
                case "url":
                    var address = tokens.FirstOrDefault(IsUrl) ?? (HostOnly.IsMatch(first) ? "https://" + first : null);
                    if (address is not null) Url(address, hint);
                    break;
                case "key":
                    // The label makes even a short value the key. "Bearer sk-..." keeps the key; a placeholder such as
                    // $API_KEY or sk-xxxxxxxx is not one.
                    var plain = tokens.Where(t => !Noise.Contains(t)).ToList();
                    var secret = plain.Count == 1
                        ? plain.FirstOrDefault(t => !IsPlaceholder(t))
                        : plain.FirstOrDefault(t => KeyValue.IsMatch(t) && t.Distinct().Count() >= 6);
                    if (secret is not null) Key(secret, hint);
                    break;
                case "name":
                    var name = items.Count == tokens.Count ? value : string.Join(' ', tokens);
                    if (name.Length is 0 or > 60) break;
                    if (_cur.Name is not null) Flush();
                    _cur.Name = name;
                    break;
            }
            foreach (var (other, its) in items.Skip(tokens.Count))
                if (other is not null) Field(other, its);
            return true;
        }

        /// <summary>
        /// Text without a label of its own: an address, a key and a model id are recognised by their shape, "key=abc" by
        /// its label, and the words before them are the heading. Returns how many values were found.
        /// </summary>
        private int Row(string text, bool title)
        {
            var items = Items(Tokens(text).ToList())
                .Select(i => i.Label is null ? (i.Label, Value: i.Value.TrimEnd(':')) : i)
                .Where(i => i.Label is not null || (i.Value.Length > 0 && !Noise.Contains(i.Value) && i.Value[0] != '-'))
                .ToList();
            var kinds = items.Select(i => i.Label is not null ? Kind(Normalise(i.Label))
                : IsUrl(i.Value) ? "url" : IsKey(i.Value) ? "key" : IsModel(i.Value) ? "models" : null).ToList();
            var (url, key) = (kinds.Contains("url"), kinds.Contains("key"));
            var model = kinds.Any(k => k is not (null or "url" or "key" or "name" or "limit"));
            // One provider per line: a row with its own address and key or model does not continue the provider above it.
            if (url && (key || model) && (_cur.Url is not null || _cur.Key is not null)) Flush();

            var heading = new List<string>(); // the words before the first value are the name; later ones are remarks
            var remarks = new List<string>();
            for (var i = 0; i < items.Count; i++)
            {
                var (label, value) = items[i];
                if (kinds[i] is null)
                {
                    if (value.Any(char.IsLetter)) (title ? heading : remarks).Add(value);
                    // A number alone on its line can only be the key.
                    else if (items.Count == 1 && value.Length > 2 && value.All(char.IsDigit)) _cur.Number = value;
                    continue;
                }
                CloseHeading();
                if (label is not null) Field(label, value);
                else if (kinds[i] == "url") Url(value, "");
                else if (kinds[i] == "key") Key(value, "");
                else _cur.Loose.Add(value);
            }
            CloseHeading();
            // "https://host sk-... llama": beside an address and a key, the one word left over is the model.
            if (url && key && !model && remarks.Count == 1) _cur.Loose.Add(remarks[0]);
            return kinds.Count(k => k is not null);

            void CloseHeading()
            {
                // Alone on its line or beside a key, one word can also be the model.
                if (title && heading.Count is > 0 and <= 5) Title(string.Join(' ', heading), heading.Count == items.Count || key);
                title = false;
            }
        }

        /// <summary>A heading names the provider that starts here; one word may instead complete the provider above it.</summary>
        private void Title(string value, bool mayBeModel)
        {
            var word = !value.Contains(' ') && PresetForWords(value) is null;
            var started = _cur.Url is not null || _cur.Key is not null;
            // "My server", then "groundgui": the second heading is the first one's model.
            if (word && _cur.Name is not null && !started && !_cur.HasModel) { _cur.Loose.Add(value); return; }
            // A word under an address or key that has no model yet belongs to that provider; anything else starts the next.
            if (_cur.Name is not null || (started && (!word || _cur.HasModel))) Flush();
            _cur.Name = value;
            _cur.NameMayBeModel = word && mayBeModel;
        }

        // A second address or key means the next provider has started, even without a blank line between them.
        private void Url(string value, string hint)
        {
            if (_cur.Url is not null)
            {
                var better = ApiScore(value) - ApiScore(_cur.Url);
                // A complete provider: this address starts the next one. Without a key, an address and its model are complete.
                if (_cur.Key is not null || ((_cur.HasModel || _cur.NameMayBeModel) && better >= 0 && !SameHost(value, _cur.Url))) Flush();
                else if (better <= 0) return; // a second link of the same provider, e.g. its website
            }
            _cur.Url = value;
            _cur.Hint += " " + hint;
        }

        private void Key(string value, string hint)
        {
            if (_cur.Key is not null) Flush();
            _cur.Key = value;
            _cur.Hint += " " + hint;
        }
    }

    private static string? Kind(string key)
    {
        if (key.Contains("opus")) return "opus";
        if (key.Contains("sonnet")) return "sonnet";
        if (key.Contains("haiku") || key.Contains("smallfast")) return "haiku";
        if (key is "default" or "defaultmodel" or "mainmodel" or "anthropicmodel") return "default";
        if (key.EndsWith("model") || key.EndsWith("models") || key.EndsWith("modelname") || key.EndsWith("modelid")) return "models";
        if (key.EndsWith("baseurl") || key.EndsWith("apibase") || key.EndsWith("apiurl") ||
            key is "url" or "endpoint" or "host" or "address" or "base" or "server" or "link") return "url";
        if (key.EndsWith("key") || key.EndsWith("token") || key is "secret" or "bearer" or "authorization") return "key";
        if (key is "name" or "provider" or "providername" or "service" or "vendor" or "title") return "name";
        if (key is ContextLimit or OutputLimit or CompactLimit) return "limit";
        return null;
    }

    // CLAUDE_CODE_MAX_CONTEXT_TOKENS and its two companions, the way Normalise writes them
    private const string ContextLimit = "claudecodemaxcontexttokens", OutputLimit = "claudecodemaxoutputtokens", CompactLimit = "claudecodeautocompactwindow";

    private static string Normalise(string label) => new string(label.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static bool IsBareLabel(string label, string value)
    {
        var key = Normalise(label);
        if (!BareLabels.Contains(key) && !(label.Contains('_') && Kind(key) is not null)) return false;
        // "Key points" is not a key: without a colon the value has to look like one.
        return Kind(key) != "key" || IsKey(value) || value.Any(char.IsDigit);
    }

    /// <summary>
    /// "key=abc" or "model:qwen4" inside a line. After a colon only the plain labels count, because "name:tag" is how a
    /// model id is written.
    /// </summary>
    private static (string Label, string Value)? InlinePair(string token)
    {
        var m = Pair.Match(token);
        if (!m.Success || m.Groups[3].Value.StartsWith("//", StringComparison.Ordinal)) return null;
        var key = Normalise(m.Groups[1].Value);
        return (m.Groups[2].Value == "=" ? Kind(key) is not null : BareLabels.Contains(key)) ? (m.Groups[1].Value, m.Groups[3].Value) : null;
    }

    /// <summary>Splits "key=abc" and "key: abc" out of a row; every other token stays a plain value without a label.</summary>
    private static IEnumerable<(string? Label, string Value)> Items(IReadOnlyList<string> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (InlinePair(tokens[i]) is { } pair) yield return pair;
            else if (i + 1 < tokens.Count && tokens[i].EndsWith(':') && BareLabels.Contains(Normalise(tokens[i])))
                yield return (tokens[i], tokens[++i]);
            else yield return (null, tokens[i]);
        }
    }

    private static IEnumerable<string> Tokens(string text) =>
        text.Split(new[] { ' ', '\t', ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => Unquote(t.Trim('(', ')', '[', ']', '<', '>', '{', '}')))
            .Where(t => t.Length > 0);

    private static string Unquote(string s) => s.Trim('"', '\'', '`');

    private static bool IsUrl(string token) =>
        (token.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || token.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) &&
        Uri.TryCreate(token, UriKind.Absolute, out var uri) && uri.Host.Length > 0;

    /// <summary>
    /// A secret by its shape: a known key prefix, or a long token with letters and digits and a long unbroken run. The
    /// run keeps dated model ids such as claude-sonnet-4-5-20250929 out.
    /// </summary>
    private static bool IsKey(string token) =>
        token.Length >= 20 && !token.Contains('/') && KeyValue.IsMatch(token) && token.Distinct().Count() >= 6 &&
        (KeyPrefix.IsMatch(token) || (token.Any(char.IsDigit) && token.Any(char.IsLetter) && LongestRun(token) >= 16));

    /// <summary>What stands where a key belongs but is not one: $API_KEY, sk-xxxxxxxx, your-key-here, none.</summary>
    private static bool IsPlaceholder(string token) =>
        !KeyChars.IsMatch(token) || (token.Length >= 12 && token.Distinct().Count() < 6) || NotAKey.Contains(token) ||
        token.StartsWith("your", StringComparison.OrdinalIgnoreCase) || token.EndsWith("xxx", StringComparison.OrdinalIgnoreCase) ||
        token.Contains("...") || Normalise(token).Contains("apikey");

    /// <summary>api.example.com, open.example.cn, dashscope.example.com: hosts that serve an API, unlike www or a console.</summary>
    private static bool IsApiHost(string host) =>
        host.StartsWith("api.", StringComparison.OrdinalIgnoreCase) || host.StartsWith("open.", StringComparison.OrdinalIgnoreCase) ||
        host.StartsWith("dashscope", StringComparison.OrdinalIgnoreCase);

    /// <summary>An IP address, localhost or a tunnel: a host whose name says nothing about the provider behind it.</summary>
    private static bool IsBareHost(Uri uri) =>
        uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback || Tunnels.Any(t => uri.Host.EndsWith(t, StringComparison.OrdinalIgnoreCase));

    /// <summary>How much an address looks like an API endpoint rather than a website or a console page.</summary>
    private static int ApiScore(string url) =>
        !Uri.TryCreate(url, UriKind.Absolute, out var u) ? -1
        : (IsApiHost(u.Host) ? 2 : 0) +
          (u.AbsolutePath.Contains("/v1") || u.AbsolutePath.Contains("/api") || u.AbsolutePath.Contains("anthropic") ? 1 : 0);

    private static bool SameHost(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y) &&
        string.Equals(x.Authority, y.Authority, StringComparison.OrdinalIgnoreCase);

    private static int LongestRun(string token)
    {
        var (best, run) = (0, 0);
        foreach (var ch in token)
        {
            run = char.IsLetterOrDigit(ch) ? run + 1 : 0;
            best = Math.Max(best, run);
        }
        return best;
    }

    private static bool IsModel(string token) =>
        ModelId.IsMatch(token) && token.Any(char.IsLetter) &&
        (token.Contains('/') || token.Any(char.IsDigit) ||
         (token.Contains('-') && Families.Any(f => token.StartsWith(f, StringComparison.OrdinalIgnoreCase))));

    /// <summary>A model id beyond doubt: a known family, a vendor prefix or a tag.</summary>
    private static bool IsSureModel(string token) =>
        token.Contains('/') || token.Contains(':') || Families.Any(f => token.StartsWith(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>One word that can be a model id: "groundgui" or "qwen4", but not a provider's name such as "deepseek".</summary>
    private static bool IsWord(string? text) =>
        text is not null && Word.IsMatch(text) && (IsModel(text) || PresetForWords(text) is null);

    private static string Capital(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    // ----- resolving: a block into a provider -----

    private static ImportedProvider? Resolve(Block b)
    {
        var given = b.Url is not null && Uri.TryCreate(b.Url, UriKind.Absolute, out var uri) ? uri : null;
        var preset = given is not null ? PresetForHost(given) : PresetForWords($"{b.Name} {b.Label} {b.Hint}");
        if (given is null && preset is null) return null; // a key or a name alone does not say where to connect

        var (name, label, key) = (b.Name, b.Label, b.Key ?? b.Number);
        var slot = b.Opus ?? b.Sonnet ?? b.Haiku ?? b.Default;
        var loose = b.Loose.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Beside an address the notes hold a key and a model, so at an endpoint no template knows a plain word is one
        // of the two. Next to a link that does not look like an endpoint, and without a key, it is just a word.
        var plain = preset is null && (key is not null || IsBareHost(given!) || ApiScore(b.Url!) > 0);
        var word = !plain ? null : b.NameMayBeModel && IsWord(name) ? name : IsWord(label) ? label : null;
        if (plain && key is null && slot is null)
        {
            // A short key has no shape of its own: of two unlabelled words it is the one that looks less like a model id.
            var two = (word is null ? loose : loose.Prepend(word)).ToList();
            var sure = two.Where(IsSureModel).ToList();
            if (two.Count == 2)
                key = sure.Count == 1 ? two.First(t => t != sure[0])
                    : sure.Count == 0 && two.Count(HasDigit) == 1 ? two.First(HasDigit)
                    : null;
            if (key is not null) loose.Remove(key);
            if (key is not null && key == word) (word, name, label) = (null, key == name ? null : name, key == label ? null : label);
        }

        // Models named by a label count alone; a model-like word beside them is the heading, so it can name the provider.
        var listed = (b.Models.Count > 0 ? b.Models : loose).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var heading = b.Models.Count > 0 ? loose.FirstOrDefault() : null;
        if (listed.Count == 0 && slot is null && word is not null)
        {
            // The word is the model and stays the name, written like one.
            listed.Add(word);
            if (word == name) name = Capital(word);
            else label = Capital(word);
        }
        if (preset is null && key is null && slot is null && listed.Count == 0) return null; // an unknown address without a key or a model is just a link in the notes

        string baseUrl;
        if (preset is null || preset.BaseUrl.Length == 0) baseUrl = ProviderClient.NormalizeBaseUrl(b.Url!);
        else
        {
            // A known provider gets its Anthropic-format address, whichever endpoint or web page the notes mention.
            // Another API host of the same provider (a regional one) keeps its host and takes that path.
            var known = new Uri(preset.BaseUrl);
            baseUrl = given is null || !IsApiHost(given.Host) || string.Equals(given.Authority, known.Authority, StringComparison.OrdinalIgnoreCase)
                ? preset.BaseUrl
                : given.AbsolutePath.Contains("anthropic", StringComparison.OrdinalIgnoreCase) ? ProviderClient.NormalizeBaseUrl(b.Url!)
                : $"{given.Scheme}://{given.Authority}{known.AbsolutePath}".TrimEnd('/');
        }

        var (opus, sonnet, haiku) = (b.Opus, b.Sonnet, b.Haiku);
        if (opus is null && sonnet is null && haiku is null && listed.Count > 1)
        {
            var probe = (preset ?? Presets.Find("custom")!).CreateProvider("import");
            probe.BaseUrl = baseUrl;
            if (ModelSuggester.Suggest(listed, probe) is { } pick) (opus, sonnet, haiku) = (pick.Opus, pick.Sonnet, pick.Haiku);
        }
        var first = opus ?? sonnet ?? haiku ?? b.Default ?? listed.FirstOrDefault();

        var item = new ImportedProvider
        {
            // A tunnel or an IP address says nothing about the provider behind it, so its model names it.
            Name = name ?? preset?.Name ?? label ?? heading ?? (first is { Length: > 0 } && IsBareHost(given!) ? Capital(first) : HostTitle(given!)),
            BaseUrl = baseUrl,
            PresetId = preset?.Id ?? "custom",
            ApiKey = key,
            ContextWindow = b.Limits.GetValueOrDefault(ContextLimit),
            MaxOutputTokens = b.Limits.GetValueOrDefault(OutputLimit),
            AutoCompactWindow = b.Limits.GetValueOrDefault(CompactLimit),
        };
        if (first is not null)
        {
            item.Opus = opus ?? first;
            item.Sonnet = sonnet ?? first;
            item.Haiku = haiku ?? first;
            item.Default = b.Default ?? "";
        }
        return item;

        static bool HasDigit(string token) => token.Any(char.IsDigit);
    }

    private static ProviderPreset? PresetForHost(Uri given)
    {
        var exact = Presets.All.FirstOrDefault(p => p.BaseUrl.Length > 0 &&
            string.Equals(new Uri(p.BaseUrl).Authority, given.Authority, StringComparison.OrdinalIgnoreCase));
        // The random words of a tunnel name are not a provider's name.
        return exact ?? (IsBareHost(given) ? null : PresetForWords(given.Host));
    }

    private static ProviderPreset? PresetForWords(string words)
    {
        var text = words.ToLowerInvariant();
        foreach (var (word, preset) in Keywords)
            if (text.Contains(word)) return Presets.Find(preset);
        return null;
    }

    /// <summary>"api.example-ai.com" becomes "Example-ai": a readable name for a provider the templates do not know.</summary>
    private static string HostTitle(Uri uri)
    {
        var parts = uri.Host.Split('.');
        var name = uri.HostNameType == UriHostNameType.Dns && parts.Length >= 2 ? parts[^2] : uri.Host;
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}
