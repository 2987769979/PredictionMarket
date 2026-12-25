namespace SignalLab;

/// <summary>叶节点序号按先涨后跌、深度优先排列。区间条件可同时修改上下界。</summary>
public record Threshold(int Index, decimal Value, decimal? Upper = null);

/// <summary>只在内存中复制规则树，原版固定排在首行。候选仅能修改阈值，不能改变方向、指标或分组。</summary>
public static class Comparison
{
    /// <summary>检查所有候选并生成互不相同的副本，拒绝越界、重复索引和错误的区间。</summary>
    public static Rule[] Build(Rule original, Threshold[][] candidates)
    {
        if (candidates.Length is < 1 or > 32) throw new ArgumentException("请选择 1–32 个对比方案");
        var leaves = original.Up.Leaves().Concat(original.Down.Leaves()).ToArray();
        var results = new List<Rule> { original };
        // decimal 的尾随零可能不同，按数值比较，0.20 和 0.2 属于同一组。
        var signatures = new List<Node[]> { leaves };
        foreach (var changes in candidates)
        {
            var index = results.Count;
            if (changes == null || changes.Length < 1 || changes.Length > leaves.Length)
                throw new ArgumentException($"方案 {index} 需要至少一个有效参数");
            var map = new Dictionary<int, Threshold>();
            foreach (var t in changes)
            {
                if (t == null || t.Index < 0 || t.Index >= leaves.Length || !map.TryAdd(t.Index, t))
                    throw new ArgumentException($"方案 {index} 参数编号重复或无效");
                var leaf = leaves[t.Index];
                if ((leaf.Op == "between") != t.Upper.HasValue || t.Upper < t.Value)
                    throw new ArgumentException($"方案 {index} 请检查区间上下界");
            }

            int cursor = 0;
            // 重建组节点并保持遍历顺序，未选中的叶子沿用不可变记录。
            Node Copy(Node n)
            {
                if (n.Children != null) return n with { Children = n.Children.Select(Copy).ToArray() };
                if (!map.TryGetValue(cursor++, out var t)) return n;
                return n with { Value = t.Value, Upper = t.Upper };
            }
            var rule = original with { Up = Copy(original.Up), Down = Copy(original.Down) };
            rule.Check();
            var signature = rule.Up.Leaves().Concat(rule.Down.Leaves()).ToArray();
            if (signatures.Any(x => x.SequenceEqual(signature))) throw new ArgumentException($"方案 {index} 与原版或其他方案相同");
            signatures.Add(signature);
            results.Add(rule);
        }
        return results.ToArray();
    }
}

/// <summary>日均按所选完整时长折算。最长未触发只统计连续、可计算且未命中的窗口。</summary>
public record ComparisonStats(int Hits, decimal PerDay, int QuietWindows, long? QuietStart, int Expected)
{
    /// <summary>单向和双向信号均计为触发。缺指标、时间断档和命中都会中断连续未触发时间。</summary>
    public static ComparisonStats Measure(IEnumerable<(long Target, int? Direction)> windows, long start, long end)
    {
        int hits = 0, streak = 0, longest = 0;
        long? previous = null, quietStart = null;
        foreach (var (target, direction) in windows)
        {
            if (target != previous + Engine.Step) streak = 0;
            previous = target;
            if (direction != 0)
            {
                if (direction != null) hits++;
                streak = 0;
                continue;
            }
            if (++streak > longest)
            {
                longest = streak;
                quietStart = target - (long)(longest - 1) * Engine.Step;
            }
        }
        return new(hits, hits * 86400000m / (end - start), longest, quietStart, (int)((end - start) / Engine.Step));
    }
}
