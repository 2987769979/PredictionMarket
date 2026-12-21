using SignalLab;
using Xunit;

/// <summary>诊断依据原规则树，独立统计所有叶子，不能把短路条件或未启用窗口当作真实命中。</summary>
public class DiagnosisTests
{
    /// <summary>用曾经差一个 ATR 条件的值，验证展示舍入不会改变交易窗口判定。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void 同一窗口的三个模板只差波动率(int index)
    {
        var rule = Engine.Templates()[index];
        var frame = new Frame(0, "下跌", new() { ["r"] = .3228m, ["boll"] = .0336m, ["rsi"] = 16.25m,
            ["spot"] = 34.7m, ["atr"] = .204491m });
        var result = Diagnosis.Inspect(rule, frame);
        Assert.Equal(0, result.Direction);
        Assert.Equal(2, result.Up.Matched);
        Assert.Equal(3, result.Up.Total);
        Assert.Equal("atr", Assert.Single(result.Up.Checks, c => c.Blocks).Key);
        Assert.DoesNotContain(result.Down.Checks, c => c.Blocks);
        frame.Values["atr"] = .2m;
        Assert.Equal(0, Diagnosis.Inspect(rule, frame).Direction);
        frame.Values["atr"] = .19999m;
        Assert.Equal(1, Diagnosis.Inspect(rule, frame).Direction);
    }

    /// <summary>满足一个 OR 分支即可通过；缺数据在三值逻辑中单独表示。</summary>
    [Fact]
    public void 嵌套条件与缺失数据()
    {
        var up = new Node("all", Children: [new("any", Children: [new(">", "atr", 1), new(">", "spot", 1)]),new(">", "rsi", 70)]);
        var rule = new Rule("嵌套", "全部", up, new("<","r",.5m));
        var frame = new Frame(0,"震荡",new() { ["r"]=1, ["atr"]=2, ["spot"]=0, ["rsi"]=65 });
        var result = Diagnosis.Inspect(rule,frame);
        Assert.Equal("rsi", Assert.Single(result.Up.Checks, c => c.Blocks).Key);
        frame.Values["atr"]=0;
        Assert.DoesNotContain(Diagnosis.Inspect(rule,frame).Up.Checks,c => c.Blocks);
        frame.Values["rsi"]=80;
        Assert.Equal(2,Diagnosis.Inspect(rule,frame).Up.Checks.Count(c => c.Blocks));
        frame.Values["atr"]=null;
        Assert.Null(Diagnosis.Inspect(rule,frame).Direction);
        frame.Values["spot"]=2;
        Assert.Equal(1,Diagnosis.Inspect(rule,frame).Direction);
        frame.Values["r"]=.4m;
        Assert.Equal(2,Diagnosis.Inspect(rule,frame).Direction);
    }

    /// <summary>震荡门槛与叶子进度分开，行情不符时不把其他指标误算成单项阻断。</summary>
    [Fact]
    public void 行情过滤独立判断()
    {
        var rule = Engine.Templates()[4];
        var frame = new Frame(0, "上涨", new() { ["r"]=2.2m, ["trades"]=1.5m });
        var d = Diagnosis.Inspect(rule,frame);
        Assert.True(d.RegimeBlocks);
        Assert.Equal(0,d.Direction);
        Assert.Equal(d.Down.Total,d.Down.Matched);
        Assert.Equal(-1,Diagnosis.Inspect(rule,frame with { Regime="震荡" }).Direction);
    }

    /// <summary>快照优先，旧发布日志支持切版、通知设置和停用。</summary>
    [Fact]
    public void 历史启用时间不会追算()
    {
        var v = new VersionInfo(10,2,1,Engine.Templates()[0],true,true,null);
        var v2 = v with { Id=11, Rev=2 };
        var history = new ActivationHistory([v,v2],2,[
            (100, v.Rule.Name + " v1 {\"active\":true}"),
            (150, v.Rule.Name + " v1 {\"active\":null,\"notify\":false}"),
            (200, v.Rule.Name + " v2 {\"active\":true}"),
            (300, v.Rule.Name + " v2 {\"active\":false}") ]);
        Assert.False(history.Resolve(10,90,null,false).Active);
        Assert.True(history.Resolve(10,160,null,false).Active);
        Assert.False(history.Resolve(10,260,null,false).Active);
        Assert.False(history.Resolve(11,320,null,false).Active);
        Assert.True(history.Resolve(10,320,[10],false).Active);
        Assert.True(history.Resolve(10,90,null,true).Active);
        Assert.Null(new ActivationHistory([v],2,[]).Resolve(10,120,null,false).Active);
    }
}
