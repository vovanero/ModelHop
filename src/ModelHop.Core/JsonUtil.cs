using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ModelHop.Core;

public static class JsonUtil
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    private static readonly JsonSerializerOptions NodeWriteOptions = new() { WriteIndented = true };

    public static T? ReadFile<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        var text = File.ReadAllText(path, Encoding.UTF8);
        return string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<T>(text, Options);
    }

    public static void WriteFile<T>(string path, T value) =>
        WriteTextAtomic(path, JsonSerializer.Serialize(value, Options));

    /// <summary>Reads a JSON object, or returns an empty one when the file is missing or not an object.</summary>
    public static JsonObject ReadObjectOrEmpty(string path)
    {
        try
        {
            if (!File.Exists(path)) return new JsonObject();
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    public static void WriteNode(string path, JsonNode node) =>
        WriteTextAtomic(path, node.ToJsonString(NodeWriteOptions));

    /// <summary>Write to a temp file next to the target, then move it over the target.</summary>
    public static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Copy a file into the backup folder with a timestamp before we change it.</summary>
    public static string? Backup(string path, string backupDir)
    {
        if (!File.Exists(path)) return null;
        Directory.CreateDirectory(backupDir);
        var name = $"{DateTime.Now:yyyyMMdd-HHmmss}-{SanitizeFileName(path)}";
        var target = Path.Combine(backupDir, name);
        File.Copy(path, target, overwrite: true);
        return target;
    }

    private static string SanitizeFileName(string path)
    {
        var s = path.Replace(':', '_').Replace('\\', '_').Replace('/', '_');
        return s.Length > 120 ? s[^120..] : s;
    }
}
