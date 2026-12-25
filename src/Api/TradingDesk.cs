using Dapper;
using MySqlConnector;
using SignalLab;

/// <summary>同一用户的交易状态。每次修改使旧页面、自动任务和所有待确认报价立即失效。</summary>
sealed record TradingState(TradePlan Plan, PredictionKeys? Wallet, Guid Revision, bool Live = false, long AutoFrom = 0,
    IReadOnlyDictionary<int, long>? Joined = null)
{
    public bool Auto => AutoFrom > 0;
    // 自动运行中加入的策略只从下一期参与。其他版本不受新版本预热影响。
    public TradePlan ForTarget(long target) => Joined == null ? Plan :
        Plan.RetainActive(Plan.Versions!.Where(id => Joined.GetValueOrDefault(id) <= target));

    public TradingState Select(TradePlan plan, long now)
    {
        if (plan == Plan) return this;
        bool running = Auto && plan.Versions is { Length: > 0 };
        var from = Engine.Floor(now) + Engine.Step;
        var joined = running ? plan.Versions!.ToDictionary(id => id,
            id => Plan.Versions!.Contains(id) ? Joined?.GetValueOrDefault(id) ?? AutoFrom : from) : null;
        return this with { Plan = plan, Revision = Guid.NewGuid(), AutoFrom = running ? AutoFrom : 0, Joined = joined };
    }
    /// <summary>禁用验证实例的真实外连，且不输出任何密钥。</summary>
    public BinancePrediction Client(HttpClient http) => Wallet != null && !Store.Validation
        ? new(http, Wallet) : throw new ArgumentException("请先在本机验证并绑定预测钱包");
}

sealed record TradingChange(Guid Revision, string Action, string? Confirm, TradePlan? Plan, PredictionKeys? Keys);
sealed record PriceRequest(Guid Revision, long Target, int Direction, decimal Amount);
sealed record TradePreview(Guid Id, PriceRequest Request, PredictionRound Round, TradeQuote? LiveQuote);
sealed record ConfirmTrade(Guid Revision, Guid Ticket, bool Live);
sealed record ReviewOrder(long Id, string Confirm);
sealed record SubmitResult(long Id, string Status, string Detail, string? ExternalOrder = null);

/// <summary>仅在本机管理 API 内执行。计算和报价期间不锁数据库，提交前再次校验快照并原子占用场次。</summary>
sealed partial class TradingDesk : BackgroundService
{
    private readonly object gate = new();
    private readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(6) };
    private volatile TradingState current;
    private volatile string autoNote = "自动下单已关闭";
    private volatile string syncNote = "";
    private volatile string paperNote = "";
    private volatile PredictionRound? displayed;
    private TradePreview? preview;
    private long processed;

    /// <summary>仅恢复参数和加密凭据。重启一律回到模拟、停止自动下单，未完成的实盘请求待核对。</summary>
    public TradingDesk()
    {
        using var db = Store.Open();
        var saved = db.Get("trade.plan") is string json ? Store.Read<TradePlan>(json) : new();
        var plan = saved.RetainActive(db.Query<int>("SELECT active_id FROM strategies WHERE active_id IS NOT NULL"));
        if (plan != saved) db.Put("trade.plan", Store.Pack(plan));
        current = new(plan, PredictionKeys.Restore(db.Get("trade.wallet")), Guid.NewGuid());
    }

    /// <summary>提供全站模式提示，不对外序列化内部状态对象。</summary>
    public object Badge()
    {
        var s = current;
        return new { s.Live, s.Auto, s.Revision, s.Plan.Amount, versions = s.Plan.Versions ?? [] };
    }

    public object Strategies()
    {
        using var db = Store.Open();
        var selected = current.Plan.Versions ?? [];
        return db.Versions().Select(v => new
        {
            v.Id, v.Sid, v.Rev, v.Rule, v.Active, v.Notify, v.Tested, autoOrder = v.Active && selected.Contains(v.Id)
        }).ToArray();
    }

    /// <summary>与订单占位串行。版本发布、名单和审计在同一事务提交，成功后再更新交易台内存。</summary>
    public object SwitchVersion(int id, Switch input)
    {
        lock (gate)
        {
            var s = current;
            using var db = Store.Open();
            using var tx = db.BeginTransaction();
            var v = db.Versions(tx: tx).SingleOrDefault(x => x.Id == id) ?? throw new ArgumentException("策略版本不存在");
            var plan = s.Plan;
            if (input.AutoOrder is bool enabled)
            {
                if (input.Active != null || input.Notify != null) throw new ArgumentException("请单独切换自动下单");
                Require(input.Revision ?? Guid.Empty);
                if (enabled && !v.Active) throw new ArgumentException("请先启用这个策略版本");
                if (enabled && s.Live && s.Auto && input.Confirm != "加入实盘自动下单")
                    throw new ArgumentException("请确认加入实盘自动下单");
                plan = plan.WithAutoOrder(id, enabled);
            }
            else
            {
                if (input.Notify == true && v.Rule.R2?.Delivery == "LOG_ONLY")
                    throw new ArgumentException("S4 不参与通知，可单独开启自动下单");
                if (input.Active == true && v.Tested == null) throw new ArgumentException("请先完成该版本回测，至少要有一个可判定样本");
                if (input.Active != null)
                {
                    if (input.Active == false && !v.Active) throw new ArgumentException("当前版本未启用，请刷新后重试");
                    db.Execute("UPDATE strategies SET active_id=@vid WHERE id=@sid", new { v.Sid, vid = input.Active.Value ? (int?)id : null }, tx);
                    plan = plan.RetainActive(db.Query<int>("SELECT active_id FROM strategies WHERE active_id IS NOT NULL", transaction: tx));
                }
                if (input.Notify != null) db.Execute("UPDATE strategies SET notify=@notify WHERE id=@sid", new { v.Sid, input.Notify }, tx);
                db.Log("发布", $"{v.Rule.Name} v{v.Rev} " + Store.Pack(new { input.Active, input.Notify }), tx);
            }
            var next = s.Select(plan, Engine.Now);
            if (next != s)
            {
                db.Put("trade.plan", Store.Pack(plan), tx);
                db.Log("预测交易", $"自动下单名单更新为 [{string.Join(",", plan.Versions!)}]" +
                    (s.Auto && !next.Auto ? "，名单已空，自动下单已停止" : ""), tx);
            }
            tx.Commit();
            if (next != s)
            {
                current = next;
                preview = null;
                autoNote = !next.Auto ? "自动下单已关闭" :
                    input.AutoOrder == true ? "已加入，下一期开始跟随" : "已移除，其他策略继续运行";
            }
            return Badge();
        }
    }

    /// <summary>按北京时间统计当日下单本金，手动、自动合计，模拟与实盘分开统计。</summary>
    private static decimal Used(MySqlConnection db, bool live, long now, MySqlTransaction? tx = null)
    {
        var start = (now + 28800000) / 86400000 * 86400000 - 28800000;
        return db.ExecuteScalar<decimal>("SELECT COALESCE(SUM(amount),0) FROM prediction_orders WHERE live=@live AND created>=@start",
            new { live, start }, tx);
    }

    /// <summary>手动单和旧单独占整期。仅同一模式的不同自动策略可以共用场次。</summary>
    private static bool Taken(MySqlConnection db, long target, bool live, int version, MySqlTransaction? tx = null) =>
        db.ExecuteScalar<bool>("""
            SELECT EXISTS(SELECT 1 FROM prediction_orders o WHERE o.target=@target
                AND (@version=0 OR o.version_id IN (0,@version) OR o.live<>@live
                OR EXISTS(SELECT 1 FROM versions v JOIN versions next_v ON next_v.sid=v.sid
                          WHERE v.id=o.version_id AND next_v.id=@version)))
            """, new { target, live, version }, tx);
    private static bool Blocked(MySqlConnection db, MySqlTransaction? tx = null) =>
        db.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM prediction_orders WHERE live=1 AND status IN ('submitting','unknown'))", transaction: tx);

    /// <summary>获取本期交易状态、可用策略及预算。行情请求独立于本机状态刷新。</summary>
    public object Read()
    {
        var s = current;
        using var db = Store.Open();
        var now = Engine.Now;
        var target = Engine.Floor(now);
        var strategies = db.Versions(true).Where(v => s.Plan.Versions?.Contains(v.Id) == true)
            .Select(v => new { v.Id, v.Rule.Name, v.Rev }).ToArray();
        return new { s.Plan, s.Revision, s.Live, s.Auto, s.AutoFrom, wallet = s.Wallet?.Mask, strategies,
            now, target, used = Used(db, s.Live, now), taken = Taken(db, target, s.Live, 0), blocked = Blocked(db),
            autoNote, syncNote, paperNote, monitor = MonitorView(s, target) };
    }

    /// <summary>防止旧标签页覆盖设置，也防止实盘切换后误用之前的模拟确认。</summary>
    private TradingState Require(Guid revision)
    {
        var s = current;
        return s.Revision == revision ? s : throw new ArgumentException("下单配置已变更，请刷新后重新确认");
    }

    /// <summary>下单版本必须仍是当前启用版本。提交时锁住对应策略，确保停用操作与占位串行。</summary>
    private static void CheckVersions(TradePlan plan, MySqlConnection db, MySqlTransaction? tx = null)
    {
        var ids = db.Query<int>("SELECT active_id FROM strategies WHERE active_id IS NOT NULL" +
            (tx == null ? "" : " FOR SHARE"), transaction: tx);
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
            var next = s with { Revision = Guid.NewGuid(), AutoFrom = 0, Joined = null };
            string action;
            switch (input.Action)
            {
                case "plan" when input.Plan != null:
                    if (input.Plan.Versions != null && !input.Plan.Versions.SequenceEqual(s.Plan.Versions ?? []))
                        throw new ArgumentException("请从策略管理调整自动下单名单");
                    var plan = input.Plan with { Versions = s.Plan.Versions };
                    plan.Check();
                    db.Put("trade.plan", Store.Pack(plan));
                    next = next with { Plan = plan };
                    action = $"已保存参数并关闭自动下单，单笔 {plan.Amount}，最高成本 {plan.MaxPrice}，" +
                        $"自动首次 {plan.LimitAutoProfit}/{plan.MinProfitPct}%，补单 {plan.MonitorEnabled}/{plan.MonitorProfitPct}%，" +
                        $"间隔 {plan.PollSeconds} 秒，收盘前 {plan.StopBeforeSeconds} 秒截止，" +
                        $"FAILED 零成交重试 {plan.RetryFailedEnabled}/{plan.RetryDelaySeconds} 秒";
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
                    if (s.Auto || input.Confirm != (s.Live ? "开启实盘逐策略自动下单" : "开启模拟逐策略自动下单"))
                        throw new ArgumentException("请刷新页面，确认每个命中策略将独立下单");
                    s.Plan.Check();
                    if (s.Wallet == null) throw new ArgumentException("请先绑定币安预测钱包以获取实时行情");
                    CheckVersions(s.Plan, db);
                    if (s.Live && Blocked(db)) throw new ArgumentException("请先核对状态未知的实盘订单");
                    Clock(db);
                    next = next with { AutoFrom = Engine.Floor(Engine.Now) + Engine.Step };
                    action = (s.Live ? "实盘" : "模拟") + "逐策略自动下单已开启，从下一期生效";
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
        var client = s.Client(http);
        using (var db = Store.Open()) Clock(db);
        var target = Engine.Floor(Engine.Now);
        // 同一期只复用场次编号，每次显示价格均重新读官方详情。下单独立验证。
        var previous = displayed;
        var r = previous?.Target == target
            ? await client.Verify(previous.Topic, target, ct)
            : await client.Find(target, ct);
        Require(revision);
        var at = Engine.Now;
        if (Engine.Floor(at) != target) throw new ArgumentException("场次已切换，正在获取新一期行情");
        displayed = r;
        return new { r.Target, r.Topic, r.Title, r.Rule, r.StartPrice, at, up = r.Up.Price, down = r.Down.Price };
    }

    private static void CheckRequest(TradingState s, PriceRequest r, int version, bool followup = false)
    {
        using var db = Store.Open();
        Clock(db);
        TradeQuote.CheckWindow(r.Target, version != 0, Engine.Now, followup ? s.Plan : null);
        if (r.Direction is not (1 or -1)) throw new ArgumentException("请选择上涨或下跌");
        if (Taken(db, r.Target, s.Live, version)) throw new ArgumentException("本期已有下单记录，不重复下单");
        if (s.Live && Blocked(db)) throw new ArgumentException("存在待核对实盘订单，已锁定实盘下单");
        s.Plan.CheckAmount(r.Amount, Used(db, s.Live, Engine.Now));
    }

    /// <summary>模拟只记录一次性下单意向，不在用户确认之前消耗短时报价。实盘仍绑定原始报价。</summary>
    public async Task<object> Preview(PriceRequest r, CancellationToken ct)
    {
        var s = Require(r.Revision);
        CheckRequest(s, r, 0);
        var api = s.Client(http);
        var round = await api.Find(r.Target, ct);
        var quote = s.Live ? await api.Quote(round, r.Direction, r.Amount, s.Plan, ct) : null;
        lock (gate)
        {
            Require(r.Revision);
            TradeQuote.CheckWindow(r.Target, false, Engine.Now);
            quote?.Check(true, false, s.Plan, Engine.Now);
            var ticket = Guid.NewGuid();
            preview = new(ticket, r, round, quote);
            return new { ticket, s.Live, r.Target, r.Direction, r.Amount, quote, round.Title, round.Rule, round.Topic };
        }
    }

    /// <summary>先消费票据再尝试提交，同一票据永不重放。</summary>
    public async Task<object> Confirm(ConfirmTrade request)
    {
        TradePreview intent;
        TradingState s;
        lock (gate)
        {
            s = Require(request.Revision);
            if (request.Live != s.Live || preview is not { } ticket || ticket.Id != request.Ticket ||
                ticket.Request.Revision != request.Revision || s.Live != (ticket.LiveQuote != null))
                throw new ArgumentException("确认已失效，请重新询价或检查订单记录");
            intent = ticket;
            preview = null;
        }
        if (intent.LiveQuote is { } liveQuote) return await Submit(s, liveQuote, null);
        var r = intent.Request;
        CheckRequest(s, r, 0);
        var api = s.Client(http);
        var round = await api.Verify(intent.Round.Topic, r.Target, CancellationToken.None);
        if (!intent.Round.SameContract(round, r.Direction))
            throw new ArgumentException("本期标的或规则已变更，请重新预览");
        Require(s.Revision);
        var price = await api.PaperQuote(round, r.Direction, r.Amount, s.Plan, false, CancellationToken.None);
        return await Submit(s, price, null);
    }

    /// <summary>锁内逐笔复核限额并占用版本名额，提交结果未知也不重复下单。</summary>
    private long Reserve(TradingState s, TradeQuote q, Hit? hit, bool followup, long? retryOf = null, int retryAttempt = 0)
    {
        var version = hit?.Version ?? 0;
        var reasons = hit == null ? "手动确认" : $"{hit.Name} v{hit.Rev}";
        var attempt = retryOf.HasValue ? retryAttempt : 0;
        if (retryOf.HasValue && attempt <= 0) throw new ArgumentException("补单尝试序号无效");
        lock (gate)
        {
            Require(s.Revision);
            using var db = Store.Open();
            using var tx = db.BeginTransaction();
            // 在首次快照读取之前串行化不同连接的额度检查及手动、自动互斥检查。
            db.ExecuteScalar<string>("SELECT v FROM settings WHERE k='trade.plan' FOR UPDATE", transaction: tx);
            Clock(db, tx);
            if (followup && retryOf == null && (hit == null || batch?.Target != q.Target ||
                !batch.Slots.Any(x => x.Hit == hit && x.State == "watching")))
                throw new ArgumentException("该策略没有待补单的原始信号");
            if (hit != null)
            {
                if (!s.Auto || q.Target < s.AutoFrom) throw new ArgumentException("自动下单已关闭或尚未生效");
                if (version <= 0 || s.ForTarget(q.Target).Versions?.Contains(version) != true || hit.Direction != q.Direction || q.Amount != s.Plan.Amount)
                    throw new ArgumentException("下单策略与当前配置不符");
                CheckVersions(s.Plan, db, tx);
            }
            if (s.Live && Blocked(db, tx)) throw new ArgumentException("实盘订单待核对，暂时禁止继续下单");
            if (retryOf is long originalId)
            {
                var original = db.QuerySingleOrDefault("""
                    SELECT target,live,version_id,direction,amount,status,attempt_no,retry_state
                    FROM prediction_orders WHERE id=@id FOR UPDATE
                    """, new { id = originalId }, tx);
                if (original == null) throw new ArgumentException("原始失败订单已变化，停止自动重试");
                if (!(bool)original.live || (long)original.target != q.Target ||
                    (int)original.version_id != version || (int)original.direction != q.Direction ||
                    (decimal)original.amount != q.Amount || (string)original.status != "unfilled" ||
                    (int)original.attempt_no != 0 || (string)original.retry_state != "submitting")
                    throw new ArgumentException("原始失败订单已变化，停止自动重试");
                if (db.ExecuteScalar<int>("""
                    SELECT COUNT(*) FROM prediction_orders
                    WHERE target=@target AND version_id=@version AND attempt_no=@attempt
                    """, new { q.Target, version, attempt }, tx) != 0)
                    throw new ArgumentException("该策略已经存在相同补单尝试");
            }
            else if (Taken(db, q.Target, s.Live, version, tx))
                throw new ArgumentException("本期已有下单记录，不重复下单");
            var now = Engine.Now;
            q.Check(s.Live, hit != null, s.Plan, now, followup);
            s.Plan.CheckAmount(q.Amount, Used(db, s.Live, now, tx));
            var side = q.Round?.Side(q.Direction);
            try
            {
                var id = db.ExecuteScalar<long>("""
                    INSERT INTO prediction_orders(target,created,live,origin,version_id,reasons,direction,amount,price,shares,fee,
                        status,wallet,topic,market,token,detail,quoted_at,start_price,is_followup,min_shares,attempt_no,retry_of)
                    VALUES(@target,@now,@live,@origin,@version,@reasons,@direction,@amount,@price,@shares,@fee,
                        @status,@wallet,@topic,@market,@token,@detail,@quotedAt,@startPrice,@followup,@minimum,@attempt,@retryOf);
                    SELECT LAST_INSERT_ID();
                    """, new { q.Target, now, s.Live, origin = hit == null ? "manual" : "auto", version, reasons, q.Direction, q.Amount,
                        q.Price, q.Shares, q.Fee, followup, q.Minimum, status = s.Live ? "submitting" : "paper",
                        wallet = s.Live ? s.Wallet!.Address : null, topic = q.Round?.Topic, market = side?.Market,
                        token = side?.Token, quotedAt = q.QuotedAt > 0 ? (long?)q.QuotedAt : null,
                        startPrice = q.Round?.StartPrice, detail = s.Live ? "已占用名额，等待币安响应" : "按币安报价模拟成交，等待官方结算",
                        attempt, retryOf }, tx);
                tx.Commit();
                return id;
            }
            catch (MySqlException e) when (e.Number == 1062) { throw new ArgumentException("本期已下单"); }
        }
    }

    /// <summary>模拟仅按刚取得的价格本地记账，实盘继续核对原始报价和标的。</summary>
    private async Task<SubmitResult> Submit(TradingState s, TradeQuote q, Hit? hit, bool followup = false,
        long? retryOf = null, int retryAttempt = 0)
    {
        q.Check(s.Live, hit != null, s.Plan, Engine.Now, followup);
        if (!s.Live)
        {
            var paperId = Reserve(s, q, hit, followup, retryOf, retryAttempt);
            return new SubmitResult(paperId, "paper", $"模拟成交 · 均价 {q.Price:0.####} USDT，到账 {q.Shares:0.####} 份");
        }
        if (q.Round is { } r)
        {
            var fresh = await s.Client(http).Verify(r.Topic, q.Target, CancellationToken.None);
            if (!r.SameContract(fresh, q.Direction))
                throw new ArgumentException("官方标的发生变化，报价已失效");
        }
        var id = Reserve(s, q, hit, followup, retryOf, retryAttempt);
        string? order = null;
        var detail = "币安已受理，等待成交确认";
        string? failureCode = null, failureReason = null;
        try { order = await s.Client(http).Buy(q, s.Plan, CancellationToken.None, hit != null, followup); }
        catch (Exception e)
        {
            if (e is BinanceApiException apiError)
            {
                failureCode = apiError.Code;
                failureReason = apiError.Reason;
            }
            if (DefiniteRejection(e))
            {
                // Binance 已明确拒绝且没有订单号。记录为未成交，不把它当作未知结果，
                // 也不自动重发同一策略，避免把最低金额拒单误判成可能已扣款。
                detail = "币安明确拒单，成交 0，不会重复下单。" + e.Message;
            }
            else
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
        }
        using var db = Store.Open();
        var status = order == null ? (DefiniteRejection(detail) ? "unfilled" : "unknown") : "submitted";
        var shortDetail = detail[..Math.Min(detail.Length, 240)];
        db.Execute("""
            UPDATE prediction_orders SET status=@status,detail=@detail,external_order=@order,
                failure_code=@failureCode,failure_reason=@failureReason WHERE id=@id
            """, new { id, status, detail = shortDetail, order, failureCode,
                failureReason = failureReason?[..Math.Min(failureReason.Length, 500)] });
        return new SubmitResult(id, status, shortDetail, order);
    }

    /// <summary>只把币安明确返回的最低金额拒单视为未成交。超时、断网和权限异常仍必须人工核对。</summary>
    private static bool DefiniteRejection(Exception e) =>
        e is ArgumentException && DefiniteRejection(e.Message);

    private static bool DefiniteRejection(string? detail) =>
        detail?.Contains("400 / -9000", StringComparison.OrdinalIgnoreCase) == true ||
        detail?.Contains("金额低于本场最低下单额", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>自动下单事件单独留痕，数据库或展示异常不能改变下单结果。</summary>
    private static void MonitorEvent(long target, bool live, Hit hit, string eventName, string detail,
        TradeQuote? quote = null, long? orderId = null, string? externalOrder = null,
        string? failureCode = null, string? failureReason = null, bool followup = false)
    {
        try
        {
            using var db = Store.Open();
            db.Execute("""
                INSERT INTO prediction_monitor_events
                    (target,created,live,version_id,direction,event,detail,price,minimum,profit_pct,order_id,external_order,failure_code,failure_reason,is_followup)
                VALUES(@target,@created,@live,@version,@direction,@event,@detail,@price,@minimum,@profit,@orderId,@external,@failureCode,@failureReason,@followup)
                """, new
            {
                target,
                created = Engine.Now,
                live,
                version = hit.Version,
                hit.Direction,
                @event = eventName,
                detail = detail[..Math.Min(detail.Length, 950)],
                price = quote?.Price,
                minimum = quote?.Minimum,
                profit = quote?.ProfitPct,
                orderId,
                external = externalOrder,
                failureCode,
                failureReason = failureReason?[..Math.Min(failureReason.Length, 500)],
                followup
            });
        }
        catch (MySqlException) { /* 历史留痕故障不能触发重试或阻断交易。 */ }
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
    private void StartBatch(TradingState s, long target)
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
            SELECT decided,hits,JSON_EXTRACT(snapshot,'$.activeVersions') AS activeIds,
                   snapshot->>'$.btc5K.level' AS kLevel FROM decisions
            WHERE symbol=@symbol AND period_ms=@ms AND target=@target
            """, new { symbol = Engine.Symbol, ms = Engine.Step, target });
        if (row == null) return;
        processed = target;
        Require(s.Revision);
        if ((long)row.decided < target || (long)row.decided > Engine.Now || row.activeIds == null)
            throw new ArgumentException("决策时间或版本快照异常");
        var plan = s.ForTarget(target);
        if (plan.Versions is not { Length: > 0 }) return;
        plan.CheckVersions(Store.Read<int[]>((string)row.activeIds));
        CheckVersions(s.Plan, db);
        var (orders, skipReason) = plan.Decide(Store.Read<Hit[]>((string)row.hits), (string?)row.kLevel == "REPLAY");
        if (skipReason != null)
        {
            autoNote = Engine.Window(target) + " · " + skipReason;
            if (skipReason.StartsWith("方向冲突")) db.Log("预测交易", autoNote[..Math.Min(autoNote.Length, 950)]);
            return;
        }
        batch = new AutoBatch(target, orders);
    }

    private long paperCursor;
    /// <summary>仅升级前没有场次的固定价单沿用旧口径。新单按官方标的分组，跨重启继续等待最终结果。</summary>
    private async Task SettlePaper(CancellationToken ct)
    {
        var s = current;
        var due = Engine.Now - Engine.Step;
        IEnumerable<dynamic> groups;
        using (var db = Store.Open())
        {
            db.Execute("""
                UPDATE prediction_orders o JOIN bars b ON b.t=o.target AND b.symbol=@symbol AND b.period_ms=@step AND b.venue='F'
                SET o.payout=IF(SIGN(b.c-b.o)=o.direction,1,0),
                    o.resolved=@now,o.status='settled',o.detail='旧版模拟 · 永续 K 线结算'
                WHERE o.live=0 AND o.status='paper' AND o.topic IS NULL AND o.quoted_at IS NULL AND o.target<=@due
                """, new { symbol = Engine.Symbol, step = Engine.Step, now = Engine.Now, due });
            groups = db.Query("""
                SELECT DISTINCT target,topic,market,token FROM prediction_orders
                WHERE live=0 AND status='paper' AND topic IS NOT NULL AND target<=@due
                ORDER BY (target<@cursor) DESC,target DESC LIMIT 12
                """, new { due, cursor = paperCursor });
        }
        var note = "";
        foreach (var o in groups)
        {
            if (current.Wallet != s.Wallet || ct.IsCancellationRequested) return;
            long target = o.target, topic = o.topic, market = o.market;
            string token = o.token;
            paperCursor = target;
            var result = await s.Client(http).Settlement(topic, market, token, target, ct);
            if (result == null)
            {
                note = "部分模拟单仍在等待币安公布或确认最终兑付，系统会自动重查";
                continue;
            }
            using var db = Store.Open();
            db.Execute("""
                UPDATE prediction_orders SET status='settled',payout=@payout,resolved=@now,
                    start_price=COALESCE(@startPrice,start_price),end_price=@endPrice,detail='按币安官方结果模拟结算'
                WHERE live=0 AND status='paper' AND target=@target AND topic=@topic AND market=@market AND token=@token
                """, new { target, topic, market, token, now = Engine.Now, result.Payout, result.StartPrice, result.EndPrice });
        }
        paperNote = note;
    }

    private readonly SemaphoreSlim syncing = new(1);
    private long syncCursor;

    private static Hit? ReadHit(MySqlConnection db, long target, int version)
    {
        var json = db.ExecuteScalar<string?>("""
            SELECT hits FROM decisions WHERE symbol=@symbol AND period_ms=@step AND target=@target
            """, new { symbol = Engine.Symbol, step = Engine.Step, target });
        return string.IsNullOrWhiteSpace(json) ? null : Store.Read<Hit[]>(json).SingleOrDefault(x => x.Version == version);
    }

    private static bool RetryWindow(TradingState s, long target, bool live, long now) =>
        live && s.Auto && s.Plan.RetryFailedEnabled && s.Plan.MonitorEnabled &&
        target == Engine.Floor(now) && now < s.Plan.MonitorEnd(target);

    private static string FailureDetail(PredictionReceipt receipt)
    {
        var reason = string.Join(" · ", new[] { receipt.FailureCode, receipt.FailureReason }
            .Where(x => !string.IsNullOrWhiteSpace(x)));
        return string.IsNullOrWhiteSpace(reason) ? "币安回执 · " + receipt.Status : "币安回执 · " + receipt.Status + " · " + reason;
    }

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
                SELECT id,target,topic,market,token,status,external_order,version_id,direction,is_followup,attempt_no,retry_of,retry_state
                FROM prediction_orders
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
                    var fill = receipt;
                    var status = fill.Shares > 0 ? "filled" : "unfilled";
                    var detail = FailureDetail(fill);
                    db.Execute("""
                        UPDATE prediction_orders SET status=@status,filled_amount=@amount,filled_shares=@shares,detail=@detail,
                            failure_code=@failureCode,failure_reason=@failureReason
                        WHERE id=@id AND status='submitted'
                        """, new { id, status, fill.Amount, fill.Shares, detail = detail[..Math.Min(detail.Length, 240)],
                            failureCode = string.IsNullOrWhiteSpace(fill.FailureCode) ? null : fill.FailureCode,
                            failureReason = string.IsNullOrWhiteSpace(fill.FailureReason) ? null : fill.FailureReason[..Math.Min(fill.FailureReason.Length, 500)] });
                    if (fill.Shares <= 0 && string.Equals(fill.Status, "FAILED", StringComparison.OrdinalIgnoreCase))
                    {
                        var hit = ReadHit(db, target, (int)o.version_id);
                        long rootId = (int)o.attempt_no == 0 ? id : (long)o.retry_of;
                        if (hit != null)
                            MonitorEvent(target, true, hit, "binance_failed", detail, orderId: id,
                                externalOrder: (string)o.external_order, failureCode: fill.FailureCode,
                                failureReason: fill.FailureReason, followup: (bool)o.is_followup);
                        if (hit != null && RetryWindow(s, target, true, Engine.Now) &&
                            db.Execute("""
                                UPDATE prediction_orders SET retry_state='scheduled',retry_due=@due,retry_id=@id
                                WHERE id=@rootId AND status='unfilled' AND retry_state IN ('','submitted','failed')
                                """, new { rootId, id, due = Engine.Now + s.Plan.RetryDelaySeconds * 1000L }) == 1)
                        {
                            MonitorEvent(target, true, hit, "retry_scheduled",
                                $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · 币安 FAILED，计划 {s.Plan.RetryDelaySeconds} 秒后重试",
                                orderId: id, externalOrder: (string)o.external_order, failureCode: fill.FailureCode,
                                failureReason: fill.FailureReason, followup: (bool)o.is_followup);
                        }
                        else if (hit != null)
                        {
                            db.Execute("""
                                UPDATE prediction_orders SET retry_state='skipped',retry_due=NULL,retry_id=@id
                                WHERE id=@rootId AND retry_state IN ('','submitted','failed')
                                """, new { rootId, id });
                            MonitorEvent(target, true, hit, "monitor_cutoff",
                                $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · 本期补单监控已截止",
                                orderId: id, externalOrder: (string)o.external_order, followup: (bool)o.is_followup);
                        }
                    }
                    else if (fill.Shares > 0)
                    {
                        long rootId = (int)o.attempt_no == 0 ? id : (long)o.retry_of;
                        db.Execute("""
                            UPDATE prediction_orders SET retry_state='success',retry_due=NULL,retry_id=@id
                            WHERE id=@rootId AND retry_state IN ('','scheduled','submitting','submitted','failed')
                            """, new { rootId, id });
                    }
                    if (fill.Shares <= 0 || target + Engine.Step > Engine.Now) continue;
                }
                var result = await client.Settlement(topic, market, (string)o.token, target, ct);
                if (result == null) continue;
                db.Execute("""
                    UPDATE prediction_orders SET status='settled',payout=@payout,resolved=@now,
                        start_price=COALESCE(@startPrice,start_price),end_price=@endPrice,detail='官方已结算，领取状态请查钱包'
                    WHERE id=@id AND status='filled'
                    """, new { id, result.Payout, result.StartPrice, result.EndPrice, now = Engine.Now });
            }
            syncNote = "";
        }
        finally { syncing.Release(); }
    }

    /// <summary>仅处理币安明确 FAILED 且零成交的首单。数据库状态先原子占位，每个策略最多产生一笔补单。</summary>
    private async Task ProcessRetries(TradingState s, CancellationToken ct)
    {
        if (!s.Live || !s.Auto || !s.Plan.RetryFailedEnabled) return;
        dynamic? row;
        var activeTarget = Engine.Floor(Engine.Now);
        using (var db = Store.Open())
        {
            // 服务在提交补单后若意外退出，先按已写入的补单记录修复占位状态，避免再次提交。
            db.Execute("""
                UPDATE prediction_orders original JOIN prediction_orders retry ON retry.retry_of=original.id
                SET original.retry_state=CASE retry.status WHEN 'submitted' THEN 'submitted' WHEN 'unknown' THEN 'unknown'
                        WHEN 'unfilled' THEN 'scheduled' ELSE 'failed' END,
                    original.retry_id=retry.id,
                    original.retry_due=CASE retry.status WHEN 'unfilled' THEN @due ELSE NULL END
                WHERE original.retry_state='submitting' AND retry.attempt_no>0
                """, new { due = Engine.Now + s.Plan.RetryDelaySeconds * 1000L });
            db.Execute("""
                UPDATE prediction_orders SET retry_state='skipped',retry_due=NULL
                WHERE live=1 AND retry_state='scheduled' AND target<>@target
                """, new { target = activeTarget });
            row = db.QuerySingleOrDefault("""
                SELECT o.id,o.target,o.topic,o.market,o.token,o.direction,o.amount,o.version_id,o.external_order,
                       d.hits,
                       (SELECT COALESCE(MAX(r.attempt_no),0)+1 FROM prediction_orders r
                        WHERE r.target=o.target AND r.version_id=o.version_id AND (r.id=o.id OR r.retry_of=o.id)) next_attempt
                FROM prediction_orders o JOIN decisions d ON d.symbol=@symbol AND d.period_ms=@step AND d.target=o.target
                WHERE o.live=1 AND o.status='unfilled' AND o.attempt_no=0 AND o.retry_state='scheduled'
                  AND o.retry_due<=@now AND o.target=@target
                ORDER BY o.retry_due,o.id LIMIT 1
                """, new { symbol = Engine.Symbol, step = Engine.Step, now = Engine.Now, target = activeTarget });
            if (row == null) return;
            if (db.Execute("""
                UPDATE prediction_orders SET retry_state='submitting'
                WHERE id=@id AND status='unfilled' AND attempt_no=0 AND retry_state='scheduled' AND retry_due<=@now
                """, new { id = (long)row.id, now = Engine.Now }) != 1) return;
        }

        var target = (long)row.target;
        var version = (int)row.version_id;
        Hit? hit = null;
        try { hit = Store.Read<Hit[]>((string)row.hits).SingleOrDefault(x => x.Version == version); }
        catch (Exception) { /* 决策快照损坏时保留失败订单，不猜测方向。 */ }
        if (hit == null)
        {
            StopRetry(target, (long)row.id, "缺少原始策略快照，未执行补单", null, false);
            return;
        }
        if (current != s || !RetryWindow(s, target, true, Engine.Now) ||
            s.ForTarget(target).Versions?.Contains(version) != true)
        {
            StopRetry(target, (long)row.id, "本期补单监控已截止、关闭或策略已移除", hit, true);
            return;
        }

        try
        {
            var client = s.Client(http);
            var round = await client.Verify((long)row.topic, target, ct);
            if (round.Side(hit.Direction).Market != (long)row.market || round.Side(hit.Direction).Token != (string)row.token)
                throw new ArgumentException("官方标的发生变化，停止失败重试");
            var quote = await client.Quote(round, hit.Direction, (decimal)row.amount, s.Plan, ct);
            var result = await Submit(s, quote, hit, true, (long)row.id, (int)row.next_attempt);
            using (var db = Store.Open())
                db.Execute("""
                    UPDATE prediction_orders SET retry_state=@state,retry_id=@retryId,retry_due=NULL
                    WHERE id=@id AND retry_state='submitting'
                    """, new { id = (long)row.id, retryId = result.Id,
                        state = result.Status == "submitted" ? "submitted" : result.Status == "unknown" ? "unknown" : "failed" });
            if (result.Status == "submitted")
                MonitorEvent(target, true, hit, "retry_success", $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · 补单已提交，等待币安回告",
                    quote, result.Id, result.ExternalOrder, followup: true);
        }
        catch (WatchableQuoteException e)
        {
            RescheduleRetry(s, target, (long)row.id, e.Message, hit);
        }
        catch (ArgumentException e)
        {
            StopRetry(target, (long)row.id, e.Message, hit, false);
        }
        catch (Exception e)
        {
            using var db = Store.Open();
            db.Execute("""
                UPDATE prediction_orders SET retry_state='unknown',retry_due=NULL
                WHERE id=@id AND retry_state='submitting'
                """, new { id = (long)row.id });
            db.Log("预测交易", $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · 补单结果未知，已停止自动下单");
            MonitorEvent(target, true, hit, "retry_skipped", $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · 补单结果未知 · {e.Message}", followup: true);
            lock (gate)
            {
                if (current == s)
                {
                    current = current with { AutoFrom = 0, Revision = Guid.NewGuid() };
                    autoNote = "补单结果未知，自动下单已停止";
                }
            }
        }
    }

    private static void StopRetry(long target, long orderId, string detail, Hit? hit, bool cutoff)
    {
        using var db = Store.Open();
        db.Execute("""
            UPDATE prediction_orders SET retry_state='skipped',retry_due=NULL
            WHERE id=@id AND retry_state IN ('scheduled','submitting')
            """, new { id = orderId });
        if (hit != null) MonitorEvent(target, true, hit, cutoff ? "monitor_cutoff" : "retry_skipped",
            $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · {detail}", followup: true);
        db.Log("预测交易", $"{Engine.Window(target)} · 补单跳过 · {detail}");
    }

    private static void RescheduleRetry(TradingState s, long target, long orderId, string detail, Hit? hit)
    {
        if (hit == null || !RetryWindow(s, target, true, Engine.Now))
        {
            StopRetry(target, orderId, detail, hit, true);
            return;
        }
        using var db = Store.Open();
        if (db.Execute("""
            UPDATE prediction_orders SET retry_state='scheduled',retry_due=@due
            WHERE id=@id AND retry_state='submitting'
            """, new { id = orderId, due = Engine.Now + s.Plan.RetryDelaySeconds * 1000L }) == 1)
        {
            MonitorEvent(target, true, hit, "retry_waiting",
                $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · 本轮报价未达标，{s.Plan.RetryDelaySeconds} 秒后继续监控 · {detail}",
                followup: true);
            db.Log("预测交易", $"{Engine.Window(target)} · {hit.Name} v{hit.Rev} · 继续补单监控 · {detail}");
        }
    }

    /// <summary>两种模式各自轮询，模拟待结算单只查市场详情，不查询账户。</summary>
    private async Task Reconcile(bool paper, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (paper) await SettlePaper(ct);
                else if (current.Live) await Sync(ct);
                else syncNote = "";
            }
            catch (Exception e)
            {
                var reason = e is ArgumentException ? e.Message : "订单同步异常，请检查服务和钱包";
                if (paper) paperNote = "模拟结算等待重试 · " + reason;
                else syncNote = reason;
            }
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
                try
                {
                    await ProcessRetries(s, ct);
                    var target = Engine.Floor(Engine.Now);
                    StartBatch(s, target);
                    if (batch is { } b && b.Target == target && target >= s.AutoFrom && !b.Done)
                        await PollBatch(s, b, ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested && current == s)
                {
                    autoNote = e is ArgumentException ? e.Message : "执行异常，请核对订单记录";
                    try { using var db = Store.Open(); db.Log("预测交易", autoNote); }
                    catch (MySqlException) { /* 数据库不可用时保留页面提示。 */ }
                }
                catch (Exception) when (ct.IsCancellationRequested || current != s) { /* 修改配置后丢弃旧任务。 */ }
            }
            await Task.Delay(batch is { Done: false } && s.Auto ? 250 : 1000, ct);
        }
    }

    /// <summary>自动交易和结果同步共用宿主生命周期。</summary>
    protected override Task ExecuteAsync(CancellationToken ct) => Task.WhenAll(RunAuto(ct), Reconcile(true, ct), Reconcile(false, ct));
}
