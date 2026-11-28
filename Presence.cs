using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Windows.Media;
using Windows.Media.Control;

namespace Pxl;

enum Status { Unknown, Active, Away, Idle, Watching, Gaming, DND }

record Settings(int IdleMinutes = 10, int RingAfterSeconds = 300, int TimeoutSeconds = 900,
    int VoiceMinutes = 10, bool AutoStart = false, string Theme = "System",
    string Games = "",
    bool ImportantTexts = true, bool AutoCall = true);

record Presence(Status Status, string Reason, bool? Locked, int? IdleSeconds,
    string? Application, bool Fullscreen, bool GameRunning, string Media);
record Signals(bool? Locked, int? IdleSeconds, string? App, bool Fullscreen, bool GameRunning,
    bool ForegroundGame, string Media, bool MediaForeground);

static class Classifier
{
    public static Presence Decide(Signals s, Settings settings, Status? manual)
    {
        var (status, reason) = (s, manual) switch
        {
            (_, Status.DND) => (Status.DND, "Включён режим «Не беспокоить»"),
            ({ Locked: true }, _) => (Status.Away, "Сеанс Windows заблокирован"),
            ({ Locked: null }, null) => (Status.Unknown, "Состояние блокировки недоступно"),
            (_, Status value) => (value, "Статус выбран вручную"),
            ({ ForegroundGame: true }, _) => (Status.Gaming, "Известная игра на переднем плане"),
            ({ Media: "video", MediaForeground: true }, _) => (Status.Watching, "Видео воспроизводится на переднем плане"),
            ({ IdleSeconds: null }, _) => (Status.Unknown, "Время последнего ввода недоступно"),
            ({ IdleSeconds: int idle }, _) when idle < settings.IdleMinutes * 60 => (Status.Active, "Недавний ввод"),
            ({ Media: "ambiguous", MediaForeground: true }, _) => (Status.Unknown, "Тип активного медиа не определён"),
            _ => (Status.Idle, "Длительное отсутствие ввода")
        };
        return new(status, reason, s.Locked, s.IdleSeconds, s.App, s.Fullscreen, s.GameRunning, s.Media);
    }
}

sealed class Monitor : IDisposable
{
    readonly System.Windows.Forms.Timer timer = new() { Interval = 2000 };
    readonly Native.WinEvent callback;
    readonly HashSet<string> desktop = new(StringComparer.OrdinalIgnoreCase) { "explorer", "dwm", "lockapp", "logonui" };
    GlobalSystemMediaTransportControlsSessionManager? media;
    List<GlobalSystemMediaTransportControlsSession> sessions = [];
    readonly IntPtr hook;
    readonly Control control;
    bool disposed;
    AppIdentity? currentApp;
    DateTime nextGameCheck;
    bool gameRunning;
    bool? observedLock;
    readonly GameDetection games = new();

    public event Action<Signals>? Updated;
    public Settings Settings { get; set; } = new();

    public Monitor(Control control)
    {
        this.control = control;
        callback = (_, _, _, _, _, _, _) => QueueRefresh();
        hook = Native.SetWinEventHook(3, 3, IntPtr.Zero, callback, 0, 0, 0);
        timer.Tick += (_, _) => Refresh();
    }

    public async void Start()
    {
        timer.Start();
        Refresh();
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (disposed) return;
            media = manager;
            manager.SessionsChanged += SessionsChanged;
            BindSessions();
            Refresh();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { }
    }

    void SessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        QueueRefresh(rebind: true);
    }

    void PlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        QueueRefresh();
    }

    void QueueRefresh(bool rebind = false)
    {
        if (disposed || !control.IsHandleCreated) return;
        try
        {
            control.BeginInvoke(() =>
            {
                if (disposed) return;
                if (rebind) BindSessions();
                Refresh();
            });
        }
        catch (InvalidOperationException) { }
    }

    void BindSessions()
    {
        foreach (var session in sessions) session.PlaybackInfoChanged -= PlaybackChanged;
        sessions = media?.GetSessions().ToList() ?? [];
        foreach (var session in sessions) session.PlaybackInfoChanged += PlaybackChanged;
    }

    public void Refresh()
    {
        var locked = observedLock ?? Native.Locked();
        var lastInput = new Native.LastInput { Size = (uint)Marshal.SizeOf<Native.LastInput>() };
        int? idle = Native.GetLastInputInfo(ref lastInput) ? (int)(unchecked((uint)Environment.TickCount - lastInput.Tick) / 1000) : null;
        var window = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(window, out var pid);
        if (currentApp?.Pid != pid)
        {
            currentApp = null;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                currentApp = new(pid, process.ProcessName);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        var app = currentApp?.Name;
        bool fullscreen = app is not null && !desktop.Contains(app) && IsFullscreen(window);
        var title = (fullscreen || IsBrowser(app)) ? WindowTitle(window) : "";
        bool youtubeMusic = title.Contains("YouTube Music", StringComparison.OrdinalIgnoreCase);
        bool youtubeVideo = title.Contains("YouTube", StringComparison.OrdinalIgnoreCase) && !youtubeMusic;
        bool pip = IsBrowser(app) && (title.Contains("Picture-in-Picture", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("Картинка в картинке", StringComparison.OrdinalIgnoreCase));
        if (DateTime.UtcNow >= nextGameCheck)
        {
            nextGameCheck = DateTime.UtcNow.AddSeconds(25);
            gameRunning = games.Running(Settings.Games);
        }
        bool playingGame = games.IsGame(pid, app, Settings.Games);

        var mediaType = "none";
        bool mediaForeground = false;
        foreach (var session in sessions)
        {
            try
            {
                var playback = session.GetPlaybackInfo();
                if (playback?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
                var source = session.SourceAppUserModelId;
                bool matches = app is not null &&
                    (source.Contains(app, StringComparison.OrdinalIgnoreCase) ||
                    (app.Equals("vlc", StringComparison.OrdinalIgnoreCase) && source.Contains("videolan", StringComparison.OrdinalIgnoreCase)) ||
                    (app.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                     source.Contains("ZuneVideo", StringComparison.OrdinalIgnoreCase)));
                var kind = playback.PlaybackType switch
                {
                    MediaPlaybackType.Music => "music",
                    MediaPlaybackType.Video when matches && youtubeMusic => "music",
                    MediaPlaybackType.Video => "video",
                    MediaPlaybackType.Image => "none",
                    _ when matches && (pip || (fullscreen && (IsVideoPlayer(app) || youtubeVideo))) => "video",
                    _ => "ambiguous"
                };
                if (kind == "none") continue;
                if (matches && kind == "video")
                {
                    mediaType = kind;
                    mediaForeground = true;
                    break;
                }
                if (mediaType == "none" || (matches && !mediaForeground))
                {
                    mediaType = kind;
                    mediaForeground = matches;
                }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        if (mediaType == "none" && fullscreen && (IsVideoPlayer(app) || IsBrowser(app)))
        {
            mediaType = "ambiguous";
            mediaForeground = true;
        }
        Updated?.Invoke(new(locked, idle, app, fullscreen, playingGame || gameRunning, playingGame, mediaType, mediaForeground));
    }

    public void ObserveLock(bool locked)
    {
        observedLock = locked;
        Refresh();
    }

    static string WindowTitle(IntPtr window)
    {
        var title = new StringBuilder(512);
        Native.GetWindowText(window, title, title.Capacity);
        return title.ToString();
    }

    static bool IsBrowser(string? app) => app?.ToLowerInvariant() is "chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi";

    static bool IsVideoPlayer(string? app) => app?.ToLowerInvariant() is "vlc" or "mpc-hc" or "mpc-hc64" or "mpv" or "moviesandtv";

    static bool IsFullscreen(IntPtr window)
    {
        if (window == IntPtr.Zero || !Native.GetWindowRect(window, out var r)) return false;
        var monitor = Native.MonitorFromWindow(window, 2);
        var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
        if (!Native.GetMonitorInfo(monitor, ref info)) return false;
        var m = info.Bounds;
        return r.Left <= m.Left + 2 && r.Top <= m.Top + 2 && r.Right >= m.Right - 2 && r.Bottom >= m.Bottom - 2;
    }

    public void Dispose()
    {
        disposed = true;
        timer.Dispose();
        if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
        if (media is not null) media.SessionsChanged -= SessionsChanged;
        foreach (var session in sessions) session.PlaybackInfoChanged -= PlaybackChanged;
    }

    record AppIdentity(uint Pid, string Name);
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct LastInput { public uint Size, Tick; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct MonitorInfo { public int Size; public Rect Bounds, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    struct WtsLevel
    {
        public uint SessionId, State;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 33)] public string Station;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string User;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 18)] public string Domain;
        public long Logon, Connect, Disconnect, LastInput, Now;
        public uint Incoming, Outgoing, IncomingFrames, OutgoingFrames, IncomingCompressed, OutgoingCompressed;
    }
    [StructLayout(LayoutKind.Sequential)] struct WtsInfo { public uint Level; public WtsLevel Data; }

    public static bool? Locked()
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, -1, 25, out var buffer, out var size)) return null;
        try
        {
            var offset = Marshal.OffsetOf<WtsInfo>(nameof(WtsInfo.Data)).ToInt32() + 8;
            if (size < offset + 4 || Marshal.ReadInt32(buffer) != 1) return null;
            return Marshal.ReadInt32(buffer, offset) switch { 0 => true, 1 => false, _ => null };
        }
        finally { WTSFreeMemory(buffer); }
    }

    public delegate void WinEvent(IntPtr hook, uint evt, IntPtr window, int id, int child, uint thread, uint time);
    [DllImport("user32")] public static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr window, StringBuilder title, int size);
    [DllImport("user32")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32")] public static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32")] public static extern bool UnhookWinEvent(IntPtr handle);
    [DllImport("wtsapi32", CharSet = CharSet.Unicode)] static extern bool WTSQuerySessionInformation(IntPtr server, int session, int info, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32")] static extern void WTSFreeMemory(IntPtr buffer);
}
