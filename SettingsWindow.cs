using System.Drawing;
using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Pxl;

sealed class SettingsWindow : Form
{
    readonly Store store;
    readonly Func<Presence> getPresence;
    readonly Func<Status?> getManual;
    readonly Action<Status?> setManual;
    readonly Action<Settings> commit;
    readonly Func<bool> readStartup;
    readonly Func<bool> credentialAvailable;
    readonly FlowLayoutPanel nav = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
    readonly Panel body = new() { Dock = DockStyle.Fill };
    readonly List<Panel> pages = [];
    readonly List<FluentButton> tabs = [];
    readonly Label liveStatus = new();
    readonly Label liveReason = new();
    readonly Label budget = new();
    readonly ListBox history = new() { BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, IntegralHeight = false };
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly Label feedback = new() { AutoSize = false, TextAlign = ContentAlignment.MiddleLeft };
    readonly FluentSelect modes;
    Action? refreshClients;
    int clientPage;
    Settings settings;
    string[] events = [];
    int page;
    FluentPalette palette = FluentPalette.Resolve(false);

    public SettingsWindow(Icon icon, Settings settings, Store store, Func<Presence> getPresence,
        Func<Status?> getManual, Action<Status?> setManual, Action<Settings> commit, Func<bool> readStartup,
        Func<bool> credentialAvailable)
    {
        this.settings = settings;
        this.store = store;
        this.getPresence = getPresence;
        this.getManual = getManual;
        this.setManual = setManual;
        this.commit = commit;
        this.readStartup = readStartup;
        this.credentialAvailable = credentialAvailable;

        Text = "PXL Presence";
        Icon = icon;
        Font = new Font("Segoe UI", 10);
        MinimumSize = new Size(780, 555);
        Size = new Size(970, 705);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;

        var sidebar = new Panel { Dock = DockStyle.Left, Width = 205, Padding = new Padding(12, 8, 12, 12), Tag = "sidebar" };
        var brand = new Label
        {
            Text = "PXL Presence", Height = 47, Dock = DockStyle.Top, Padding = new Padding(13, 0, 0, 0),
            Font = new Font("Segoe UI Semibold", 13), TextAlign = ContentAlignment.MiddleLeft, Tag = "brand"
        };
        sidebar.Controls.Add(nav);
        sidebar.Controls.Add(brand);
        Controls.Add(body);
        Controls.Add(sidebar);

        var presence = NewPage("Присутствие", "\uE80F");
        var hero = new FluentCard { Height = 94, Padding = new Padding(16, 14, 16, 14) };
        liveStatus.Dock = DockStyle.Top;
        liveStatus.Height = 38;
        liveStatus.Font = new Font("Segoe UI Semibold", 21);
        liveReason.Dock = DockStyle.Fill;
        liveReason.Tag = "subtle";
        liveReason.AutoEllipsis = true;
        hero.Controls.Add(liveReason);
        hero.Controls.Add(liveStatus);
        Append(presence, hero);

        modes = new FluentSelect(["Автоматически", .. Enum.GetValues<Status>().Select(Tray.LabelFor)], IndexFor(getManual()), 205);
        modes.Changed += () => { setManual(modes.SelectedIndex == 0 ? null : (Status)(modes.SelectedIndex - 1)); RefreshData(); };
        Append(presence, Row("Режим присутствия", "Автоматическое определение или ручной статус", modes));
        var dnd = new FluentToggle(getManual() == Status.DND) { AccessibleName = "Не беспокоить" };
        dnd.CheckedChanged += (_, _) => { setManual(dnd.Checked ? Status.DND : null); RefreshData(); };
        Append(presence, Row("Не беспокоить", "Оставлять обращения в чате Codex", dnd));

        var contacts = NewPage("Связь", "\uE8BD");
        var credential = new FluentButton("Настроить ключ", 146);
        credential.Click += (_, _) => EditKey();
        Append(contacts, Row("AgentRing", "Сообщения и голосовые звонки", credential));
        budget.Height = 30;
        budget.Dock = DockStyle.Fill;
        budget.Margin = new Padding(0, 0, 0, 5);
        budget.TextAlign = ContentAlignment.MiddleLeft;
        budget.AutoEllipsis = true;
        budget.Padding = new Padding(5, 0, 0, 0);
        budget.Tag = "subtle";
        Append(contacts, budget);

        var call = new FluentToggle(settings.AutoCall) { AccessibleName = "Автоматический звонок" };
        var notify = new FluentToggle(settings.ImportantTexts) { AccessibleName = "Пересылка уведомлений" };
        Append(contacts, Row("Пересылка уведомлений", "Отправлять обновления на телефон по правилам присутствия", notify));
        Append(contacts, Row("Автоматический звонок", "Звонить по важному вопросу, если ПК заблокирован и нет ответа", call));
        var ring = Field(settings.RingAfterSeconds.ToString(), "Ожидание перед звонком", 105, 4);
        var timeout = Field(settings.TimeoutSeconds.ToString(), "Таймаут обращения MCP", 105, 4);
        var minutes = Field(settings.VoiceMinutes.ToString(), "Голосовой бюджет", 105, 3);
        Append(contacts, Row("Ожидание перед звонком", "Секунды после отправки сообщения", ring));
        Append(contacts, Row("Таймаут обращения MCP", "Общее время ожидания в секундах", timeout));
        Append(contacts, Row("Голосовой бюджет", "Минуты в месяц. 0 отключает звонки", minutes));

        var app = NewPage("Приложение", "\uE713");
        var startup = new FluentToggle(readStartup()) { AccessibleName = "Запускать при входе в Windows" };
        Append(app, Row("Запускать при входе в Windows", "Открывать PXL Presence в фоне", startup));
        var theme = new FluentSelect(["Как в Windows", "Светлая", "Тёмная"], settings.Theme == "Dark" ? 2 : settings.Theme == "Light" ? 1 : 0, 175);
        theme.Changed += () => ApplyTheme(Theme());
        Append(app, Row("Тема", "Оформление окна и меню трея", theme));
        var idle = Field(settings.IdleMinutes.ToString(), "Порог простоя", 105, 3);
        Append(app, Row("Порог простоя", "Минуты без ввода с клавиатуры или мыши", idle));

        clientPage = pages.Count;
        var clients = NewPage("Клиенты", "\uE8B7");
        BuildClients(clients);

        var log = NewPage("История", "\uE81C");
        var historyCard = new FluentCard { Height = 385, Padding = new Padding(14) };
        historyCard.Controls.Add(history);
        Append(log, historyCard);

        var contactsFooter = Footer(contacts);
        var appFooter = Footer(app);
        contactsFooter.Click += Save;
        appFooter.Click += Save;

        void Save(object? sender, EventArgs e)
        {
            try
            {
                int idleValue = ReadNumber(idle, 1, 180);
                int ringValue = ReadNumber(ring, 15, 1650);
                int limit = ReadNumber(timeout, 60, 1800);
                int voice = ReadNumber(minutes, 0, 600);
                if (call.Checked && ringValue + 45 > limit)
                    throw new ArgumentException("Оставь в таймауте хотя бы 45 секунд после ожидания до звонка.");
                var next = new Settings(idleValue, ringValue, limit, voice, startup.Checked, Theme(),
                    settings.Games, notify.Checked, call.Checked);
                commit(next);
                settings = next;
                ApplyTheme(settings.Theme);
                feedback.Text = "Настройки сохранены";
                RefreshData();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
            { MessageBox.Show(this, ex.Message, "PXL Presence", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        string Theme() => theme.SelectedIndex switch { 2 => "Dark", 1 => "Light", _ => "System" };

        timer.Tick += (_, _) =>
        {
            RefreshData();
            if (dnd.Checked != (this.getManual() == Status.DND)) dnd.SetQuietly(this.getManual() == Status.DND);
        };
        timer.Start();
        ApplyTheme(settings.Theme);
        Navigate(0);
        RefreshData();
    }

    TableLayoutPanel NewPage(string title, string glyph)
    {
        int index = pages.Count;
        var tab = new FluentButton(title, 179) { Glyph = glyph, Navigation = true, Margin = new Padding(0, 2, 0, 2) };
        tab.Click += (_, _) => Navigate(index);
        tabs.Add(tab);
        nav.Controls.Add(tab);
        var pageView = new Panel { Dock = DockStyle.Fill, Visible = false, AutoScroll = true, Padding = new Padding(24, 20, 25, 16) };
        var content = new TableLayoutPanel
        {
            ColumnCount = 1, RowCount = 0, Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, GrowStyle = TableLayoutPanelGrowStyle.AddRows
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pageView.Controls.Add(content);
        body.Controls.Add(pageView);
        pages.Add(pageView);
        Append(content, new Label
        {
            Text = title, Font = new Font("Segoe UI Semibold", 23), Height = 50, Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 7)
        });
        return content;
    }

    static void Append(TableLayoutPanel table, Control child)
    {
        int row = table.RowCount++;
        table.RowStyles.Add(new RowStyle(SizeType.Absolute, child.Height + child.Margin.Vertical));
        table.Controls.Add(child, 0, row);
    }

    FluentButton Footer(TableLayoutPanel table)
    {
        var row = new Panel { Height = 49, Dock = DockStyle.Fill };
        var save = new FluentButton("Сохранить", 130) { Dock = DockStyle.Right, Primary = true, TabStop = true };
        var message = new Label { AutoSize = false, Dock = DockStyle.Fill, Tag = "subtle", TextAlign = ContentAlignment.MiddleLeft };
        feedback.TextChanged += (_, _) => message.Text = feedback.Text;
        row.Controls.Add(message);
        row.Controls.Add(save);
        Append(table, row);
        return save;
    }

    static Panel Row(string title, string description, Control widget, Label? detail = null)
    {
        var card = new FluentCard { Height = 62 };
        var label = new Label { Text = title, Height = 22, Dock = DockStyle.Top, AutoEllipsis = true };
        var sub = detail ?? new Label();
        sub.Text = description;
        sub.Height = 21;
        sub.Dock = DockStyle.Fill;
        sub.Tag = "subtle";
        sub.AutoEllipsis = true;
        sub.Font = new Font("Segoe UI", 9);
        var right = new Panel { Dock = DockStyle.Right, Width = widget.Width + 24 };
        widget.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        widget.Location = new Point(8, (card.Height - widget.Height) / 2);
        right.Controls.Add(widget);
        var left = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 10, 7, 5) };
        left.Controls.Add(sub);
        left.Controls.Add(label);
        card.Controls.Add(left);
        card.Controls.Add(right);
        return card;
    }

    void BuildClients(TableLayoutPanel table)
    {
        var rows = new Dictionary<McpClient, (FluentToggle Choice, Label Detail)>();
        foreach (var client in Enum.GetValues<McpClient>())
        {
            var name = ClientSetup.Label(client);
            var toggle = new FluentToggle(false) { AccessibleName = $"Подключить {name}" };
            var detail = new Label();
            rows.Add(client, (toggle, detail));
            Append(table, Row(name, "", toggle, detail));
        }
        var footer = new Panel { Height = 49, Dock = DockStyle.Fill };
        var submit = new FluentButton("Подключить выбранные", 205) { Dock = DockStyle.Right, Primary = true, Enabled = false };
        var info = new Label
        {
            Text = "Выбери клиенты для подключения", Tag = "subtle", Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
        };
        footer.Controls.Add(info);
        footer.Controls.Add(submit);
        Append(table, footer);
        bool busy = false;
        foreach (var row in rows.Values) row.Choice.CheckedChanged += (_, _) => UpdateAction();

        refreshClients = () =>
        {
            if (busy) return;
            foreach (var (client, row) in rows) SetRow(row, ClientSetup.Inspect(client));
            UpdateAction();
        };
        submit.Click += async (_, _) =>
        {
            busy = true;
            var selected = rows.Where(pair => pair.Value.Choice.Enabled && pair.Value.Choice.Checked).ToArray();
            foreach (var row in rows.Values) row.Choice.Enabled = false;
            UpdateAction();
            info.Text = "Подключение…";
            bool allConnected = true;
            foreach (var (client, row) in selected)
            {
                var state = await Task.Run(() => ClientSetup.Connect(client));
                if (IsDisposed) return;
                SetRow(row, state);
                allConnected &= state == ClientState.Connected;
            }
            busy = false;
            foreach (var (client, row) in rows)
                if (!selected.Any(pair => pair.Key == client)) SetRow(row, ClientSetup.Inspect(client));
            info.Text = allConnected ? "Обнови сеанс выбранных клиентов" : "Проверь строки со статусом ошибки";
            UpdateAction();
        };

        void UpdateAction() => submit.Enabled = !busy && rows.Values.Any(row => row.Choice.Enabled && row.Choice.Checked);

        void SetRow((FluentToggle Choice, Label Detail) row, ClientState state)
        {
            row.Choice.SetQuietly(state == ClientState.Connected || (state == ClientState.ReadyToAdd && row.Choice.Checked));
            row.Choice.Enabled = state == ClientState.ReadyToAdd;
            row.Detail.Text = state switch
            {
                ClientState.Connected => "PXL Presence записан в настройках клиента",
                ClientState.Custom => "Найдена существующая запись с другой настройкой",
                ClientState.Unavailable => "Сначала установи Claude Code",
                ClientState.Invalid => "Не удалось проверить или обновить конфигурацию",
                _ => "Готов к подключению"
            };
        }
    }

    static FluentField Field(string text, string name, int width, int max) => new(text, width, max) { AccessibleName = name };

    static int ReadNumber(FluentField field, int min, int max) =>
        int.TryParse(field.Text, out int value) && value >= min && value <= max ? value
            : throw new ArgumentException($"{field.AccessibleName}: введи число от {min} до {max}.");

    static int IndexFor(Status? status) => status is Status selected ? (int)selected + 1 : 0;

    void Navigate(int index)
    {
        page = index;
        for (int i = 0; i < pages.Count; i++)
        {
            tabs[i].Current = i == index;
            tabs[i].Invalidate();
            pages[i].Visible = i == index;
        }
        pages[index].BringToFront();
        if (index == clientPage) refreshClients?.Invoke();
        RefreshData();
    }

    void RefreshData()
    {
        var p = getPresence();
        liveStatus.Text = Tray.LabelFor(p.Status);
        liveReason.Text = p.Reason + (p.Application is { Length: > 0 } app && !app.Equals("PXLPresence", StringComparison.OrdinalIgnoreCase)
            ? $"  ·  {app}{(p.Fullscreen ? "  ·  полный экран" : "")}" : "");
        modes.SelectQuietly(IndexFor(getManual()));
        try
        {
            if (page == 1)
            {
                var seconds = store.Usage(Router.Month());
                budget.Text = $"Использовано {seconds / 60}:{seconds % 60:00} из {settings.VoiceMinutes}:00  ·  " +
                    (credentialAvailable() ? "ключ сохранён" : "требуется ключ AgentRing");
            }
            if (page == pages.Count - 1)
            {
                var lines = store.History().TakeLast(60).Reverse().Select(e => $"{e.Time:dd.MM HH:mm}    {e.Type}    {e.Detail}").ToArray();
                if (events.SequenceEqual(lines)) return;
                events = lines;
                history.BeginUpdate();
                history.Items.Clear();
                history.Items.AddRange(lines);
                history.EndUpdate();
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { budget.Text = "История недоступна"; }
    }

    void EditKey()
    {
        using var dialog = new Form
        {
            Text = "Ключ AgentRing", StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(454, 160), Font = Font, Icon = Icon
        };
        var input = new FluentField("", 418, 300, secret: true) { Left = 18, Top = 54, AccessibleName = "Ключ AgentRing" };
        var label = new Label { Text = "Введи ключ из панели AgentRing", AutoSize = true, Left = 18, Top = 21 };
        var save = new FluentButton("Сохранить", 117) { Left = 18, Top = 108, Primary = true };
        var remove = new FluentButton("Удалить ключ", 125) { Left = 146, Top = 108 };
        save.Click += (_, _) =>
        {
            try { Credentials.Write(input.Text); input.Text = ""; dialog.Close(); }
            catch (Exception ex) when (ex is ArgumentException or System.ComponentModel.Win32Exception) { MessageBox.Show(dialog, ex.Message); }
        };
        remove.Click += (_, _) => { if (Credentials.Forget()) dialog.Close(); else MessageBox.Show(dialog, "Ключ удалить не удалось"); };
        dialog.Controls.AddRange([label, input, save, remove]);
        dialog.AcceptButton = save;
        ThemeControls(dialog, palette.Back);
        dialog.ShowDialog(this);
        RefreshData();
    }

    public void RefreshSystemTheme() { if (settings.Theme == "System") ApplyTheme(settings.Theme); }

    public void ApplyTheme(string preference)
    {
        bool dark = preference == "Dark" || (preference == "System" && Tray.SystemDark());
        palette = FluentPalette.Resolve(dark);
        ThemeControls(this, palette.Back);
        int value = dark ? 1 : 0;
        _ = DwmSetWindowAttribute(Handle, 20, ref value, sizeof(int));
        int corners = 2;
        _ = DwmSetWindowAttribute(Handle, 33, ref corners, sizeof(int));
    }

    void ThemeControls(Control control, Color inherited)
    {
        Color bg = control.Tag is "surface" ? palette.Surface : inherited;
        control.BackColor = bg;
        control.ForeColor = control.Tag is "subtle" ? palette.Subtle : palette.Front;
        if (control is IFluentControl styled) styled.Theme(palette);
        foreach (Control child in control.Controls) ThemeControls(child, bg);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }

    [DllImport("dwmapi")] static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int count);
}

interface IFluentControl { void Theme(FluentPalette palette); }

sealed class FluentCard : Panel
{
    public FluentCard()
    {
        Dock = DockStyle.Fill;
        Margin = new Padding(0, 0, 0, 8);
        Tag = "surface";
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); UpdateCorners(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); UpdateCorners(); }

    void UpdateCorners()
    {
        var previous = Region;
        float radius = 7f * DeviceDpi / 96f;
        if (Width > radius * 2 && Height > radius * 2)
        {
            using var path = TrayGlyph.Rounded(new RectangleF(0, 0, Width, Height), radius);
            Region = new Region(path);
        }
        else Region = null;
        previous?.Dispose();
    }
}

class FluentButton : Button, IFluentControl
{
    FluentPalette palette = FluentPalette.Resolve(false);
    bool hover;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Primary { get; init; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Navigation { get; init; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool Current { get; set; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal string? Glyph { get; init; }
    protected virtual bool Chevron => false;

    public FluentButton(string text, int width)
    {
        Text = text;
        Width = width;
        Height = 38;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        TabStop = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }

    public void Theme(FluentPalette current) { palette = current; Invalidate(); }
    protected FluentPalette CurrentPalette => palette;
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var rect = TrayGlyph.Rounded(new RectangleF(1, 1, Width - 3, Height - 3), 5);
        var background = Primary ? (Enabled ? palette.Accent : palette.Hover) :
            Current || hover ? palette.Hover : Navigation ? BackColor : palette.Surface;
        using var fill = new SolidBrush(background);
        g.FillPath(fill, rect);
        if (Focused || (!Navigation && !Primary))
        {
            using var stroke = new Pen(Focused ? palette.Accent : palette.Stroke);
            g.DrawPath(stroke, rect);
        }
        if (Current && Navigation)
        {
            using var marker = new SolidBrush(palette.Accent);
            using var markerShape = TrayGlyph.Rounded(new RectangleF(2, 9, 3, Height - 18), 1.5f);
            g.FillPath(marker, markerShape);
        }
        Color ink = !Enabled ? palette.Subtle : Primary ? (palette.Accent.GetBrightness() > .5 ? Color.FromArgb(20, 20, 20) : Color.White) : palette.Front;
        if (Glyph is not null)
        {
            using var symbol = new Font("Segoe Fluent Icons", 12);
            TextRenderer.DrawText(g, Glyph, symbol, new Rectangle(12, 0, 26, Height), ink, TextFormatFlags.VerticalCenter);
        }
        int left = Glyph is not null ? 41 : 11;
        TextRenderer.DrawText(g, Text, Font, new Rectangle(left, 0, Width - left - (Chevron ? 27 : 7), Height),
            ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
            (!Navigation && !Chevron ? TextFormatFlags.HorizontalCenter : TextFormatFlags.Left));
        if (Chevron)
        {
            using var pen = new Pen(palette.Subtle, 1.3f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            var cy = Height / 2f;
            g.DrawLines(pen, [new PointF(Width - 17, cy - 2), new PointF(Width - 13, cy + 2), new PointF(Width - 9, cy - 2)]);
        }
    }
}

sealed class FluentSelect(string[] options, int selected, int width) : FluentButton(options[selected], width)
{
    public int SelectedIndex { get; private set; } = selected;
    public event Action? Changed;
    protected override bool Chevron => true;

    public void SelectQuietly(int index)
    {
        if (SelectedIndex == index) return;
        SelectedIndex = index;
        Text = options[index];
        Invalidate();
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        var menu = new ContextMenuStrip
        {
            Renderer = new FluentMenuRenderer(CurrentPalette), BackColor = CurrentPalette.Surface, Font = Font, Padding = new Padding(4)
        };
        for (int i = 0; i < options.Length; i++)
        {
            int choice = i;
            var item = new ToolStripMenuItem(options[i]) { ForeColor = CurrentPalette.Front, Checked = i == SelectedIndex, Padding = new Padding(3) };
            item.Click += (_, _) =>
            {
                if (choice == SelectedIndex) return;
                SelectQuietly(choice);
                Changed?.Invoke();
            };
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => { if (!IsDisposed) BeginInvoke(menu.Dispose); else menu.Dispose(); };
        menu.Show(this, new Point(0, Height));
    }
}

sealed class FluentToggle : CheckBox, IFluentControl
{
    FluentPalette palette = FluentPalette.Resolve(false);
    public FluentToggle(bool value)
    {
        Checked = value;
        Size = new Size(51, 31);
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
    }
    public void Theme(FluentPalette value) { palette = value; Invalidate(); }
    public void SetQuietly(bool value)
    {
        AutoCheck = false;
        try { Checked = value; }
        finally { AutoCheck = true; }
    }
    protected override void OnCheckedChanged(EventArgs e)
    {
        Invalidate();
        if (AutoCheck) base.OnCheckedChanged(e);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var pill = TrayGlyph.Rounded(new RectangleF(4, 5, Width - 9, Height - 11), 9);
        using var fill = new SolidBrush(Checked ? palette.Accent : palette.Hover);
        g.FillPath(fill, pill);
        using var pen = new Pen(Focused ? palette.Accent : Checked ? palette.Accent : palette.Subtle);
        g.DrawPath(pen, pill);
        using var thumb = new SolidBrush(Checked ? (palette.Accent.GetBrightness() > .5 ? palette.Back : Color.White) : palette.Subtle);
        g.FillEllipse(thumb, Checked ? Width - 21 : 8, 9, 12, 12);
    }
}

sealed class FluentField : Panel, IFluentControl
{
    readonly TextBox input;
    FluentPalette palette = FluentPalette.Resolve(false);
    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string Text { get => input?.Text ?? ""; set { if (input is not null) input.Text = value ?? ""; } }

    public FluentField(string text, int width, int max, bool secret = false)
    {
        Size = new Size(width, 35);
        Padding = new Padding(10, 7, 10, 0);
        DoubleBuffered = true;
        input = new TextBox { BorderStyle = BorderStyle.None, Dock = DockStyle.Top, Text = text, MaxLength = max, UseSystemPasswordChar = secret };
        Controls.Add(input);
        input.Enter += (_, _) => Invalidate();
        input.Leave += (_, _) => Invalidate();
        MouseDown += (_, _) => input.Focus();
    }

    public void Theme(FluentPalette value)
    {
        palette = value;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = TrayGlyph.Rounded(new RectangleF(1, 1, Width - 3, Height - 3), 5);
        using var fill = new SolidBrush(palette.Surface);
        using var stroke = new Pen(input.Focused ? palette.Accent : palette.Stroke);
        e.Graphics.FillPath(fill, path);
        e.Graphics.DrawPath(stroke, path);
    }
}
