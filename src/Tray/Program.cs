using System.Diagnostics;
using System.Media;
using SignalLab;

/// <summary>桌面会话中的本地提醒进程。数据库和退避在后台运行，窗口仅在 UI 线程创建。</summary>
internal static class Program
{
    /// <summary>保证每个登录会话只运行一个托盘。--history 只读检查本应用仍可见的系统通知编号。</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--history"])
        {
            Console.WriteLine(Store.Pack(NativeToast.History()));
            return;
        }
        using var mutex = new Mutex(true, @"Local\SignalLab.Tray" + (Store.Validation ? ".Validation" : ""), out var first);
        if (!first) return;
        ApplicationConfiguration.Initialize();
        using var context = new ApplicationContext();
        using var menu = new ContextMenuStrip();
        using var stack = new NoticeStack();
        using var dispatcher = new Control();
        _ = dispatcher.Handle;
        using var stop = new CancellationTokenSource();
        menu.Items.Add("打开 Signal Lab", null, (_, _) => Open());
        menu.Items.Add("消息通知设置", null, (_, _) => Open(Home + "#notifications"));
        menu.Items.Add("退出桌面通知", null, (_, _) => context.ExitThread());
        using var icon = new NotifyIcon { Icon = SystemIcons.Information, Text = "Signal Lab · BTC 预测实验室", Visible = true, ContextMenuStrip = menu };
        icon.DoubleClick += (_, _) => Open();
        _ = Task.Run(() => Pump(dispatcher, stack, icon, stop.Token));
        Application.Run(context);
        stop.Cancel(); icon.Visible = false;
        try { using var db = Store.Open(); db.Put("tray", "0"); } catch (Exception) {/* 数据库不可用时由心跳超时判断。 */}
    }

    private static string Home => Store.Validation ? "http://127.0.0.1:5289/" : "http://127.0.0.1:5288/";

    /// <summary>只打开本应用生成的本机地址，不接受通知正文中的外部链接。</summary>
    internal static void Open(string? url = null)
    {
        if (url != null && !url.StartsWith(Home, StringComparison.Ordinal)) return;
        try { Process.Start(new ProcessStartInfo(url ?? Home) { UseShellExecute = true }); }
        catch (Exception ex) { LogFailure(ex); }
    }

    /// <summary>仅记录异常类别和错误码，不写入凭据或通知正文。</summary>
    private static void LogFailure(Exception e)
    {
        try
        {
            Directory.CreateDirectory(Store.Home);
            File.AppendAllText(Path.Combine(Store.Home, "tray-errors.log"), $"{DateTime.Now:O} {e.GetType().Name} 0x{e.HResult:X8} {e.StackTrace}\n");
        }
        catch (IOException) {/* 避免诊断信息阻断投递。 */}
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>定时校准托盘、监控 Worker，配置生效无需重启或打开后台网页。</summary>
    private static async Task Pump(Control ui, NoticeStack stack, NotifyIcon icon, CancellationToken ct)
    {
        long beat = 0;
        bool offline = false;
        DesktopSettings? previous = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using (var db = Store.Open())
                {
                    if (Engine.Now - beat >= 10000)
                    {
                        if (long.TryParse(db.Get("clock"), out var offset)) Engine.Sync(offset);
                        beat = Engine.Now; db.Put("tray", beat.ToString());
                        var stale = long.TryParse(db.Get("worker"), out var worker) && beat - worker > 60000;
                        if (stale && !offline && Policy.Load(db).Alerts)
                        {
                            db.Log("异常", "行情后台超过一分钟没有心跳");
                            QueueStore.Enqueue(db, null, "health", beat, beat + 120000, "Signal Lab · 行情后台离线", "超过一分钟没有收到后台心跳，请重新运行启动脚本。");
                        }
                        offline = stale;
                    }
                    var settings = DesktopSettings.Load(db);
                    if (previous != settings)
                    {
                        await ui.InvokeAsync(() =>
                        {
                            stack.Configure(settings);
                            icon.Text = "Signal Lab · BTC 预测实验室";
                        }, ct);
                        previous = settings;
                    }
                    // 一次循环可发完同一窗口的两个通道，失败任务在数据库中另行调度。
                    for (int i = 0; i < 6 && !ct.IsCancellationRequested; i++)
                    {
                        var item = QueueStore.Claim(db);
                        if (item == null) break;
                        await Deliver(db, item, ui, stack, ct);
                    }
                }
                await Task.Delay(650, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                LogFailure(e); previous = null;
                await ui.InvokeAsync(() => { icon.Text = "Signal Lab · 通知服务重连中"; }, ct);
                await Task.Delay(4000, ct);
            }
        }
    }

    /// <summary>重新核对暂停及通道设置；已成功投递的另一种提醒不会再次响铃。</summary>
    private static async Task Deliver(MySqlConnector.MySqlConnection db, DesktopMessage item, Control ui, NoticeStack stack, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var policy = Policy.Load(db);
        var options = DesktopSettings.Load(db);
        string status = "submitted", result = "";
        try
        {
            if (!item.Allowed(options, policy)) { status = "skipped"; result = "已停用或暂停"; }
            else await ui.InvokeAsync(() =>
            {
                if (Engine.Now >= item.Expires) { status = "expired"; result = "已过期"; return; }
                if (item.Kind == "signal" && Engine.Now < item.Target) { status = "skipped"; result = "尚未到目标窗口"; return; }
                bool sound = options.Sound && !item.AlreadySounded;
                if (item.Channel == "native")
                {
                    NativeToast.Show(item, options, sound);
                    result = "已提交 Windows";
                }
                else
                {
                    stack.Configure(options);
                    stack.Show(item);
                    result = "已显示悬浮窗";
                    if (sound) try { SystemSounds.Asterisk.Play(); } catch (Exception e) { LogFailure(e); }
                }
            }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogFailure(ex); status = "failed";
            result = ex is InvalidOperationException ? ex.Message : $"投递失败 · {ex.GetType().Name} 0x{ex.HResult:X8}";
        }
        QueueStore.Complete(db, item, status, result, (int)clock.ElapsedMilliseconds, policy.Retries);
    }
}
