using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SignalLab;
using Xunit;

/// <summary>验证下单安全边界。所有平台响应来自内存，不读取用户凭据或访问真实钱包。</summary>
public class TradingTests
{
    private static Hit Match(int id, int direction) => new(id, id, 1, "测试", direction, false, null, 0);

    [Fact]
    public void 自动选择不依赖通知且冲突时不跟单()
    {
        var plan = new TradePlan(Versions: [1, 2]);
        var selected = plan.Decide([Match(1, 1), Match(2, 1), Match(3, -1)]);
        Assert.Equal(new[] { Match(1, 1), Match(2, 1) }, selected.Orders);
        Assert.Null(selected.SkipReason);
        Assert.Equal(Match(2, -1), Assert.Single(plan.Decide([Match(2, -1)]).Orders));
        Assert.Empty(plan.Decide([Match(1, 1), Match(2, -1)]).Orders);
        Assert.Empty(plan.Decide([Match(1, 2)]).Orders);
        Assert.Empty(plan.Decide([Match(3, -1)]).Orders);
        Assert.Throws<ArgumentException>(() => plan.CheckVersions([1, 3]));
        Assert.Throws<ArgumentException>(() => new TradePlan().CheckVersions([1, 3]));
    }

    [Fact]
    public void 同期独立下单按版本去重且嵌套策略分别计数()
    {
        var plan = new TradePlan(Amount: 1, PerOrder: 2, Daily: 3, Versions: [8, 6, 7]);
        var v2 = Match(7, 1) with { R2 = new("V2", "HIGH", 1, ["V2_CORE"], true) };
        var s3 = Match(8, 1) with { R2 = new("S3", "NORMAL", 1, ["V2_CORE"], true) };
        var s4 = Match(9, -1) with { R2 = new("S4", "LOG_ONLY", -1, ["R0"], false) };
        var (orders, reason) = plan.Decide([s3, v2, s4, Match(6, 1), s3]);
        Assert.Null(reason);
        Assert.Equal(new[] { 6, 7, 8 }, orders.Select(o => o.Version));
        Assert.All(orders, o => Assert.Equal(1, o.Direction));
        for (int i = 0; i < orders.Length; ++i) plan.CheckAmount(plan.Amount, plan.Amount * i);
        Assert.Throws<ArgumentException>(() => plan.CheckAmount(plan.Amount, plan.Amount * orders.Length));
        Assert.Empty(plan.Decide([v2, s3, v2 with { Direction = -1 }]).Orders);
        Assert.Empty(plan.Decide([s4]).Orders);
        var joined = plan.WithAutoOrder(9, true);
        Assert.Equal(s4, Assert.Single(joined.Decide([s4]).Orders));
        Assert.Empty(joined.Decide([v2, s4]).Orders);
        Assert.Equal([7, 8, 9], joined.Decide([v2, s3, s4 with { Direction = 1 }]).Orders.Select(o => o.Version));
    }

    [Fact]
    public void 取消立即移除持久化重新加入且不改额度()
    {
        var original = new TradePlan(Amount: 1, PerOrder: 2, Daily: 500, Versions: [1, 2, 7]);
        var removed = Store.Read<TradePlan>(Store.Pack(original.WithAutoOrder(2, false)));
        Assert.Equal([1, 7], removed.Versions!);
        Assert.Same(removed, removed.WithAutoOrder(2, false));
        Assert.Equal(Match(1, 1), Assert.Single(removed.Decide([Match(1, 1), Match(2, -1)]).Orders));
        var restored = removed.WithAutoOrder(2, true);
        Assert.Same(restored, restored.WithAutoOrder(2, true));
        Assert.Equal(2, Assert.Single(restored.Decide([Match(2, 1)]).Orders).Version);
        Assert.Equal(original with { Versions = null }, restored with { Versions = null });
        Assert.Equal([1, 2, 7], original.Versions!);
        var switched = restored.RetainActive([1, 7, 20]);
        Assert.Equal([1, 7], switched.Versions!);
        Assert.Empty(switched.Decide([Match(2, 1), Match(20, 1)]).Orders);
        Assert.Empty(switched.RetainActive([]).Versions!);
        Assert.Throws<ArgumentException>(() => original.WithAutoOrder(-1, true));
    }

    [Fact]
    public void 风控校验金额精度预算窗口及模式()
    {
        var plan = new TradePlan();
        var target = Engine.Floor(Engine.Now);
        var round = new PredictionRound(target, 11, "", "", new(22, "", "1", .48m), new(22, "", "2", .52m));
        var paper = new TradeQuote(target, -1, 2, .50m, 4, 3.9m, .01m, target + Engine.Step, "q", round, target).AsPaper();
        Assert.Equal(4, paper.Shares);
        paper.Check(false, true, plan, target);
        Assert.Throws<ArgumentException>(() => paper.Check(true, false, plan, target));
        Assert.Throws<ArgumentException>(() => paper.Check(false, true, plan, target + 30000));
        Assert.Throws<ArgumentException>(() => paper.Check(false, false, plan, target + Engine.Step - 10000));
        Assert.Throws<ArgumentException>(() => paper.Check(false, false, plan, target - 1));
        Assert.Throws<WatchableQuoteException>(() => (paper with { Minimum = 3 }).Check(false, false, plan, target));
        Assert.Throws<ArgumentException>(() => (paper with { Expires = target }).Check(false, false, plan, target));
        plan.CheckAmount(5, 5);
        foreach (var amount in new[] { 0, -1, 0.001m, 6 }) Assert.Throws<ArgumentException>(() => plan.CheckAmount(amount, 0));
        Assert.Throws<ArgumentException>(() => plan.CheckAmount(5, 5.01m));
        Assert.Throws<ArgumentException>(() => (plan with { SlippageBps = 0 }).Check());
        Assert.Throws<ArgumentException>(() => (plan with { Daily = 1 }).Check());
    }

    /// <summary>独立核对请求主机、签名、表单和交易方向，未知路径立即报错。</summary>
    private sealed class Exchange : HttpMessageHandler
    {
        public long Target = Engine.Floor(Engine.Now);
        public string Trading = "OPEN", Up = "YES", Token = "123";
        public string WinnerPrice = "1";
        public bool? Winner = true;
        public string OrderStatus = "CLOSED", FilledAmount = "2", FilledShares = "4", FailureCode = "", FailureReason = "";
        public int Buys, Quotes;
        public Func<int, long>? QuoteTime;
        public long Lifetime = 30000;
        public bool Timeout, Resolved;
        public const string Address = "0x1111111111111111111111111111111111111111";
        public const string Secret = "XXXXXXXXXXXXXXXXXXXXXXXX";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("api.binance.com", uri.Host);
            Assert.Equal("https", uri.Scheme);
            Assert.True(request.Headers.Contains("X-MBX-APIKEY"));
            var body = request.Content == null ? uri.Query.TrimStart('?') : await request.Content.ReadAsStringAsync(ct);
            var parts = body.Split("&signature=");
            Assert.Equal(Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret),
                Encoding.UTF8.GetBytes(parts[0]))), parts[1]);
            Assert.DoesNotContain("fundTransferAmount", body);
            var market = new { marketId = 21, externalId = "ext", title = "UP", tradingStatus = Trading,
                status = Resolved ? "RESOLVED" : "REGISTERED", outcomes = new[] {
                    new { name = Up, price = "0.48", tokenId = "123", winner = (bool?)false },
                    new { name = "NO", price = Resolved ? WinnerPrice : "0.52", tokenId = "124", winner = Winner } } };
            var topic = new { startDate = Target, endDate = Target + Engine.Step, marketTopicId = 11,
                variantData = new { startPrice = "90123.50", endPrice = Resolved ? "90113.12" : null },
                chartType = "CRYPTO_UP_DOWN", symbol = "BTCUSDT", chainId = "56", collateral = "USDT", markets = new[] { market } };
            object data;
            switch (uri.AbsolutePath.Split("/prediction/")[1])
            {
                case "wallet/list": data = new { wallets = new[] { new { walletAddress = Address, walletId = "w" } } }; break;
                case "market/search": data = new[] { topic }; break;
                case "market/detail": data = topic; break;
                case "trade/get-quote":
                    Quotes++;
                    var at = QuoteTime?.Invoke(Quotes) ?? Target + 1000;
                    Assert.Contains("amountIn=2000000000000000000", body);
                    Assert.Contains("tokenId=123", body);
                    Assert.Contains("side=BUY", body);
                    data = new { walletAddress = Address, tokenId = Token, side = "BUY", orderType = "MARKET", marketExtId = "ext",
                        quoteId = "not-for-browser", amountIn = "2000000000000000000", amountOut = "4000000000000000000",
                        minReceive = "3900000000000000000", feeAmount = "20000000000000000", averagePrice = 0.5m,
                        chainId = "56", slippageBps = 50, timestamp = at, expireAt = at + Lifetime };
                    break;
                case "trade/place-order-bundle":
                    Buys++;
                    Assert.Contains("timeInForce=FOK", body);
                    Assert.Contains("fundingSource=MPC", body);
                    Assert.Contains("quoteId=not-for-browser", body);
                    if (Timeout) throw new TaskCanceledException();
                    data = new { orderId = "99" };
                    break;
                case "order/history":
                    data = new { orders = new[] { new { orderId = "99", marketTopicId = 11, marketId = 21,
                        side = "BUY", status = OrderStatus, filledUsdtAmount = FilledAmount, filledShareQty = FilledShares,
                        failureCode = FailureCode, failureReason = FailureReason, terminalTime = 1L } } };
                    break;
                default: throw new InvalidOperationException();
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(data)) };
        }
    }

    [Fact]
    public async Task 模拟币安签名询价下单及按订单号结算()
    {
        var fake = new Exchange();
        using var http = new HttpClient(fake);
        var keys = new PredictionKeys { Key = "AAAAAAAAAAAAAAAAAAAA", Secret = Exchange.Secret };
        var client = new BinancePrediction(http, keys, () => fake.Target + 1000);
        var plan = new TradePlan();
        await client.Bind(default);
        Assert.Equal("w", keys.WalletId);
        var round = await client.Find(fake.Target, default);
        Assert.Equal("124", round.Down.Token);
        var q = await client.Quote(round, 1, 2, plan, default);
        Assert.DoesNotContain("not-for-browser", Store.Pack(q));
        Assert.Equal(0.02m, q.Fee);
        Assert.Equal("99", await client.Buy(q, plan, default));
        Assert.Equal(1, fake.Buys);
        Assert.Null(await client.Receipt("other", 11, 21, default));
        Assert.Equal(4, (await client.Receipt("99", 11, 21, default))!.Shares);
        Assert.Null(await client.Settlement(11, 21, "123", fake.Target, default));
        fake.Resolved = true;
        Assert.Equal(0, (await client.Settlement(11, 21, "123", fake.Target, default))!.Payout);
        await Assert.ThrowsAsync<ArgumentException>(() => client.Find(fake.Target, default));
    }

    [Fact]
    public async Task 失败回告保留币安失败编号和原因()
    {
        var fake = new Exchange { OrderStatus = "FAILED", FilledAmount = "0", FilledShares = "0", FailureCode = "-9000", FailureReason = "too small" };
        using var http = new HttpClient(fake);
        var client = new BinancePrediction(http, new PredictionKeys { Key = "A", Secret = Exchange.Secret,
            Address = Exchange.Address }, () => fake.Target + 1000);
        var receipt = await client.Receipt("99", 11, 21, default);
        Assert.Equal(("FAILED", "-9000", "too small", 0m, 0m),
            (receipt!.Status, receipt.FailureCode, receipt.FailureReason, receipt.Amount, receipt.Shares));
    }

    [Fact]
    public async Task 模拟使用同额官方报价并销毁实盘编号且核对标的()
    {
        var fake = new Exchange();
        using var http = new HttpClient(fake);
        var now = fake.Target + 1000;
        var client = new BinancePrediction(http, new PredictionKeys { Key = "A", Secret = Exchange.Secret,
            Address = Exchange.Address }, () => now);
        var plan = new TradePlan();
        var round = await client.Find(fake.Target, default);
        Assert.Equal(90123.5m, round.StartPrice);
        var original = await client.Quote(round, 1, 2, plan, default);
        Assert.Throws<ArgumentException>(() => original.Check(false, false, plan, now));
        Assert.Throws<ArgumentException>(() => (original with { QuotedAt = 0 }).AsPaper());
        Assert.Throws<ArgumentException>(() => (original with { QuoteId = "" }).AsPaper());
        var paper = original.AsPaper();
        paper.Check(false, true, plan, now);
        Assert.Null(paper.QuoteId);
        Assert.Equal((.5m, 4m, 3.9m, .02m), (paper.Price, paper.Shares, paper.Minimum, paper.Fee));
        Assert.Equal(now + 5000, paper.Expires);
        await Assert.ThrowsAsync<ArgumentException>(() => client.Buy(paper, plan, default));
        Assert.Equal(0, fake.Buys);
        Assert.Throws<WatchableQuoteException>(() => paper.Check(false, false, plan, now + 15000));
        Assert.Throws<ArgumentException>(() => (paper with { Round = null }).Check(false, true, plan, now));
        Assert.True(round.SameContract(round with { Up = round.Up with { Price = .52m } }, 1));
        Assert.False(round.SameContract(round with { Topic = 9 }, 1));
        Assert.False(round.SameContract(round with { Up = round.Up with { Token = "other" } }, 1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 模拟按成交时取价且仅重取一次失效报价(bool automatic)
    {
        var fake = new Exchange { Lifetime = 3000 };
        var now = fake.Target + 1000;
        using var http = new HttpClient(fake);
        var client = new BinancePrediction(http, new PredictionKeys { Key = "A", Secret = Exchange.Secret,
            Address = Exchange.Address }, () => now);
        var plan = new TradePlan();
        var round = await client.Find(fake.Target, default);
        Assert.Equal(0, fake.Quotes);
        now += 20000; // 已超过旧版的预览期限，仍在当期订单窗口内。
        fake.QuoteTime = i => i == 1 ? now - 3500 : now;
        var result = await client.PaperQuote(round, 1, 2, plan, automatic, default);
        Assert.Equal(now, result.QuotedAt);
        Assert.Equal(2, fake.Quotes);
        Assert.Null(result.QuoteId);
        result.Check(false, automatic, plan, now + 2400);
        Assert.Throws<WatchableQuoteException>(() => result.Check(false, automatic, plan, now + 3000));
        fake.QuoteTime = _ => now - 3500;
        await Assert.ThrowsAsync<WatchableQuoteException>(() => client.PaperQuote(round, 1, 2, plan, automatic, default));
        Assert.Equal(4, fake.Quotes);
        fake.QuoteTime = _ => now;
        await Assert.ThrowsAsync<WatchableQuoteException>(() =>
            client.PaperQuote(round, 1, 2, plan with { MaxPrice = .51m }, automatic, default));
        Assert.Equal(5, fake.Quotes);
        now = fake.Target + (automatic ? 30000 : Engine.Step - 10000);
        await Assert.ThrowsAsync<ArgumentException>(() => client.PaperQuote(round, 1, 2, plan, automatic, default));
        Assert.Equal(5, fake.Quotes);
        Assert.Equal(0, fake.Buys);
    }

    [Fact]
    public async Task 实盘短报价仍需预留一秒且绝不替换原报价()
    {
        var fake = new Exchange { Lifetime = 3000 };
        var now = fake.Target + 1000;
        using var http = new HttpClient(fake);
        var client = new BinancePrediction(http, new PredictionKeys { Key = "A", Secret = Exchange.Secret,
            Address = Exchange.Address }, () => now);
        var plan = new TradePlan();
        var round = await client.Find(fake.Target, default);
        var original = await client.Quote(round, 1, 2, plan, default);
        now += 2100;
        await Assert.ThrowsAsync<WatchableQuoteException>(() => client.Buy(original, plan, default));
        Assert.Equal(1, fake.Quotes);
        Assert.Equal(0, fake.Buys);
    }

    [Fact]
    public async Task 官方结算核对场次标的支持拆分且未决不判输()
    {
        var fake = new Exchange();
        using var http = new HttpClient(fake);
        var client = new BinancePrediction(http, new PredictionKeys { Key = "A", Secret = Exchange.Secret });
        Task<PredictionSettlement?> Read() => client.Settlement(11, 21, "124", fake.Target, default);
        Assert.Null(await Read());
        fake.Resolved = true;
        Assert.Equal(new PredictionSettlement(1, 90123.5m, 90113.12m), await Read());
        fake.WinnerPrice = "0.5";
        Assert.Equal(.5m, (await Read())!.Payout);
        Assert.Null(await client.Settlement(12, 21, "124", fake.Target, default));
        Assert.Null(await client.Settlement(11, 22, "124", fake.Target, default));
        Assert.Null(await client.Settlement(11, 21, "1234", fake.Target, default));
        Assert.Null(await client.Settlement(11, 21, "124", fake.Target - Engine.Step, default));
        fake.WinnerPrice = "1.1";
        Assert.Null(await Read());
        fake.Winner = null;
        Assert.Null(await Read());
        Assert.Equal(0, fake.Buys);
    }

    [Fact]
    public async Task 错期停盘歧义错误标的拦截且超时不重发()
    {
        var fake = new Exchange();
        using var http = new HttpClient(fake);
        var client = new BinancePrediction(http, new PredictionKeys { Key = "A", Secret = Exchange.Secret, Address = Exchange.Address },
            () => fake.Target + 1000);
        var plan = new TradePlan();
        await Assert.ThrowsAsync<ArgumentException>(() => client.Find(fake.Target - Engine.Step, default));
        fake.Trading = "CANCEL_ONLY";
        await Assert.ThrowsAsync<ArgumentException>(() => client.Find(fake.Target, default));
        fake.Trading = "OPEN";
        fake.Up = "MAYBE";
        await Assert.ThrowsAsync<ArgumentException>(() => client.Find(fake.Target, default));
        fake.Up = "YES";
        var round = await client.Find(fake.Target, default);
        fake.Token = "124";
        await Assert.ThrowsAsync<ArgumentException>(() => client.Quote(round, 1, 2, plan, default));
        Assert.Equal(0, fake.Buys);
        fake.Token = "123";
        var quote = await client.Quote(round, 1, 2, plan, default);
        fake.Timeout = true;
        await Assert.ThrowsAsync<ArgumentException>(() => client.Buy(quote, plan, default));
        Assert.Equal(1, fake.Buys);
    }
}
