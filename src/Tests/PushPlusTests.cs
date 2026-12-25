using SignalLab;
using System.Net;
using System.Text.Json;
using Xunit;

/// <summary>只使用模拟 HTTP 响应，不需要微信账号或真实令牌。</summary>
public sealed class PushPlusTests
{
    private const string Demo = "test-only-do-not-use";

    /// <summary>捕获请求格式，在内存中构造响应，禁止连接外部服务。</summary>
    private sealed class FakeHttp(int code) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public JsonElement Payload { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://www.pushplus.plus/send", request.RequestUri?.AbsoluteUri);
            Payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            if (code == -1) throw new TaskCanceledException();
            if (code == -2) throw new HttpRequestException(HttpRequestError.NameResolutionError);
            return new(HttpStatusCode.OK) { Content = new StringContent(code == 0 ? "invalid json" : Store.Pack(new { code, msg = Demo, data = Demo })) };
        }
    }

    /// <summary>测试环境用的时效内消息，通道为 PushPlus。</summary>
    private static DesktopMessage Message(string kind = "signal", long? expires = null, string title = "测试") => new()
    {
        Kind = kind,
        Channel = "pushplus",
        Expires = expires ?? Engine.Now + 60000,
        Title = title,
        Body = "测试内容 & 中文"
    };

    /// <summary>直接核对微信请求中的标题，旧策略、分级提醒和重试均不改写共享消息或正文。</summary>
    [Theory]
    [InlineData("signal", "BTCUSDT · 预测涨", "预测涨")]
    [InlineData("signal", "【普通提醒】BTCUSDT · 预测跌", "预测跌")]
    [InlineData("signal", "【重点提醒】BTCUSDT · 预测涨", "预测涨")]
    [InlineData("signal", "BTCUSDT · ⚠ 涨跌冲突", "⚠ 涨跌冲突")]
    [InlineData("settle", "BTCUSDT · 结算下跌", "结算下跌")]
    [InlineData("settle", "【普通提醒】BTCUSDT · 结算上涨", "结算上涨")]
    [InlineData("settle", "【重点提醒】BTCUSDT · 结算平盘（判输）", "结算平盘（判输）")]
    [InlineData("signal", "预测跌", "预测跌")]
    [InlineData("test", "Signal Lab · 微信推送测试", "Signal Lab · 微信推送测试")]
    [InlineData("health", "Signal Lab · 数据源异常", "Signal Lab · 数据源异常")]
    public async Task 仅精简微信预测和结算标题(string kind, string original, string expected)
    {
        var fake = new FakeHttp(200);
        using var http = new HttpClient(fake);
        var client = new PushPlusClient(http);
        var settings = new PushPlusSettings().Change("save", Demo).Change("enable");
        var message = Message(kind, title: original);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await client.SendAsync(message, settings, default);
            Assert.Equal(expected, fake.Payload.GetProperty("title").GetString());
            Assert.Equal(PushPlusClient.Content(message), fake.Payload.GetProperty("content").GetString());
            Assert.Equal(original, message.Title);
        }
    }

    /// <summary>令牌加密、状态脱敏、替换后恢复默认关闭，清除后禁止自动投递。</summary>
    [Fact]
    public void 凭据生命周期和默认关闭()
    {
        var initial = new PushPlusSettings();
        Assert.Throws<ArgumentException>(() => initial.Change("enable"));
        Assert.Throws<ArgumentException>(() => initial.Change("save", "   "));
        Assert.Throws<ArgumentException>(() => initial.Change("save", "https://example.org"));
        var saved = initial.Change("save", Demo);
        Assert.True(saved.Status().Configured);
        Assert.False(saved.Enabled);
        Assert.DoesNotContain(Demo, Store.Pack(saved));
        Assert.DoesNotContain(saved.Cipher, Store.Pack(saved.Status()));
        var active = saved.Change("enable");
        Assert.True(active.Enabled);
        Assert.False(active.Change("save", Demo).Enabled);
        Assert.False(active.Change("disable").Enabled);
        Assert.False(active.Change("clear").Status().Configured);
    }

    /// <summary>微信单独运行，桌面测试不产生外发任务，关闭自动推送后仍能主动测试。</summary>
    [Fact]
    public void 微信与桌面独立投递()
    {
        var saved = new PushPlusSettings().Change("save", Demo);
        var active = saved.Change("enable");
        var off = new DesktopSettings(false, false);
        Assert.Empty(QueueStore.Targets(off, saved, "signal"));
        Assert.Equal(new[] { "pushplus" }, QueueStore.Targets(off, active, "signal"));
        Assert.Equal(new[] { "pushplus" }, QueueStore.Targets(new(), saved, "test", "pushplus"));
        Assert.Equal(new[] { "native", "floating" }, QueueStore.Targets(new(), active, "test"));
        Assert.Equal(new[] { "native", "floating", "pushplus" }, QueueStore.Targets(new(), active, "settle"));
        Assert.False(Message().Permitted(new(Paused: true)));
        Assert.False(Message("settle").Permitted(new(Settle: false)));
        Assert.False(Message("health").Permitted(new(Alerts: false)));
    }

    /// <summary>所有外部错误都使用脱敏提示，令牌只在发往固定地址的 POST 正文中出现。</summary>
    [Theory]
    [InlineData(200, "submitted", false, false)]
    [InlineData(900, "failed", false, true)]
    [InlineData(903, "failed", false, true)]
    [InlineData(905, "failed", false, true)]
    [InlineData(999, "failed", false, false)]
    [InlineData(500, "failed", true, false)]
    [InlineData(0, "unknown", true, false)]
    [InlineData(-1, "unknown", true, false)]
    [InlineData(-2, "failed", true, false)]
    public async Task 平台受理与失败分类(int code, string expected, bool retry, bool suspend)
    {
        var fake = new FakeHttp(code);
        using var http = new HttpClient(fake);
        var message = Message();
        var settings = new PushPlusSettings().Change("save", Demo).Change("enable");
        var result = await new PushPlusClient(http).SendAsync(message, settings, default);
        Assert.Equal(expected, result.Status);
        Assert.Equal(retry, result.Retry);
        Assert.Equal(suspend, result.Suspend);
        Assert.DoesNotContain(Demo, result.Detail);
        Assert.Null(result.ShortCode);
        Assert.Equal(Demo, fake.Payload.GetProperty("token").GetString());
        Assert.Equal("wechat", fake.Payload.GetProperty("channel").GetString());
        Assert.Equal("txt", fake.Payload.GetProperty("template").GetString());
        Assert.Equal(message.Expires, fake.Payload.GetProperty("timestamp").GetInt64());
        Assert.Equal(message.Body, fake.Payload.GetProperty("content").GetString());
        Assert.False(fake.Payload.TryGetProperty("topic", out _));
    }

    /// <summary>禁用与过期时不发请求，告警不泄露本机异常原文。</summary>
    [Fact]
    public async Task 拦截无效消息并隐藏内部错误()
    {
        var fake = new FakeHttp(200);
        using var http = new HttpClient(fake);
        var client = new PushPlusClient(http);
        var saved = new PushPlusSettings().Change("save", Demo);
        Assert.Equal("skipped", (await client.SendAsync(Message(), saved, default)).Status);
        Assert.Equal("expired", (await client.SendAsync(Message(expires: 1), saved.Change("enable"), default)).Status);
        Assert.Equal(0, fake.Calls);
        var alert = Message("health");
        await client.SendAsync(alert, saved.Change("enable"), default);
        Assert.NotEqual(alert.Body, fake.Payload.GetProperty("content").GetString());
    }
}
