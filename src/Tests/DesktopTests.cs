using SignalLab;
using Xunit;

/// <summary>验证双通道配置、测试发送和业务投递资格。</summary>
public sealed class DesktopTests
{
    /// <summary>新装及升级沿用相同默认值，手动关闭和两个独立开关必须可完整保存。</summary>
    [Fact]
    public void 桌面选项可持久化()
    {
        var settings = new DesktopSettings();
        Assert.Equal(new[] { "native", "floating" }, settings.Targets());
        Assert.Equal(24, settings.HistoryHours);
        Assert.Equal(30, settings.FloatSeconds);
        var custom = settings with { Native = false, HistoryHours = 168, FloatSeconds = 0, TopMost = false, Countdown = false, Sound = false };
        custom.Check();
        Assert.Equal(custom, Store.Read<DesktopSettings>(Store.Pack(custom)));
    }

    /// <summary>两种通知独立开关，测试指定通道也不得绕过停用状态。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void 开关组合决定实际投递方式(bool native, bool floating)
    {
        var options = new DesktopSettings(native, floating);
        Assert.Equal(native, options.Targets().Contains("native"));
        Assert.Equal(floating, options.Targets().Contains("floating"));
        Assert.Equal(native ? new[] { "native" } : Array.Empty<string>(), options.Targets("native"));
        Assert.Equal(floating ? new[] { "floating" } : Array.Empty<string>(), options.Targets("floating"));
        Assert.Throws<ArgumentException>(() => options.Targets("other"));
    }

    /// <summary>限制系统历史过期时间和悬浮窗定时范围。</summary>
    [Theory]
    [InlineData(0, 30)]
    [InlineData(169, 30)]
    [InlineData(24, -1)]
    [InlineData(24, 4)]
    public void 不允许无效显示时间(int hours, int seconds) =>
        Assert.Throws<ArgumentException>(() => new DesktopSettings(HistoryHours: hours, FloatSeconds: seconds).Check());

    /// <summary>暂停只影响方向，关闭通道阻止该通道所有类型的待发消息。</summary>
    [Theory]
    [InlineData("signal", false, true)]
    [InlineData("settle", true, false)]
    [InlineData("health", true, false)]
    [InlineData("test", true, true)]
    [InlineData("other", false, false)]
    public void 领取后重新核对业务开关(string kind, bool whenPaused, bool whenAlertsAndSettleOff)
    {
        var message = new DesktopMessage { Kind = kind, Channel = "floating" };
        Assert.Equal(whenPaused, message.Allowed(new(), new(Paused: true)));
        Assert.Equal(whenAlertsAndSettleOff, message.Allowed(new(), new(Alerts: false, Settle: false)));
        Assert.False(message.Allowed(new(Floating: false), new()));
    }
}
