using System.Text.Json.Serialization;

namespace SignalLab;

/// <summary>持久化的下单参数。实盘和自动开关只在本次 API 进程内有效。</summary>
public sealed record TradePlan(decimal Amount = 2, decimal PerOrder = 5, decimal Daily = 10,
    decimal MaxPrice = 0.60m, int SlippageBps = 50, int[]? Versions = null,
    bool LimitAutoProfit = true, bool LimitManualProfit = true, decimal MinProfitPct = 30,
    bool MonitorEnabled = true, decimal MonitorProfitPct = 200, int PollSeconds = 2, int StopBeforeSeconds = 30,
    bool RetryFailedEnabled = true, int RetryDelaySeconds = 6)
{
    /// <summary>在服务端统一约束金额精度、每日预算、最高单位成本和滑点。</summary>
    public void Check()
    {
        if (!Money(Amount) || !Money(PerOrder) || !Money(Daily) || Amount > PerOrder || PerOrder > Daily)
            throw new ArgumentException("金额须为正数，最多两位小数，自动金额 ≤ 单笔上限 ≤ 每日上限");
        if (MaxPrice is <= 0 or >= 1 || decimal.Round(MaxPrice, 4) != MaxPrice || SlippageBps is < 1 or > 500)
            throw new ArgumentException("每份最高成本需在 0 与 1 之间，滑点范围 1 至 500 基点");
        if (Versions is { } ids && (ids.Length > 100 || ids.Any(i => i <= 0) || ids.Distinct().Count() != ids.Length))
            throw new ArgumentException("请检查勾选的策略版本");
        if (!ValidPercent(MinProfitPct) || !ValidPercent(MonitorProfitPct) ||
            MonitorEnabled && LimitAutoProfit && MonitorProfitPct < MinProfitPct)
            throw new ArgumentException("净盈利率需在 0 至 100000% 之间，最多两位小数，补单门槛不能低于自动首单");
        if (PollSeconds is < 1 or > 60 || StopBeforeSeconds is < 10 or > 270)
            throw new ArgumentException("监控间隔须为 1 至 60 秒，截止时间须为收盘前 10 至 270 秒");
        if (RetryDelaySeconds is < 1 or > 60)
            throw new ArgumentException("失败重试间隔须为 1 至 60 秒");
    }

    private static bool ValidPercent(decimal value) => value is >= 0 and <= 100000 && decimal.Round(value, 2) == value;
    public long MonitorEnd(long target) => target + Engine.Step - StopBeforeSeconds * 1000L;

    public decimal? ProfitFloor(bool automatic, bool followup)
    {
        if (followup)
        {
            if (!automatic || !MonitorEnabled) throw new ArgumentException("当前未启用自动补单");
            return MonitorProfitPct;
        }
        return (automatic ? LimitAutoProfit : LimitManualProfit) ? MinProfitPct : null;
    }

    /// <summary>只接受以分为单位的有限正数。</summary>
    private static bool Money(decimal value) => value is > 0 and <= 1000000 && decimal.Round(value, 2) == value;

    /// <summary>手动和自动在询价和提交前都检查当日已占用本金，未确认订单照常计入。</summary>
    public void CheckAmount(decimal amount, decimal used)
    {
        if (!Money(amount) || amount > PerOrder) throw new ArgumentException("金额须为正数，最多两位小数，且不超过单笔上限");
        if (used + amount > Daily) throw new ArgumentException("已超过当前模式的每日下单额度");
    }

    /// <summary>交易名单按精确版本保存，独立于通知方式和全局启停状态。</summary>
    public TradePlan WithAutoOrder(int version, bool enabled)
    {
        if (version <= 0) throw new ArgumentException("策略版本不存在");
        int[] ids = Versions ?? [];
        if (ids.Contains(version) == enabled) return this;
        var plan = this with { Versions = enabled ? [.. ids, version] : ids.Where(id => id != version).ToArray() };
        plan.Check();
        return plan;
    }

    /// <summary>停用或换版后清理失效项，新版本需要单独加入。</summary>
    public TradePlan RetainActive(IEnumerable<int> active)
    {
        if (Versions is not { Length: > 0 }) return this;
        var ids = Versions.Intersect(active).ToArray();
        return ids.Length == Versions.Length ? this : this with { Versions = ids };
    }

    /// <summary>锁定用户选中的确切版本。下单前再次核对真实启用状态。</summary>
    public void CheckVersions(IEnumerable<int> available)
    {
        if (Versions is not { Length: > 0 } || Versions.Except(available).Any())
            throw new ArgumentException("请在策略管理中为运行中的版本开启自动下单");
    }

    /// <summary>先校验整期方向，再逐版本下单。通知合并规则不影响下单，同一版本每期只处理一次。</summary>
    public (Hit[] Orders, string? SkipReason) Decide(Hit[] hits, bool kReplay = false)
    {
        var chosen = hits.Where(h => Versions?.Contains(h.Version) == true && !(kReplay && h.KCode != null)).ToArray();
        if (chosen.Length == 0) return ([], "参与自动下单的策略未命中");
        var direction = chosen[0].Direction;
        if (direction is not (1 or -1) || chosen.Any(h => h.Direction != direction))
            return ([], "方向冲突，已跳过 · " + string.Join("、", chosen.Select(h => $"{h.Name} v{h.Rev}")));
        return (chosen.DistinctBy(h => h.Version).OrderBy(h => h.Version).ToArray(), null);
    }
}

/// <summary>可成交的单一方向。只从官方详情解析 token，前端不能指定。</summary>
public sealed record PredictionSide(long Market, string External, string Token, decimal Price);

/// <summary>核对后的单期预测市场，按方向定位标的。</summary>
public sealed record PredictionRound(long Target, long Topic, string Title, string Rule, PredictionSide Up, PredictionSide Down,
    decimal? StartPrice = null)
{
    /// <summary>禁止把缺失、冲突或非法方向误当成下跌。</summary>
    public PredictionSide Side(int direction) => direction switch
    {
        1 => Up, -1 => Down, _ => throw new ArgumentException("请选择上涨或下跌")
    };

    public bool SameContract(PredictionRound other, int direction)
    {
        var a = Side(direction);
        var b = other.Side(direction);
        return Target == other.Target && Topic == other.Topic && Rule == other.Rule &&
            a.Token == b.Token && a.Market == b.Market && a.External == b.External;
    }
}

/// <summary>每份兑付与 BTC 标的起止价格含义不同，缺少后者时不从其他行情补齐。</summary>
public sealed record PredictionSettlement(decimal Payout, decimal? StartPrice, decimal? EndPrice);

/// <summary>币安订单历史回告。失败编号和原因来自原始订单记录，缺失时保持空值。</summary>
public sealed record PredictionReceipt(string Status, decimal Amount, decimal Shares,
    string FailureCode = "", string FailureReason = "");

/// <summary>只有确认尚未提交的价格、时效或询价网络问题才允许继续观察。余额、权限及其他异常关闭本次机会。</summary>
public sealed class WatchableQuoteException(string message) : ArgumentException(message);

/// <summary>报价保留在服务器，浏览器只收到一次性确认号和展示数据。</summary>
public sealed record TradeQuote(long Target, int Direction, decimal Amount, decimal Price, decimal Shares,
    decimal Minimum, decimal Fee, long Expires, [property: JsonIgnore] string? QuoteId = null,
    [property: JsonIgnore] PredictionRound? Round = null, long QuotedAt = 0)
{
    /// <summary>模拟成交只用刚收到的价格和份数，销毁实盘编号，绝不延长平台的有效期。</summary>
    public TradeQuote AsPaper()
    {
        if (string.IsNullOrWhiteSpace(QuoteId) || Round == null || QuotedAt <= 0 || Expires <= QuotedAt)
            throw new ArgumentException("未取得完整的币安询价，暂停模拟成交");
        return this with { QuoteId = null, Expires = Math.Min(Expires, QuotedAt + 5000) };
    }

    /// <summary>手动模拟确认沿用本期交易窗口，不受预览用时影响。</summary>
    public static void CheckWindow(long target, bool automatic, long now, TradePlan? followupPlan = null)
    {
        if (target != Engine.Floor(now)) throw new ArgumentException("场次已切换，请选择本期重新下单");
        if (now >= target + Engine.Step - 10000) throw new ArgumentException("本期已进入收盘前 10 秒，停止接单");
        if (followupPlan != null)
        {
            if (!automatic || !followupPlan.MonitorEnabled || now >= followupPlan.MonitorEnd(target))
                throw new ArgumentException("本期补单监控已截止或关闭");
        }
        else if (automatic && now >= target + 30000) throw new ArgumentException("本期已超过开盘后 30 秒的自动下单时间");
    }

    // 按获胜每份兑付 1 USDT 假设计算。展示值不参与比较，避免边界四舍五入导致误下单。
    public decimal? ProfitPct => Amount > 0 && Minimum > 0
        ? decimal.Floor((Minimum - Amount) * 10000m / Amount) / 100m : null;

    public void Check(bool live, bool automatic, TradePlan plan, long now, bool followup = false)
    {
        CheckWindow(Target, automatic, now, followup ? plan : null);
        if (Direction is not (1 or -1) || Round == null || Round.Target != Target ||
            (live ? string.IsNullOrWhiteSpace(QuoteId) : QuoteId != null))
            throw new ArgumentException("场次、模式或方向不匹配");
        if (Amount <= 0 || Price is <= 0 or > 1 || Minimum <= 0 || Shares < Minimum || Fee < 0 || Expires <= 0)
            throw new ArgumentException("币安返回的价格、份数、费用或有效期异常");
        if (live && Expires <= now + 1000) throw new WatchableQuoteException("实盘报价已过期或即将过期，请重新询价");
        if (!live && (QuotedAt < Target || QuotedAt > now + 1000 || Expires <= QuotedAt))
            throw new ArgumentException("币安报价时间异常，请重新询价");
        if (!live && (Expires <= now || now - QuotedAt >= 5000))
            throw new WatchableQuoteException("币安返回的实时价格已失效，未模拟成交");
        var floor = plan.ProfitFloor(automatic, followup);
        if (Price > plan.MaxPrice || Amount > Minimum * plan.MaxPrice)
            throw new WatchableQuoteException($"均价 {Price:0.####}，最低到手 {Minimum} 份，{(Price > plan.MaxPrice ? "均价" : $"每份成本 {Amount / Minimum:0.######}")} 超过上限 {plan.MaxPrice}");
        if (floor is decimal pct && Minimum * 100m < Amount * (100m + pct))
            throw new WatchableQuoteException($"最低到手 {Minimum} 份，若获胜净盈利率 {ProfitPct:0.##}% 低于{(followup ? "补单" : "首次")}要求 {pct}%");
    }
}
