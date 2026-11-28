using System.Globalization;
using System.Text;
using Tomlyn;
using Tomlyn.Model;

namespace Pxl;

static class CodexConfig
{
    static readonly UTF8Encoding Utf8 = new(false, true);
    public const int Existing = 0, Updated = 10, Created = 11;

    public static (string? Command, IEnumerable<string> Arguments, bool Enabled)? Registration(string path)
    {
        var root = Parse(File.ReadAllText(path, Utf8));
        if (!root.TryGetValue("mcp_servers", out var servers)) return null;
        if (servers is not TomlTable table) throw new FormatException("mcp_servers is not a table");
        if (!table.TryGetValue("pxl_presence", out var value)) return null;
        if (value is not TomlTable entry) throw new FormatException("pxl_presence is not a table");
        return (entry.TryGetValue("command", out var command) ? command as string : null,
            entry.TryGetValue("args", out var args) && args is TomlArray array ? array.OfType<string>() : [],
            !entry.TryGetValue("enabled", out var enabled) || enabled is true);
    }

    public static int Install(string path, string executable)
    {
        bool existed = File.Exists(path);
        byte[] original = existed ? File.ReadAllBytes(path) : [];
        bool bom = original.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var source = Utf8.GetString(original.AsSpan(bom ? 3 : 0));
        var root = Parse(source);
        if (root.TryGetValue("mcp_servers", out var servers))
        {
            if (servers is not TomlTable table) throw new FormatException("mcp_servers is not a table");
            if (table.TryGetValue("pxl_presence", out var registered))
            {
                if (registered is not TomlTable) throw new FormatException("pxl_presence is not a table");
                return Existing;
            }
        }

        string newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string rest = string.Join(newline, "", "", "[mcp_servers.pxl_presence]",
            "command = " + Json.Write(executable), "args = [\"--mcp\"]",
            "startup_timeout_sec = 10", "tool_timeout_sec = 1860", "");
        var candidate = Parse(source + rest);
        if (candidate["mcp_servers"] is not TomlTable updated || updated["pxl_presence"] is not TomlTable)
            throw new FormatException("Failed to register MCP table");

        return ConfigFile.Save(path, existed, original, [.. original, .. Utf8.GetBytes(rest)]);
    }

    static TomlTable Parse(string text)
    {
        try { return Toml.ToModel(text); }
        catch (TomlException ex) { throw new FormatException("Invalid TOML", ex); }
    }
}

static class ConfigFile
{
    public static int Save(string path, bool existed, byte[] original, byte[] contents)
    {
        var staged = path + ".pxl-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(contents);
                file.Flush(true);
            }
            if (!existed)
            {
                File.Move(staged, path);
                return CodexConfig.Created;
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
                throw new IOException("Configuration changed during installation");
            var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string backup = path + ".pxl-" + stamp + "-" + Guid.NewGuid().ToString("N")[..8] + ".bak";
            File.Replace(staged, path, backup);
            return CodexConfig.Updated;
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }
    }

}
