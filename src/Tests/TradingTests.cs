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
        Assert.Equal(1, plan.Decide([Match(1, 1), Match(2, 1), Match(3, -1)]).Direction);
        Assert.Equal(-1, plan.Decide([Match(2, -1)]).Direction);
        Assert.Equal(0, plan.Decide([Match(1, 1), Match(2, -1)]).Direction);
        Assert.Equal(0, plan.Decide([Match(1, 2)]).Direction);
        Assert.Equal(0, plan.Decide([Match(3, -1)]).Direction);
        Assert.Throws<ArgumentException>(() => plan.CheckVersions([1, 3]));
        Assert.Throws<ArgumentException>(() => new TradePlan().CheckVersions([1, 3]));
    }

    [Fact]
    public void 风控校验金额精度预算窗口及模式()
    {
        var plan = new TradePlan();
        var target = Engine.Floor(Engine.Now);
        var paper = TradeQuote.Paper(target, -1, 2) with { Expires = target + Engine.Step };
        Assert.Equal(4, paper.Shares);
        paper.Check(false, true, plan, target);
        Assert.Throws<ArgumentException>(() => paper.Check(true, false, plan, target));
        Assert.Throws<ArgumentException>(() => paper.Check(false, true, plan, target + 30000));
        Assert.Throws<ArgumentException>(() => paper.Check(false, false, plan, target + Engine.Step - 10000));
        Assert.Throws<ArgumentException>(() => paper.Check(false, false, plan, target - 1));
        Assert.Throws<ArgumentException>(() => (paper with { Minimum = 3 }).Check(false, false, plan, target));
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
        public int Buys;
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
                    new { name = Up, price = "0.48", tokenId = "123", winner = false },
                    new { name = "NO", price = "0.52", tokenId = "124", winner = true } } };
            var topic = new { startDate = Target, endDate = Target + Engine.Step, marketTopicId = 11,
                chartType = "CRYPTO_UP_DOWN", symbol = "BTCUSDT", chainId = "56", collateral = "USDT", markets = new[] { market } };
            object data;
            switch (uri.AbsolutePath.Split("/prediction/")[1])
            {
                case "wallet/list": data = new { wallets = new[] { new { walletAddress = Address, walletId = "w" } } }; break;
                case "market/search": data = new[] { topic }; break;
                case "market/detail": data = topic; break;
                case "trade/get-quote":
                    Assert.Contains("amountIn=2000000000000000000", body);
                    Assert.Contains("tokenId=123", body);
                    Assert.Contains("side=BUY", body);
                    data = new { walletAddress = Address, tokenId = Token, side = "BUY", orderType = "MARKET", marketExtId = "ext",
                        quoteId = "not-for-browser", amountIn = "2000000000000000000", amountOut = "4000000000000000000",
                        minReceive = "3900000000000000000", feeAmount = "20000000000000000", averagePrice = 0.5m,
                        chainId = "56", slippageBps = 50, expireAt = Engine.Now + 30000 };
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
                        side = "BUY", status = "CLOSED", filledUsdtAmount = "2", filledShareQty = "4" } } };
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
        Assert.Equal(4, (await client.Receipt("99", 11, 21, default))!.Value.Shares);
        Assert.Null(await client.Resolution(11, 21, "123", fake.Target, default));
        fake.Resolved = true;
        Assert.Equal(0, await client.Resolution(11, 21, "123", fake.Target, default));
        await Assert.ThrowsAsync<ArgumentException>(() => client.Find(fake.Target, default));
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
