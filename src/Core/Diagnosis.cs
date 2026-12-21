using System.Text.Json;

namespace SignalLab;

/// <summary>规则树的可展示节点，路径区分同一指标在不同条件组中的多次出现。</summary>
public record ConditionCheck(string Path, string Key, string Op, decimal Value, decimal? Upper,
    decimal? Actual, bool? Passed, bool Blocks, int Depth, bool IsGroup);

/// <summary>展示完整条件树，包括被短路的叶子。最终方向使用正式引擎的三值判定。</summary>
public record DirectionCheck(bool? Passed, int Matched, int Total, ConditionCheck[] Checks);

/// <summary>保持原始指标精度，行情门槛独立于双向条件树，仅计算一次。</summary>
public record Diagnosis(int? Direction, bool RegimePassed, bool RegimeBlocks, DirectionCheck Up, DirectionCheck Down)
{
    /// <summary>只有其他条件保持不变、单独让当前叶子通过即可命中时，才算单项阻断。</summary>
    public static Diagnosis Inspect(Rule rule, Frame frame, bool requireSpot = false)
    {
        int? direction = rule.Predict(frame, requireSpot);
        bool regime = rule.Regime == "全部" || rule.Regime == frame.Regime;
        var up = rule.Up.Evaluate(frame.Values);
        var down = rule.Down.Evaluate(frame.Values);
        // BTC5-R2 将空 B/N 限于对应条件组，缺必需的市场输入则跳过整套判定。
        if (rule.R2 != null)
        {
            up = direction == null ? null : direction is 1 or 2;
            down = direction == null ? null : direction is -1 or 2;
        }
        var gateBlocks = !regime && up != null && down != null && (up == true || down == true);
        return new(direction, regime, gateBlocks,
            Explain(rule.Up, "up", up, regime && direction == 0),
            Explain(rule.Down, "down", down, regime && direction == 0));

        // AND 要求其他分支全通过，OR 只要求这个分支通过。满足的 OR 不产生虚假的阻断项。
        DirectionCheck Explain(Node root, string side, bool? passed, bool canBlock)
        {
            var checks = new List<ConditionCheck>();
            int matched = 0, count = 0;
            void Visit(Node node, string path, int depth, bool? state, bool pivotal)
            {
                bool group = node.Children != null;
                checks.Add(new(path, node.Key, node.Op, node.Value, node.Upper,
                    group ? null : frame.Values.GetValueOrDefault(node.Key), state,
                    !group && pivotal && state == false, depth, group));
                if (node.Children == null)
                {
                    count++;
                    if (state == true) matched++;
                    return;
                }
                var states = node.Children.Select(n => n.Evaluate(frame.Values)).ToArray();
                if (rule.R2 != null && depth == 0 && direction != null)
                    for (int i = 0; i < states.Length; i++) states[i] ??= false;
                int unsatisfied = states.Count(s => s != true);
                for (int i = 0; i < states.Length; i++)
                {
                    bool only = pivotal && states[i] == false && (node.Op == "any" || unsatisfied == 1);
                    Visit(node.Children[i], $"{path}.{i + 1}", depth + 1, states[i], only);
                }
            }
            Visit(root, side, 0, passed, canBlock && passed == false);
            return new(passed, matched, count, checks.ToArray());
        }
    }
}

/// <summary>旧快照没有参与版本清单时，用发布日志按时间推断。重名或日志不完整时保留未知。</summary>
public sealed class ActivationHistory
{
    private readonly List<(long At, int? Version)> events = [];

    /// <summary>按策略 ID 处理发布、停用和回滚。只有通知开关的操作不影响启用时间。</summary>
    public ActivationHistory(VersionInfo[] versions, int sid, IEnumerable<(long At, string Detail)> logs)
    {
        var keys = versions.GroupBy(v => $"{v.Rule.Name} v{v.Rev}").ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var (time, text) in logs)
        {
            int cut = text.LastIndexOf(" {", StringComparison.Ordinal);
            if (cut < 0 || !keys.TryGetValue(text[..cut], out var matches) || !matches.Any(v => v.Sid == sid)) continue;
            try
            {
                using var doc = JsonDocument.Parse(text[(cut + 1)..]);
                if (!doc.RootElement.TryGetProperty("active", out var flag) || flag.ValueKind == JsonValueKind.Null) continue;
                events.Add((time, matches.Length != 1 ? null : flag.GetBoolean() ? matches[0].Id : 0));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { events.Add((time, null)); }
        }
    }

    /// <summary>优先返回原始快照和实际命中的证据；旧窗口按决策时刻定位最近一次启停日志。</summary>
    public (bool? Active, string Source) Resolve(int version, long decided, int[]? activeVersions, bool hit)
    {
        if (activeVersions != null) return (activeVersions.Contains(version), "snapshot");
        if (hit) return (true, "hit");
        if (events.Count == 0) return (null, "unknown");
        int left = 0, right = events.Count;
        while (left < right)
        {
            int mid = (left + right) / 2;
            if (events[mid].At <= decided) left = mid + 1;
            else right = mid;
        }
        if (left == 0) return (events[0].Version is > 0 ? false : null, "log");
        var last = events[left - 1];
        return (last.Version == null ? null : last.Version == version, "log");
    }
}
