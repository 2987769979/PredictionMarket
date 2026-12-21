using Dapper;
using MySqlConnector;
using SignalLab;

/// <summary>同一用户的交易状态。每次修改使旧页面、自动任务和所有待确认报价立即失效。</summary>
sealed record TradingState(TradePlan Plan, PredictionKeys? Wallet, Guid Revision, bool Live = false, long AutoFrom = 0)
{
    public bool Auto => AutoFrom > 0;
    /// <summary>禁用验证实例的真实外连，且不输出任何密钥。</summary>
    public BinancePrediction Client(HttpClient http) => Wallet != null && !Store.Validation
        ? new(http, Wallet) : throw new ArgumentException("请先在本机验证并绑定预测钱包");
}

sealed record TradingChange(Guid Revision, string Action, string? Confirm, TradePlan? Plan, PredictionKeys? Keys);
sealed record PriceRequest(Guid Revision, long Target, int Direction, decimal Amount);
sealed record ConfirmTrade(Guid Revision, Guid Ticket, bool Live);
sealed record ReviewOrder(long Id, string Confirm);

/// <summary>仅在本机管理 API 内执行。计算和报价期间不锁数据库，提交前再次校验快照并原子占用场次。</summary>
sealed class TradingDesk : BackgroundService
{
    private readonly object gate = new();
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(6) };
    private volatile TradingState current;
    private volatile string autoNote = "自动下单已关闭";
    private volatile string syncNote = "";
    private (Guid Id, TradeQuote Quote)? preview;
    private long processed;

    /// <summary>仅恢复参数和加密凭据。重启一律回到模拟、停止自动下单，未完成的实盘请求待核对。</summary>
    public TradingDesk()
    {
        using var db = Store.Open();
        current = new(db.Get("trade.plan") is string json ? Store.Read<TradePlan>(json) : new(),
            PredictionKeys.Restore(db.Get("trade.wallet")), Guid.NewGuid());
    }

    /// <summary>提供全站模式提示，不对外序列化内部状态对象。</summary>
    public object Badge()
    {
        var s = current;
        return new { s.Live, s.Auto };
    }

    /// <summary>按北京时间统计当日下单本金，手动、自动合计，模拟与实盘分开统计。</summary>
    private static decimal Used(MySqlConnection db, bool live, long now, MySqlTransaction? tx = null)
    {
        var start = (now + 28800000) / 86400000 * 86400000 - 28800000;
        return db.ExecuteScalar<decimal>("SELECT COALESCE(SUM(amount),0) FROM prediction_orders WHERE live=@live AND created>=@start",
            new { live, start }, tx);
    }

    /// <summary>用持久化记录判断名额和实盘未知结果，程序重启也不会重新提交。</summary>
    private static bool Taken(MySqlConnection db, long target, MySqlTransaction? tx = null) =>
        db.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM prediction_orders WHERE target=@target)", new { target }, tx);
    private static bool Blocked(MySqlConnection db, MySqlTransaction? tx = null) =>
        db.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM prediction_orders WHERE live=1 AND status IN ('submitting','unknown'))", transaction: tx);

    /// <summary>获取本期交易状态、可用策略及预算。模拟不请求官方接口。</summary>
    public object Read()
    {
        var s = current;
        using var db = Store.Open();
        var now = Engine.Now;
        var target = Engine.Floor(now);
        var strategies = db.Versions(true).Where(v => v.Rule.R2?.Delivery != "LOG_ONLY")
            .Select(v => new { v.Id, v.Rule.Name, v.Rev });
        return new { s.Plan, s.Revision, s.Live, s.Auto, s.AutoFrom, wallet = s.Wallet?.Mask, strategies,
            now, target, used = Used(db, s.Live, now), taken = Taken(db, target), blocked = Blocked(db), autoNote, syncNote };
    }

    /// <summary>防止旧标签页覆盖设置，也防止实盘切换后误用之前的模拟确认。</summary>
    private TradingState Require(Guid revision) => current.Revision == revision ? current :
        throw new ArgumentException("下单配置已变更，请刷新后重新确认");

    /// <summary>下单版本必须仍是当前启用版本。提交时锁住对应策略，确保停用操作与占位串行。</summary>
    private static void CheckVersions(TradePlan plan, MySqlConnection db, MySqlTransaction? tx = null)
    {
        var ids = db.Query<int>("""
            SELECT s.active_id FROM strategies s JOIN versions v ON v.id=s.active_id
            WHERE COALESCE(v.definition->>'$.r2.delivery','')<>'LOG_ONLY'
            """ + (tx == null ? "" : " FOR SHARE"), transaction: tx);
        plan.CheckVersions(ids);
    }

    /// <summary>禁止使用过期时钟提交实盘或跟随自动信号。</summary>
    private static void Clock(MySqlConnection db, MySqlTransaction? tx = null)
    {
        if (!long.TryParse(db.Get("clock", tx), out var offset) || offset is < -30000 or > 30000 ||
            !long.TryParse(db.Get("clockAt", tx), out var at) || Engine.Raw + offset - at is < -1000 or > 180000)
            throw new ArgumentException("币安时钟校验已过期，请检查行情服务和电脑时间");
        Engine.Sync(offset);
    }

    /// <summary>参数保存、密钥绑定、模式切换、自动启动分别确认。停止操作不依赖外网和钱包状态。</summary>
    public async Task Change(TradingChange input, CancellationToken ct)
    {
        var s = Require(input.Revision);
        if (input.Action is "bind" or "live")
        {
            if (Store.Validation) throw new ArgumentException("验证环境禁止访问真实钱包");
            if (s.Live || s.Auto) throw new ArgumentException("请先停止自动下单并返回模拟模式");
            if (input.Action == "live" && input.Confirm != "开启实盘") throw new ArgumentException("请手动确认开启实盘");
            using var db = Store.Open();
            Clock(db);
            if (input.Action == "bind")
            {
                if (input.Keys == null) throw new ArgumentException("请填写密钥");
                input.Keys.WalletId = "";
                await new BinancePrediction(http, input.Keys).Bind(ct);
            }
            else await s.Client(http).Bind(ct);
        }
        lock (gate)
        {
            Require(input.Revision);
            using var db = Store.Open();
            var next = s with { Revision = Guid.NewGuid(), AutoFrom = 0 };
            string action;
            switch (input.Action)
            {
                case "plan" when input.Plan != null:
                    input.Plan.Check();
                    if (input.Plan.Versions is { Length: > 0 }) CheckVersions(input.Plan, db);
                    db.Put("trade.plan", Store.Pack(input.Plan));
                    next = next with { Plan = input.Plan };
                    action = "已保存参数并关闭自动下单";
                    break;
                case "bind":
                    db.Put("trade.wallet", input.Keys!.Protect());
                    next = next with { Wallet = input.Keys };
                    action = "已验证并保存预测钱包";
                    break;
                case "clear":
                    db.Put("trade.wallet", "");
                    next = next with { Live = false, Wallet = null };
                    action = "已清除钱包并返回模拟";
                    break;
                case "live":
                    if (Blocked(db)) throw new ArgumentException("请先核对状态未知的实盘订单");
                    next = next with { Live = true };
                    action = "已手动开启实盘";
                    break;
                case "paper":
                    next = next with { Live = false };
                    action = "已切回模拟";
                    break;
                case "start":
                    if (s.Auto || input.Confirm != (s.Live ? "开启实盘自动下单" : "开启模拟自动下单"))
                        throw new ArgumentException("请再次确认自动下单模式");
                    s.Plan.Check();
                    CheckVersions(s.Plan, db);
                    if (s.Live && Blocked(db)) throw new ArgumentException("请先核对状态未知的实盘订单");
                    Clock(db);
                    next = next with { AutoFrom = Engine.Floor(Engine.Now) + Engine.Step };
                    action = (s.Live ? "实盘" : "模拟") + "自动下单已开启，从下一期生效";
                    break;
                case "stop":
                    action = "已停止自动下单";
                    break;
                default: throw new ArgumentException("未知的下单设置");
            }
            current = next;
            autoNote = next.Auto ? action : "自动下单已关闭";
            preview = null;
            db.Log("预测交易", action);
        }
    }

    /// <summary>刷新官方市场的指示价，实际提交价格由单独询价决定。</summary>
    public async Task<object> Market(Guid revision, CancellationToken ct)
    {
        var s = Require(revision);
        if (!s.Live) throw new ArgumentException("模拟模式不请求实盘市场");
        var r = await s.Client(http).Find(Engine.Floor(Engine.Now), ct);
        Require(revision);
        return new { r.Target, r.Topic, r.Title, r.Rule, up = r.Up.Price, down = r.Down.Price };
    }

    /// <summary>先检查金额与场次，再获取报价。模拟路径无需密钥且不访问外网。</summary>
    private async Task<TradeQuote> Quote(TradingState s, PriceRequest r, bool auto, CancellationToken ct)
    {
        using (var db = Store.Open())
        {
            if (s.Live || auto) Clock(db);
            if (r.Direction is not (1 or -1) || r.Target != Engine.Floor(Engine.Now) || Engine.Now >= r.Target + Engine.Step - 10000)
                throw new ArgumentException("请检查本期方向和剩余时间");
            if (Taken(db, r.Target)) throw new ArgumentException("本期已有下单记录，不重复下单");
            if (s.Live && Blocked(db)) throw new ArgumentException("存在待核对实盘订单，已锁定实盘下单");
            s.Plan.CheckAmount(r.Amount, Used(db, s.Live, Engine.Now));
        }
        if (!s.Live) return TradeQuote.Paper(r.Target, r.Direction, r.Amount);
        var api = s.Client(http);
        var round = await api.Find(r.Target, ct);
        return await api.Quote(round, r.Direction, r.Amount, s.Plan, ct);
    }

    /// <summary>手动询价。保存单次确认票据，禁止浏览器在确认环节提交修改后的金额或方向。</summary>
    public async Task<object> Preview(PriceRequest r, CancellationToken ct)
    {
        var s = Require(r.Revision);
        var q = await Quote(s, r, false, ct);
        lock (gate)
        {
            Require(r.Revision);
            q.Check(s.Live, false, s.Plan, Engine.Now);
            var ticket = Guid.NewGuid();
            preview = (ticket, q);
            return new { ticket, s.Live, quote = q, title = q.Round?.Title, rule = q.Round?.Rule, topic = q.Round?.Topic };
        }
    }

    /// <summary>先消费票据再尝试提交，同一票据永不重放。</summary>
    public Task<object> Confirm(ConfirmTrade request)
    {
        TradeQuote q;
        TradingState s;
        lock (gate)
        {
            s = Require(request.Revision);
            if (request.Live != s.Live || preview is not { } ticket || ticket.Id != request.Ticket)
                throw new ArgumentException("确认已失效，请重新询价或检查订单记录");
            q = ticket.Quote;
            preview = null;
        }
        return Submit(s, q, false, "手动确认");
    }

    /// <summary>锁内执行最终风控和持久化。先占用唯一场次再请求币安，进程退出也不会重复扣款。</summary>
    private long Reserve(TradingState s, TradeQuote q, bool auto, string reasons)
    {
        lock (gate)
        {
            Require(s.Revision);
            using var db = Store.Open();
            using var tx = db.BeginTransaction();
            if (s.Live || auto) Clock(db, tx);
            if (auto)
            {
                if (!s.Auto || q.Target < s.AutoFrom) throw new ArgumentException("自动下单已关闭或尚未生效");
                CheckVersions(s.Plan, db, tx);
            }
            if (s.Live && Blocked(db, tx)) throw new ArgumentException("实盘订单待核对，暂时禁止继续下单");
            if (Taken(db, q.Target, tx)) throw new ArgumentException("本期已有下单记录，不重复下单");
            var now = Engine.Now;
            q.Check(s.Live, auto, s.Plan, now);
            s.Plan.CheckAmount(q.Amount, Used(db, s.Live, now, tx));
            var side = q.Round?.Side(q.Direction);
            try
            {
                var id = db.ExecuteScalar<long>("""
                    INSERT INTO prediction_orders(target,created,live,origin,reasons,direction,amount,price,shares,fee,
                        status,wallet,topic,market,token,detail)
                    VALUES(@target,@now,@live,@origin,@reasons,@direction,@amount,@price,@shares,@fee,
                        @status,@wallet,@topic,@market,@token,@detail);
                    SELECT LAST_INSERT_ID();
                    """, new { q.Target, now, s.Live, origin = auto ? "auto" : "manual", reasons, q.Direction, q.Amount,
                        q.Price, q.Shares, q.Fee, status = s.Live ? "submitting" : "paper",
                        wallet = s.Live ? s.Wallet!.Address : null, topic = q.Round?.Topic, market = side?.Market,
                        token = side?.Token, detail = s.Live ? "已占用名额，等待币安响应" : "模拟成交，等待永续 K 线结算" }, tx);
                tx.Commit();
                return id;
            }
            catch (MySqlException e) when (e.Number == 1062) { throw new ArgumentException("本期已下单"); }
        }
    }

    /// <summary>手动、自动共用实盘交易通道。确认后独立于浏览器连接，不重试任何下单请求。</summary>
    private async Task<object> Submit(TradingState s, TradeQuote q, bool auto, string reason)
    {
        q.Check(s.Live, auto, s.Plan, Engine.Now);
        if (q.Round is { } r)
        {
            var fresh = await s.Client(http).Verify(r.Topic, q.Target, CancellationToken.None);
            var side = fresh.Side(q.Direction);
            if (side.Token != r.Side(q.Direction).Token || side.Market != r.Side(q.Direction).Market ||
                side.External != r.Side(q.Direction).External || fresh.Rule != r.Rule)
                throw new ArgumentException("官方标的发生变化，报价已失效");
        }
        var id = Reserve(s, q, auto, reason);
        if (!s.Live) return new { id, status = "paper", detail = "模拟下单成功" };
        string? order = null;
        var detail = "币安已受理，等待成交确认";
        try { order = await s.Client(http).Buy(q, s.Plan, CancellationToken.None); }
        catch (Exception e)
        {
            detail = "请核对币安订单，禁止重发。" + (e is ArgumentException ? e.Message : "提交结果未知");
            lock (gate)
            {
                if (current.Live)
                {
                    current = current with { AutoFrom = 0, Revision = Guid.NewGuid() };
                    autoNote = "提交结果未知，自动下单已停止";
                }
            }
        }
        using var db = Store.Open();
        var status = order == null ? "unknown" : "submitted";
        db.Execute("UPDATE prediction_orders SET status=@status,detail=@detail,external_order=@order WHERE id=@id",
            new { id, status, detail, order });
        return new { id, status, detail };
    }

    /// <summary>只允许在用户自行对照币安历史订单后解锁，永远保留原记录和已占用额度。</summary>
    public void Review(ReviewOrder input)
    {
        if (input.Confirm != "已核对币安订单") throw new ArgumentException("请先在币安核对订单");
        using var db = Store.Open();
        if (db.Execute("""
            UPDATE prediction_orders SET status='reviewed',detail='管理员已自行核对，实际结果以币安为准'
            WHERE id=@id AND live=1 AND status IN ('unknown','submitting') AND created<@before
            """, new { input.Id, before = Engine.Now - 60000 }) != 1) throw new ArgumentException("请等待至少一分钟并重新核对状态");
        db.Log("预测交易", $"管理员已核对订单 #{input.Id}");
    }

    /// <summary>当前期首次出现有效决策时评估一次。关闭浏览器仍运行，重启不追单。</summary>
    private async Task Follow(TradingState s, long target, CancellationToken ct)
    {
        if (target < s.AutoFrom || target <= processed) return;
        using var db = Store.Open();
        if (Engine.Now >= target + 30000)
        {
            processed = target;
            autoNote = "未及时取得有效信号，本期跳过";
            return;
        }
        var row = db.QuerySingleOrDefault("""
            SELECT decided,hits,JSON_EXTRACT(snapshot,'$.activeVersions') AS activeIds FROM decisions
            WHERE symbol=@symbol AND period_ms=@ms AND target=@target
            """, new { symbol = Engine.Symbol, ms = Engine.Step, target });
        if (row == null) return;
        processed = target;
        Require(s.Revision);
        if ((long)row.decided < target || (long)row.decided > Engine.Now || row.activeIds == null)
            throw new ArgumentException("决策时间或版本快照异常");
        s.Plan.CheckVersions(Store.Read<int[]>((string)row.activeIds));
        CheckVersions(s.Plan, db);
        var choice = s.Plan.Decide(Store.Read<Hit[]>((string)row.hits));
        if (choice.Direction == 0)
        {
            autoNote = Engine.Window(target) + " · " + choice.Reason;
            if (choice.Reason.StartsWith("方向冲突")) db.Log("预测交易", autoNote[..Math.Min(autoNote.Length, 950)]);
            return;
        }
        var q = await Quote(s, new(s.Revision, target, choice.Direction, s.Plan.Amount), true, ct);
        await Submit(s, q, true, choice.Reason);
        if (current == s) autoNote = Engine.Window(target) + " · 已提交，请查看订单记录";
    }

    /// <summary>模拟按目标永续 K 线结算，平盘退模拟本金。明确限制在模拟记录。</summary>
    private static void SettlePaper()
    {
        using var db = Store.Open();
        db.Execute("""
            UPDATE prediction_orders o JOIN bars b ON b.t=o.target AND b.symbol=@symbol AND b.period_ms=@step AND b.venue='F'
            SET o.payout=CASE WHEN b.c=b.o THEN o.price WHEN SIGN(b.c-b.o)=o.direction THEN 1 ELSE 0 END,
                o.resolved=@now,o.status='settled',o.detail=IF(b.c=b.o,'模拟平局',IF(SIGN(b.c-b.o)=o.direction,'模拟正确','模拟错误'))
            WHERE o.live=0 AND o.status='paper' AND o.target+@step<=@now
            """, new { symbol = Engine.Symbol, step = Engine.Step, now = Engine.Now });
    }

    private readonly SemaphoreSlim syncing = new(1);
    private long syncCursor;
    /// <summary>只读同步本钱包已提交订单的实际成交和官方结果，绝不触发购买或领取。</summary>
    public async Task Sync(CancellationToken ct)
    {
        if (!await syncing.WaitAsync(0, ct)) return;
        try
        {
            var s = current;
            var client = s.Client(http);
            using var db = Store.Open();
            var rows = db.Query("""
                SELECT id,target,topic,market,token,status,external_order FROM prediction_orders
                WHERE live=1 AND wallet=@address AND (status='submitted' OR (status='filled' AND target+@step<=@now))
                ORDER BY (id<=@cursor) DESC,id DESC LIMIT 20
                """, new { s.Wallet!.Address, step = Engine.Step, now = Engine.Now, cursor = syncCursor });
            foreach (var o in rows)
            {
                if (current != s) return;
                long id = o.id, topic = o.topic, market = o.market, target = o.target;
                syncCursor = id - 1;
                if (o.status == "submitted")
                {
                    var receipt = await client.Receipt((string)o.external_order, topic, market, ct, target);
                    if (receipt == null) continue;
                    var fill = receipt.Value;
                    var status = fill.Shares > 0 ? "filled" : "unfilled";
                    db.Execute("""
                        UPDATE prediction_orders SET status=@status,filled_amount=@amount,filled_shares=@shares,detail=@detail
                        WHERE id=@id AND status='submitted'
                        """, new { id, status, fill.Amount, fill.Shares, detail = "币安回执 · " + fill.Status });
                    if (fill.Shares <= 0 || target + Engine.Step > Engine.Now) continue;
                }
                var payout = await client.Resolution(topic, market, (string)o.token, target, ct);
                if (payout == null) continue;
                db.Execute("""
                    UPDATE prediction_orders SET status='settled',payout=@payout,resolved=@now,detail='官方已结算，领取状态请查钱包'
                    WHERE id=@id AND status='filled'
                    """, new { id, payout, now = Engine.Now });
            }
            syncNote = "";
        }
        finally { syncing.Release(); }
    }

    /// <summary>结算同步独立轮询，避免网络延迟阻塞自动下单。模拟模式不会自动访问钱包。</summary>
    private async Task Reconcile(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SettlePaper();
                if (current.Live) await Sync(ct);
                else syncNote = "";
            }
            catch (Exception e) { syncNote = e is ArgumentException ? e.Message : "订单同步异常，请检查服务和钱包"; }
            await Task.Delay(15000, ct);
        }
    }

    /// <summary>按新决策评估自动下单，异常只记录一次，不在下一次轮询重发。</summary>
    private async Task RunAuto(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var s = current;
            if (s.Auto)
            {
                try { await Follow(s, Engine.Floor(Engine.Now), ct); }
                catch (Exception e) when (!ct.IsCancellationRequested && current == s)
                {
                    autoNote = e is ArgumentException ? e.Message : "执行异常，请核对订单记录";
                    try { using var db = Store.Open(); db.Log("预测交易", autoNote); }
                    catch (MySqlException) { /* 数据库不可用时保留页面提示。 */ }
                }
                catch (Exception) when (ct.IsCancellationRequested || current != s) { /* 修改配置后丢弃旧任务。 */ }
            }
            await Task.Delay(1000, ct);
        }
    }

    /// <summary>自动交易和结果同步共用宿主生命周期。</summary>
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(RunAuto(ct), Reconcile(ct));
}
