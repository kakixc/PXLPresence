using System.Diagnostics;
using System.Text.Json;

namespace Pxl;

enum McpClient { Codex, ClaudeCode, Cursor }
enum ClientState { ReadyToAdd, Connected, Custom, Unavailable, Invalid }

static class ClientSetup
{
    const string Name = "pxl_presence";
    static string Profile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string CodexPath => Path.Combine(
        Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } custom ? custom : Path.Combine(Profile, ".codex"), "config.toml");
    static string CursorPath => Path.Combine(Profile, ".cursor", "mcp.json");
    static string ClaudePath => Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } custom
        ? Path.Combine(custom, ".claude.json") : Path.Combine(Profile, ".claude.json");

    public static string Label(McpClient client) => client switch
    {
        McpClient.ClaudeCode => "Claude Code",
        _ => client.ToString()
    };

    public static ClientState Inspect(McpClient client)
    {
        try
        {
            var path = client switch { McpClient.Codex => CodexPath, McpClient.Cursor => CursorPath, _ => ClaudePath };
            if (File.Exists(path))
            {
                if (client == McpClient.Codex)
                {
                    var registration = CodexConfig.Registration(path);
                    if (registration is not null)
                        return registration.Value.Enabled && registration.Value.Arguments.Contains("--mcp") &&
                            IsThisApp(registration.Value.Command) ? ClientState.Connected : ClientState.Custom;
                }
                else
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path), new()
                    {
                        AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
                    });
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) return ClientState.Invalid;
                    var entries = doc.RootElement.Prop("mcpServers");
                    if (entries.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined)) return ClientState.Invalid;
                    var entry = entries.Prop(Name);
                    if (entry.ValueKind != JsonValueKind.Undefined)
                    {
                        var args = entry.Prop("args");
                        bool hasMcp = args.ValueKind == JsonValueKind.Array &&
                            args.EnumerateArray().Any(element => element.ValueKind == JsonValueKind.String && element.GetString() == "--mcp");
                        return hasMcp && IsThisApp(entry.Text("command")) ? ClientState.Connected : ClientState.Custom;
                    }
                }
            }
            return client == McpClient.ClaudeCode && FindClaude() is null ? ClientState.Unavailable : ClientState.ReadyToAdd;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or JsonException)
        { return ClientState.Invalid; }
    }

    public static async Task<ClientState> Connect(McpClient client)
    {
        var current = Inspect(client);
        if (current != ClientState.ReadyToAdd) return current;
        try
        {
            var executable = Environment.ProcessPath!;
            if (client == McpClient.ClaudeCode)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var cli = FindClaude();
                if (cli is null) return ClientState.Unavailable;
                var info = new ProcessStartInfo(cli)
                {
                    WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                foreach (var argument in new[] { "mcp", "add", "--scope", "user", "--transport", "stdio", Name, "--", executable, "--mcp" })
                    info.ArgumentList.Add(argument);
                using var process = Process.Start(info);
                if (process is null) return ClientState.Invalid;
                var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var errors = process.StandardError.ReadToEndAsync(deadline.Token);
                try
                {
                    await process.WaitForExitAsync(deadline.Token);
                    _ = await output;
                    _ = await errors;
                    if (process.ExitCode == 0) return ClientState.Connected;
                    var refreshed = Inspect(client);
                    return refreshed == ClientState.ReadyToAdd ? ClientState.Invalid : refreshed;
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill();
                    return ClientState.Invalid;
                }
            }
            var path = client == McpClient.Codex ? CodexPath : CursorPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (client == McpClient.Codex) CodexConfig.Install(path, executable);
            else CursorConfig.Install(path, executable);
            return Inspect(client);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException
            or FormatException or ArgumentException or InvalidOperationException or JsonException)
        { return ClientState.Invalid; }
    }

    static bool IsThisApp(string? command) => string.Equals(command, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    static string? FindClaude()
    {
        var native = Path.Combine(Profile, ".local", "bin", "claude.exe");
        if (File.Exists(native)) return native;
        // Inspect PATH without invoking a shell or loading an arbitrary script.
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
                     StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), "claude.exe");
            if (Path.IsPathFullyQualified(candidate) && File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
