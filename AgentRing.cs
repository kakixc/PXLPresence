using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pxl;

static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static string? Text(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String
            ? item.GetString() : null;
    public static bool True(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.True;
    public static JsonElement Prop(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var item) ? item : default;
}

record Reply(string ReplyTo, string Text);
record CallResult(bool Answered, string? Id, string? FallbackId, string? Transcript, int Seconds, string? EndReason);

interface IContactChannel
{
    bool Available { get; }
    Task<string> Send(string text, string? replyTo, CancellationToken ct);
    Task<IReadOnlyList<Reply>> ReadReplies(CancellationToken ct);
    Task<CallResult> Call(string reason, string context, CancellationToken ct);
}

sealed class RingException(string message, bool uncertain = false) : Exception(message)
{
    public bool Uncertain { get; } = uncertain;
}

sealed class AgentRing : IContactChannel
{
    static readonly Uri Endpoint = new("https://agentring.io/mcp");
    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };

    public bool Available => Credentials.Read() is not null;

    public async Task<string> Send(string text, string? replyTo, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var result = await Tool("send_message", new { text, reply_to = replyTo }, timeout.Token);
        return result.Text("msg_id") ?? throw new RingException("AgentRing не вернул ID сообщения", true);
    }

    public async Task<IReadOnlyList<Reply>> ReadReplies(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var result = await Tool("get_replies", new { wait_s = 0 }, timeout.Token);
        if (result.ValueKind == JsonValueKind.Object)
        {
            var replies = result.Prop("replies");
            result = replies.ValueKind == JsonValueKind.Array ? replies : result.Prop("messages");
        }
        if (result.ValueKind != JsonValueKind.Array) throw new RingException("Неожиданный формат ответа AgentRing");
        return result.EnumerateArray()
            .Select(item => new Reply(item.Text("reply_to") ?? "", item.Text("text") ?? ""))
            .Where(item => item.Text.Length > 0)
            .ToArray();
    }

    public async Task<CallResult> Call(string reason, string context, CancellationToken ct)
    {
        var result = await Tool("call", new { reason, context, caller_name = "PXL Presence" }, ct);
        if (result.Prop("answered").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new RingException("AgentRing не подтвердил исход звонка", true);
        var audio = result.Prop("transcript");
        string? transcript = audio.ValueKind switch
        {
            JsonValueKind.String => audio.GetString(),
            JsonValueKind.Array when audio.GetArrayLength() > 0 => audio.GetRawText(),
            _ => null
        };
        var duration = result.Prop("duration_s");
        return new(result.True("answered"), result.Text("call_id"), result.Text("fallback_msg_id"),
            transcript, duration.ValueKind == JsonValueKind.Number ? Math.Max(0, (int)Math.Ceiling(duration.GetDouble())) : 0,
            result.Text("end_reason"));
    }

    static async Task<JsonElement> Tool(string name, object args, CancellationToken ct)
    {
        var credential = Credentials.Read() ?? throw new RingException("Ключ AgentRing не настроен");
        bool dispatched = false;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            setup.CancelAfter(TimeSpan.FromSeconds(15));
            var hello = await Rpc(new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new
            {
                protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "PXL Presence", version = "1.0" }
            } }, credential, null, null, 1, setup.Token);
            var version = hello.Payload.Prop("result").Text("protocolVersion") ?? throw new RingException("AgentRing не согласовал версию MCP");
            await Rpc(new { jsonrpc = "2.0", method = "notifications/initialized" }, credential, version, hello.Session, null, setup.Token);
            ct.ThrowIfCancellationRequested();
            dispatched = true;
            var call = await Rpc(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name, arguments = args } },
                credential, version, hello.Session, 2, ct);
            var root = call.Payload;
            if (root.Prop("error").ValueKind == JsonValueKind.Object || root.Prop("result").True("isError"))
                throw new RingException("AgentRing сообщил об ошибке инструмента", dispatched);
            var result = root.Prop("result");
            var structured = result.Prop("structuredContent");
            if (structured.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return structured;
            var content = result.Prop("content");
            if (content.ValueKind == JsonValueKind.Array)
                foreach (var item in content.EnumerateArray())
                    if (item.Text("text") is string value)
                    {
                        using var doc = JsonDocument.Parse(value);
                        return doc.RootElement.Clone();
                    }
            throw new RingException("AgentRing вернул пустой результат", dispatched);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
        {
            throw new RingException(dispatched
                ? "Соединение прервано. Статус доставки неизвестен"
                : "Не удалось подключиться к AgentRing", dispatched);
        }
    }

    static async Task<(JsonElement Payload, string? Session)> Rpc(object payload, string key, string? version,
        string? session, int? id, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (version is not null) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", version);
        if (session is not null) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
        request.Content = new StringContent(Json.Write(payload), Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new RingException($"AgentRing HTTP {(int)response.StatusCode}", id == 2 && (int)response.StatusCode >= 500);
        var serverSession = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.FirstOrDefault() : null;
        if (id is null) return (default, serverSession);

        using var stream = await response.Content.ReadAsStreamAsync(token);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return (doc.RootElement.Clone(), serverSession);
        }

        using var reader = new StreamReader(stream);
        var frame = new StringBuilder();
        while (await reader.ReadLineAsync(token) is string line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal)) frame.AppendLine(line[5..].TrimStart());
            if (line.Length > 0 || frame.Length == 0) continue;
            using var doc = JsonDocument.Parse(frame.ToString());
            frame.Clear();
            var responseId = doc.RootElement.Prop("id");
            if (responseId.ValueKind == JsonValueKind.Number && responseId.TryGetInt32(out int resultId) && resultId == id)
                return (doc.RootElement.Clone(), serverSession);
        }
        throw new IOException("AgentRing stream ended");
    }
}

static class Credentials
{
    const string Target = "PXL Presence / AgentRing Cloud";
    public static string? Read()
    {
        if (!CredRead(Target, 1, 0, out var pointer)) return null;
        try
        {
            var item = Marshal.PtrToStructure<Credential>(pointer);
            return Marshal.PtrToStringUni(item.Blob, checked((int)item.BlobSize / 2));
        }
        finally { CredFree(pointer); }
    }

    public static void Write(string key)
    {
        key = key.Trim();
        if (!key.StartsWith("ak_", StringComparison.Ordinal) || key.Length is < 15 or > 300 || key.Any(char.IsWhiteSpace))
            throw new ArgumentException("Нужен ключ AgentRing в формате ak_…");
        var secret = Marshal.StringToCoTaskMemUni(key);
        try
        {
            var item = new Credential { Type = 1, TargetName = Target, Blob = secret, BlobSize = (uint)(key.Length * 2), Persist = 2 };
            if (!CredWrite(ref item, 0)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(secret); }
    }

    public static bool Forget() => CredDelete(Target, 1, 0) || Marshal.GetLastWin32Error() == 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Credential
    {
        public uint Flags, Type;
        public string TargetName, Comment;
        public long LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes;
        public string TargetAlias, UserName;
    }

    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredWrite(ref Credential credential, uint flags);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32")] static extern void CredFree(IntPtr pointer);
}
