using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AuthService.Endpoints;

// The editor payload is private, inert JSON. Published images remain owned media.
public static class ProfileArtworkRules
{
    public static JsonObject? Normalize(JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.Null) return null;
        if (input.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(input.GetRawText()) > 16384) throw Invalid();
        var nodes = 0;
        Walk(input, 0, ref nodes);
        Keys(input, "schemaVersion", "avatar", "cover");
        if (!input.TryGetProperty("schemaVersion", out var version) || !version.TryGetInt32(out var number) || number != 1) throw Invalid();
        foreach (var kind in new[] { "avatar", "cover" })
        {
            if (!input.TryGetProperty(kind, out var entry) || entry.ValueKind == JsonValueKind.Null) continue;
            Keys(entry, kind == "avatar" ? ["publishedUrl", "sourceUrl", "shape", "frameOverlay", "editor"] : ["publishedUrl", "sourceUrl", "editor"]);
            Url(entry.GetProperty("publishedUrl"));
            if (entry.TryGetProperty("sourceUrl", out var source) && source.ValueKind != JsonValueKind.Null) Url(source);
            if (entry.TryGetProperty("shape", out var shape) && (shape.ValueKind != JsonValueKind.String || shape.GetString() is not ("circle" or "rounded"))) throw Invalid();
            if (entry.TryGetProperty("frameOverlay", out var frame) && frame.ValueKind != JsonValueKind.Null)
            {
                Keys(frame, "frameId", "url", "inset");
                var id = frame.GetProperty("frameId");
                if (id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString()) || id.GetString()!.Length > 160 || id.GetString()!.Any(char.IsControl)) throw Invalid();
                Url(frame.GetProperty("url"));
                if (!frame.TryGetProperty("inset", out var inset) || !inset.TryGetDouble(out var value) || !double.IsFinite(value) || value < 0 || value > .25) throw Invalid();
            }
            var editor = entry.GetProperty("editor");
            Keys(editor, "client", "state");
            if (editor.GetProperty("client").GetString() is not ("web" or "mobile") || editor.GetProperty("state").ValueKind != JsonValueKind.Object) throw Invalid();
        }
        return JsonNode.Parse(input.GetRawText())!.AsObject();
    }

    public static JsonObject? ReadStored(string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Normalize(doc.RootElement);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or KeyNotFoundException or JsonException) { return null; }
    }

    public static void PruneUnboundEntries(JsonObject doc, string? avatar, string? cover)
    {
        foreach (var kind in new[] { "avatar", "cover" })
            if (doc[kind] is JsonObject entry && entry["publishedUrl"]?.GetValue<string>() != (kind == "avatar" ? avatar : cover)) doc.Remove(kind);
    }

    private static void Keys(JsonElement value, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Any(p => !allowed.Contains(p.Name))) throw Invalid();
    }
    private static void Url(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 1000 } text || text != text.Trim()
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo)) throw Invalid();
    }
    private static void Walk(JsonElement value, int depth, ref int nodes)
    {
        if (depth > 12 || ++nodes > 2048) throw Invalid();
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject())
            {
                if (p.Name.Length > 80 || p.Name is "__proto__" or "constructor" or "prototype" || !names.Add(p.Name)) throw Invalid();
                Walk(p.Value, depth + 1, ref nodes);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Walk(item, depth + 1, ref nodes);
        else if (value.ValueKind == JsonValueKind.String && value.GetString()!.Length > 6000) throw Invalid();
        else if (value.ValueKind == JsonValueKind.Number && (!value.TryGetDouble(out var number) || !double.IsFinite(number))) throw Invalid();
    }
    private static ArgumentException Invalid() => new("Invalid profile artwork document.");
}
