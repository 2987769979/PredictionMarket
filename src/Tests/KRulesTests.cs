using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using SignalLab;
using Xunit;

public class KRulesTests
{
    private static string Fixture(string name)
    {
        using var archive = new ZipArchive(typeof(KRulesTests).Assembly.GetManifestResourceStream("BTC5-K.cases.zip")!);
        using var reader = new StreamReader(archive.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }

    private static readonly Bar[] Bars = KReplay.Read(new StringReader(Fixture("bars.csv")));
    private static readonly Rule[] Rules = KRules.Templates();

    [Fact]
    public void 全月逐期方向行情结算及分组()
    {
        Assert.Equal(8664, Bars.Length);
        var samples = Research.Samples(Bars, [], Bars[24].T, Bars[^1].T + Engine.Step);
        Assert.Equal(8640, samples.Length);
        Assert.Equal([4215,4417,8], new[] { 1,-1,0 }.Select(d => samples.Count(s => s.Actual == d)));
        using var csv = new StringWriter();
        KReplay.Export(samples, csv);
        var actual = csv.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var expected = Fixture("expected.csv").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(8641, actual.Length);
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 1; i < actual.Length; i++)
        {
            var cells = expected[i].Split(',');
            Assert.Equal(cells[0] + "," + string.Join(",", cells[2..^1]), actual[i]);
            Assert.Equal(int.Parse(cells[^1]), samples[i - 1].Actual);
        }
        var groups = Rules.Select(r => Research.Evaluate(samples, r, samples[4320].Frame.Target)).ToArray();
        var scores = groups.Select(g => g["全部"]).ToArray();
        Assert.Equal([505,574,565,861,1095,2762], scores.Select(s => s.N));
        Assert.Equal([310,344,325,493,609,1505], scores.Select(s => s.Wins));
        Assert.Equal([0,0,0,0,1,1], scores.Select(s => s.Ties));
        Assert.Equal([(102,70),(141,85),(262,155)], new[] { "上涨","下跌","震荡" }
            .Select(g => (groups[0][g].N, groups[0][g].Wins)));
        foreach (var r in Rules) Store.Read<Rule>(Store.Pack(r)).Check();
    }

    [Fact]
    public void 验收包三十七组边界()
    {
        var tests = Store.Read<JsonElement[]>(Fixture("boundary.json"));
        Assert.Equal(37, tests.Length);
        foreach (var test in tests)
        {
            var x = test.GetProperty("in");
            decimal D(int i) => decimal.Parse(x[i].ToString(), CultureInfo.InvariantCulture);
            decimal? Optional(int i) => x[i].ValueKind == JsonValueKind.Null ? null : D(i);
            int[] Colors() => x[0].EnumerateArray().Select(c => c.GetInt32()).ToArray();
            int[] Combine()
            {
                var (a,b,both,k) = KRules.Combine((int)D(0), (int)D(1), (int)D(2));
                return [a,b,both,k];
            }
            object? result = test.GetProperty("fn").GetString() switch
            {
                "back" => KRules.Back(D(0),D(1),D(2),D(3),D(4)),
                "edge" => KRules.Edge(Optional(0), D(1)),
                "move" => KRules.Move(D(0),D(1)),
                "first" => KRules.First((int)D(0), (int)D(1)),
                "combine" => Combine(),
                "run4" => KRules.Run4(Colors()),
                "volume3" => KRules.Volume3(Colors(), Optional(1), Optional(2)),
                "regime" => KRules.Regime(D(0),D(1)),
                _ => throw new InvalidDataException()
            };
            Assert.True(Store.Pack(test.GetProperty("out")) == Store.Pack(result), test.GetProperty("name").GetString());
        }
    }

    [Fact]
    public void 严格使用二十一根连续闭合永续行情()
    {
        var window = Bars[3..24];
        long at = Bars[24].T;
        Frame? Calc(Bar[] bars) => Engine.Calculate(bars, bars.Length - 1, new Dictionary<long, Bar>(), at);
        Assert.Null(Calc(window[1..]));
        Assert.Null(Calc(window[..8].Concat(window[9..]).Append(Bars[24]).ToArray()));
        var old = window[8];
        foreach (var bad in new[] { old with { IsClosed = false }, old with { T = window[7].T },
            old with { T = old.T + 2 * Engine.Step }, old with { Received = at + 1 }, old with { O = old.H + 1 },
            old with { L = 0 }, old with { Venue = "S" }, old with { H = old.C - 1 } })
        {
            window[8] = bad;
            var invalid = Calc(window);
            Assert.All(Rules, r => Assert.True(invalid == null || r.Predict(invalid) == null));
        }
        window[8] = old;
        var f = Calc(window)!;
        Assert.Equal(at, f.Target);
        Assert.Equal(1, Rules[2].Predict(f));
        foreach (var i in new[] { 0, 15, 20 })
        foreach (var q in new decimal?[] { null, -1 })
        {
            var changed = window.ToArray();
            changed[i] = changed[i] with { Volume = q };
            var other = Calc(changed)!;
            Assert.Null(Rules[2].Predict(other));
            Assert.All(Rules.Where(r => r.Btc5K!.Code != "RUN3_Q"), r => Assert.Equal(r.Predict(f), r.Predict(other)));
        }
        Assert.Null(Rules[2].Predict(Calc(window.Select(b => b with { Volume = 0 }).ToArray())!));
        window[^1] = window[^1] with { Volume = 0 };
        Assert.Equal(0, Rules[2].Predict(Calc(window)!));
    }

    [Fact]
    public void 只启用首次提醒且重启后仍然去重()
    {
        long start = DateTimeOffset.Parse("2026-11-17T11:35:00+08:00").ToUnixTimeMilliseconds();
        int index = Array.FindIndex(Bars, b => b.T == start);
        var active = new VersionInfo(1,1,1,Rules[0],true,true,null);
        for (int i = index; i <= index + 1; i++)
        {
            var f = Engine.Calculate(Bars[(i-21)..i], 20, new Dictionary<long, Bar>(), Bars[i].T)!;
            Assert.Equal(-1, f.Values["K"]);
            var s = Assert.Single(KNotice.Inspect([active], f, [], true)!.Signals);
            Assert.Equal(i == index ? -1 : 0, s.Direction);
            Assert.Equal(s.Direction, Diagnosis.Inspect(active.Rule, f).Direction);
        }
    }

    [Theory]
    [InlineData("06:40",1,"45700.1","46729.8","-535.7","194.6786","-0.155622","20.2064",1,0)]
    [InlineData("14:10",-1,"47383.1","47974.2","288.9","186.7857","0.958900","86.0279",0,-1)]
    public void 十二月七日快照及目标隔离(string time, int direction, string lower, string upper,
        string delta, string atr, string percentB, string rsi, int volume, int run4)
    {
        long target = DateTimeOffset.Parse($"2026-12-07T{time}:00+08:00", CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        int i = Array.FindIndex(Bars, b => b.T == target);
        var slice = Bars[(i-21)..(i+1)];
        var sample = Assert.Single(Research.Samples(slice, [], target, target + Engine.Step));
        Assert.Equal(1, sample.Actual);
        var v = sample.Frame.Values;
        Assert.All(new[] { "FIRST_K", "K", "BACK", "R15", "EDGE", "R_B", "E_B", "K_BOTH" }, key =>
            Assert.Equal(direction, v[key]));
        Assert.Equal(volume, v["RUN3_Q"]);
        Assert.Equal(run4, v["RUN4"]);
        void Check(string key, string value, int digits) =>
            Assert.Equal(decimal.Parse(value, CultureInfo.InvariantCulture), decimal.Round(v[key]!.Value, digits));
        Check("channelLow", lower, 1);
        Check("channelHigh", upper, 1);
        Check("delta15", delta, 1);
        Check("atr14", atr, 4);
        Check("percentB", percentB, 6);
        Check("rsi6", rsi, 4);
        slice[^1] = slice[^1] with { O = slice[^1].C, C = slice[^1].O };
        var reversed = Assert.Single(Research.Samples(slice, [], target, target + Engine.Step));
        Assert.Equal(-1, reversed.Actual);
        Assert.Equal(sample.Frame.Values, reversed.Frame.Values);
    }

    [Fact]
    public void 冲突静默补数与手动加入自动下单()
    {
        var versions = Rules.Select((r,i) => new VersionInfo(i+1,i+1,1,r,true,true,null)).ToArray();
        var f = new Frame(0, "震荡", new() { ["FIRST_K"]=1, ["K"]=1, ["R15"]=-1, ["BACK"]=1, ["RUN4"]=0, ["RUN3_Q"]=null });
        var conflict = KNotice.Inspect(versions, f, [], true)!;
        Assert.Equal("CONFLICT", conflict.Level);
        Assert.All(conflict.Signals, s => Assert.NotNull(s.Reason));
        versions[^1] = versions[^1] with { Notify = false };
        Assert.Equal("READY", KNotice.Inspect(versions, f, [], true)!.Level);
        Assert.Equal("REPLAY", KNotice.Inspect(versions, f, [], false)!.Level);
        Assert.Equal("LOG_ONLY", KNotice.Inspect(versions.Select(v => v with { Notify = false }), f, [], true)!.Level);
        var old = new Hit(7,7,1,"旧策略",-1,true,null,0);
        Assert.Equal("CONFLICT", KNotice.Inspect(versions, f, [old], true)!.Level);
        var plan = new TradePlan(Versions: [7]);
        foreach (var v in versions)
        {
            var hit = new Hit(v.Sid, v.Id, v.Rev, v.Rule.Name, 1, false, null, 0, KCode: v.Rule.Btc5K!.Code);
            Assert.Equal(old, Assert.Single(plan.Decide([old, hit]).Orders));
            var selected = plan.WithAutoOrder(v.Id, true);
            Assert.Equal(hit, Assert.Single(selected.Decide([hit]).Orders));
            Assert.Empty(selected.Decide([old, hit]).Orders);
            Assert.Equal(old, Assert.Single(selected.Decide([old, hit], kReplay: true).Orders));
        }
    }
}
