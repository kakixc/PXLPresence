using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Pxl;

sealed class Tray : IDisposable
{
    const string RunName = "PXL Presence";
    readonly Store store = new(Program.Folder);
    readonly Control dispatcher = new();
    readonly NotifyIcon icon = new() { Text = "PXL Presence" };
    readonly ContextMenuStrip menu = new() { Padding = new Padding(5), Font = new Font("Segoe UI", 10) };
    readonly Icon appIcon = TrayGlyph.Create();
    readonly Dictionary<Status, Icon> stateIcons = Enum.GetValues<Status>().ToDictionary(status => status, status => TrayGlyph.Create(status));
    readonly ToolStripLabel menuTitle = new("PXL Presence") { Font = new Font("Segoe UI Semibold", 11), TextAlign = ContentAlignment.MiddleLeft };
    readonly ToolStripLabel menuStatus = new() { TextAlign = ContentAlignment.MiddleLeft };
    readonly SessionWindow session;
    readonly Monitor monitor;
    readonly PipeServer server;
    readonly CancellationTokenSource replyRecovery = new();
    readonly AgentRing channel = new();
    volatile Settings settings;
    volatile Presence current = new(Status.Unknown, "Ожидание данных Windows", null, null, null, false, false, "none");
    Status? manual;
    Signals? last;
    SettingsWindow? window;
    bool initializing = true;

    public Tray(bool show)
    {
        settings = Load();
        _ = dispatcher.Handle;
        session = new(dispatcher.Handle);
        session.Changed += locked => monitor?.ObserveLock(locked);
        monitor = new(dispatcher) { Settings = settings };
        monitor.Updated += UpdatePresence;
        var router = new Router(store, channel, () => current, () => settings);
        server = new((name, args, ct) => Mcp.Dispatch(name, args, router, () => current, ct));
        server.Start();
        _ = Task.Run(() => router.RecoverReplies(replyRecovery.Token));

        var modes = new ToolStripMenuItem("Выбрать статус");
        modes.DropDownItems.Add("Автоматически", null, (_, _) => SetManual(null));
        foreach (var status in Enum.GetValues<Status>())
            modes.DropDownItems.Add(LabelFor(status), null, (_, _) => SetManual(status));
        menuTitle.Margin = new Padding(12, 5, 12, 0);
        menuStatus.Margin = new Padding(12, 0, 12, 4);
        menu.Items.Add(menuTitle);
        menu.Items.Add(menuStatus);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Открыть настройки", null, (_, _) => Open());
        menu.Items.Add(modes);
        var quiet = menu.Items.Add("Не беспокоить", null, (_, _) => SetManual(manual == Status.DND ? null : Status.DND));
        foreach (var item in menu.Items.OfType<ToolStripMenuItem>().Concat(modes.DropDownItems.OfType<ToolStripMenuItem>()))
            item.Padding = new Padding(4, 3, 9, 3);
        menu.Opening += (_, _) =>
        {
            menuStatus.Text = LabelFor(current.Status);
            ApplyMenuTheme(modes.DropDown);
            ((ToolStripMenuItem)quiet).Checked = manual == Status.DND;
            ((ToolStripMenuItem)modes.DropDownItems[0]).Checked = manual is null;
            foreach (var status in Enum.GetValues<Status>())
                ((ToolStripMenuItem)modes.DropDownItems[(int)status + 1]).Checked = manual == status;
        };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Application.ExitThread());
        menu.Items[^1].Padding = new Padding(4, 3, 9, 3);
        icon.ContextMenuStrip = menu;
        icon.Icon = stateIcons[Status.Unknown];
        icon.Visible = true;
        icon.MouseClick += (_, args) => { if (args.Button == MouseButtons.Left) Open(); };
        SystemEvents.UserPreferenceChanged += PreferenceChanged;

        dispatcher.BeginInvoke(() =>
        {
            if (show) Open();
            monitor.Start();
        });
    }

    internal void RequestOpen()
    {
        if (dispatcher.IsDisposed) return;
        try { dispatcher.BeginInvoke(Open); }
        catch (InvalidOperationException) { }
    }

    Settings Load()
    {
        try
        {
            if (File.Exists(store.SettingsPath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(store.SettingsPath), Json.Options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new();
    }

    void SetManual(Status? value)
    {
        manual = value;
        if (last is not null) UpdatePresence(last);
    }

    void UpdatePresence(Signals signals)
    {
        last = signals;
        var next = Classifier.Decide(signals, settings, manual);
        if (initializing || next.Status != current.Status || next.Reason != current.Reason)
        {
            initializing = false;
            try { store.Log("Статус", $"{LabelFor(next.Status)} · {next.Reason}"); }
            catch (Exception ex) when (ex is IOException or JsonException) { }
            icon.Text = $"PXL Presence · {LabelFor(next.Status)}";
            icon.Icon = stateIcons[next.Status];
        }
        current = next;
    }

    void Open()
    {
        if (window is not null)
        {
            window.WindowState = FormWindowState.Normal;
            Reveal(window);
            return;
        }

        var view = new SettingsWindow(appIcon, settings, store, () => current, () => manual, SetManual, SaveSettings,
            Startup, () => channel.Available);
        window = view;
        view.FormClosed += (_, _) => window = null;
        view.Show();
        Reveal(view);
    }

    static void Reveal(Form view)
    {
        // A launcher can apply SW_HIDE to the tray process's first ShowWindow call.
        ShowWindow(view.Handle, 5);
        view.Activate();
    }

    [DllImport("user32")] static extern bool ShowWindow(IntPtr window, int command);

    void SaveSettings(Settings value)
    {
        SetStartup(value.AutoStart);
        Store.Atomic(store.SettingsPath, value);
        settings = value;
        monitor.Settings = value;
        monitor.Refresh();
        store.Log("Настройки", "Изменения сохранены");
    }

    void PreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (dispatcher.IsDisposed) return;
        try { dispatcher.BeginInvoke(() => window?.RefreshSystemTheme()); }
        catch (InvalidOperationException) { }
    }

    internal static bool SystemDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    void ApplyMenuTheme(ToolStripDropDown statusMenu)
    {
        bool dark = settings.Theme == "Dark" || (settings.Theme == "System" && SystemDark());
        var palette = FluentPalette.Resolve(dark);
        var renderer = new FluentMenuRenderer(palette);
        menu.Renderer = statusMenu.Renderer = renderer;
        menu.BackColor = statusMenu.BackColor = palette.Surface;
        foreach (var item in menu.Items.Cast<ToolStripItem>().Concat(statusMenu.Items.Cast<ToolStripItem>()))
            item.ForeColor = item == menuStatus ? palette.Subtle : palette.Front;
    }
    internal static string LabelFor(Status value) => value switch
    {
        Status.Active => "За компьютером",
        Status.Away => "Компьютер заблокирован",
        Status.Idle => "Нет активности",
        Status.Watching => "Смотрю видео",
        Status.Gaming => "В игре",
        Status.DND => "Не беспокоить",
        _ => "Статус неизвестен"
    };

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static bool Startup()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunName) is string;
    }
    static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
        else key.DeleteValue(RunName, throwOnMissingValue: false);
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= PreferenceChanged;
        window?.Dispose();

        replyRecovery.Cancel();
        server.Dispose();
        monitor.Dispose();
        session.Dispose();
        icon.Dispose();
        menu.Dispose();
        foreach (var stateIcon in stateIcons.Values) stateIcon.Dispose();
        appIcon.Dispose();
        dispatcher.Dispose();
    }

}

sealed class SessionWindow : NativeWindow, IDisposable
{
    public event Action<bool>? Changed;
    public SessionWindow(IntPtr handle)
    {
        AssignHandle(handle);
        WTSRegisterSessionNotification(handle, 0);
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x02B1 && m.WParam.ToInt64() is 7 or 8) Changed?.Invoke(m.WParam.ToInt64() == 7);
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        WTSUnRegisterSessionNotification(Handle);
        ReleaseHandle();
    }

    [DllImport("wtsapi32")] static extern bool WTSRegisterSessionNotification(IntPtr window, uint flags);
    [DllImport("wtsapi32")] static extern bool WTSUnRegisterSessionNotification(IntPtr window);
}
