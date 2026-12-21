using System.Net;
using System.Text.Json;
using Dapper;
using SignalLab;
using Xunit;

/// <summary>覆盖旧配置升级、时间预算、回执授权和重试开关，不连接真实推送平台。</summary>
public sealed class PushRetryTests
{
    private const string Token = "demo-user-token";
    private const string Secret = "mock-only-SecretKey";
    private const string Serial = "a0123456789abcde";
    private static readonly PushResult Timeout = new("unknown", "请求超时，受理状态未知", true);

    /// <summary>旧令牌直接采用新默认值，所有等待均从上次结束开始计时。</summary>
    [Theory]
    [InlineData("signal", 5, 1, 3)]
    [InlineData("settle", 10, 5, 15)]
    public void 重试受次数有效期和开关约束(string kind, int timeout, int first, int second)
    {
        var options = Store.Read<PushPlusSettings>("{}").Options;
        Assert.Equal(timeout, options.Timing(kind).Timeout);
        DesktopMessage Item(int n, long end = 300000) => new() { Kind = kind, Attempt = n, Expires = end };
        Assert.Equal(1000L + first * 1000, options.RetryAt(Item(1), Timeout, 1000));
        Assert.Equal(1000L + second * 1000, options.RetryAt(Item(2), Timeout, 1000));
        Assert.Null(options.RetryAt(Item(3), Timeout, 1000));
        Assert.Null(options.RetryAt(Item(1, 1000 + first * 1000), Timeout, 1000));
        Assert.Null(options.RetryAt(Item(1), new("submitted", "已受理"), 1000));
        Assert.Null((options with { AutoRetry = false }).RetryAt(Item(1), Timeout, 1000));
        Assert.Null((options with { RetryUnknown = false }).RetryAt(Item(1), Timeout, 1000));
        Assert.NotNull((options with { RetryUnknown = false }).RetryAt(Item(1), new("failed", "DNS", true), 1000));
        Assert.NotNull((options with { Signal = new(1, [1,2,3,4,5]) }).RetryAt(new() { Attempt = 5, Kind = "signal", Expires = 30000 }, Timeout, 1000));
    }

    /// <summary>自定义代理禁止夹带凭据，异常输入不会进入保存配置。</summary>
    [Fact]
    public void 校验网络和密钥设置()
    {
        var options = new PushOptions { Network = "custom", Proxy = "http://127.0.0.1:7890" };
        using var handler = options.Validate().CreateHandler();
        Assert.True(handler.UseProxy);
        Assert.NotNull(handler.Proxy);
        using var direct = (options with { Network = "direct" }).Validate().CreateHandler();
        Assert.False(direct.UseProxy);
        Assert.False(direct.AllowAutoRedirect);
        Assert.Throws<ArgumentException>(() => (options with { Proxy = "http://user:pw@localhost:9000" }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { Signal = new(31, []) }).Validate());
        Assert.Throws<ArgumentException>(() => (options with { Settle = new(10, [1,2,3,4,5,6]) }).Validate());
        var user = new PushPlusSettings().Change("save", Token).Change("enable");
        options = options with { Track = true };
        Assert.Throws<ArgumentException>(() => user.Configure(options, null, false));
        var active = user.Configure(options, Secret, false);
        Assert.DoesNotContain(Secret, Store.Pack(active));
        Assert.DoesNotContain(active.SecretCipher, Store.Pack(active.Status()));
        Assert.True(active.Change("disable").Status().SecretConfigured);
        Assert.False(active.Change("save", Token).Status().SecretConfigured);
        Assert.False(active.Configure(options with { Track = false }, null, true).Status().SecretConfigured);
    }

    /// <summary>模拟发送、换取临时凭据及回执查询，确认敏感请求只到指定地址。</summary>
    private sealed class MockPlatform(params int[] results) : HttpMessageHandler
    {
        public int Authorizations { get; private set; }
        public int Queries { get; private set; }
        public int Sends { get; private set; }
        /// <summary>按测试给定的返回序列模拟登录过期、等待、成功、失败。</summary>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("www.pushplus.plus", request.RequestUri!.Host);
            object reply;
            if (request.RequestUri.AbsolutePath == "/send")
            {
                Sends++;
                reply = new { code = 200, data = Serial };
            }
            else if (request.RequestUri.AbsolutePath == "/api/common/openApi/getAccessKey")
            {
                Authorizations++;
                var json = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal(Token, json.GetProperty("token").GetString());
                Assert.Equal(Secret, json.GetProperty("secretKey").GetString());
                reply = new { code = 200, data = new { accessKey = "test-key-" + Authorizations, expiresIn = 7200 } };
            }
            else
            {
                Assert.Equal("/api/open/message/sendMessageResult?shortCode=" + Serial, request.RequestUri.PathAndQuery);
                Assert.Equal("test-key-" + Authorizations, request.Headers.GetValues("access-key").Single());
                var status = results[Queries++];
                reply = new { code = status >= 100 ? status : 200, data = new { status, errorMessage = Secret } };
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(Store.Pack(reply)) };
        }
    }

    /// <summary>回执轮询复用临时凭据，无论状态如何均不重复推送。</summary>
    [Fact]
    public async Task 回执查询独立刷新授权()
    {
        var fake = new MockPlatform(302, 0, 1, 2, 3, 403);
        using var http = new HttpClient(fake);
        var user = new PushPlusSettings().Change("save", Token).Change("enable").Configure(new() { Track = true }, Secret, false);
        var result = await new PushPlusClient(http).SendAsync(new() { Channel = "pushplus", Kind = "signal", Expires = Engine.Now + 10000 }, user, default);
        Assert.Equal(Serial, result.ShortCode);
        var client = new PushReceiptClient(http);
        Assert.True((await client.QueryAsync(user, Serial, default)).Again);
        Assert.True((await client.QueryAsync(user, Serial, default)).Again);
        Assert.Equal("delivered", (await client.QueryAsync(user, Serial, default)).State);
        var rejected = await client.QueryAsync(user, Serial, default);
        Assert.Equal("rejected", rejected.State);
        Assert.DoesNotContain(Secret, rejected.Detail);
        Assert.False((await client.QueryAsync(user, Serial, default)).Again);
        Assert.Equal(2, fake.Authorizations);
        Assert.Equal(1, fake.Sends);
    }
}
