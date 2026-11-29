using System.Text;

namespace Pxl;

static class SelfTest
{
    public static async Task<int> Run()
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        int assertions = 0;
        string folder = Path.Combine(Path.GetTempPath(), $"pxl-presence-tests-{Guid.NewGuid():N}");
        try
        {
            // This console-style test has no Windows message loop for async continuations.
            WindowsFormsSynchronizationContext.AutoInstall = false;
            using (var card = new FluentCard { Size = new System.Drawing.Size(320, 62) })
                Check(card.Margin.Left == card.Margin.Right && card.Region is { } outline &&
                    !outline.IsVisible(0, 0) && outline.IsVisible(160, 31), "even card margins and rounded clipping");
            Directory.CreateDirectory(folder);
            string config = Path.Combine(folder, "config.toml");
            var encodedPath = Path.Combine(folder, "app", "PXLPresence.exe");
            var original = Encoding.UTF8.GetBytes("# User settings\r\n[mcp_servers.example]\r\ncommand = \"example\"\r\n");
            File.WriteAllBytes(config, original);
            Check(CodexConfig.Install(config, encodedPath) == CodexConfig.Updated, "append validated TOML");
            var registered = File.ReadAllBytes(config);
            Check(CodexConfig.Registration(config) is { Enabled: true } installed && installed.Command == encodedPath && installed.Arguments.SequenceEqual(["--mcp"]), "read registered client without changing config");
            Check(registered.AsSpan(0, original.Length).SequenceEqual(original), "TOML prefix preserved");
            Check(Directory.GetFiles(folder, "*.bak").Select(File.ReadAllBytes).Single().SequenceEqual(original), "config backup retains original bytes");
            Check(CodexConfig.Install(config, encodedPath) == CodexConfig.Existing && File.ReadAllBytes(config).SequenceEqual(registered), "second install makes no config changes");
            var literal = "[mcp_servers.\"pxl_presence\"]\r\n# My override\r\ntool_timeout_sec = 777\r\n";
            File.WriteAllText(config, literal);
            Check(CodexConfig.Install(config, encodedPath) == CodexConfig.Existing && File.ReadAllText(config) == literal, "quoted table and custom timeout preserved");
            File.WriteAllText(config, literal + "\r\n[mcp_servers.pxl_presence]\r\nargs = []\r\n");
            var duplicate = File.ReadAllBytes(config);
            try { CodexConfig.Install(config, encodedPath); Check(false, "duplicate table must fail"); }
            catch (FormatException) { Check(File.ReadAllBytes(config).SequenceEqual(duplicate), "invalid TOML left byte-identical"); }
            string cursor = Path.Combine(folder, "mcp.json");
            File.WriteAllText(cursor, "{\n // keep this comment\n \"mcpServers\":{\"other\":{\"command\":\"test\"},},\n}");
            Check(CursorConfig.Install(cursor, encodedPath) == CodexConfig.Updated &&
                File.ReadAllText(cursor).Contains("// keep this comment"), "Cursor inserts into existing JSON without losing comments");
            var cursorBytes = File.ReadAllBytes(cursor);
            Check(CursorConfig.Install(cursor, encodedPath) == CodexConfig.Existing && File.ReadAllBytes(cursor).SequenceEqual(cursorBytes), "Cursor second install makes no changes");
            Check(GameDetection.MatchesLibrary(@"D:\SteamLibrary\steamapps\common\Example\game.exe", []), "custom Steam library game");
            Check(GameDetection.MatchesLibrary(@"D:\Tools\Example\Game.exe", [@"D:\Tools\Example\"]), "custom Epic manifest location");
            Check(GameDetection.MatchesLibrary(@"E:\XboxGames\Example\Content\x64\Example.exe", []), "Xbox library game");
            Check(!GameDetection.MatchesLibrary(@"C:\Program Files\Epic Games\Launcher\Portal\EpicGamesLauncher.exe", []), "launcher is not gameplay");
            Check(!GameDetection.MatchesLibrary(@"C:\Steam\steamapps\common\Steamworks Shared\helper.exe", []), "Steam helper is not gameplay");
            var baseSignals = new Signals(false, 720, "browser", false, false, false, "none", false);
            var options = new Settings();
            Check(Classifier.Decide(baseSignals, options, null).Status == Status.Idle, "idle");
            Check(Classifier.Decide(baseSignals with { IdleSeconds = 5 }, options, null).Status == Status.Active, "active");
            Check(Classifier.Decide(baseSignals with { Locked = null }, options, null).Status == Status.Unknown, "unknown lock");
            Check(Classifier.Decide(baseSignals with { Media = "video", MediaForeground = true }, options, null).Status == Status.Watching, "video without input");
            Check(Classifier.Decide(baseSignals with { Media = "music", MediaForeground = true }, options, null).Status == Status.Idle, "music is not video");
            Check(Classifier.Decide(baseSignals with { Media = "ambiguous", MediaForeground = true }, options, null).Status == Status.Unknown, "uncertain media");
            Check(Classifier.Decide(baseSignals with { GameRunning = true }, options, null).Status == Status.Idle, "background game");
            Check(Classifier.Decide(baseSignals with { ForegroundGame = true }, options, null).Status == Status.Gaming, "foreground game");
            Check(Classifier.Decide(baseSignals with { Locked = true, ForegroundGame = true, Media = "video" }, options, null).Status == Status.Away, "lock wins");
            Check(Classifier.Decide(baseSignals with { Locked = true }, options, Status.DND).Status == Status.DND, "DND wins");

            var store = new Store(folder);
            var current = Classifier.Decide(baseSignals, options, Status.Active);
            var transport = new Fake();
            var router = new Router(store, transport, () => current, () => options);
            var request = new Request("normal-1", "Как продолжить?", "", "high", true);
            var token = CancellationToken.None;
            Check((await router.Run("ask_user", request, token)).Status == "use_chat" && transport.Sent == 0, "active uses chat");
            current = current with { Status = Status.DND };
            Check((await router.Run("force_call", request, token)).Status == "use_chat" && transport.Calls == 0, "DND blocks forced call");
            current = current with { Status = Status.Away, Locked = true };
            transport.Next = () => [new($"message-{transport.Sent}", "Да, продолжай")];
            Check((await router.Run("ask_user", request, token)).Text == "Да, продолжай" && transport.Sent == 1, "correlated text answer");
            Check((await router.Run("ask_user", request, token)).Status == "answered" && transport.Sent == 1, "idempotent completed request");
            Check((await router.Run("ask_user", request with { Text = "Другой вопрос" }, token)).Status == "id_conflict", "id collision");
            transport.Next = () => [];
            transport.Response = new(false, "call-1", "remote-fallback", null, 0, "declined");
            var forced = request with { Id = "force-1" };
            Check((await router.Run("force_call", forced, token)).Status == "missed" && transport.Sent == 1, "remote fallback isn't duplicated");
            var afterRestart = new Router(new Store(folder), transport, () => current, () => options);
            Check((await afterRestart.Run("force_call", forced, token)).Status == "missed" && transport.Calls == 1, "call not repeated after restart");
            router = afterRestart;
            transport.Response = new(false, "call-2", null, null, 0, "missed");
            Check((await router.Run("force_call", forced with { Id = "force-2" }, token)).Status == "missed" &&
                transport.Sent == 2 && transport.LastLink == "call-2", "local missed fallback");
            transport.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = router.Run("force_call", forced with { Id = "concurrent" }, token);
            Check((await router.Run("force_call", forced with { Id = "concurrent" }, token)).Status == "in_progress", "parallel duplicate");
            var second = router.Run("force_call", forced with { Id = "queued" }, token);
            Check(!second.IsCompleted && transport.Calls == 3, "single call queue");
            transport.Hold.SetResult();
            await Task.WhenAll(first, second);
            Check(transport.MaximumConcurrent == 1, "no overlapping calls");
            transport.Hold = null;
            options = options with { VoiceMinutes = 0 };
            Check((await router.Run("force_call", forced with { Id = "budget" }, token)).Status == "budget_exhausted", "zero budget gate");
            options = options with { VoiceMinutes = 10, RingAfterSeconds = 0, TimeoutSeconds = 1 };
            current = current with { Status = Status.Watching, Locked = false };
            Check((await router.Run("ask_user", request with { Id = "watching-timeout" }, token)).Status == "timeout" &&
                transport.Calls == 4, "watching prefers text and silence times out");
            options = options with { TimeoutSeconds = 60, RingAfterSeconds = 0 };
            transport.Response = new(true, "call-3", null, "Пользователь: да, продолжай", 12, "end_call");
            current = current with { Status = Status.Away, Locked = true };
            Check((await router.Run("ask_user", request with { Id = "away-auto" }, token)).Channel == "agentring_call", "automatic escalation when locked");
            Check(transport.LastContext is { } callContext && callContext.Contains("Сразу скажи главное") &&
                callContext.Contains("завершай звонок после ясного ответа") && !callContext.Contains("через 10 мин"),
                "voice prompt ends when resolved instead of suggesting the monthly budget");
            transport.FailCall = true;
            var unstable = forced with { Id = "network" };
            Check((await router.Run("force_call", unstable, token)).Status == "delivery_unknown", "ambiguous network error");
            Check((await router.Run("force_call", unstable, token)).Status == "delivery_unknown" && transport.Calls == 6, "ambiguous call isn't retried");
            await ReplyIntegration.Run(Path.Combine(folder, "reply-integration"), Check);
            await output.WriteLineAsync($"{assertions} scenarios passed.");
            return 0;
        }
        catch (Exception ex)
        {
            await output.WriteLineAsync($"FAIL after {assertions}: {ex}");
            return 1;
        }

        void Check(bool success, string name)
        {
            if (!success) throw new InvalidOperationException(name);
            assertions++;
        }
    }

    sealed class Fake : IContactChannel
    {
        public bool Available => true;
        public int Sent, Calls, ConcurrentCalls, MaximumConcurrent;
        public string? LastLink;
        public string? LastContext;
        public bool FailCall;
        public Func<IReadOnlyList<Reply>> Next = () => [];
        public CallResult Response = new(false, null, null, null, 0, null);
        public TaskCompletionSource? Hold;

        public Task<string> Send(string text, string? replyTo, CancellationToken ct)
        {
            LastLink = replyTo;
            return Task.FromResult($"message-{++Sent}");
        }

        public Task<IReadOnlyList<Reply>> ReadReplies(CancellationToken ct) => Task.FromResult(Next());

        public async Task<CallResult> Call(string reason, string context, CancellationToken ct)
        {
            LastContext = context;
            Calls++;
            ConcurrentCalls++;
            MaximumConcurrent = Math.Max(MaximumConcurrent, ConcurrentCalls);
            try
            {
                if (Hold is not null) await Hold.Task.WaitAsync(ct);
                if (FailCall) throw new RingException("Потеря соединения", true);
                return Response;
            }
            finally { ConcurrentCalls--; }
        }
    }
}
