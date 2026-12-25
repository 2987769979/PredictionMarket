using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SignalLab;

/// <summary>币安接口返回的可核对错误。仅保存编号和说明，不保存请求签名或凭据。</summary>
public sealed class BinanceApiException(int httpStatus, string code, string reason, string message)
    : ArgumentException(message)
{
    public int HttpStatus { get; } = httpStatus;
    public string Code { get; } = code;
    public string Reason { get; } = reason;
}

/// <summary>本机密钥只允许写入。绑定钱包由官方列表校验，不使用私钥、助记词或提现接口。</summary>
public sealed class PredictionKeys
{
    public string Key { get; init; } = "";
    public string Secret { get; init; } = "";
    public string Address { get; set; } = "";
    public string WalletId { get; set; } = "";

    /// <summary>不能在 API、审计和异常日志中返回凭据。</summary>
    public string Mask => Address.Length < 12 ? "" : Address[..6] + "…" + Address[^4..];

    /// <summary>交易凭据使用当前 Windows 用户加密和独立用途标识。</summary>
    public string Protect() => Convert.ToBase64String(ProtectedData.Protect(
        JsonSerializer.SerializeToUtf8Bytes(this, Store.Json), "SignalLab.Prediction"u8.ToArray(), DataProtectionScope.CurrentUser));

    /// <summary>解密失败时保持实盘关闭，允许重新绑定。</summary>
    public static PredictionKeys? Restore(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher) || Store.Validation) return null;
        try
        {
            return JsonSerializer.Deserialize<PredictionKeys>(ProtectedData.Unprotect(
                Convert.FromBase64String(cipher), "SignalLab.Prediction"u8.ToArray(), DataProtectionScope.CurrentUser), Store.Json);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or JsonException) { return null; }
    }
}

/// <summary>币安钱包预测市场客户端。只对固定官方 HTTPS 地址签名，不支持转账、卖出或补发。</summary>
public sealed class BinancePrediction(HttpClient client, PredictionKeys keys, Func<long>? clock = null)
{
    private const decimal Unit = 1000000000000000000m;

    /// <summary>对实际发送的表单字节签名。上游异常只保留可核对的错误编号。</summary>
    private async Task<JsonElement> Request(string path, Dictionary<string, string> data, CancellationToken ct, bool post = false)
    {
        data["timestamp"] = Engine.Now.ToString(CultureInfo.InvariantCulture);
        var body = string.Join("&", data.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value)));
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(keys.Secret), Encoding.UTF8.GetBytes(body));
        var signed = body + "&signature=" + Convert.ToHexStringLower(signature);
        var url = "https://api.binance.com/sapi/v1/w3w/wallet/prediction/" + path;
        using var req = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get, post ? url : url + "?" + signed);
        if (post) req.Content = new StringContent(signed, Encoding.UTF8, "application/x-www-form-urlencoded");
        req.Headers.Add("X-MBX-APIKEY", keys.Key);
        try
        {
            using var res = await client.SendAsync(req, ct);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsByteArrayAsync(ct));
            var root = doc.RootElement;
            var code = Text(root, "code");
            if (!res.IsSuccessStatusCode || code is not ("" or "0" or "000000" or "200") || Text(root, "success") == "False")
            {
                var note = code switch
                {
                    "-1021" => "请检查本机时钟",
                    "-1022" or "-2014" or "-2015" => "请核对 HMAC 密钥、IP 和预测交易权限",
                    "-9000" when Text(root, "msg").Contains("too small", StringComparison.OrdinalIgnoreCase) =>
                        "金额低于本场最低下单额",
                    _ => "请核对钱包授权、市场状态、余额及最小下单额"
                };
                throw new BinanceApiException((int)res.StatusCode, code, Text(root, "msg"),
                    $"币安接口异常（{(int)res.StatusCode} / {(int.TryParse(code, out var n) ? n : 0)}），{note}");
            }
            return (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var payload) ? payload : root).Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException &&
            !ct.IsCancellationRequested && path is "market/search" or "market/detail" or "trade/get-quote")
        {
            throw new WatchableQuoteException("币安行情或询价请求超时、网络中断");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            throw new ArgumentException("币安请求超时、网络中断或响应格式异常");
        }
    }

    /// <summary>兼容接口中的数字和字符串编号，避免超长 token 被转换成浮点数。</summary>
    private static string Text(JsonElement e, string field) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(field, out var v) ? v.ToString() : "";

    /// <summary>只读整数，缺失的时间或编号不能匹配。</summary>
    private static long Id(JsonElement e, string field) => long.TryParse(Text(e, field), out var value) ? value : 0;

    /// <summary>拒绝把缺失值解释为零价或零成交。</summary>
    private static decimal Number(JsonElement e, string field) =>
        decimal.TryParse(Text(e, field), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value : throw new ArgumentException("币安返回的金额或价格不完整");

    // 起止价可能延迟发布，绝不能把缺失值解释为 BTC 价格 0。
    private static decimal? BtcPrice(JsonElement detail, string field) =>
        detail.TryGetProperty("variantData", out var variant) &&
        decimal.TryParse(Text(variant, field), NumberStyles.Float, CultureInfo.InvariantCulture, out var price) && price > 0
            ? price : null;

    /// <summary>缺失集合时不推测场次、钱包及交易方向。</summary>
    private static JsonElement[] Items(JsonElement e, string field) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(field, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().ToArray() : [];

    /// <summary>验证签名和钱包归属。若有多个钱包，要求管理员提供准确的公开地址。</summary>
    public async Task Bind(CancellationToken ct)
    {
        if (new[] { keys.Key, keys.Secret }.Any(s => string.IsNullOrWhiteSpace(s) || s.Length is < 16 or > 256 || s.Any(c => !char.IsAsciiLetterOrDigit(c))))
            throw new ArgumentException("请填写有效的币安系统生成的 HMAC API Key 和 Secret");
        var wallets = Items(await Request("wallet/list", new(), ct), "wallets")
            .Where(w => string.IsNullOrWhiteSpace(keys.Address) || string.Equals(Text(w, "walletAddress"), keys.Address, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (wallets.Length != 1) throw new ArgumentException("未找到唯一的预测钱包，请开通预测账户或指定完整钱包地址");
        var address = Text(wallets[0], "walletAddress");
        var id = Text(wallets[0], "walletId");
        if (address.Length != 42 || !address.StartsWith("0x") || string.IsNullOrWhiteSpace(id) ||
            !string.IsNullOrEmpty(keys.WalletId) && id != keys.WalletId) throw new ArgumentException("钱包信息不完整或与绑定信息不一致");
        keys.Address = address;
        keys.WalletId = id;
    }

    /// <summary>同一标的、涨跌类型、抵押资产、链及起止时间必须全部相符。</summary>
    private static bool Matches(JsonElement e, long target) =>
        Id(e, "startDate") == target && Id(e, "endDate") == target + Engine.Step &&
        Text(e, "symbol") == Engine.Symbol && Text(e, "chartType") == "CRYPTO_UP_DOWN" &&
        Text(e, "collateral") == "USDT" && Text(e, "chainId") == "56" && Id(e, "marketTopicId") > 0;

    /// <summary>按场次查看官方交易状态和结算标记。</summary>
    private Task<JsonElement> Detail(long topic, CancellationToken ct) =>
        Request("market/detail", new() { ["marketTopicId"] = topic.ToString(CultureInfo.InvariantCulture) }, ct);

    /// <summary>搜索并二次核对唯一的 BTC 五分钟场次，不以标题近似度代替时间和币种校验。</summary>
    public async Task<PredictionRound> Find(long target, CancellationToken ct)
    {
        var result = await Request("market/search", new() { ["query"] = "BTC 5m Up or Down", ["topK"] = "50" }, ct);
        var topics = result.ValueKind == JsonValueKind.Array ? result.EnumerateArray().ToArray() : Items(result, "marketTopics");
        var ids = topics.Where(t => Matches(t, target)).Select(t => Id(t, "marketTopicId")).Distinct().ToArray();
        if (ids.Length != 1) throw new ArgumentException("未找到唯一匹配的币安 BTC 5 分钟场次，本期不下单");
        return await Verify(ids[0], target, ct);
    }

    /// <summary>只接受明确的 UP/DOWN，或明确以某方向为标题的 YES/NO 二元市场，不按数组顺序猜方向。</summary>
    public async Task<PredictionRound> Verify(long topic, long target, CancellationToken ct)
    {
        var detail = await Detail(topic, ct);
        var markets = Items(detail, "markets");
        if (!Matches(detail, target) || Id(detail, "marketTopicId") != topic || markets.Length is < 1 or > 2 ||
            markets.Any(m => Text(m, "tradingStatus") != "OPEN" || Text(m, "status") == "RESOLVED" || Id(m, "marketId") <= 0))
            throw new ArgumentException("场次不匹配、方向不唯一或市场已停止交易");
        var sides = new Dictionary<int, PredictionSide>();
        foreach (var m in markets)
        foreach (var o in Items(m, "outcomes"))
        {
            var title = Text(m, "title").Trim().ToUpperInvariant();
            var name = Text(o, "name").Trim().ToUpperInvariant();
            // 独立的 UP、DOWN 子市场只买各自的肯定份额，不使用反向市场的 NO 替代。
            if (markets.Length == 2 && name == "NO") continue;
            if (markets.Length == 2 && (title is not ("UP" or "DOWN") || name != "YES" && name != title))
                throw new ArgumentException("子市场名称或方向不明确");
            var direction = name switch
            {
                "UP" => 1, "DOWN" => -1,
                "YES" when title == "UP" => 1, "NO" when title == "UP" => -1,
                "YES" when title == "DOWN" => -1, "NO" when title == "DOWN" => 1,
                _ => 0
            };
            var side = new PredictionSide(Id(m, "marketId"), Text(m, "externalId"), Text(o, "tokenId"), Number(o, "price"));
            if (direction == 0 || string.IsNullOrWhiteSpace(side.Token) || side.Price is < 0 or > 1 || !sides.TryAdd(direction, side))
                throw new ArgumentException("官方方向或价格不明确，已停止下单");
        }
        if (sides.Count != 2 || sides[1].Token == sides[-1].Token || markets.Length == 2 && sides[1].Market == sides[-1].Market)
            throw new ArgumentException("上涨和下跌标的无法区分");
        return new(target, topic, Text(detail, "title"), Text(detail, "description"), sides[1], sides[-1],
            BtcPrice(detail, "startPrice"));
    }

    /// <summary>获取指定本金的买入报价，逐字段核对钱包、方向、滑点、wei 金额及期限。</summary>
    public async Task<TradeQuote> Quote(PredictionRound round, int direction, decimal amount, TradePlan plan, CancellationToken ct)
    {
        var side = round.Side(direction);
        var wei = (amount * Unit).ToString("0", CultureInfo.InvariantCulture);
        var q = await Request("trade/get-quote", new()
        {
            ["walletAddress"] = keys.Address, ["tokenId"] = side.Token, ["amountIn"] = wei,
            ["side"] = "BUY", ["orderType"] = "MARKET", ["slippageBps"] = plan.SlippageBps.ToString(),
            ["fundingSource"] = "MPC", ["chainId"] = "56"
        }, ct, true);
        if (Text(q, "tokenId") != side.Token || Text(q, "side") != "BUY" || Text(q, "orderType") != "MARKET" ||
            Text(q, "amountIn") != wei || Text(q, "chainId") != "56" || Id(q, "slippageBps") != plan.SlippageBps ||
            !string.Equals(Text(q, "walletAddress"), keys.Address, StringComparison.OrdinalIgnoreCase) ||
            side.External.Length > 0 && Text(q, "marketExtId") != side.External)
            throw new ArgumentException("币安报价与请求不符，已停止下单");
        // BUY 的 amountOut / minReceive / feeAmount 都以份额计，amountIn 才是 USDT。
        return new(round.Target, direction, amount, Number(q, "averagePrice"), Number(q, "amountOut") / Unit,
            Number(q, "minReceive") / Unit, Number(q, "feeAmount") / Unit, Math.Min(Id(q, "expireAt"), (clock?.Invoke() ?? Engine.Now) + 30000),
            Text(q, "quoteId"), round, Id(q, "timestamp"));
    }

    /// <summary>模拟手动确认和自动命中共用。仅当价格在传输中已过期或接近过期时，再取一次价。</summary>
    public async Task<TradeQuote> PaperQuote(PredictionRound round, int direction, decimal amount, TradePlan plan,
        bool automatic, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            TradeQuote.CheckWindow(round.Target, automatic, clock?.Invoke() ?? Engine.Now);
            var price = (await Quote(round, direction, amount, plan, ct)).AsPaper();
            var now = clock?.Invoke() ?? Engine.Now;
            if (attempt == 0 && price.Expires <= now + 250) continue;
            price.Check(false, automatic, plan, now);
            return price;
        }
    }

    /// <summary>仅用预测钱包余额执行一次市价全成或撤单，返回编号仅代表受理。</summary>
    public async Task<string> Buy(TradeQuote quote, TradePlan plan, CancellationToken ct, bool automatic = false, bool followup = false)
    {
        quote.Check(true, automatic, plan, clock?.Invoke() ?? Engine.Now, followup);
        var result = await Request("trade/place-order-bundle", new()
        {
            ["walletId"] = keys.WalletId, ["walletAddress"] = keys.Address, ["quoteId"] = quote.QuoteId!,
            ["timeInForce"] = "FOK", ["accountType"] = "SPOT", ["orderType"] = "MARKET",
            ["fundingSource"] = "MPC", ["slippageBps"] = plan.SlippageBps.ToString()
        }, ct, true);
        var id = Text(result, "orderId");
        return id.Length is > 0 and <= 128 ? id : throw new ArgumentException("未返回有效订单编号");
    }

    private static string FirstText(JsonElement e, params string[] fields)
    {
        foreach (var field in fields)
        {
            var value = Text(e, field);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return "";
    }

    /// <summary>只从账户订单历史按官方订单号匹配成交，不按金额或时间猜测。</summary>
    public async Task<PredictionReceipt?> Receipt(string order, long topic, long market, CancellationToken ct, long? target = null)
    {
        var args = new Dictionary<string, string> { ["walletAddress"] = keys.Address, ["limit"] = "100" };
        if (target != null)
        {
            var day = DateTimeOffset.FromUnixTimeMilliseconds(target.Value);
            args["startDate"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            args["endDate"] = day.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        for (var offset = 0; ; )
        {
            args["offset"] = offset.ToString(CultureInfo.InvariantCulture);
            var orders = await Request("order/history", args, ct);
            var page = Items(orders, "orders");
            foreach (var o in page)
            {
                if (Text(o, "orderId") != order || Id(o, "marketTopicId") != topic || Id(o, "marketId") != market || Text(o, "side") != "BUY") continue;
                var status = Text(o, "status");
                if (Id(o, "terminalTime") <= 0 && status is not ("CLOSED" or "FILLED" or "CANCELED" or "CANCELLED" or "REJECTED" or "EXPIRED")) return null;
                var code = FirstText(o, "failureCode", "failCode", "rejectCode", "errorCode", "reasonCode", "code");
                var reason = FirstText(o, "failureReason", "failReason", "rejectReason", "errorMessage", "errorMsg", "rejectMsg", "msg", "message", "reason", "statusReason");
                return new PredictionReceipt(status, Number(o, "filledUsdtAmount"), Number(o, "filledShareQty"), code, reason);
            }
            offset += page.Length;
            if (page.Length == 0 || offset >= Id(orders, "total")) return null;
            if (offset >= 2000) throw new ArgumentException("币安当日历史订单较多，请在钱包核对成交");
        }
    }

    /// <summary>以官方已结算状态和目标 token 的每份兑付值为准，支持多方向拆分兑付。</summary>
    public async Task<PredictionSettlement?> Settlement(long topic, long market, string token, long target, CancellationToken ct)
    {
        var d = await Detail(topic, ct);
        if (!Matches(d, target) || Id(d, "marketTopicId") != topic || market <= 0 || string.IsNullOrWhiteSpace(token))
            return null;
        var markets = Items(d, "markets").Where(x => Id(x, "marketId") == market).ToArray();
        if (markets.Length != 1 || Text(markets[0], "status") != "RESOLVED") return null;
        var outcomes = Items(markets[0], "outcomes").Where(x => Text(x, "tokenId") == token).ToArray();
        if (outcomes.Length != 1) return null;
        var outcome = outcomes[0];
        decimal? payout = Text(outcome, "winner") switch
        {
            "True" when Number(outcome, "price") is > 0 and <= 1 => Number(outcome, "price"),
            "False" => 0, _ => null
        };
        return payout == null ? null : new(payout.Value, BtcPrice(d, "startPrice"), BtcPrice(d, "endPrice"));
    }
}
