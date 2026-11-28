using System.Text;
using System.Text.Json;

namespace Pxl;

static class CursorConfig
{
    const string Name = "pxl_presence";
    const string Servers = "mcpServers";
    static readonly JsonDocumentOptions DocumentOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static int Install(string path, string executable)
    {
        var entry = Json.Write(new { type = "stdio", command = executable, args = new[] { "--mcp" } });
        bool exists = File.Exists(path);
        var original = exists ? File.ReadAllBytes(path) : [];
        if (!exists)
        {
            var fresh = Encoding.UTF8.GetBytes($"{{\n  \"{Servers}\": {{\n    \"{Name}\": {entry}\n  }}\n}}\n");
            Validate(fresh);
            return ConfigFile.Save(path, false, original, fresh);
        }

        int bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        var input = original.AsMemory(bom);
        using var doc = Parse(input);
        JsonElement root = doc.RootElement;
        int offset;
        string insertion;
        if (root.TryGetProperty(Servers, out var entries))
        {
            if (entries.TryGetProperty(Name, out _)) return CodexConfig.Existing;
            offset = ObjectStart(input.Span, nested: true);
            insertion = $"\n    \"{Name}\": {entry}{(entries.EnumerateObject().Any() ? "," : "")}\n";
        }
        else
        {
            offset = ObjectStart(input.Span, nested: false);
            insertion = $"\n  \"{Servers}\": {{ \"{Name}\": {entry} }}{(root.EnumerateObject().Any() ? "," : "")}\n";
        }

        offset += bom + 1;
        byte[] candidate = [.. original.AsSpan(0, offset), .. Encoding.UTF8.GetBytes(insertion), .. original.AsSpan(offset)];
        Validate(candidate.AsMemory(bom));
        return ConfigFile.Save(path, true, original, candidate);
    }

    static JsonDocument Parse(ReadOnlyMemory<byte> content)
    {
        var doc = JsonDocument.Parse(content, DocumentOptions);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count(x => x.NameEquals(Servers)) <= 1 &&
            (!root.TryGetProperty(Servers, out var entries) ||
             (entries.ValueKind == JsonValueKind.Object && entries.EnumerateObject().Count(x => x.NameEquals(Name)) <= 1 &&
              (!entries.TryGetProperty(Name, out var entry) || entry.ValueKind == JsonValueKind.Object))))
            return doc;
        doc.Dispose();
        throw new FormatException("Invalid Cursor configuration");
    }

    static void Validate(ReadOnlyMemory<byte> content)
    {
        using var doc = Parse(content);
        if (!doc.RootElement.TryGetProperty(Servers, out var entries) || !entries.TryGetProperty(Name, out _))
            throw new FormatException("Missing PXL Presence Cursor entry");
    }

    static int ObjectStart(ReadOnlySpan<byte> document, bool nested)
    {
        var reader = new Utf8JsonReader(document, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new FormatException("Cursor config must be an object");
        if (!nested) return checked((int)reader.TokenStartIndex);
        while (reader.Read())
        {
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals(Servers))
                continue;
            if (reader.Read() && reader.TokenType == JsonTokenType.StartObject) return checked((int)reader.TokenStartIndex);
            break;
        }
        throw new FormatException("Invalid Cursor MCP table");
    }
}
