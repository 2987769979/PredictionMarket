using SignalLab;
using Xunit;

/// <summary>覆盖公式边界、窗口隔离、组合投票和历史基线。</summary>
public class Verification
{
    /// <summary>制造可精确控制的闭合 K 线。</summary>
    private static Bar[] Flat() => Enumerable.Range(0, 24).Select(i => new Bar { T = i * Engine.Step, O = 100, H = 101, L = 99, C = 100, Volume = 20, Buy = 20, Trades = 100, Received = 1 }).ToArray();
    /// <summary>构造参与或不参与投票的策略命中记录。</summary>
    private static Hit H(int id, int d, bool notify = true) => new(id, id, 1, "策略" + id, d, notify, null, 0);

    [Fact]
    public void 零分母保留空值且平盘相对强弱为五十()
    {
        var f = Engine.Calculate(Flat(), 23, new Dictionary<long, Bar>())!;
        Assert.Null(f.Values["r"]); Assert.Null(f.Values["boll"]); Assert.Null(f.Values["spot"]);
        Assert.Equal(50m, f.Values["rsi"]); Assert.Equal(2m, f.Values["atr"]); Assert.Equal(1m, f.Values["trades"]);
    }
    [Fact]
    public void 缺口及迟到数据不得进入快照()
    {
        var a = Flat();
        Assert.Null(Engine.Calculate(a, 22, new Dictionary<long, Bar>(), 0));
        a[15] = a[15] with { T = 0 };
        Assert.Null(Engine.Calculate(a, 22, new Dictionary<long, Bar>()));
    }
    [Fact]
    public void 条件嵌套和闭区间逻辑()
    {
        var test = new Node("any", Children: [new Node("between", "r", 1, Upper: 2), new("all", Children: [new(">", "rsi", 70), new(">", "atr", 2)])]);
        test.Check(); Assert.True(test.Evaluate(new() { ["r"] = 2 }));
        Assert.True(test.Evaluate(new() { ["rsi"] = 71, ["atr"] = 3 }));
        Assert.Null(test.Evaluate(new() { ["rsi"] = 70 }));
        Assert.Throws<ArgumentException>(() => new Node("all", Children: []).Check());
    }
    [Fact]
    public void 组合要求同向满足后保留冲突()
    {
        var p = new Policy(Mode: "combo", Combos: [[1, 2], [1, 4]]);
        Assert.False(p.Decide([H(1, 1), H(2, -1)]).Pass);
        Assert.True(p.Decide([H(1, 1), H(4, 1), H(3, -1)]).Conflict);
        Assert.True(p.Decide([H(1, 1), H(4, 1), H(3, -1)]).Pass);
        Assert.False(p.Decide([H(1, 1), H(4, 1, false)]).Pass);
    }
    [Fact]
    public void 同一策略不能重复计票()
    {
        var p = new Policy(Minimum: 2);
        Assert.False(p.Decide([H(1, 1), H(1, 1)]).Pass);
        Assert.True(p.Decide([H(1, -1), H(2, -1), H(3, 1)]).Pass);
        Assert.False(p.Decide([H(1, 1), H(2, 1), H(3, -1, false)]).Conflict);
    }
    [Fact]
    public void 多维搜索包含端点且不修改原规则()
    {
        var r = Engine.Templates()[0];
        var all = Research.Expand(r, [new(0, .3m, .5m, .1m), new(3, 2, 3, 1)]).ToArray();
        Assert.Equal(6, all.Length); Assert.Equal(.5m, r.Up.Leaves().First().Value);
        Assert.Equal(3m, all.Last().Down.Leaves().First().Value);
    }
    [Fact]
    public void 目标线只用于结算且平局排除()
    {
        var a = Flat(); var r = Engine.Templates()[5];
        for (int i = 0; i < a.Length; i++) a[i] = a[i] with { Buy = 1 };
        var samples = Research.Samples(a, [], 0, long.MaxValue);
        var score = Research.Evaluate(samples, r, 0)["全部"];
        Assert.Equal(3, score.Ties); Assert.Equal(0, score.N); Assert.Null(score.Accuracy);
        a[^1] = a[^1] with { C = 101, Buy = 19 };
        var after = Research.Samples(a, [], 0, long.MaxValue);
        Assert.Equal(samples[^1].Frame.Values, after[^1].Frame.Values);
        Assert.Equal(1, Research.Evaluate(after, r, 0)["全部"].Wins);
    }
    [Fact]
    public void 三十天逐策略回归_提供本地数据时运行()
    {
        var file = Environment.GetEnvironmentVariable("SIGNALLAB_FIXTURE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "BTC_30d_extended.csv");
        if (!File.Exists(file)) return;
        var input = Store.Csv(file).ToArray(); var bars = input.Where(b => b.Venue == "F").ToArray();
        var data = Research.Samples(bars, input.Where(b => b.Venue == "S").ToDictionary(b => b.T), bars[24].T, bars[^1].T + Engine.Step);
        Assert.Equal(8640, data.Length);
        var all = Engine.Templates().Select(r => Research.Evaluate(data, r, data[4320].Frame.Target)["全部"]).ToArray();
        Assert.Equal(new[] { 66, 86, 74, 64, 48, 561 }, all.Select(x => x.Wins));
        Assert.Equal(new[] { 103, 135, 117, 104, 73, 1038 }, all.Select(x => x.N));
        Assert.Equal(new[] { 21, 21, 29, 17, 14, 189 }, all.Select(x => x.TestWins));
        Assert.Equal(new[] { 28, 36, 52, 26, 17, 354 }, all.Select(x => x.TestN));
    }
}
