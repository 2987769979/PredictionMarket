using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using Dapper;

namespace SignalLab;

/// <summary>浏览器只获取配置状态，不提供令牌查询接口。</summary>
public sealed record PushPlusStatus(bool Configured, bool Enabled, string? Warning);

/// <summary>微信一对一推送配置。库中只保存绑定当前 Windows 用户的 DPAPI 密文。</summary>
public sealed class PushPlusSettings
{
    public const string Channel = "pushplus";
    public bool Enabled { get; init; }
    public string Cipher { get; init; } = "";
    public string? Warning { get; init; }

    /// <summary>首次部署或移除令牌后，微信通道默认停用。</summary>
    public static PushPlusSettings Load(MySqlConnection db, MySqlTransaction? tx = null, bool editing = false)
    {
        // 入队和令牌变更按同一行串行，防止旧事务在更换令牌后插入待发消息。
        var json = tx == null ? db.Get(Channel) : db.ExecuteScalar<string>(
            "SELECT v FROM settings WHERE k='pushplus' " + (editing ? "FOR UPDATE" : "FOR SHARE"), transaction: tx);
        return json == null ? new() : Store.Read<PushPlusSettings>(json);
    }

    /// <summary>只向已登录的管理员返回开关及可公开的错误提示。</summary>
    public PushPlusStatus Status() => new(Cipher.Length > 0, Enabled && Cipher.Length > 0, Warning);

    /// <summary>只有明确的微信测试可以在自动推送关闭时发送。</summary>
    public bool Accepts(string kind) => Cipher.Length > 0 && (kind == "test" || Enabled);

    /// <summary>令牌变更后先停用，待用户测试并确认接收账号，再开启自动发送。</summary>
    public PushPlusSettings Change(string action, string? token = null)
    {
        if (action == "save")
        {
            var value = token?.Trim();
            if (string.IsNullOrEmpty(value) || value.Length > 256 || value.Any(c => c < 33 || c > 126)
                || value.Contains("://"))
                throw new ArgumentException("请粘贴 PushPlus 令牌本身，不要填写网址、空格或中文");
            var bytes = Encoding.UTF8.GetBytes(value);
            try
            {
                return new() { Cipher = Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)) };
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return action switch
        {
            "clear" => new(),
            "enable" when Cipher.Length > 0 => new() { Enabled = true, Cipher = Cipher },
            "enable" => throw new ArgumentException("请先保存 PushPlus 令牌"),
            "disable" => new() { Cipher = Cipher },
            _ => throw new ArgumentException("未知微信推送操作")
        };
    }

    /// <summary>只在实际发送前还原令牌，禁止将明文传给 API 的返回值或日志。</summary>
    internal string OpenToken()
    {
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(Cipher), null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>与取消待发任务一起提交，避免旧消息转发给新令牌对应的用户。</summary>
    public void Save(MySqlConnection db, MySqlTransaction tx)
    {
        db.Put(Channel, Store.Pack(this), tx);
        if (!Enabled) QueueStore.Cancel(db, tx, pushPlus: true);
        db.Log("微信推送", Warning ?? (Cipher.Length == 0 ? "已清除令牌" : Enabled ? "已开启自动推送" : "令牌已保存，自动推送关闭"), tx);
    }
}

/// <summary>只记录可公开的投递结果，不保留第三方原始响应或请求正文。</summary>
public sealed record PushResult(string Status, string Detail, bool Retry = false, bool Suspend = false);

/// <summary>通过 HTTPS JSON 调用一对一消息接口，固定接收渠道为 PushPlus 微信公众号。</summary>
public sealed class PushPlusClient(HttpClient http)
{
    /// <summary>按平台返回码分类。200 代表异步受理，不能据此断言微信已送达。</summary>
    private static PushResult Interpret(int code) => code switch
    {
        200 => new("submitted", "PushPlus 已受理"),
        900 => new("failed", "账号受限，请在 PushPlus 检查发送额度（900）", Suspend: true),
        903 => new("failed", "令牌无效，请重新保存（903）", Suspend: true),
        905 => new("failed", "请先在 PushPlus 完成实名认证（905）", Suspend: true),
        999 => new("failed", "消息参数校验失败（999）"),
        500 => new("failed", "PushPlus 暂时不可用（500）", Retry: true),
        _ => new("failed", $"PushPlus 未受理（{code}），请检查平台配置")
    };

    /// <summary>沿用原消息过期时间。仅明确失败的瞬时错误允许重试，响应丢失时防止重复提醒。</summary>
    public async Task<PushResult> SendAsync(DesktopMessage item, PushPlusSettings options, CancellationToken ct)
    {
        var remaining = item.Expires - Engine.Now;
        if (remaining <= 0) return new("expired", "已过期");
        if (item.Channel != PushPlusSettings.Channel || !options.Accepts(item.Kind))
            return new("skipped", "微信推送已关闭或未配置");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter((int)Math.Min(remaining, 7000L));
        string token;
        try { token = options.OpenToken(); }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return new("failed", "当前 Windows 用户无法读取令牌，请重新保存", Suspend: true);
        }
        // 运行异常只发通用提示，原始异常和本地路径不离开本机。
        var content = item.Kind == "health" ? "行情服务发生异常，请在本机查看运行日志。" : item.Body;
        try
        {
            using var response = await http.PostAsJsonAsync("https://www.pushplus.plus/send",
                new { token, title = item.Title, content, channel = "wechat", template = "txt", timestamp = item.Expires },
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                return new("failed", $"PushPlus HTTP {status}", Retry: status is 502 or 503);
            }
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            if (body.RootElement.ValueKind == JsonValueKind.Object &&
                body.RootElement.TryGetProperty("code", out var value) && int.TryParse(value.ToString(), out var code))
                return Interpret(code);
            return new("failed", "响应缺少状态码，请核对微信");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("failed", "请求超时，受理状态未知，请核对微信");
        }
        catch (HttpRequestException e)
        {
            var offline = e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError;
            return new("failed", "无法连接 PushPlus，请检查本机网络", Retry: offline);
        }
        catch (JsonException) { return new("failed", "响应异常，受理状态未知，请核对微信"); }
    }
}
