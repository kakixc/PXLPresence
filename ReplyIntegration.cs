using System.Net;
using System.Text;
using System.Text.Json;

namespace Pxl;

static class ReplyIntegration
{
    public static async Task Run(string folder, Action<bool, string> check)
    {
        var away = new Presence(Status.Away, "locked", true, 0, null, false, false, "none");
        var state = away;
        var options = new Settings(TimeoutSeconds: 60, RingAfterSeconds: 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var ct = deadline.Token;
        using var cloud = new Cloud();
        using var http = new HttpClient(cloud);
        var agent = new AgentRing(http, () => "integration-fixture");
        var store = new Store(folder);
        var router = new Router(store, agent, () => state, () => options);
        var name = $"PXL-Presence-test-{Guid.NewGuid():N}";
        using var server = new PipeServer((tool, args, token) => Mcp.Dispatch(tool, args, router, () => state, token), name);
        server.Start();

        async Task<JsonElement> Ask(string id, string text = "Какой вариант выбираешь?")
        {
            var args = JsonSerializer.SerializeToElement(new { id, text, priority = "high", blocking = true }, Json.Options);
            var response = await Mcp.Bridge("ask_user", args, ct, name);
            return JsonSerializer.SerializeToElement(response, Json.Options).Prop("structuredContent");
        }

        cloud.OnSend = sent => cloud.Add("user", "Выбираю вторую схему", null, sent.At.AddSeconds(1));
        var plain = await Ask("ordinary-phone");
        check(plain.Text("status") == "unlinked_reply" && plain.Text("text") == "Выбираю вторую схему" && state.Locked == true,
            "phone app plain text reaches MCP while locked");
        check(cloud.Calls == 0 && cloud.Sends == 1 && cloud.Consumed == 0, "reply suppresses call and preserves shared queue");

        cloud.PageSize = 1;
        cloud.OnSend = sent =>
        {
            state = away with { Status = Status.Active, Locked = false };
            cloud.Add("agent", "Вопрос другого приложения", null, sent.At.AddSeconds(1));
            cloud.Add("user", "Прямой ответ после разблокировки", sent.Id, sent.At.AddSeconds(2));
        };
        var linked = await Ask("unlock-during-wait");
        check(linked.Text("status") == "answered" && linked.Text("text") == "Прямой ответ после разблокировки",
            "unlock does not cancel the sent question and linked reply crosses pages");
        check(cloud.Calls == 0 && cloud.Sends == 2, "unlock and reply suppress outbound escalation");

        state = away;
        options = options with { TimeoutSeconds = 1, RingAfterSeconds = 300 };
        cloud.OnSend = sent =>
        {
            cloud.Add("agent", "Другое уведомление", null, sent.At.AddMilliseconds(20));
            cloud.Add("user", "Не относится к нашему вопросу", null, sent.At.AddMilliseconds(30));
        };
        var timed = await Ask("late-linked");
        check(timed.Text("status") == "timeout" && store.Find("late-linked")?.Reply is null,
            "unlinked text after another agent's message is never attached");
        var late = store.Find("late-linked")!;
        cloud.Add("user", "Поздний ответ", late.Message, late.Deadline.AddSeconds(1));
        store = new Store(folder);
        router = new Router(store, agent, () => state, () => options);
        state = away with { Status = Status.Active, Locked = false };
        var recovered = await Ask("late-linked");
        check(recovered.Text("status") == "answered" && recovered.Text("text") == "Поздний ответ" && cloud.Sends == 3,
            "same MCP ID retrieves late linked reply after restart without resending");

        var legacyAt = DateTimeOffset.UtcNow.AddMinutes(2);
        var legacyAnchor = cloud.Add("agent", "Старый вопрос", null, legacyAt);
        store.Save(new("legacy-use-chat", "legacy", legacyAt, legacyAt.AddMinutes(15),
            Message: legacyAnchor.Id, MessageAt: legacyAt, Result: new("use_chat")));
        cloud.Add("user", "Ответ на старый вопрос", null, legacyAt.AddSeconds(46));
        router = new Router(store, agent, () => state, () => options);
        using (var recovery = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var task = router.RecoverReplies(recovery.Token);
            while (store.Find("legacy-use-chat")?.Reply is null) await Task.Delay(25, ct);
            await recovery.CancelAsync();
            await task;
        }
        check(store.Find("legacy-use-chat") is { Reply: "Ответ на старый вопрос", ReplyUnlinked: true },
            "recovery persists previously dropped use_chat reply without an MCP waiter");

        var overlapAt = legacyAt.AddMinutes(25);
        var first = cloud.Add("agent", "Первый параллельный вопрос", null, overlapAt);
        var second = cloud.Add("agent", "Второй параллельный вопрос", null, overlapAt.AddSeconds(1));
        store.Save(new("parallel-a", "test", overlapAt, overlapAt.AddMinutes(1), Message: first.Id));
        store.Save(new("parallel-b", "test", overlapAt.AddSeconds(1), overlapAt.AddMinutes(1), Message: second.Id));
        cloud.Add("user", "Да", null, overlapAt.AddSeconds(2));
        store.LinkHistory(first.Id, await agent.ReadAfter(first.Id, ct));
        check(store.Find("parallel-a")?.Reply is null && store.Find("parallel-b")?.Reply is null,
            "unlinked yes is not assigned when two questions were outstanding");
        cloud.Add("user", "Точный ответ второму", second.Id, overlapAt.AddSeconds(3));
        store.LinkHistory(first.Id, await agent.ReadAfter(first.Id, ct));
        check(store.Find("parallel-a")?.Reply is null && store.Find("parallel-b")?.Reply == "Точный ответ второму",
            "explicit reply_to isolates concurrent questions");

        state = away;
        options = options with { TimeoutSeconds = 60, RingAfterSeconds = 0 };
        cloud.OnSend = sent =>
        {
            state = away with { Status = Status.DND };
            cloud.Add("user", "Ответ при DND", sent.Id, DateTimeOffset.UtcNow);
        };
        router = new Router(store, agent, () => state, () => options);
        var quiet = await Ask("dnd-after-send");
        check(quiet.Text("text") == "Ответ при DND" && cloud.Calls == 0, "DND cancels escalation but not reception");

        state = away;
        cloud.OnSend = null;
        cloud.OnCall = () =>
        {
            var fallback = cloud.Add("agent", "Сообщение AgentRing после пропущенного звонка", "call-1", DateTimeOffset.UtcNow);
            cloud.Add("user", "Ответил на сообщение после звонка", fallback.Id, DateTimeOffset.UtcNow);
            return new { answered = false, call_id = "call-1", fallback_msg_id = fallback.Id, duration_s = 0 };
        };
        router = new Router(store, agent, () => state, () => options);
        var callFallback = await Ask("automated-call-fallback");
        check(callFallback.Text("status") == "answered" && callFallback.Text("text") == "Ответил на сообщение после звонка" &&
            cloud.Calls == 1 && cloud.Sends == 5, "missed-call reply resolves the original query with no duplicate fallback");
    }

    sealed class Cloud : HttpMessageHandler
    {
        readonly List<RingMessage> messages = [];
        int serial;
        public int Sends, Calls, Consumed;
        public int PageSize = 100;
        public Action<RingMessage>? OnSend;
        public Func<object>? OnCall;

        public RingMessage Add(string who, string text, string? replyTo, DateTimeOffset at)
        {
            lock (messages)
            {
                var entry = new RingMessage($"msg_{++serial:D26}", who, replyTo, text, at);
                messages.Add(entry);
                return entry;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "agentring.io" || request.Headers.Authorization?.Parameter != "integration-fixture")
                throw new InvalidOperationException("Credential or origin in test did not match");
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri.AbsolutePath != "/t/tnt_00000000000000000000000000/v1/messages")
                    throw new InvalidOperationException("History did not use the authenticated tenant path");
                var anchor = request.RequestUri.Query.Split('&', StringSplitOptions.RemoveEmptyEntries)[0]["?after=".Length..];
                RingMessage[] rows;
                bool more;
                lock (messages)
                {
                    var remaining = messages.Where(m => string.CompareOrdinal(m.Id, anchor) > 0).ToArray();
                    rows = remaining.Take(PageSize).ToArray();
                    more = remaining.Length > rows.Length;
                }
                return Response(new
                {
                    messages = rows.Select(m => new { msg_id = m.Id, from = m.From, reply_to = m.ReplyTo, text = m.Text, created_at = m.At.ToUnixTimeMilliseconds() }),
                    has_more = more
                });
            }

            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var frame = doc.RootElement;
            var method = frame.Text("method");
            if (method == "initialize")
            {
                var response = Response(new { jsonrpc = "2.0", id = 1, result = new { protocolVersion = "2025-03-26" } });
                response.Headers.Add("Mcp-Session-Id", "fixture");
                return response;
            }
            if (!request.Headers.TryGetValues("Mcp-Session-Id", out var session) || session.Single() != "fixture")
                throw new InvalidOperationException("MCP session was not propagated");
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var args = frame.Prop("params");
            object data = args.Text("name") switch
            {
                "status" => new { relay = "http://private-relay:8080/t/tnt_00000000000000000000000000" },
                "send_message" => Sent(args.Prop("arguments")),
                "get_replies" => Consuming(),
                "call" => Called(),
                _ => throw new InvalidOperationException("Unexpected AgentRing tool")
            };
            return Response(new { jsonrpc = "2.0", id = 2, result = new { structuredContent = data, isError = false } });
        }

        object Sent(JsonElement args)
        {
            Sends++;
            var sent = Add("agent", args.Text("text") ?? "", args.Text("reply_to"), DateTimeOffset.UtcNow.AddMilliseconds(1));
            OnSend?.Invoke(sent);
            return new { msg_id = sent.Id };
        }

        object Called()
        {
            Calls++;
            return OnCall?.Invoke() ?? new { answered = false, duration_s = 0 };
        }

        object Consuming()
        {
            Consumed++;
            return new { replies = Array.Empty<object>() };
        }

        static HttpResponseMessage Response(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(Json.Write(value), Encoding.UTF8, "application/json") };
    }
}
