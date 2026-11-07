using System.Globalization;
using System.Text.Json;

namespace TgHouseFinder.Llm;

/// <summary>
/// Lenient parser for model answers: handles ```json fences, text around the JSON,
/// numbers sent as strings, "true"/"да" as strings, etc. Works for any provider.
/// </summary>
public static class JsonExtractor
{
    public static bool TryParse(string? raw, out ClassificationResult result)
    {
        result = null!;
        var json = ExtractJsonObject(raw);
        if (json is null) return false;

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            var match = GetBool(root, "match");
            if (match is null) return false;

            var score = GetInt(root, "score") ?? (match.Value ? 100 : 0);
            result = new ClassificationResult(
                Match: match.Value,
                Score: Math.Clamp(score, 0, 100),
                Reason: GetString(root, "reason") ?? "",
                Price: GetInt(root, "price"),
                Rooms: GetInt(root, "rooms"),
                District: GetString(root, "district"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Returns the first balanced {...} block in the text, ignoring braces inside strings.</summary>
    public static string? ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        int start = raw.IndexOf('{');
        while (start >= 0)
        {
            int depth = 0;
            bool inString = false, escaped = false;
            for (int i = start; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (ch == '\\') escaped = true;
                    else if (ch == '"') inString = false;
                    continue;
                }
                if (ch == '"') inString = true;
                else if (ch == '{') depth++;
                else if (ch == '}' && --depth == 0)
                    return raw[start..(i + 1)];
            }
            start = raw.IndexOf('{', start + 1);
        }
        return null;
    }

    private static JsonElement? Find(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                return p.Value.ValueKind == JsonValueKind.Null ? null : p.Value;
        return null;
    }

    private static bool? GetBool(JsonElement obj, string name) => Find(obj, name) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        { ValueKind: JsonValueKind.Number } e => e.GetDouble() != 0,
        { ValueKind: JsonValueKind.String } e => e.GetString()!.Trim().ToLowerInvariant() switch
        {
            "true" or "yes" or "да" or "1" => true,
            "false" or "no" or "нет" or "0" => false,
            _ => null,
        },
        _ => null,
    };

    private static int? GetInt(JsonElement obj, string name)
    {
        var e = Find(obj, name);
        if (e is null) return null;
        if (e.Value.ValueKind == JsonValueKind.Number)
            return e.Value.TryGetInt32(out var i) ? i : (int)Math.Round(e.Value.GetDouble());
        if (e.Value.ValueKind == JsonValueKind.String)
        {
            var digits = new string(e.Value.GetString()!.Where(char.IsDigit).ToArray());
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        return null;
    }

    private static string? GetString(JsonElement obj, string name)
    {
        var e = Find(obj, name);
        if (e is null) return null;
        var s = e.Value.ValueKind == JsonValueKind.String ? e.Value.GetString() : e.Value.GetRawText();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }
}
