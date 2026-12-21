using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using MySqlConnector;

namespace SignalLab;

/// <summary>回执查询只更新平台状态。查询失败不能触发再次发送。</summary>
public sealed record ReceiptResult(string State, string Detail, bool Again = false);

/// <summary>独立的开放接口客户端。AccessKey 仅在内存缓存，并按平台有效期刷新。</summary>
public sealed class PushReceiptClient(HttpClient http)
{
    private string key = "";
    private string tokenCipher = "", secretCipher = "";
    private long refreshAt;

    /// <summary>凭据或网络切换时立刻丢弃旧账号的临时授权。</summary>
    public void Reset()
    {
        key = tokenCipher = secretCipher = "";
        refreshAt = 0;
    }

    /// <summary>使用用户令牌和 SecretKey 换取短期凭据，错误只公开数字返回码。</summary>
    private async Task<ReceiptResult?> Authorize(PushPlusSettings settings, CancellationToken ct)
    {
        if (Engine.Now < refreshAt && tokenCipher == settings.Cipher && secretCipher == settings.SecretCipher) return null;
        Reset();
        using var response = await http.PostAsJsonAsync("https://www.pushplus.plus/api/common/openApi/getAccessKey",
            new { token = PushPlusSettings.Open(settings.Cipher), secretKey = PushPlusSettings.Open(settings.SecretCipher) }, ct);
        if (!response.IsSuccessStatusCode) return Failure((int)response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var root = json.RootElement;
        int code = Number(root, "code");
        if (code != 200) return Failure(code);
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("accessKey", out var access) || access.ValueKind != JsonValueKind.String ||
            access.GetString() is not { Length: > 0 and <= 512 } value || value.Any(c => c < 33 || c > 126))
            return Failure(-1);
        key = value;
        tokenCipher = settings.Cipher;
        secretCipher = settings.SecretCipher;
        refreshAt = Engine.Now + Math.Max(1L, (long)Number(data, "expiresIn") - 60) * 1000;
        return null;
    }

    /// <summary>兼容整数或数字字符串，缺少字段时不误判为投递成功。</summary>
    private static int Number(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && int.TryParse(value.ToString(), out int n) ? n : -1;

    /// <summary>查询权限不足不影响正常推送，无需记录含敏感字段的服务端原文。</summary>
    private static ReceiptResult Failure(int code) => new("submitted", code switch
    {
        403 => "查询被拒绝，请检查开放接口和出口安全 IP（403）",
        302 => "查询授权已失效（302）",
        -1 => "回执响应格式异常",
        _ => $"回执查询失败（{code}），请检查用户令牌和 SecretKey"
    }, code is -1 or 429 or >= 500 and <= 599);

    /// <summary>按流水号查询，遇到授权失效只刷新一次。平台未完成时由数据库安排下次查询。</summary>
    public async Task<ReceiptResult> QueryAsync(PushPlusSettings settings, string shortCode, CancellationToken ct)
    {
        if (!settings.Options.Track || settings.SecretCipher.Length == 0 || shortCode.Length == 0)
            return new("submitted", "未开启查询或缺少流水号");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(10000);
        try
        {
            for (int i = 0; i < 2; i++)
            {
                var error = await Authorize(settings, timeout.Token);
                if (error != null) return error;
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    "https://www.pushplus.plus/api/open/message/sendMessageResult?shortCode=" + Uri.EscapeDataString(shortCode));
                request.Headers.Add("access-key", key);
                using var response = await http.SendAsync(request, timeout.Token);
                if ((int)response.StatusCode == 302) { Reset(); continue; }
                if (!response.IsSuccessStatusCode) return Failure((int)response.StatusCode);
                using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
                var root = json.RootElement;
                int code = Number(root, "code");
                if (code == 302) { Reset(); continue; }
                if (code != 200) return Failure(code);
                if (!root.TryGetProperty("data", out var data)) return Failure(-1);
                return Number(data, "status") switch
                {
                    0 => new("submitted", "平台等待投递", true),
                    1 => new("submitted", "平台发送中", true),
                    2 => new("delivered", "平台投递成功"),
                    3 => new("rejected", "平台投递失败，请检查 PushPlus 发送记录"),
                    _ => Failure(-1)
                };
            }
            return Failure(302);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new("submitted", "回执查询超时", true); }
        catch (HttpRequestException) { return new("submitted", "回执查询网络异常", true); }
        catch (JsonException) { return Failure(-1); }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return new("submitted", "请在当前 Windows 账号下重新保存查询凭据");
        }
    }
}

/// <summary>持久化待查流水号，短租约使重启后可继续查询，同时防止重复领取。</summary>
public sealed class PendingReceipt
{
    public long Id { get; init; }
    public string Code { get; init; } = "";
    public int Checks { get; init; }
    public long Lease { get; private set; }

    /// <summary>仅在查询已开启时领取，检查同一账号的最新配置。</summary>
    public static PendingReceipt? Claim(MySqlConnection db, PushPlusSettings settings)
    {
        if (!settings.Options.Track || settings.SecretCipher.Length == 0) return null;
        using var tx = db.BeginTransaction();
        var current = PushPlusSettings.Load(db, tx);
        if (!current.Options.Track || current.Cipher != settings.Cipher || current.SecretCipher != settings.SecretCipher) return null;
        long now = Engine.Now;
        var item = db.QueryFirstOrDefault<PendingReceipt>("""
            SELECT message_id id,short_code code,checks FROM push_receipt WHERE next_check<=@now
            ORDER BY next_check LIMIT 1 FOR UPDATE SKIP LOCKED
            """, new { now }, tx);
        if (item != null)
        {
            item.Lease = now + 20000;
            db.Execute("UPDATE push_receipt SET next_check=@lease WHERE message_id=@id", new { item.Id, item.Lease }, tx);
        }
        tx.Commit();
        return item;
    }

    /// <summary>最多查六次，查询用尽保留已受理状态，查询日志和最终结果一起写入。</summary>
    public void Finish(MySqlConnection db, ReceiptResult result, int elapsed)
    {
        int[] delays = [5, 10, 20, 40, 80];
        var now = Engine.Now;
        long? next = result.Again && Checks < delays.Length ? now + delays[Checks] * 1000L : null;
        var detail = result.Again && next == null ? result.Detail + "，查询已结束" : result.Detail;
        using var tx = db.BeginTransaction();
        int changed = db.Execute("""
            UPDATE push_receipt SET state=@state,detail=@detail,checks=checks+1,next_check=@next
            WHERE message_id=@id AND next_check=@lease AND checks=@checks
            """, new { Id, Lease, Checks, result.State, detail, next }, tx);
        if (changed == 1)
            db.Execute("INSERT INTO delivery_log(message_id,ts,result,elapsed) VALUES(@id,@now,@detail,@elapsed)",
                new { Id, now, detail = "receipt " + detail, elapsed }, tx);
        tx.Commit();
    }
}
