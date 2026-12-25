using System.Text.Json;

namespace SignalLab;

/// <summary>固定身份随版本保存。开关来自 strategies，规则间的依赖不受开关影响。</summary>
public record KSpec(string RuleSet, int Version, string Code, string Delivery);

/// <summary>BTC5-K v1。只向前取数，分别还原两期原始 K，不依赖上一条通知。</summary>
public static class KRules
{
    public const int Window = 21;
    private record Definition(string Id, string Label, string Delivery);
    private record Config(string RuleSet, int Version, string Symbol, string Instrument,
        int IntervalMs, int WindowBars, bool ClosedBarsOnly, Definition[] Rules);
    private static readonly Config Source = Load();

    private static Config Load()
    {
        using var stream = typeof(KRules).Assembly.GetManifestResourceStream("BTC5-K.json")!;
        var cfg = JsonSerializer.Deserialize<Config>(stream, Store.Json)!;
        if (cfg is not { RuleSet: "BTC5-K", Version: 1, Symbol: Engine.Symbol, Instrument: "USDT_PERPETUAL",
                IntervalMs: Engine.Step, WindowBars: Window, ClosedBarsOnly: true } ||
            !cfg.Rules.Select(r => r.Id).SequenceEqual(["FIRST_K", "K", "RUN3_Q", "RUN4", "BACK", "R15"]) ||
            cfg.Rules.Any(r => r.Delivery != "LOG_ONLY"))
            throw new InvalidDataException("BTC5-K v1 配置不完整");
        return cfg;
    }

    public static bool IsKnown(KSpec s) => s.RuleSet == Source.RuleSet && s.Version == Source.Version &&
        Source.Rules.Any(r => r.Id == s.Code && r.Delivery == s.Delivery);

    // 专用方向字段只允许系统固定版本引用，不加入可编辑指标清单。
    public static Rule[] Templates() => Source.Rules.Select(r => new Rule(
        r.Id == "FIRST_K" ? r.Label : $"{r.Id} · {r.Label}", "全部", new("=", r.Id, 1), new("=", r.Id, -1),
        Btc5K: new(Source.RuleSet, Source.Version, r.Id, r.Delivery))).ToArray();

    public static int Back(decimal low, decimal high, decimal close, decimal lower, decimal upper) =>
        close <= lower || close >= upper ? 0 :
        low < lower && high <= upper ? 1 : high > upper && low >= lower ? -1 : 0;

    public static int Move(decimal delta, decimal atr) =>
        atr <= 0 ? 0 : delta <= -atr ? 1 : delta >= atr ? -1 : 0;

    public static int Edge(decimal? percentB, decimal rsi) =>
        percentB <= .1m && rsi <= 30 ? 1 : percentB >= .9m && rsi >= 70 ? -1 : 0;

    public static (int RB, int EB, int Both, int K) Combine(int back, int move, int edge)
    {
        int a = back == move ? back : 0, b = back == edge ? back : 0;
        return (a, b, a == b ? a : 0, a != 0 ? a : b);
    }

    public static int First(int k, int previous) => k == previous ? 0 : k;

    public static int Run4(ReadOnlySpan<int> colors) =>
        Math.Abs(colors[^4] + colors[^3] + colors[^2] + colors[^1]) == 4 ? -colors[^1] : 0;

    public static int? Volume3(ReadOnlySpan<int> colors, decimal? current, decimal? total) =>
        current is null or < 0 || total is null or <= 0 ? null :
        current * 40 >= total * 3 && Math.Abs(colors[^3] + colors[^2] + colors[^1]) == 3 ? -colors[^1] : 0;

    public static string Regime(decimal close, decimal prior) =>
        close * 1000 >= prior * 1005 ? "UP" : close * 1000 <= prior * 995 ? "DOWN" : "RANGE";

    public static bool Valid(Bar b) => b.Venue == "F" && b.IsClosed && b.T >= 0 && b.T % Engine.Step == 0 &&
        b.L > 0 && b.L <= Math.Min(b.O, b.C) && Math.Max(b.O, b.C) <= b.H;

    /// <summary>Engine 已检查 21 根连续性、收盘标记和实际到达时间。无效 OHLC 不产生方向字段。</summary>
    internal static void AddFeatures(IReadOnlyList<Bar> bars, int i, long at, Dictionary<string, decimal?> values)
    {
        var last = bars[i];
        if (last.T + Engine.Step > at) return;
        decimal? total = 0;
        Span<int> colors = stackalloc int[4];
        for (int j = i - 20; j <= i; j++)
        {
            var b = bars[j];
            if (!Valid(b)) return;
            if (j < i) total += b.Volume >= 0 ? b.Volume : null;
            if (j >= i - 3) colors[j - i + 3] = Math.Sign(b.C - b.O);
        }
        int previous = Price(bars, i - 1, null);
        int current = Price(bars, i, values);
        values["prevK"] = previous;
        values["FIRST_K"] = First(current, previous);
        values["RUN4"] = Run4(colors);
        values["RUN3_Q"] = Volume3(colors, last.Volume, total);
        values["volumeMultiple"] = last.Volume >= 0 && total > 0 ? last.Volume * 20 / total : null;
    }

    // 每次只使用截至 end 的 20 根。上期只返回 K，不能覆盖本期特征。
    private static int Price(IReadOnlyList<Bar> bars, int end, Dictionary<string, decimal?>? values)
    {
        var z = bars[end];
        decimal lower = decimal.MaxValue, upper = 0, sum = 0, tr = 0, rise = 0, change = 0;
        for (int j = end - 19; j <= end; j++)
        {
            var b = bars[j];
            sum += b.C;
            if (j >= end - 12 && j < end)
            {
                lower = Math.Min(lower, b.L);
                upper = Math.Max(upper, b.H);
            }
            if (j < end - 13) continue;
            decimal prev = bars[j - 1].C;
            tr += Math.Max(b.H, prev) - Math.Min(b.L, prev);
            if (j >= end - 5)
            {
                rise += Math.Max(0, b.C - prev);
                change += Math.Abs(b.C - prev);
            }
        }
        int back = Back(z.L, z.H, z.C, lower, upper);
        if (values == null && back == 0) return 0;
        decimal delta = z.C - bars[end - 3].C;
        int move = Move(delta * 14, tr);
        decimal mean = sum / 20, squares = 0;
        for (int j = end - 19; j <= end; j++)
        {
            decimal diff = bars[j].C - mean;
            squares += diff * diff;
        }
        decimal sd = Sqrt(squares / 20);
        decimal? pctB = sd == 0 ? null : .5m + (z.C - mean) / (4 * sd);
        decimal rsi = change == 0 ? 50 : 100 * rise / change;
        int edge = Edge(pctB, rsi);
        var (a, bMatch, both, k) = Combine(back, move, edge);
        if (values != null)
        {
            values["channelLow"] = lower;
            values["channelHigh"] = upper;
            values["delta15"] = delta;
            values["atr14"] = tr / 14;
            values["percentB"] = pctB;
            values["rsi6"] = rsi;
            values["BACK"] = back;
            values["R15"] = move;
            values["EDGE"] = edge;
            values["R_B"] = a;
            values["E_B"] = bMatch;
            values["K_BOTH"] = both;
            values["K"] = k;
        }
        return k;
    }

    // 浮点值只用于初始估计，随后在 decimal 精度内迭代。
    private static decimal Sqrt(decimal x)
    {
        if (x == 0) return 0;
        decimal y = (decimal)Math.Sqrt((double)x);
        for (int i = 0; i < 4; i++)
        {
            decimal next = (y + x / y) / 2;
            if (next == y) break;
            y = next;
        }
        return y;
    }
}
