using SignalLab;
using MySqlConnector;

sealed partial class TradingDesk
{
    // 只有后台串行循环能写入本期状态。页面只读快照，没有补发订单的接口。
    private sealed record Slot(Hit Hit, string State = "ready", string Detail = "等待首次询价",
        long At = 0, decimal? Price = null, decimal? Minimum = null, decimal? ProfitPct = null,
        bool Followup = false)
    {
        public bool Pending => State is "ready" or "watching";
    }

    private sealed class AutoBatch(long target, Hit[] hits)
    {
        public long Target { get; } = target;
        public Slot[] Slots { get; } = hits.Select(h => new Slot(h)).ToArray();
        public HashSet<int> FirstQuoted { get; } = [];
        public PredictionRound? Contract;
        public long NextPoll;
        public bool Done => !Slots.Any(x => x.Pending);
    }

    private AutoBatch? batch;
    private sealed record Snapshot(long Target, Slot[] Rows);
    private volatile Snapshot? monitor;

    private object[] MonitorView(TradingState s, long target)
    {
        var view = monitor;
        if (!s.Auto || target < s.AutoFrom || view?.Target != target) return [];
        var enabled = s.ForTarget(target).Versions ?? [];
        return view.Rows.Where(x => !x.Pending || enabled.Contains(x.Hit.Version)).Select(x => new
        {
            x.Hit.Version, x.Hit.Name, x.Hit.Rev, x.Hit.Direction, x.State, x.Detail, x.At,
            x.Price, x.Minimum, x.ProfitPct, x.Followup
        }).ToArray();
    }

    private void Publish(TradingState s, AutoBatch b)
    {
        lock (gate)
        {
            if (s != current) return;
            monitor = new Snapshot(b.Target, [.. b.Slots]);
            var placed = b.Slots.Count(x => x.State == "placed");
            var waiting = b.Slots.Count(x => x.State == "watching");
            var skipped = b.Slots.Count(x => x.State == "skipped");
            autoNote = $"{Engine.Window(b.Target)} · {(s.Live ? "已提交" : "模拟成交")} {placed}/{b.Slots.Length} 笔" +
                (waiting > 0 ? $" · 监控 {waiting} 笔" : "") + (skipped > 0 ? $" · 跳过 {skipped} 笔" : "");
        }
    }

    private void NoteTransition(AutoBatch b, Slot before, Slot after)
    {
        if (before.State == after.State) return;
        var detail = $"{Engine.Window(b.Target)} · {after.Hit.Name} v{after.Hit.Rev} · " +
            (after.State == "watching" ? "进入补单监控" : after.State == "skipped" ? "本期跳过" : after.Followup ? "补单" : "首次") +
            $" · {after.Detail}";
        try { using var db = Store.Open(); db.Log("预测交易", detail[..Math.Min(detail.Length, 950)]); }
        catch (MySqlException) { /* 审计失败不能导致再次下单。 */ }
        if (after.State == "watching")
            MonitorEvent(b.Target, current.Live, after.Hit, "watching", detail, afterQuote(after), followup: true);
        else if (after.State == "skipped" && (before.State == "watching" || after.Followup) &&
            after.Detail.Contains("监控", StringComparison.Ordinal))
            MonitorEvent(b.Target, current.Live, after.Hit, "monitor_cutoff", detail, afterQuote(after), followup: after.Followup);

        static TradeQuote? afterQuote(Slot row) => row.Price is decimal price && row.Minimum is decimal minimum
            ? new TradeQuote(0, row.Hit.Direction, 0, price, 0, minimum, 0, 0, null, null, row.At)
            : null;
    }

    /// <summary>同一期的首单只评估一次。之后仅轮询尚未占位的候选，每笔提交继续走统一事务。</summary>
    private async Task PollBatch(TradingState s, AutoBatch b, CancellationToken ct)
    {
        var plan = s.Plan;
        var now = Engine.Now;
        var end = plan.MonitorEnd(b.Target);
        if (now < b.NextPoll && now < end) return;
        var enabled = s.ForTarget(b.Target).Versions ?? [];
        var api = s.Client(http);
        PredictionRound? verified = null;
        long verifiedAt = 0;
        // 本期方向与金额一致。只共享未达标的观察结果，达标时仍逐笔获取独立报价。
        Slot? below = null;
        for (int i = 0; i < b.Slots.Length; i++)
        {
            var slot = b.Slots[i];
            if (!slot.Pending) continue;
            if (current != s || ct.IsCancellationRequested) return;
            var hit = slot.Hit;
            var followup = slot.State == "watching";
            TradeQuote? quote = null;
            Slot next;
            bool firstQuote = b.FirstQuoted.Add(hit.Version);
            try
            {
                if (!enabled.Contains(hit.Version)) throw new ArgumentException("已移出自动下单名单");
                CheckRequest(s, new(s.Revision, b.Target, hit.Direction, plan.Amount), hit.Version, followup);
                if (followup && below != null)
                {
                    b.Slots[i] = below with { Hit = hit };
                    continue;
                }
                if (verified == null || Engine.Now - verifiedAt >= 4000)
                {
                    var candidate = b.Contract == null ? await api.Find(b.Target, ct) :
                        await api.Verify(b.Contract.Topic, b.Target, ct);
                    if (b.Contract != null && !b.Contract.SameContract(candidate, hit.Direction))
                        throw new ArgumentException("本期标的或规则变化，停止跟随");
                    verified = candidate;
                    b.Contract ??= verified;
                    verifiedAt = Engine.Now;
                }
                if (current != s || ct.IsCancellationRequested) return;
                TradeQuote.CheckWindow(b.Target, true, Engine.Now, followup ? plan : null);
                var raw = await api.Quote(verified, hit.Direction, plan.Amount, plan, ct);
                quote = s.Live ? raw : raw.AsPaper();
                if (firstQuote)
                    MonitorEvent(b.Target, s.Live, hit, "first_quote", $"{Engine.Window(b.Target)} · {hit.Name} v{hit.Rev} · 首次询价完成", quote);
                if (current != s || ct.IsCancellationRequested) return;
                var submitted = await Submit(s, quote, hit, followup);
                if (followup && submitted.Status is "submitted" or "paper")
                    MonitorEvent(b.Target, s.Live, hit, "retry_success", $"{Engine.Window(b.Target)} · {hit.Name} v{hit.Rev} · 补单成功",
                        quote, submitted.Id, submitted.ExternalOrder, followup: true);
                if (current != s) return;
                next = new(hit, "placed", s.Live ? "已提交，成交情况见订单记录" : "已模拟成交",
                    quote.QuotedAt, quote.Price, quote.Minimum, quote.ProfitPct, followup);
            }
            catch (WatchableQuoteException e) when (current == s && !ct.IsCancellationRequested)
            {
                if (firstQuote)
                    MonitorEvent(b.Target, s.Live, hit, "first_quote", $"{Engine.Window(b.Target)} · {hit.Name} v{hit.Rev} · 首次询价未通过 · {e.Message}", quote);
                bool watch = plan.MonitorEnabled && Engine.Now < end;
                next = new(hit, watch ? "watching" : "skipped", e.Message, Engine.Now,
                    quote?.Price, quote?.Minimum, quote?.ProfitPct, followup || watch);
                if (followup && watch && quote != null && quote.Expires > Engine.Now + 1000)
                    below = next;
            }
            catch (Exception e) when (current == s && !ct.IsCancellationRequested)
            {
                if (firstQuote)
                    MonitorEvent(b.Target, s.Live, hit, "first_quote", $"{Engine.Window(b.Target)} · {hit.Name} v{hit.Rev} · 首次询价异常 · {e.Message}", quote);
                next = new(hit, "skipped", e is ArgumentException ? e.Message : "执行异常，请核对订单记录",
                    Engine.Now, quote?.Price, quote?.Minimum, quote?.ProfitPct, followup);
            }
            b.Slots[i] = next;
            Publish(s, b);
            NoteTransition(b, slot, next);
        }
        var waiting = b.Slots.Any(x => x.State == "watching");
        b.NextPoll = Engine.Now + (waiting ? plan.RetryDelaySeconds : plan.PollSeconds) * 1000L;
        Publish(s, b);
    }
}
