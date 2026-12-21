using System.Text.Json.Serialization;

namespace SignalLab;

/// <summary>持久化的下单参数。实盘和自动开关只在本次 API 进程内有效。</summary>
public sealed record TradePlan(decimal Amount = 2, decimal PerOrder = 5, decimal Daily = 10,
    decimal MaxPrice = 0.60m, int SlippageBps = 50, int[]? Versions = null)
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
    }

    /// <summary>只接受以分为单位的有限正数。</summary>
    private static bool Money(decimal value) => value is > 0 and <= 1000000 && decimal.Round(value, 2) == value;

    /// <summary>手动和自动在询价和提交前都检查当日已占用本金，未确认订单照常计入。</summary>
    public void CheckAmount(decimal amount, decimal used)
    {
        if (!Money(amount) || amount > PerOrder) throw new ArgumentException("金额须为正数，最多两位小数，且不超过单笔上限");
        if (used + amount > Daily) throw new ArgumentException("已超过当前模式的每日下单额度");
    }

    /// <summary>锁定用户选中的确切版本，换版、停用或仅记录的策略不能自动下单。</summary>
    public void CheckVersions(IEnumerable<int> available)
    {
        if (Versions is not { Length: > 0 } || Versions.Except(available).Any())
            throw new ArgumentException("请选择已启用且可交易的策略，若已换版请重新勾选");
    }

    /// <summary>只统计已勾选版本的实际命中，排除双向信号及互相冲突的命中，与通知开关独立。</summary>
    public (int Direction, string Reason) Decide(Hit[] hits)
    {
        var chosen = hits.Where(h => Versions?.Contains(h.Version) == true && h.R2?.Delivery != "LOG_ONLY").ToArray();
        if (chosen.Length == 0) return (0, "勾选的策略未命中");
        var names = string.Join("、", chosen.Select(h => $"{h.Name} v{h.Rev}"));
        var direction = chosen[0].Direction;
        return direction is 1 or -1 && chosen.All(h => h.Direction == direction)
            ? (direction, names) : (0, "方向冲突，已跳过 · " + names);
    }
}

/// <summary>可成交的单一方向。只从官方详情解析 token，前端不能指定。</summary>
public sealed record PredictionSide(long Market, string External, string Token, decimal Price);

/// <summary>核对后的单期预测市场，按方向定位标的。</summary>
public sealed record PredictionRound(long Target, long Topic, string Title, string Rule, PredictionSide Up, PredictionSide Down)
{
    /// <summary>禁止把缺失、冲突或非法方向误当成下跌。</summary>
    public PredictionSide Side(int direction) => direction switch
    {
        1 => Up, -1 => Down, _ => throw new ArgumentException("请选择上涨或下跌")
    };
}

/// <summary>报价保留在服务器，浏览器只收到一次性确认号和展示数据。</summary>
public sealed record TradeQuote(long Target, int Direction, decimal Amount, decimal Price, decimal Shares,
    decimal Minimum, decimal Fee, long Expires, [property: JsonIgnore] string? QuoteId = null,
    [property: JsonIgnore] PredictionRound? Round = null)
{
    /// <summary>本地演练假设每份 0.50 USDT、无费用。真实场次永远不能引用模拟报价。</summary>
    public static TradeQuote Paper(long target, int direction, decimal amount) =>
        new(target, direction, amount, 0.5m, amount * 2, amount * 2, 0, Math.Min(target + Engine.Step - 10000, Engine.Now + 30000));

    /// <summary>距收盘至少十秒。自动仅在开盘后 30 秒内执行，所有价格均以最少收到的份数再核算。</summary>
    public void Check(bool live, bool automatic, TradePlan plan, long now)
    {
        if (Target != Engine.Floor(now) || now >= Target + Engine.Step - 10000 || Expires <= now + 1000 ||
            automatic && now >= Target + 30000)
            throw new ArgumentException("本期交易时间已过或报价已过期，请重新询价");
        if (Direction is not (1 or -1) || live != (Round != null) || live && (Round!.Target != Target || string.IsNullOrWhiteSpace(QuoteId)))
            throw new ArgumentException("场次、模式或方向不匹配");
        if (Price <= 0 || Price > plan.MaxPrice || Minimum <= 0 || Shares < Minimum || Fee < 0 || Amount > Minimum * plan.MaxPrice)
            throw new ArgumentException("报价无效或按最低到手份数计算的成本超过上限");
    }
}
