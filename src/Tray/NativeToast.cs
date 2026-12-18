using Microsoft.Win32;
using SignalLab;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Xml.Linq;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

/// <summary>使用桌面应用专属 AUMID 发布 WinRT Toast。点击采用 HTTP 协议打开已鉴权的本机详情。</summary>
internal static class NativeToast
{
    private static readonly string AppId = Store.Validation ? "SignalLab.Desktop.Validation" : "SignalLab.Desktop";
    private static ToastNotifier? notifier;

    /// <summary>仅在当前用户下登记本应用名称和图标，不修改任何系统通知开关或勿扰模式。</summary>
    private static ToastNotifier Register()
    {
        var logo = Path.Combine(Store.Home, "SignalLab.png");
        Directory.CreateDirectory(Store.Home);
        if (!File.Exists(logo))
        {
            using var img = new Bitmap(96, 96);
            using var g = Graphics.FromImage(img);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(8, 126, 121));
            using var pen = new Pen(Color.White, 6) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(pen, new Point[] { new(13, 48), new(30, 48), new(39, 19), new(54, 77), new(65, 48), new(83, 48) });
            img.Save(logo, ImageFormat.Png);
        }
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
        key.SetValue("DisplayName", Store.Validation ? "Signal Lab · 测试" : "Signal Lab");
        key.SetValue("IconUri", logo);
        key.SetValue("IconBackgroundColor", "0");
        // 仅使用协议激活，固定占位 CLSID 让非打包桌面程序的通知具备独立历史身份。
        key.SetValue("CustomActivator", Store.Validation ? "{828222BB-1AC2-42F9-A091-0E3CD1178168}" : "{B1FC10AD-563D-4D75-A99A-AB039F10C96E}");
        return ToastNotificationManager.CreateToastNotifier(AppId);
    }

    /// <summary>构建安全 XML，策略名称可能含 &amp;、小于号或表情，禁止直接拼入模板。</summary>
    internal static string Payload(DesktopMessage m, bool sound)
    {
        var url = m.DetailsUrl;
        var text = m.Body.Length > 500 ? string.Concat(m.Body.EnumerateRunes().Take(450)) + "…" : m.Body;
        var root = new XElement("toast", new XAttribute("activationType", "protocol"), new XAttribute("launch", url),
            new XElement("visual", new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", m.Title), new XElement("text", text))),
            new XElement("actions", new XElement("action", new XAttribute("content", "查看详情"), new XAttribute("activationType", "protocol"), new XAttribute("arguments", url))));
        if (!sound) root.Add(new XElement("audio", new XAttribute("silent", "true")));
        return root.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>按消息 ID 去重；保留期和实时信号的入队时限相互独立。</summary>
    public static void Show(DesktopMessage m, DesktopSettings options, bool sound)
    {
        var sender = notifier ??= Register();
        try
        {
            var setting = sender.Setting;
            if (setting != NotificationSetting.Enabled)
                throw new InvalidOperationException("系统未允许 Signal Lab 通知 · " + setting);
        }
        catch (System.Runtime.InteropServices.COMException e) when (e.HResult == unchecked((int)0x80070490))
        {
            // 新注册的身份可能尚无设置行。首次提交仍由 Windows 执行用户的系统通知策略。
        }
        var xml = new XmlDocument();
        xml.LoadXml(Payload(m, sound));
        var toast = new ToastNotification(xml)
        {
            Group = "SignalLab",
            Tag = m.Id.ToString("X"),
            ExpirationTime = DateTimeOffset.Now.AddHours(options.HistoryHours),
            ExpiresOnReboot = false
        };
        sender.Show(toast);
    }

    /// <summary>诊断仅返回本应用仍在通知中心的消息编号，避免读取其他程序的通知内容。</summary>
    public static long[] History() => ToastNotificationManager.History.GetHistory(AppId)
        .Where(x => x.Group == "SignalLab").Select(x => Convert.ToInt64(x.Tag, 16)).ToArray();
}
