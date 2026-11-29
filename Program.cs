using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pxl;

static class Program
{
    internal static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PXL Presence", "data");
    internal static string Pipe => $"PXL-Presence-{WindowsIdentity.GetCurrent().User?.Value}-{Process.GetCurrentProcess().SessionId}";

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--mcp")) return Mcp.Run().GetAwaiter().GetResult();
        if (args.Contains("--self-test")) return SelfTest.Run().GetAwaiter().GetResult();
        if (args.Contains("--import-agentring")) return Import().GetAwaiter().GetResult();
        if (args is ["--configure-codex" or "--configure-cursor", var config])
        {
            try
            {
                var exe = Environment.ProcessPath!;
                return args[0] == "--configure-codex" ? CodexConfig.Install(config, exe) : CursorConfig.Install(config, exe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or InvalidOperationException or JsonException)
            { return 1; }
        }
        bool show = !args.Contains("--tray");
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\{Pipe}-show");
        using var mutex = new Mutex(true, $"Local\\{Pipe}", out var first);
        if (!first)
        {
            if (show) activation.Set();
            return 0;
        }
        ApplicationConfiguration.Initialize();
        using var view = new Tray(show);
        var waiter = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => view.RequestOpen(), null, Timeout.Infinite, false);
        try { Application.Run(); }
        finally { waiter.Unregister(null); }
        return 0;
    }

    static async Task<int> Import()
    {
        if (Credentials.Read() is not null) return 0;
        try
        {
            var info = new ProcessStartInfo("codex", "mcp get agentring --json")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            using var process = Process.Start(info);
            if (process is null) return 1;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            _ = await errors;
            if (process.ExitCode != 0) return 1;
            using var doc = JsonDocument.Parse(await output);
            var transport = doc.RootElement.Prop("transport");
            if (transport.Text("url")?.TrimEnd('/') != "https://agentring.io/mcp") return 1;
            var reference = transport.Text("bearer_token_env_var");
            var token = reference is null ? null : Environment.GetEnvironmentVariable(reference);
            if (token is null && reference?.StartsWith("ak_", StringComparison.Ordinal) == true) token = reference;
            token ??= transport.Prop("http_headers").Text("Authorization") is string authorization &&
                authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..] : null;
            if (token is null) return 1;
            Credentials.Write(token);
            return 0;
        }
        catch { return 1; }
    }
}

record PipeRequest(string Name, JsonElement Arguments);

sealed class PipeServer(Func<string, JsonElement, CancellationToken, Task<object>> handle, string? pipeName = null) : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim slots = new(65);
    public void Start() => _ = Task.Run(Listen);

    async Task Listen()
    {
        var ct = stop.Token;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                await slots.WaitAsync(ct);
                try
                {
                    pipe = new(pipeName ?? Program.Pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(ct);
                    _ = Serve(pipe, ct);
                    pipe = null;
                }
                catch
                {
                    slots.Release();
                    throw;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (IOException) { await Task.Delay(150, ct); }
            finally { pipe?.Dispose(); }
        }
    }

    async Task Serve(NamedPipeServerStream pipe, CancellationToken stopToken)
    {
        try
        {
            using (pipe)
            using (var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true))
            await using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
            using (var ct = CancellationTokenSource.CreateLinkedTokenSource(stopToken))
            {
                var line = await reader.ReadLineAsync(ct.Token);
                if (line is null || line.Length > 24_000) return;
                var request = JsonSerializer.Deserialize<PipeRequest>(line, Json.Options);
                if (request is null) return;
                var disconnect = reader.ReadLineAsync(ct.Token).AsTask();
                var work = handle(request.Name, request.Arguments, ct.Token);
                if (await Task.WhenAny(work, disconnect) == disconnect && !work.IsCompleted)
                {
                    await ct.CancelAsync();
                    try { await work; } catch (OperationCanceledException) { }
                    return;
                }
                await writer.WriteLineAsync(Json.Write(await work));
                await ct.CancelAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException) { }
        finally { slots.Release(); }
    }

    public void Dispose() { stop.Cancel(); }
}

static partial class Mcp
{
    static readonly object[] Tools =
    [
        new { name = "get_presence", description = "Локальный статус Windows и причина. Для диагностики.", inputSchema = new { type = "object", additionalProperties = false } },
        Tool("notify", "Важное уведомление. При use_chat напиши в обычном чате."),
        Tool("ask_user", "Запрос решения по блокирующему вопросу. При use_chat задай вопрос в чате. unlinked_reply возвращает текст с телефона без явной привязки: уточни в чате, если связь с вопросом неясна. Повтори вызов с теми же параметрами и ID для позднего ответа."),
        Tool("force_call", "Позвонить через AgentRing по прямой просьбе пользователя. Действуют DND, бюджет и защита от повторов.")
    ];

    static object Tool(string name, string description) => new
    {
        name, description, inputSchema = new
        {
            type = "object", additionalProperties = false, required = new[] { "id", "text" },
            properties = new
            {
                id = new { type = "string", maxLength = 100, description = "Уникальный ID обращения, сохраняй при повторном вызове" },
                text = new { type = "string", minLength = 1, maxLength = 1800 },
                reason = new { type = "string", maxLength = 450 },
                priority = new { type = "string", @enum = new[] { "normal", "high" } },
                blocking = new { type = "boolean", description = "Работа блокируется до ответа" }
            }
        }
    };

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,100}$")]
    private static partial Regex TicketId();

    public static async Task<object> Dispatch(string name, JsonElement arguments, Router router, Func<Presence> presence, CancellationToken ct)
    {
        if (name == "get_presence")
        {
            var current = presence();
            return new { current.Status, current.Reason, current.Locked, current.IdleSeconds,
                current.Fullscreen, current.GameRunning, current.Media };
        }
        if (name is not ("notify" or "ask_user" or "force_call")) return new Outcome("invalid", Detail: "Неизвестный инструмент");
        var id = arguments.Text("id");
        var text = arguments.Text("text");
        var reason = arguments.Text("reason") ?? "";
        var priority = arguments.Text("priority") ?? "normal";
        if (id is null || !TicketId().IsMatch(id) || string.IsNullOrWhiteSpace(text) || text.Length > 1800 ||
            reason.Length > 450 || priority is not ("normal" or "high"))
            return new Outcome("invalid", Detail: "Проверь ID, текст, причину и приоритет");
        try { return await router.Run(name, new(id, text.Trim(), reason.Trim(), priority, arguments.True("blocking")), ct); }
        catch (IOException) { return new Outcome("local_error", Detail: "Не удалось безопасно сохранить историю"); }
        catch (JsonException) { return new Outcome("local_error", Detail: "История не читается"); }
    }

    public static async Task<int> Run()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        await using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        using var writes = new SemaphoreSlim(1);
        var requests = new ConcurrentDictionary<string, CancellationTokenSource>();
        var pending = new ConcurrentDictionary<long, Task>();
        long serial = 0;
        while (await input.ReadLineAsync() is string line)
        {
            JsonElement request;
            try
            {
                using var doc = JsonDocument.Parse(line);
                request = doc.RootElement.Clone();
            }
            catch (JsonException) { await Write(new { jsonrpc = "2.0", id = (string?)null, error = new { code = -32700, message = "Parse error" } }); continue; }
            var method = request.Text("method");
            var args = request.Prop("params");
            var id = request.Prop("id");
            if (id.ValueKind == JsonValueKind.Undefined)
            {
                var cancelled = args.Prop("requestId");
                if (method == "notifications/cancelled" && cancelled.ValueKind != JsonValueKind.Undefined &&
                    requests.TryGetValue(cancelled.GetRawText(), out var target))
                    try { target.Cancel(); } catch (ObjectDisposedException) { }
                continue;
            }
            long index = ++serial;
            var task = Handle();
            pending.TryAdd(index, task);
            _ = task.ContinueWith(_ => { pending.TryRemove(index, out var unused); }, TaskScheduler.Default);

            async Task Handle()
            {
                var key = id.GetRawText();
                using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(1850));
                if (!requests.TryAdd(key, ct)) return;
                try
                {
                    object? value = method switch
                    {
                        "initialize" => new { protocolVersion = Version(args.Text("protocolVersion")),
                            capabilities = new { tools = new { } }, serverInfo = new { name = "pxl_presence", version = "0.1.1" },
                            instructions = "Use ask_user only for a blocking decision and notify for an important update. Reuse the same request ID and parameters to retrieve a late answer without resending. For use_chat, ask in the current chat. An unlinked_reply is phone text with no explicit link to the question; show it to the user or ask for confirmation if its meaning is unclear. Silence and unclear replies are not approval. Use force_call only at the user's direct request." },
                        "ping" => new { },
                        "tools/list" => new { tools = Tools },
                        "tools/call" => await Bridge(args.Text("name") ?? "", args.Prop("arguments"), ct.Token),
                        _ => null
                    };
                    if (value is null) await Write(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
                    else await Write(new { jsonrpc = "2.0", id, result = value });
                }
                catch (OperationCanceledException) { }
                finally { requests.TryRemove(key, out _); }
            }
        }
        foreach (var item in requests.Values)
            try { item.Cancel(); } catch (ObjectDisposedException) { }
        await Task.WhenAll(pending.Values);
        return 0;

        async Task Write(object value)
        {
            await writes.WaitAsync();
            try { await output.WriteLineAsync(Json.Write(value)); }
            finally { writes.Release(); }
        }
    }

    static string Version(string? requested) => requested is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25"
        ? requested : "2025-11-25";

    internal static async Task<object> Bridge(string name, JsonElement args, CancellationToken ct, string? pipeName = null)
    {
        string response;
        bool mayHaveReachedTray = false;
        try
        {
            if (args.ValueKind == JsonValueKind.Undefined) args = JsonSerializer.SerializeToElement(new { });
            using var pipe = new NamedPipeClientStream(".", pipeName ?? Program.Pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { await pipe.ConnectAsync(pipeName is null ? 250 : 4000, ct); }
            catch (TimeoutException) when (pipeName is null)
            {
                using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--tray") { UseShellExecute = false, CreateNoWindow = true });
                await pipe.ConnectAsync(4000, ct);
            }
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            mayHaveReachedTray = true;
            await writer.WriteLineAsync(Json.Write(new PipeRequest(name, args)));
            response = await reader.ReadLineAsync(ct) ?? throw new IOException();
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            response = name == "get_presence"
                ? Json.Write(new { status = "Unknown", reason = "Приложение в трее недоступно" })
                : mayHaveReachedTray
                    ? Json.Write(new Outcome("delivery_unknown", Detail: "Связь потеряна после передачи запроса. Повтори вызов с тем же ID и параметрами."))
                    : Json.Write(new Outcome("use_chat", Detail: "Приложение в трее недоступно"));
        }
        using var doc = JsonDocument.Parse(response);
        return new { content = new[] { new { type = "text", text = response } }, structuredContent = doc.RootElement.Clone() };
    }
}
