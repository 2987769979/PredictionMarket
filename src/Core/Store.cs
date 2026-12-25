using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using MySqlConnector;

namespace SignalLab;

/// <summary>单个版本在界面和运行时的状态，历史成绩只属于当前版本。</summary>
public record VersionInfo(int Id, int Sid, int Rev, Rule Rule, bool Active, bool Notify, Score? Tested);

/// <summary>Dapper 存储入口。调用者管理连接和跨表事务，连接串从当前用户密文读取。</summary>
public static class Store
{
    public static readonly bool Validation = Environment.GetEnvironmentVariable("SIGNALLAB_VALIDATION") == "1";
    public static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Validation ? "SignalLab.Validation" : "SignalLab");
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    /// <summary>统一按 Web 命名规则序列化数据。</summary>
    public static string Pack<T>(T data) => JsonSerializer.Serialize(data, Json);
    /// <summary>将数据库中带版本的 JSON 还原成业务对象。</summary>
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Json) ?? throw new ArgumentException("缺少有效数据");
    /// <summary>允许手动指定独立库；默认密文仅限当前 Windows 用户解开。</summary>
    public static MySqlConnection Open()
    {
        var cs = Validation ? null : Environment.GetEnvironmentVariable("SIGNALLAB_DB");
        if (string.IsNullOrWhiteSpace(cs)) cs = Encoding.UTF8.GetString(ProtectedData.Unprotect(
            File.ReadAllBytes(Path.Combine(Home, "connection.bin")), null, DataProtectionScope.CurrentUser));
        var db = new MySqlConnection(cs);
        db.Open(); return db;
    }

    /// <summary>按迁移锁串行安装模板。旧库只追加新规则，不替换已有版本或修改启用、通知状态。</summary>
    public static void Init()
    {
        using var db = Open();
        if (db.ExecuteScalar<int>("SELECT GET_LOCK('signal_lab_migration',15)") != 1) throw new TimeoutException("数据库正在升级");
        try
        {
            db.Execute("CREATE TABLE IF NOT EXISTS migrations(name VARCHAR(200) PRIMARY KEY,applied BIGINT NOT NULL)");
            var asm = typeof(Store).Assembly;
            foreach (var file in asm.GetManifestResourceNames().Where(x => x.EndsWith(".sql")).Order())
            {
                if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM migrations WHERE name=@file", new { file }) != 0) continue;
                using var stream = new StreamReader(asm.GetManifestResourceStream(file)!);
                db.Execute(stream.ReadToEnd());
                db.Execute("INSERT INTO migrations VALUES(@file,@at)", new { file, at = Engine.Now });
            }
            if (db.ExecuteScalar<int>("SELECT COUNT(*) FROM strategies") == 0)
            {
                using var tx = db.BeginTransaction();
                foreach (var r in Engine.Templates()) SaveRule(db, tx, 0, r, !r.Name.StartsWith("原始"));
                tx.Commit();
            }
            if (db.Get("BTC5-R2.v1") == null)
            {
                using var tx = db.BeginTransaction();
                var ids = R2Rules.Templates().Select(r => InsertRule(db, tx, 0, r, r.R2!.Delivery != "LOG_ONLY")).ToArray();
                db.Put("BTC5-R2.v1", Pack(ids), tx);
                tx.Commit();
            }
            if (db.Get("BTC5-K.v1") == null)
            {
                using var tx = db.BeginTransaction();
                var ids = KRules.Templates().Select(r => InsertRule(db, tx, 0, r, false)).ToArray();
                db.Put("BTC5-K.v1", Pack(ids), tx);
                tx.Commit();
            }
        }
        finally { db.Execute("DO RELEASE_LOCK('signal_lab_migration')"); }
    }

    /// <summary>持久化运行配置、服务心跳或管理员密码哈希。</summary>
    public static void Put(this MySqlConnection db, string key, string value, MySqlTransaction? tx = null) =>
        db.Execute("INSERT INTO settings VALUES(@key,@value) ON DUPLICATE KEY UPDATE v=@value", new { key, value }, tx);
    /// <summary>读取一个配置项，缺少时返回 null。</summary>
    public static string? Get(this MySqlConnection db, string key, MySqlTransaction? tx = null) =>
        db.ExecuteScalar<string?>("SELECT v FROM settings WHERE k=@key", new { key }, tx);
    /// <summary>记录业务审计和采集状态，不保存密码或连接串。</summary>
    public static void Log(this MySqlConnection db, string category, string detail, MySqlTransaction? tx = null) =>
        db.Execute("INSERT INTO logs(ts,category,detail) VALUES(@now,@category,@detail)", new { now = Engine.Now, category, detail }, tx);

    /// <summary>新建策略或追加不可变草稿。在策略行上加锁，防止版本号冲突。</summary>
    public static int SaveRule(MySqlConnection db, MySqlTransaction tx, int sid, Rule rule, bool notify = true)
    {
        if (rule.Btc5K != null || sid != 0 && db.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM versions WHERE sid=@sid AND definition->>'$.btc5K.ruleSet'='BTC5-K'", new { sid }, tx) > 0)
            throw new ArgumentException("BTC5-K v1 为系统固定版本，不能修改");
        if (rule.R2 != null || sid != 0 && db.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM versions WHERE sid=@sid AND definition->>'$.r2.ruleSet'='BTC5-R2'", new { sid }, tx) > 0)
            throw new ArgumentException("BTC5-R2 为固定版本，请在参数对比中试算，或复制为独立普通策略");
        return InsertRule(db, tx, sid, rule, notify);
    }

    /// <summary>系统模板安装和普通草稿共用写入过程，内置策略身份只能由安装程序指定。</summary>
    private static int InsertRule(MySqlConnection db, MySqlTransaction tx, int sid, Rule rule, bool notify)
    {
        rule.Check();
        if (sid == 0) sid = db.ExecuteScalar<int>("INSERT INTO strategies(notify) VALUES(@notify); SELECT LAST_INSERT_ID()", new { notify }, tx);
        else if (db.ExecuteScalar<int>("SELECT id FROM strategies WHERE id=@sid FOR UPDATE", new { sid }, tx) == 0)
            throw new ArgumentException("未找到策略");
        var rev = db.ExecuteScalar<int>("SELECT COALESCE(MAX(rev),0)+1 FROM versions WHERE sid=@sid", new { sid }, tx);
        var id = db.ExecuteScalar<int>("INSERT INTO versions(sid,rev,definition,created) VALUES(@sid,@rev,@json,@now); SELECT LAST_INSERT_ID()",
            new { sid, rev, json = Pack(rule), now = Engine.Now }, tx);
        db.Log("策略", $"保存 {rule.Name} v{rev}", tx);
        return id;
    }
    /// <summary>按最新版本优先返回列表，运行时可只读取已启用版本。</summary>
    public static VersionInfo[] Versions(this MySqlConnection db, bool active = false, MySqlTransaction? tx = null) =>
        db.Query("SELECT v.*,s.active_id,s.notify FROM versions v JOIN strategies s ON v.sid=s.id WHERE @active=0 OR s.active_id=v.id ORDER BY v.sid,v.rev DESC", new { active }, tx)
        .Select(x => new VersionInfo((int)x.id, (int)x.sid, (int)x.rev, Read<Rule>((string)x.definition), x.active_id != null && (int)x.active_id == (int)x.id,
            Convert.ToBoolean((object)x.notify), x.tested == null ? null : Read<Score>((string)x.tested))).ToArray();

    /// <summary>批量参数化写入，重复数据只补充缺失的成交额和持仓指标。</summary>
    public static void WriteBars(this MySqlConnection db, IEnumerable<Bar> bars)
    {
        foreach (var part in bars.Chunk(400))
        {
            var args = new DynamicParameters(new { sym = Engine.Symbol, ms = Engine.Step });
            var rows = new List<string>();
            for (int i = 0; i < part.Length; i++)
            {
                var b = part[i];
                decimal? quote = b.Volume >= 0 ? b.Volume : null;
                if (!b.IsClosed || b.T % Engine.Step != 0 || b.L <= 0 || b.L > Math.Min(b.O, b.C) || b.H < Math.Max(b.O, b.C) || b.Buy < 0 || quote < b.Buy || b.Trades < 0)
                    throw new ArgumentException($"K 线字段异常 {b.T}");
                object?[] fields = [b.Venue, b.T, b.O, b.H, b.L, b.C, quote, b.Buy, b.Trades, b.Oi, b.TopRatio, b.Received, b.MetricAt, b.Source];
                var names = fields.Select((value, index) => { var name = $"p{i}_{index}"; args.Add(name, value); return "@" + name; });
                rows.Add("(@sym,@ms," + string.Join(",", names) + ")");
            }
            db.Execute("INSERT INTO bars(symbol,period_ms,venue,t,o,h,l,c,volume,buy,trades,oi,top_ratio,received,metric_at,source) VALUES " +
                string.Join(",", rows) + " AS incoming ON DUPLICATE KEY UPDATE volume=COALESCE(bars.volume,incoming.volume),metric_at=IF(bars.oi IS NULL AND incoming.oi IS NOT NULL,incoming.metric_at,bars.metric_at),oi=COALESCE(bars.oi,incoming.oi),top_ratio=COALESCE(bars.top_ratio,incoming.top_ratio)", args);
        }
    }

    /// <summary>读取给定开盘时间区间，按时间排序。右边界不包含。</summary>
    public static Bar[] Bars(this MySqlConnection db, long start, long end, string venue = "F") =>
        db.Query<Bar>("SELECT venue,t,o,h,l,c,volume,buy,trades,oi,top_ratio AS TopRatio,received,metric_at AS MetricAt,source FROM bars WHERE symbol=@sym AND period_ms=@ms AND venue=@venue AND t>=@start AND t<@end ORDER BY t",
            new { sym = Engine.Symbol, ms = Engine.Step, venue, start, end }).ToArray();

    /// <summary>解析配套的 extended CSV，按表头读取，避免依赖列顺序或电脑区域设置。</summary>
    public static IEnumerable<Bar> Csv(string path)
    {
        using var file = File.OpenText(path);
        var columns = file.ReadLine()!.Split(',').Select((name, i) => (name, i)).ToDictionary(x => x.name, x => x.i);
        if (!columns.ContainsKey("open_timestamp_ms")) throw new ArgumentException("需要 BTC_30d_extended 格式");
        while (file.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cells = line.Split(',');
            // 科学计数法及普通十进制都按不变区域格式解析。
            decimal? Field(string name) => columns.TryGetValue(name, out var ix) && decimal.TryParse(cells[ix], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
            var t = long.Parse(cells[columns["open_timestamp_ms"]]);
            if (t + Engine.Step > Engine.Now) continue;
            foreach (var v in new[] { "futures", "spot" })
            {
                // 必填的 K 线字段如果缺失，返回对应时间供定位。
                decimal Required(string name) => Field(v + "_" + name) ?? throw new ArgumentException($"缺少 {name}，时间 {t}");
                yield return new()
                {
                    T = t,
                    Venue = v == "spot" ? "S" : "F",
                    O = Required("open"),
                    C = Required("close"),
                    H = Required("high"),
                    L = Required("low"),
                    Volume = Field(v + "_quote_volume") is decimal q && q >= 0 ? q : null,
                    Buy = Required("taker_buy_quote"),
                    Trades = (long)Required("trade_count"),
                    Oi = v == "spot" ? null : Field("sum_open_interest"),
                    TopRatio = v == "spot" ? null : Field("sum_toptrader_long_short_ratio"),
                    Received = Engine.Now,
                    MetricAt = Engine.Now,
                    Source = "csv"
                };
            }
        }
    }
}
