using SignalLab;
using System.Diagnostics;

/// <summary>管理当前会话的悬浮提醒，沿主屏工作区右边缘从上到下排列。</summary>
internal sealed class NoticeStack : IDisposable
{
    private readonly List<FloatingNotice> cards = [];
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 400 };
    private DesktopSettings display = new();

    /// <summary>窗口倒计时独立于网络和数据库查询，避免重连时卡住关闭按钮。</summary>
    public NoticeStack()
    {
        timer.Tick += (_, _) =>
        {
            if (cards.Count == 0) return;
            foreach (var c in cards.ToArray()) c.Tick();
            Layout();
        };
        timer.Start();
    }

    /// <summary>禁用悬浮通道立即收起所有提醒，其他设置在新消息到达时应用。</summary>
    public void Configure(DesktopSettings options)
    {
        display = options;
        if (!options.Floating) foreach (var c in cards.ToArray()) c.Close();
        else foreach (var c in cards) c.TopMost = options.TopMost;
    }

    /// <summary>同一预测窗口未关闭时原位显示结算；相同消息重试不产生第二张卡片。</summary>
    public void Show(DesktopMessage message)
    {
        if (cards.Any(c => c.MessageId == message.Id)) return;
        var card = message.Kind == "settle" ? cards.Find(c => c.IsPrediction && c.Target == message.Target) : null;
        if (card == null)
        {
            card = new FloatingNotice();
            var added = card;
            added.FormClosed += (_, _) => cards.Remove(added);
            added.CycleRequested += () => { if (cards.Remove(added)) cards.Add(added); Layout(); };
        }
        else cards.Remove(card);
        card.Render(message, display);
        cards.Insert(0, card);
        try { Layout(); }
        catch { cards.Remove(card); card.Dispose(); throw; }
    }

    /// <summary>高度不足时折叠溢出卡片，保留手动关闭的提醒并允许轮换查看。</summary>
    private void Layout()
    {
        var screen = Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.WorkingArea;
        int y = screen.Top + 16, shown = 0;
        foreach (var card in cards)
        {
            if (shown > 0 && y + card.Height > screen.Bottom - 12)
            {
                if (card.Visible) card.Hide();
                continue;
            }
            var point = new Point(screen.Right - card.Width - 16, y);
            if (card.Location != point) card.Location = point;
            if (!card.Visible) card.Show();
            y += card.Height + 12;
            shown++;
        }
        for (var i = 0; i < shown; i++) cards[i].SetOverflow(cards.Count - shown);
    }

    /// <summary>释放窗口资源和 UI 计时器。</summary>
    public void Dispose() { timer.Dispose(); foreach (var c in cards.ToArray()) c.Dispose(); }
}

/// <summary>无焦点的 Windows 原生窗体。显示时不抢占键盘，允许单独固定或手动关闭。</summary>
internal sealed class FloatingNotice : Form
{
    private readonly Label brand = new(), title = new(), body = new(), time = new();
    private readonly Button close = new(), pin = new(), details = new(), cycle = new();
    private readonly Panel accent = new(), progress = new();
    private DesktopMessage current = new();
    private DesktopSettings options = new();
    private long deadline;
    private bool pinned;
    public long MessageId => current.Id;
    public long Target => current.Target;
    public bool IsPrediction => current.Kind == "signal";
    public event Action? CycleRequested;
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x08000000 | 0x80; return cp; } // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
    }

    /// <summary>初始化高分屏友好的固定布局，右上角关闭，底部提供详情和停留操作。</summary>
    public FloatingNotice()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        ForeColor = Color.FromArgb(21, 43, 61);
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9);
        ClientSize = new Size(Px(404), Px(232));
        void Place(Control c, int x, int y, int w, int h)
        {
            c.SetBounds(Px(x), Px(y), Px(w), Px(h));
            if (c is Label l) { l.UseMnemonic = false; l.TextAlign = ContentAlignment.MiddleLeft; l.AutoEllipsis = true; }
            if (c is Button b)
            {
                b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0;
                b.Cursor = Cursors.Hand; b.UseMnemonic = false;
            }
            Controls.Add(c);
        }
        Place(accent, 0, 0, 5, 232);
        Place(brand, 20, 9, 270, 24);
        Place(close, 359, 5, 36, 30);
        Place(title, 19, 36, 365, 31);
        Place(body, 20, 73, 362, 74);
        Place(time, 20, 148, 362, 24);
        Place(cycle, 15, 184, 112, 32);
        Place(pin, 165, 184, 112, 32);
        Place(details, 288, 184, 95, 32);
        Place(progress, 5, 228, 399, 4);
        brand.Font = new Font(Font.FontFamily, 9, FontStyle.Bold);
        title.Font = new Font(Font.FontFamily, 13, FontStyle.Bold);
        body.ForeColor = Color.FromArgb(61, 80, 99);
        body.TextAlign = ContentAlignment.TopLeft;
        close.Text = "×"; close.AccessibleName = "关闭通知";
        close.Font = new Font("Segoe UI", 14);
        close.Click += (_, _) => Close();
        details.Text = "查看详情"; details.ForeColor = Color.White;
        details.Click += (_, _) => Program.Open(current.DetailsUrl);
        cycle.Click += (_, _) => CycleRequested?.Invoke();
        pin.Click += (_, _) => { pinned = !pinned; ResetDeadline(); };
        Paint += (_, e) => e.Graphics.DrawRectangle(Pens.LightGray, 0, 0, Width - 1, Height - 1);
    }

    /// <summary>将设计尺寸转换为设备像素。</summary>
    private int Px(int n) => LogicalToDeviceUnits(n);

    /// <summary>根据剩余提醒数量决定是否显示轮换按钮。</summary>
    public void SetOverflow(int count)
    {
        cycle.Visible = count > 0;
        if (count > 0) cycle.Text = $"另 {count} 条 · 切换";
    }

    /// <summary>更新内容与主题，保留用户对本张卡片的固定选择。</summary>
    public void Render(DesktopMessage item, DesktopSettings settings)
    {
        var wasPinned = MessageId != 0 && pinned;
        current = item;
        options = settings;
        pinned = wasPinned || options.FloatSeconds == 0;
        TopMost = options.TopMost;
        Text = "Signal Lab · " + item.Title;
        var category = item.Kind switch { "settle" => "窗口结算", "health" => "运行告警", "test" => "通知测试", _ => "方向预测" };
        brand.Text = "SIGNAL LAB    /    " + category;
        title.Text = item.Title;
        body.Text = item.Body;
        var tint = item.Title.Contains("冲突") || item.Kind == "health" ? Color.FromArgb(184, 100, 14) :
            item.Title.Contains('跌') ? Color.FromArgb(191, 60, 81) :
            item.Title.Contains('涨') ? Color.FromArgb(8, 134, 95) : Color.FromArgb(8, 115, 128);
        accent.BackColor = progress.BackColor = details.BackColor = brand.ForeColor = title.ForeColor = tint;
        ResetDeadline();
    }

    /// <summary>0 秒模式默认保持到关闭，也能临时恢复 30 秒后自动收起。</summary>
    private void ResetDeadline()
    {
        deadline = Environment.TickCount64 + 1000L * (options.FloatSeconds == 0 ? 30 : options.FloatSeconds);
        pin.Text = pinned ? "恢复定时关闭" : "保持显示";
        Tick();
    }

    /// <summary>预测倒计时使用校准时钟，窗体的自动关闭使用单调时钟。</summary>
    public void Tick()
    {
        var ms = deadline - Environment.TickCount64;
        if (!pinned && ms <= 0) { Close(); return; }
        var left = Target + Engine.Step - Engine.Now;
        var status = pinned ? "手动关闭" : $"{(ms + 999) / 1000} 秒后关闭";
        var expired = IsPrediction && left <= 0;
        if (IsPrediction && options.Countdown && left > 0)
        {
            long secs = (left + 999) / 1000;
            status = $"窗口剩余 {secs / 60:00}:{secs % 60:00}    ·    " + status;
        }
        time.Text = expired ? "窗口已结束    ·    " + status : status;
        time.ForeColor = expired ? Color.DimGray : Color.FromArgb(84, 104, 125);
        progress.Visible = !pinned;
        if (!pinned) progress.Width = (int)(Px(399) * ms / ((options.FloatSeconds == 0 ? 30 : options.FloatSeconds) * 1000L));
    }

    /// <summary>销毁窗体持有的字体，长时间运行不累积 GDI 对象。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            brand.Font.Dispose(); title.Font.Dispose(); close.Font.Dispose(); Font.Dispose();
        }
        base.Dispose(disposing);
    }
}
