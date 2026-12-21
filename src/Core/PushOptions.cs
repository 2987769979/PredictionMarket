using System.Net;

namespace SignalLab;

/// <summary>等待秒数从上一次失败结束时算起，数组长度就是允许追加的重试次数。</summary>
public sealed record PushTiming(int Timeout, int[] Delays)
{
    /// <summary>限制单次等待和队列长度，避免越过投递租约或无限重发。</summary>
    public void Check()
    {
        if (Timeout is < 1 or > 30 || Delays == null || Delays.Length > 5 || Delays.Any(n => n is < 1 or > 300))
            throw new ArgumentException("微信超时为 1–30 秒，最多重试 5 次，每次间隔 1–300 秒");
    }
}

/// <summary>微信专用设置。未升级过的旧账号自动获得相同的默认值，不改变桌面重试或行情网络。</summary>
public sealed record PushOptions
{
    public string Network { get; init; } = "system";
    public string Proxy { get; init; } = "";
    public bool AutoRetry { get; init; } = true;
    public bool RetryUnknown { get; init; } = true;
    public bool RateLimit { get; init; } = true;
    public int DailyLimit { get; init; } = 200;
    public bool Track { get; init; }
    public PushTiming Signal { get; init; } = new(5, [1, 3]);
    public PushTiming Settle { get; init; } = new(10, [5, 15]);

    /// <summary>代理仅支持无凭据的服务地址，避免把账号密码保存到可回显的字段。</summary>
    public PushOptions Validate()
    {
        if (Network is not ("system" or "direct" or "custom") || Signal == null || Settle == null ||
            DailyLimit is < 1 or > 2000)
            throw new ArgumentException("请检查网络模式、重试设置及每日请求上限（1–2000）");
        Signal.Check();
        Settle.Check();
        if (Network != "custom") return this with { Proxy = "" };
        if (Proxy is not { Length: > 0 and <= 256 } || !Uri.TryCreate(Proxy, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "socks5") || uri.Host.Length == 0 || uri.Port < 1
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || uri.AbsolutePath != "/")
            throw new ArgumentException("代理请使用 HTTP、HTTPS 或 SOCKS5 地址和端口，不含账号、密码或路径");
        return this with { Proxy = uri.GetLeftPart(UriPartial.Authority) };
    }

    /// <summary>测试和健康告警沿用结算参数，发送时仍受自己的原始有效期约束。</summary>
    public PushTiming Timing(string kind) => kind == "signal" ? Signal : Settle;

    /// <summary>只有瞬时问题和允许补发的未知结果才继续，一旦受理或超过截止时间立即停止。</summary>
    public long? RetryAt(DesktopMessage message, PushResult result, long now)
    {
        var delays = Timing(message.Kind).Delays;
        if (!AutoRetry || !result.Retry || result.Suspend || result.Status is not ("failed" or "unknown")
            || (result.Status == "unknown" && !RetryUnknown) || message.Attempt < 1 || message.Attempt > delays.Length)
            return null;
        long next = now + delays[message.Attempt - 1] * 1000L;
        return next < message.Expires ? next : null;
    }

    /// <summary>每条通道仅访问固定 HTTPS 主机，禁用重定向及 Cookie，切换线路时释放旧连接池。</summary>
    public SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = Network != "direct",
        Proxy = Network == "custom" ? new WebProxy(Proxy) : null,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
}
