using SignalLab;
using Xunit;

public class ProfitMonitorTests
{
    private const long T = 1800000000000L;
    private static readonly TradePlan Plan = new(Amount: 1, MaxPrice: .8m);
    private static TradeQuote Quote(decimal minimum, long at, bool live = true)
    {
        var r = new PredictionRound(T, 1, "BTC", "5m", new(11, "", "yes", .3m), new(11, "", "no", .7m));
        return new(T, 1, 1, .30m, 3.2m, minimum, .02m, at + 3000, live ? "q" : null, r, at);
    }

    [Fact]
    public void 旧配置保留金额名单并启用方案C()
    {
        var plan = Store.Read<TradePlan>("""{"amount":1,"perOrder":1,"daily":500,"maxPrice":0.8,"versions":[13,14,16]}""");
        plan.Check();
        Assert.Equal([13, 14, 16], plan.Versions!);
        Assert.Equal((1m, 1m, 500m, .80m), (plan.Amount, plan.PerOrder, plan.Daily, plan.MaxPrice));
        Assert.True(plan.LimitManualProfit && plan.LimitAutoProfit && plan.MonitorEnabled);
        Assert.Equal((30m, 200m, 2, 30), (plan.MinProfitPct, plan.MonitorProfitPct, plan.PollSeconds, plan.StopBeforeSeconds));
        Assert.True(plan.RetryFailedEnabled);
        Assert.Equal(6, plan.RetryDelaySeconds);
        foreach (var invalid in new[] { plan with { MinProfitPct = -1 }, plan with { MonitorProfitPct = 20 },
            plan with { PollSeconds = 0 }, plan with { StopBeforeSeconds = 9 }, plan with { StopBeforeSeconds = 271 },
            plan with { MonitorProfitPct = 200.001m }, plan with { RetryDelaySeconds = 0 }, plan with { RetryDelaySeconds = 61 } })
            Assert.Throws<ArgumentException>(invalid.Check);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void 按最少到手份数判断包含等号且永不四舍五入(bool live)
    {
        var first = Quote(1.30m, T, live);
        Assert.Equal(30m, first.ProfitPct);
        first.Check(live, true, Plan, T);
        Assert.Throws<WatchableQuoteException>(() => Quote(1.299999999999999999m, T, live).Check(live, true, Plan, T));
        var later = T + 45000;
        Assert.Equal(199.99m, Quote(2.999999999999999999m, later, live).ProfitPct);
        Assert.Throws<WatchableQuoteException>(() => Quote(2.999999999999999999m, later, live).Check(live, true, Plan, later, true));
        var q = Quote(3m, later, live);
        Assert.Equal(200m, q.ProfitPct);
        q.Check(live, true, Plan, later, true);
        (q with { Amount = 2, Minimum = 6, Shares = 6.2m }).Check(live, true, Plan, later, true);
        Assert.Throws<WatchableQuoteException>(() => q.Check(live, true, Plan with { MaxPrice = .33m }, later, true));
        Assert.Throws<ArgumentException>(() => (q with { Minimum = 0 }).Check(live, true, Plan, later, true));
    }

    [Fact]
    public void 首单与补单的时间和开关互相独立()
    {
        var q = Quote(1.26m, T);
        q.Check(true, false, Plan with { LimitManualProfit = false }, T);
        q.Check(true, true, Plan with { LimitAutoProfit = false }, T);
        Assert.Throws<WatchableQuoteException>(() => q.Check(true, true, Plan with { LimitAutoProfit = false }, T, true));
        Assert.Throws<ArgumentException>(() => q.Check(true, false, Plan, T, true));
        Assert.Throws<ArgumentException>(() => q.Check(true, true, Plan with { MonitorEnabled = false }, T, true));
        Assert.Throws<ArgumentException>(() => TradeQuote.CheckWindow(T, true, T + 30000));
        TradeQuote.CheckWindow(T, true, T + 269999, Plan);
        Assert.Throws<ArgumentException>(() => TradeQuote.CheckWindow(T, true, T + 270000, Plan));
        Assert.Throws<ArgumentException>(() => TradeQuote.CheckWindow(T, true, T + Engine.Step, Plan));
    }
}
