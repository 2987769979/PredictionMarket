using Dapper;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SignalLab;

/// <summary>参数搜索维度，按先涨后跌的顺序定位条件树中的阈值。</summary>
public record Axis(int Index, decimal Min, decimal Max, decimal Step);
/// <summary>指定目标开盘时间区间 [Start,End)。显式候选、范围搜索与普通回测互斥。</summary>
public record RunRequest(long Start, long End, int[] Ids, Axis[] Axes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Threshold[][]? Candidates = null)
{
    /// <summary>只有独立普通回测能写入策略的发布成绩。</summary>
    [JsonIgnore] public bool UpdatesVersions => Candidates == null && Axes.Length == 0;

    /// <summary>校验回测规模，防止参数笛卡尔积耗尽本机资源。</summary>
    public int Check(VersionInfo[] versions)
    {
        if (Start < 0 || End <= Start || End > Engine.Floor(Engine.Now) || End - Start > 366L * 86400000 || Start % Engine.Step != 0 || End % Engine.Step != 0)
            throw new ArgumentException("请选择已收盘、按 5 分钟对齐的时间范围，单次最长 366 天");
        if (Ids == null || Axes == null || Ids.Length is < 1 or > 64 || Ids.Distinct().Count() != Ids.Length || Ids.Any(x => !versions.Any(v => v.Id == x)))
            throw new ArgumentException("请选择有效策略版本");
        if (!UpdatesVersions && versions.Any(v => Ids.Contains(v.Id) && v.Rule.Btc5K != null))
            throw new ArgumentException("BTC5-K v1 为固定规则，仅支持普通回测");
        if (Candidates != null)
        {
            if (Ids.Length != 1 || Axes.Length != 0) throw new ArgumentException("参数对比仅支持一个基准版本，不能混用参数搜索");
            return Comparison.Build(versions.Single(v => v.Id == Ids[0]).Rule, Candidates).Length;
        }
        if (Axes.Length == 0) return Ids.Length;
        if (Ids.Length != 1 || Axes.Length > 6 || Axes.DistinctBy(x => x.Index).Count() != Axes.Length) throw new ArgumentException("搜索限一个策略和最多六个不同参数");
        var rule = versions.Single(v => v.Id == Ids[0]).Rule;
        var leaves = rule.Up.Leaves().Concat(rule.Down.Leaves()).ToArray();
        var count = 1;
        foreach (var a in Axes)
        {
            if (a.Index < 0 || a.Index >= leaves.Length || a.Step <= 0 || a.Min > a.Max || a.Max > 1000000000 || a.Min < -1000000000 || a.Step < .00000001m || a.Step > 1000000000 || leaves[a.Index].Upper < a.Max)
                throw new ArgumentException("搜索参数不合法，请检查索引、范围和步长");
            var n = 1 + decimal.Floor((a.Max - a.Min) / a.Step);
            if (count * n > 3000 || count * n * ((End - Start) / Engine.Step) > 40000000) throw new ArgumentException("搜索范围过大，请减少组合数或缩短日期");
            count *= (int)n;
        }
        return count;
    }
}

/// <summary>BTC5-K 单列平盘，其余策略保持原口径。置信区间按 Wilson 95% 计算。</summary>
public record Score(int Total, int N, int Wins, int Ties, int Conflicts, int Missing, int TrainN, int TrainWins, int TestN, int TestWins, int MaxWin, int MaxLoss)
{
    public decimal? Accuracy => N > 0 ? (decimal)Wins / N : null;
    public decimal? Coverage => Total > 0 ? (decimal)(N + Ties) / Total : null;
    public double[]? Wilson
    {
        get
        {
            if (N == 0) return null;
            double p = (double)Wins / N, z = 1.95996398454, d = 1 + z * z / N;
            var mid = (p + z * z / (2 * N)) / d;
            var margin = z * Math.Sqrt((p * (1 - p) + z * z / (4 * N)) / N) / d;
            return [mid - margin, mid + margin];
        }
    }
}
/// <summary>可复现候选和各行情成绩，搜索结果允许另存为草稿。</summary>
public record Result(int Id, int Rev, Rule Rule, Dictionary<string, Score> Groups,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ComparisonStats? Comparison = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] R2Bucket[]? Routes = null);
/// <summary>按互斥提醒等级统计历史候选，每个目标时段只计入一行。</summary>
public record R2Bucket(string Level, int Total, int Wins, int Losses, int Ties);
public record Sample(Frame Frame, int Actual);

/// <summary>历史研究引擎。初始化样本时一次性计算指标，后续仅替换规则参数。</summary>
public static class Research
{
    /// <summary>以目标K线开盘、收盘的差为代理标签。遇到缺口绝不跨周期配对。</summary>
    public static Sample[] Samples(Bar[] bars, Dictionary<long, Bar> spot, long start, long end)
    {
        var samples = new List<Sample>();
        for (int i = 20; i < bars.Length - 1; i++)
        {
            var next = bars[i + 1];
            if (!next.IsClosed || next.T < start || next.T >= end || next.T != bars[i].T + Engine.Step) continue;
            if (Engine.Calculate(bars, i, spot) is Frame f) samples.Add(new(f, Math.Sign(next.C - next.O)));
        }
        return samples.ToArray();
    }

    /// <summary>统计整段以及三类行情，按日历时间而非命中次数切分训练和验证。</summary>
    public static Dictionary<string, Score> Evaluate(Sample[] data, Rule rule, long split) =>
        Evaluate(data, rule, split, null, out _, false);

    /// <summary>对比方案与普通回测共用一次逐行判定，避免命中口径、训练切分或取样范围不一致。</summary>
    private static Dictionary<string, Score> Evaluate(Sample[] data, Rule rule, long split, RunRequest? comparison,
        out ComparisonStats? stats, bool requireSpot)
    {
        var rows = data.Select(x => (x.Frame, x.Actual, dir: rule.Predict(x.Frame, requireSpot))).ToArray();
        stats = comparison == null ? null : ComparisonStats.Measure(
            rows.Select(x => (x.Frame.Target, x.dir)), comparison.Start, comparison.End);
        var results = new Dictionary<string, Score>();
        foreach (var group in new[] { "全部", "上涨", "下跌", "震荡" })
        {
            int n = 0, w = 0, tn = 0, tw = 0, total = 0, miss = 0, conf = 0, ties = 0, win = 0, loss = 0, mw = 0, ml = 0;
            foreach (var (frame, actual, direction) in rows)
            {
                if (group != "全部" && frame.Regime != group) continue;
                total++;
                if (direction == null) { miss++; continue; }
                if (direction == 0) continue;
                if (direction == 2) { conf++; continue; }
                if (actual == 0 && rule.Btc5K != null) { ties++; continue; }
                n++; bool correct = actual == direction;
                if (correct) { w++; mw = Math.Max(mw, ++win); loss = 0; } else { ml = Math.Max(ml, ++loss); win = 0; }
                if (frame.Target >= split) { tn++; if (correct) tw++; }
            }
            results[group] = new(total, n, w, ties, conf, miss, n - tn, w - tw, tn, tw, mw, ml);
        }
        return results;
    }

    /// <summary>枚举笛卡尔积，替换叶子阈值时保持原有规则和其他候选不变。</summary>
    public static IEnumerable<Rule> Expand(Rule original, Axis[] axes)
    {
        var replacements = new Dictionary<int, decimal>();
        // 递归固定各维度，末层复制整棵规则树。
        IEnumerable<Rule> Visit(int depth)
        {
            if (depth == axes.Length)
            {
                int cursor = 0;
                Node Copy(Node n) => n.Children == null ? n with { Value = replacements.GetValueOrDefault(cursor++, n.Value) } : n with { Children = n.Children.Select(Copy).ToArray() };
                yield return original with { Up = Copy(original.Up), Down = Copy(original.Down) };
                yield break;
            }
            var a = axes[depth];
            for (decimal x = a.Min; x <= a.Max; x += a.Step)
            {
                replacements[a.Index] = x;
                foreach (var r in Visit(depth + 1)) yield return r;
            }
        }
        return Visit(0);
    }

    /// <summary>以默认订阅复算候选，不依赖用户当前的通知开关、推送渠道或实际送达记录。</summary>
    public static R2Bucket[] Routes(Sample[] data, Rule[] rules)
    {
        bool spot = R2Rules.NeedsSpot(rules);
        return data.Select(x => (Route: R2Rules.Route(rules.Select(r =>
                R2Rules.Evaluate(r, x.Frame, spot)).ToArray(), spot), x.Actual))
            .GroupBy(x => x.Route.Level).Select(g => new R2Bucket(g.Key, g.Count(),
                g.Count(x => x.Route.Direction is 1 or -1 && x.Route.Direction == x.Actual),
                g.Count(x => x.Route.Direction is 1 or -1 && x.Route.Direction != x.Actual),
                0)).ToArray();
    }

    /// <summary>后台处理持久化回测任务，仅普通回测可为原版本取得发布资格。</summary>
    public static void Run(int id, CancellationToken ct)
    {
        using var db = Store.Open();
        var req = Store.Read<RunRequest>(db.ExecuteScalar<string>("SELECT request_json FROM runs WHERE id=@id", new { id })!);
        var versions = db.Versions(); var count = req.Check(versions);
        var from = req.Start - Engine.Warmup * Engine.Step;
        var bars = db.Bars(from, req.End);
        var spot = db.Bars(from, req.End, "S");
        var data = Samples(bars, spot.ToDictionary(x => x.T), req.Start, req.End);
        if (data.Length == 0) throw new ArgumentException("无可用的连续历史数据");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var b in bars.Concat(spot)) hash.AppendData(Encoding.UTF8.GetBytes(Store.Pack(b)));
        var digest = Convert.ToHexString(hash.GetHashAndReset());
        var results = new List<Result>();
        var selected = versions.Where(v => req.Ids.Contains(v.Id)).ToArray();
        var family = selected.Where(v => v.Rule.R2 != null).Select(v => v.Rule).ToArray();
        bool requireSpot = R2Rules.NeedsSpot(family);
        foreach (var ver in selected)
        {
            var variants = req.Candidates == null ? Expand(ver.Rule, req.Axes) : Comparison.Build(ver.Rule, req.Candidates);
            foreach (var rule in variants)
            {
                ct.ThrowIfCancellationRequested();
                var groups = Evaluate(data, rule, req.Start + (req.End - req.Start) / 2,
                    req.Candidates != null ? req : null, out var stats, requireSpot);
                results.Add(new(ver.Id, ver.Rev, rule, groups, stats));
                if (results.Count % Math.Max(1, count / 40) == 0) db.Execute("UPDATE runs SET progress=@p WHERE id=@id", new { id, p = results.Count * 99 / count });
            }
        }
        if (req.UpdatesVersions && family.Length == 3)
            results[0] = results[0] with { Routes = Routes(data, family) };
        using var tx = db.BeginTransaction();
        if (req.UpdatesVersions)
            foreach (var x in results.Where(x => x.Groups["全部"].N > 0))
                db.Execute("UPDATE versions SET tested=@score WHERE id=@vid", new { vid = x.Id, score = Store.Pack(x.Groups["全部"]) }, tx);
        db.Execute("UPDATE runs SET status='done',progress=100,results=@json,data_hash=@digest WHERE id=@id", new { id, json = Store.Pack(results), digest }, tx);
        tx.Commit();
    }
}
