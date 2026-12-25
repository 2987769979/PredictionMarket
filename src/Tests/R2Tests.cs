using System.Globalization;
using System.IO.Compression;
using SignalLab;
using Xunit;

/// <summary>使用验收包的原始三份数据，不执行附件脚本，也不依赖下载目录或网络。</summary>
public class R2Tests
{
    private record Boundary(string Name, Dictionary<string, decimal?> Features, Dictionary<string,int> Expected, string Route);

    /// <summary>按文件名读取仅含 CSV 和 JSON 的嵌入验收数据。</summary>
    private static string Fixture(string file)
    {
        using var archive = new ZipArchive(typeof(R2Tests).Assembly.GetManifestResourceStream("BTC5-R2.cases.zip")!);
        using var reader = new StreamReader(archive.GetEntry(file)!.Open());
        return reader.ReadToEnd();
    }

    /// <summary>解析数字和时间，验收输入没有下一根开盘价，也不需要结算值来计算指标。</summary>
    private static (Bar[] Futures, Dictionary<long, Bar> Spot) Input()
    {
        var data = Fixture("bars.csv").Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)
            .Select(line => line.Trim().Split(',').Select(x => decimal.Parse(x, CultureInfo.InvariantCulture)).ToArray()).ToArray();
        return (data.Select(x => new Bar { T=(long)x[0], H=x[1], L=x[2], C=x[3], Volume=x[4], Buy=x[5],
            Trades=decimal.ToInt64(x[6]), Received=(long)x[0]+Engine.Step }).ToArray(),
            data.ToDictionary(x => (long)x[0], x => new Bar { Venue="S", T=(long)x[0], Volume=x[7],
                Buy=x[8], Received=(long)x[0]+Engine.Step }));
    }

    /// <summary>逐期检查四个组、三个策略、完整来源、主来源、等级、嵌套关系和结算总计。</summary>
    [Fact]
    public void 全月逐期对照验收包()
    {
        var (bars, spot) = Input();
        var expected = Fixture("expected.csv").Split('\n',StringSplitOptions.RemoveEmptyEntries).Skip(1).ToArray();
        Assert.Equal(8663, bars.Length);
        Assert.Equal(8640, expected.Length);
        var rules = R2Rules.Templates();
        var samples = new List<Sample>();
        string[] groups = ["R0","V2_CORE","D_RANGE","J_SPOT"];
        for (int i=0; i<expected.Length; i++)
        {
            var row = expected[i].Trim().Split(',');
            long target = bars[i+23].T + Engine.Step;
            Assert.Equal(long.Parse(row[0]),target);
            var frame = Engine.Calculate(bars,i+23,spot,target)!;
            Assert.Equal(target,frame.Target);
            var signals = rules.Select(r => R2Rules.Evaluate(r,frame,true)).ToArray();
            var graded = R2Rules.Route(signals);
            Assert.Equal(row[9],graded.Level);
            for (int k=0; k<3; k++)
            {
                var s = signals[k];
                Assert.Equal(int.Parse(row[k+6]),s.Direction);
                var refs = rules[k].R2!.AnyOf;
                var matched = refs.Where(g => row[2+Array.IndexOf(groups,g)] != "0").ToArray();
                Assert.Equal(matched,s.Groups);
                Assert.Equal(matched.FirstOrDefault(),s.Primary);
                foreach (var g in refs)
                    Assert.Equal(int.Parse(row[2+Array.IndexOf(groups,g)]),s.Groups.Contains(g) ? s.Direction : 0);
                if (k>0 && signals[k-1].Direction != 0) Assert.Equal(signals[k-1].Direction,s.Direction);
            }
            // 信号确认之后才读取标签，包含最后一个没有目标 K 线输入的窗口。
            samples.Add(new(frame,int.Parse(row[10])));
        }
        var scores = rules.Select(r => Research.Evaluate(samples.ToArray(),r,samples[4320].Frame.Target)["全部"]).ToArray();
        Assert.Equal(new[] {98,246,1120},scores.Select(s => s.N));
        Assert.Equal(new[] {66,150,608},scores.Select(s => s.Wins));
        var tiers = Research.Routes(samples.ToArray(),rules).ToDictionary(b => b.Level);
        Assert.Equal(new R2Bucket("HIGH",98,66,32,0),tiers["HIGH"]);
        Assert.Equal(new R2Bucket("NORMAL",148,84,64,0),tiers["NORMAL"]);
        Assert.Equal(new R2Bucket("LOG_ONLY",874,458,416,0),tiers["LOG_ONLY"]);
        Assert.Equal(7520,tiers["NONE"].Total);
    }

    [Fact]
    public void 平盘只对已命中的方向计一次错误()
    {
        var hit = new Frame(0,"震荡",new() { ["r"]=.4m,["atr"]=.1m,["boll"]=0,["rsi"]=28,
            ["hour"]=0,["trades"]=2,["spot"]=3 });
        var quiet = hit with { Values = new(hit.Values) { ["r"] = 1m } };
        var tiers = Research.Routes([new(hit,0), new(quiet,0)], R2Rules.Templates()).ToDictionary(x => x.Level);
        Assert.Equal(new R2Bucket("HIGH",1,0,1,0),tiers["HIGH"]);
        Assert.Equal(new R2Bucket("NONE",1,0,0,0),tiers["NONE"]);
    }

    /// <summary>布林带、RSI 的闭边界，R、ATR、趋势和现货占比的开边界，以及空 B/N。</summary>
    [Fact]
    public void 二十个边界和诊断一致()
    {
        var cases = Store.Read<Boundary[]>(Fixture("boundaries.json"));
        Assert.Equal(20,cases.Length);
        var rules = R2Rules.Templates();
        foreach (var test in cases)
        {
            var f = new Frame(0,"震荡",test.Features.ToDictionary(x => R2Rules.Field(x.Key), x => x.Value));
            var signals = rules.Select(r => R2Rules.Evaluate(r,f,true)).ToArray();
            foreach (var rule in rules)
                Assert.Equal(test.Expected[rule.R2!.Code],Diagnosis.Inspect(rule,f,true).Direction);
            Assert.Equal(test.Route,R2Rules.Route(signals).Level);
        }
    }

    /// <summary>现货未齐时单独 V2 可用，联跑严格等待；无效数量与乱序行情不当成未命中。</summary>
    [Fact]
    public void 不使用错位迟到或非法数据()
    {
        var (bars, spot) = Input();
        var last = bars[20];
        var time = last.T + Engine.Step;
        var rules = R2Rules.Templates();
        Assert.Null(Engine.Calculate(bars,19,spot,time));
        Assert.Null(Engine.Calculate(bars,20,spot,time-1));
        var stale = spot[last.T];
        foreach (var s in new[] { stale with { T=last.T-Engine.Step },stale with { Received=time+1 },
            stale with { Buy=-1 }, stale with { Volume=0 },stale with { Buy=stale.Volume!.Value+1 } })
        {
            spot[last.T] = s;
            var f = Engine.Calculate(bars,20,spot,time)!;
            Assert.NotNull(rules[0].Predict(f));
            Assert.Null(rules[0].Predict(f,true));
            Assert.Null(rules[1].Predict(f));
            Assert.Null(rules[2].Predict(f));
        }
        spot[last.T] = stale;
        foreach (var b in new[] { last with { Buy=last.Volume!.Value }, last with { Trades=-1 }, last with { L=0 },
            last with { Buy=-1 }, last with { H=last.C-1 } })
        {
            bars[20] = b;
            Assert.Null(rules[0].Predict(Engine.Calculate(bars,20,spot,time)!));
        }
        bars[20] = bars[19];
        Assert.Null(Engine.Calculate(bars,20,spot,time));
        bars[20] = bars[21];
        Assert.Null(Engine.Calculate(bars,20,spot,time+Engine.Step));
    }

    /// <summary>三套同时命中只算一票，关闭通知逐级降级；S4 永远不参与通知，旧版冲突规则独立。</summary>
    [Fact]
    public void 互斥分流开关冲突与去重()
    {
        var versions = R2Rules.Templates().Select((r,i) => new VersionInfo(7+i,7+i,1,r,true,true,null)).ToArray();
        var f = new Frame(0,"震荡",new() { ["r"]=.4m,["atr"]=.1m,["boll"]=0,["rsi"]=28,
            ["hour"]=0,["trades"]=2,["spot"]=3 });
        var window = R2Rules.Inspect(versions,f)!;
        Assert.Equal("HIGH",window.Level);
        Assert.Equal(new[] {"V2_CORE","D_RANGE","J_SPOT"},window.Signals[1].Groups);
        Assert.False(window.Signals[2].Notify);
        var hits = window.Signals.Select((s,i) => new Hit(i+7,i+7,1,versions[i].Rule.Name,1,s.Notify,null,0,s)).ToArray();
        var policy = new Policy();
        Assert.True(policy.Decide(hits).Pass);
        Assert.False((policy with { Minimum=2 }).Decide(hits).Pass);
        Assert.False(policy.Decide([hits[2]]).Pass);
        Assert.False(policy.Decide([hits[0], hits[1] with {Direction=-1}]).Pass);
        Assert.False(policy.Decide([hits[0],new(1,1,1,"旧版",-1,true,null,0)]).Pass);
        Assert.Throws<ArgumentException>(() => (policy with {Combos=[[7,8]]}).Check(versions));
        var text = R2Notice.Compose(f,hits,window.Main!,30000);
        Assert.Contains("重点",text.Title);
        Assert.Contains("同时命中 S3、S4",text.Body);
        versions[0] = versions[0] with {Notify=false};
        var muted = R2Rules.Inspect(versions,f)!;
        Assert.Equal("NORMAL",muted.Level);
        Assert.Equal("V2_CORE",muted.Main!.Primary);
        Assert.Equal("MUTED",R2Rules.Inspect([versions[0],versions[2]],f)!.Level);
        Assert.Equal("LOG_ONLY",R2Rules.Inspect([versions[2]],f)!.Level);
        Assert.Equal("CONFLICT",R2Rules.Route([window.Signals[0],window.Signals[1] with {Direction=-1}]).Level);
    }

    /// <summary>方向通知仅在有效窗口发送。截止时刻、暂停、过早及静默候选都被拦截。</summary>
    [Fact]
    public void 绝对有效期不会随重试延长()
    {
        var end = R2Rules.Expires(0,R2Rules.DefaultTtl);
        Assert.Equal(30000,end);
        Assert.True(R2Rules.Eligible("HIGH",0,29999,end,false));
        Assert.False(R2Rules.Eligible("HIGH",0,30000,end,false));
        Assert.False(R2Rules.Eligible("NORMAL",0,1000,R2Rules.Expires(0,30,900),false));
        Assert.False(R2Rules.Eligible("NORMAL",0,500,end,true));
        Assert.False(R2Rules.Eligible("HIGH",0,-1,end,false));
        Assert.False(R2Rules.Eligible("LOG_ONLY",0,1,end,false));
    }
}
