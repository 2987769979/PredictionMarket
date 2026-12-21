using SignalLab;
using Xunit;

/// <summary>验证候选隔离、区间参数、未触发时间和原有任务兼容性。</summary>
public class ComparisonTests
{
    /// <summary>原版永远第一，涨跌两侧同步修改不会枚举成笛卡尔积。</summary>
    [Fact]
    public void 显式对比不改变基准与发布成绩()
    {
        var rule = Engine.Templates()[1];
        var before = Store.Pack(rule);
        var v = new VersionInfo(2,2,1,rule,true,true,null);
        var task = new RunRequest(0, 300000, [2], [], [
            [new(2,.25m),new(5,.25m)], [new(2,.30m),new(5,.30m)], [new(2,.35m),new(5,.35m)]
        ]);
        Assert.Equal(4, task.Check([v]));
        var rows = Comparison.Build(rule,task.Candidates!);
        Assert.Equal(new[] { .20m,.25m,.30m,.35m },rows.Select(r => r.Down.Leaves().Last().Value));
        Assert.Equal(rows.Select(r => r.Down.Leaves().Last().Value),rows.Select(r => r.Up.Leaves().Last().Value));
        Assert.Equal(before,Store.Pack(rule));
        Assert.False(task.UpdatesVersions);
        Assert.False(Store.Read<RunRequest>(Store.Pack(task)).UpdatesVersions);
        Assert.True(Store.Read<RunRequest>("""{"start":0,"end":300000,"ids":[2],"axes":[]}""").UpdatesVersions);
        Assert.False(new RunRequest(0,300000,[2],[new(2,.2m,.3m,.1m)]).UpdatesVersions);
        Assert.Throws<ArgumentException>(() => (task with { Axes = [new(2,.2m,.3m,.1m)] }).Check([v]));
    }

    /// <summary>逐项拒绝重复方案、错误索引和非法上下界。</summary>
    [Fact]
    public void 候选校验()
    {
        var r = Engine.Templates()[0];
        Assert.Throws<ArgumentException>(() => Comparison.Build(r,[]));
        Assert.Throws<ArgumentException>(() => Comparison.Build(r,[[new(2,.20m)]]));
        Assert.Throws<ArgumentException>(() => Comparison.Build(r,[[new(2,.25m)],[new(2,.250m)]]));
        Assert.Throws<ArgumentException>(() => Comparison.Build(r,[[new(2,.25m),new(2,.4m)]]));
        Assert.Throws<ArgumentException>(() => Comparison.Build(r,[[new(10,.25m)]]));
        var range = r with { Up = new("between","rsi",5,Upper:15) };
        Assert.Throws<ArgumentException>(() => Comparison.Build(range,[[new(0,40,20)]]));
        var copy = Comparison.Build(range,[[new(0,10,20)]])[1];
        Assert.True(copy.Up.Evaluate(new() { ["rsi"]=20 }));
        Assert.Equal(15,range.Up.Upper);
    }

    /// <summary>首尾连续空窗均计入；跳过缺失和时间断档，双向也算命中。</summary>
    [Fact]
    public void 连续窗口和日均触发()
    {
        const long s = Engine.Step;
        var stats = ComparisonStats.Measure([(0,0),(s,0),(2*s,null),(3*s,0),(4*s,2),(5*s,1),
            (6*s,0),(9*s,0),(10*s,0),(11*s,0)],0,12*s);
        Assert.Equal(3,stats.QuietWindows);
        Assert.Equal(9*s,stats.QuietStart);
        Assert.Equal(2,stats.Hits);
        Assert.Equal(48,stats.PerDay);
        Assert.Equal(12,stats.Expected);
        var zero = ComparisonStats.Measure([(0,0),(s,0)],0,2*s);
        Assert.Equal(0,zero.Hits);
        Assert.Equal(2,zero.QuietWindows);
        Assert.Null(ComparisonStats.Measure([(0,1)],0,s).QuietStart);
    }
}
