using SignalLab;
using Xunit;

/// <summary>验证实时策略的互斥计数及查询时间边界。</summary>
public class ReportTests
{
    /// <summary>比率只使用有明确判定的方向信号。</summary>
    [Fact]
    public void 命中总数保留非判定类型()
    {
        var row = new StrategyStats { Wins = 3, Losses = 1, Pending = 1, Conflicts = 1, Ties = 1 };
        Assert.Equal(7, row.Total);
        Assert.Equal(4, row.N);
        Assert.Equal(0.75m, row.Accuracy);
        Assert.Equal(0.25m, row.ErrorRate);
    }

    /// <summary>暂无命中或仅有平局、冲突和待结算时不展示虚假的零正确率。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void 无样本时比率为空(long n)
    {
        var row = new StrategyStats { Pending = n, Ties = n, Conflicts = n };
        Assert.Equal(3 * n, row.Total);
        Assert.Null(row.Accuracy);
        Assert.Null(row.ErrorRate);
    }

    /// <summary>检查左闭右开区间和可选起止日期。</summary>
    [Fact]
    public void 查询区间允许缺省但不允许倒置()
    {
        new QueryRange(null, null).Check();
        new QueryRange(null, 1000).Check();
        new QueryRange(1000, null).Check();
        new QueryRange(1000, 1001).Check();
        Assert.Throws<ArgumentException>(() => new QueryRange(1000, 1000).Check());
        Assert.Throws<ArgumentException>(() => new QueryRange(1001, 1000).Check());
        Assert.Throws<ArgumentException>(() => new QueryRange(-1, null).Check());
    }
}
