using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MySqlConnector;
using Dapper;

namespace SignalLab;

/// <summary>浏览器只获取配置状态，不提供令牌查询接口。</summary>
public sealed record PushPlusStatus(bool Configured, bool Enabled, string? Warning, PushOptions Options, bool SecretConfigured);

/// <summary>微信一对一推送配置。库中只保存绑定当前 Windows 用户的 DPAPI 密文。</summary>
public sealed record PushPlusSettings
{
    public const string Channel = "pushplus";
    public bool Enabled { get; init; }
    public string Cipher { get; init; } = "";
    public string? Warning { get; init; }
    public PushOptions Options { get; init; } = new();
    public string SecretCipher { get; init; } = "";

    /// <summary>禁止日志通过记录类型的默认字符串展开加密字段。</summary>
    public override string ToString() => "PushPlusSettings";

    /// <summary>首次部署或移除令牌后，微信通道默认停用。</summary>
    public static PushPlusSettings Load(MySqlConnection db, MySqlTransaction? tx = null, bool editing = false)
    {
        // 入队和令牌变更按同一行串行，防止旧事务在更换令牌后插入待发消息。
        var json = tx == null ? db.Get(Channel) : db.ExecuteScalar<string>(
            "SELECT v FROM settings WHERE k='pushplus' " + (editing ? "FOR UPDATE" : "FOR SHARE"), transaction: tx);
        return json == null ? new() : Store.Read<PushPlusSettings>(json);
    }

    /// <summary>只向已登录的管理员返回开关及可公开的错误提示。</summary>
    public PushPlusStatus Status() => new(Cipher.Length > 0, Enabled && Cipher.Length > 0, Warning, Options, SecretCipher.Length > 0);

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
            return new() { Cipher = Protect(value), Options = Options with { Track = false } };
        }
        return action switch
        {
            "clear" => new() { Options = Options with { Track = false } },
            "enable" when Cipher.Length > 0 => this with { Enabled = true, Warning = null },
            "enable" => throw new ArgumentException("请先保存 PushPlus 令牌"),
            "disable" => this with { Enabled = false, Warning = null },
            _ => throw new ArgumentException("未知微信推送操作")
        };
    }

    /// <summary>高级设置单独保存。密钥留空沿用原值，只有显式清除才删除。</summary>
    public PushPlusSettings Configure(PushOptions options, string? secret, bool clear)
    {
        var validated = options.Validate();
        var cipher = clear ? "" : SecretCipher;
        if (!string.IsNullOrWhiteSpace(secret))
        {
            if (clear || Cipher.Length == 0 || secret.Length > 256 || secret.Any(c => c < 33 || c > 126))
                throw new ArgumentException("请先保存用户令牌，再填写有效的 SecretKey");
            cipher = Protect(secret);
        }
        if (validated.Track && (Cipher.Length == 0 || cipher.Length == 0))
            throw new ArgumentException("开启投递查询需要用户令牌和开放接口 SecretKey");
        return this with { Options = validated, SecretCipher = cipher };
    }

    /// <summary>明文只用于本机 DPAPI 加密，及时清除临时缓冲区。</summary>
    private static string Protect(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        try { return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>仅在服务端请求前解密，不将明文或密文返回给浏览器。</summary>
    internal static string Open(string cipher)
    {
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(cipher), null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>与取消待发任务一起提交，避免旧消息转发给新令牌对应的用户。</summary>
    public void Save(MySqlConnection db, MySqlTransaction tx, bool advanced = false)
    {
        db.Put(Channel, Store.Pack(this), tx);
        if (!Enabled && !advanced) QueueStore.Cancel(db, tx, pushPlus: true);
        if (!Options.Track || (!Enabled && !advanced))
            db.Execute("UPDATE push_receipt SET next_check=NULL,detail='已停止查询' WHERE next_check IS NOT NULL", transaction: tx);
        db.Log("微信推送", advanced ? "已更新微信网络、重试与回执设置" :
            Warning ?? (Cipher.Length == 0 ? "已清除令牌" : Enabled ? "已开启自动推送" : "令牌已保存，自动推送关闭"), tx);
    }
}

/// <summary>只记录可公开的投递结果，不保留第三方原始响应或请求正文。</summary>
public sealed record PushResult(string Status, string Detail, bool Retry = false, bool Suspend = false,
    string? ShortCode = null, bool Unsent = false);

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

    /// <summary>只接受官方返回的单个或多渠道流水号，异常内容不会写进记录或查询地址。</summary>
    private static string? ShortCode(JsonElement root, string token)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String) return null;
        var value = data.GetString();
        return value is { Length: > 0 and <= 4096 } && !value.Contains(token, StringComparison.Ordinal)
            && value.Split(',') is { Length: <= 100 } codes
            && codes.All(s => s.Length is > 0 and <= 64 && s.All(char.IsAsciiLetterOrDigit)) ? value : null;
    }

    /// <summary>微信卡片的标题空间有限。预测和结算只取分隔符后的结果，保留其他渠道使用的完整标题。</summary>
    private static string WeChatTitle(DesktopMessage item)
    {
        if (item.Kind is not ("signal" or "settle")) return item.Title;
        int separator = item.Title.LastIndexOf('·');
        if (separator < 0) return item.Title;
        var result = item.Title[(separator + 1)..].Trim();
        return result.Length > 0 ? result : item.Title;
    }

    /// <summary>发送内容也供同内容频率保护使用，异常摘要不包含内部日志。</summary>
    public static string Content(DesktopMessage item) =>
        item.Kind == "health" ? "行情服务发生异常，请在本机查看运行日志。" : item.Body;

    /// <summary>每次请求沿用原消息截止时间。响应丢失标记为未知，是否补发由微信策略决定。</summary>
    public async Task<PushResult> SendAsync(DesktopMessage item, PushPlusSettings options, CancellationToken ct)
    {
        var remaining = item.Expires - Engine.Now;
        if (item.Kind == "signal" && Engine.Now < item.Target) return new("skipped", "尚未到目标窗口");
        if (remaining <= 0) return new("expired", "已过期");
        if (item.Channel != PushPlusSettings.Channel || !options.Accepts(item.Kind))
            return new("skipped", "微信推送已关闭或未配置");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter((int)Math.Min(remaining, options.Options.Timing(item.Kind).Timeout * 1000L));
        string token;
        try { token = PushPlusSettings.Open(options.Cipher); }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return new("failed", "当前 Windows 用户无法读取令牌，请重新保存", Suspend: true);
        }
        // 运行异常只发通用提示，原始异常和本地路径不离开本机。
        var content = Content(item);
        try
        {
            using var response = await http.PostAsJsonAsync("https://www.pushplus.plus/send",
                new { token, title = WeChatTitle(item), content, channel = "wechat", template = "txt", timestamp = item.Expires },
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                return new("failed", $"PushPlus HTTP {status}", Retry: status is 500 or 502 or 503 or 504);
            }
            using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            if (body.RootElement.ValueKind == JsonValueKind.Object &&
                body.RootElement.TryGetProperty("code", out var value) && int.TryParse(value.ToString(), out var code))
                return code == 200 ? Interpret(code) with { ShortCode = ShortCode(body.RootElement, token) } : Interpret(code);
            return new("unknown", "响应缺少状态码，受理状态未知", Retry: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("unknown", "请求超时，受理状态未知，请核对微信", Retry: true);
        }
        catch (HttpRequestException e)
        {
            return e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => new("failed", "域名解析失败", Retry: true, Unsent: true),
                HttpRequestError.ProxyTunnelError => new("failed", "代理隧道连接失败", Retry: true, Unsent: true),
                HttpRequestError.SecureConnectionError => new("failed", "HTTPS 安全连接失败，请检查证书和代理", Unsent: true),
                HttpRequestError.ConnectionError => new("failed", "网络连接失败，请检查线路", Retry: true),
                _ => new("unknown", $"响应中断，受理状态未知（{e.HttpRequestError}）", Retry: true)
            };
        }
        catch (JsonException) { return new("unknown", "响应异常，受理状态未知，请核对微信", Retry: true); }
    }
}
