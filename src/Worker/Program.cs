using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using SignalLab;

// 命令行只负责显式初始化及历史导入，日常由独立后台进程驱动。
if (args.Contains("--init"))
{
    Store.Init();
    using var db = Store.Open();
    Console.WriteLine("MySQL " + db.ServerVersion);
    if (args.Length >= 2 && File.Exists(args[1]) && db.Get("baseline") == null)
    {
        var input = Store.Csv(args[1]).ToArray();
        db.WriteBars(input);
        long start = input.Min(b => b.T) + 24L * Engine.Step, end = input.Max(b => b.T) + Engine.Step;
        var req = new RunRequest(start, end, db.Versions().Where(v => v.Rev == 1 && v.Sid <= 6).Select(v => v.Id).ToArray(), []);
        var id = db.ExecuteScalar<int>("INSERT INTO runs(created,request_json,status) VALUES(@now,@req,'running'); SELECT LAST_INSERT_ID()", new { now = Engine.Now, req = Store.Pack(req) });
        Research.Run(id, default);
        db.Put("baseline", id.ToString());
        db.Log("导入", $"已导入 {input.Length} 条现货及合约记录");
    }
    // 复用本机已导入基线的时间边界。只为新增的三个版本排一次普通回测，不自动发布。
    if (int.TryParse(db.Get("baseline"), out var original) && db.Get("BTC5-R2.baseline") == null)
    {
        using var tx = db.BeginTransaction();
        var installed = db.ExecuteScalar<string>("SELECT v FROM settings WHERE k='BTC5-R2.v1' FOR UPDATE", transaction: tx);
        var json = db.ExecuteScalar<string>("SELECT request_json FROM runs WHERE id=@original AND status='done'", new { original }, tx);
        if (installed != null && json != null && db.Get("BTC5-R2.baseline", tx) == null)
        {
            var source = Store.Read<RunRequest>(json);
            var ids = Store.Read<int[]>(installed);
            var added = db.Versions(tx: tx).Where(v => v.Rule.R2?.RuleSet == "BTC5-R2" && ids.Contains(v.Id)).ToArray();
            if (added.Length == 3 && added.All(v => v.Tested == null))
            {
                var req = new RunRequest(source.Start, source.End, added.Select(v => v.Id).ToArray(), []);
                var run = db.ExecuteScalar<int>("INSERT INTO runs(created,request_json,status) VALUES(@now,@req,'queued'); SELECT LAST_INSERT_ID()",
                    new { now = Engine.Now, req = Store.Pack(req) }, tx);
                db.Put("BTC5-R2.baseline", run.ToString(), tx);
            }
        }
        tx.Commit();
    }
    foreach (var v in db.Versions()) Console.WriteLine($"{v.Rule.Name} {v.Tested?.Wins}/{v.Tested?.N}");
    return;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(o => o.ServiceName = "SignalLab.Worker");
builder.Services.AddSerilog((_, c) => c.WriteTo.File(Path.Combine(Store.Home, "logs", "worker-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: null));
// 后台采集与回测分别注册，不让参数搜索阻塞收盘。
builder.Services.AddHostedService<Market>();
builder.Services.AddHostedService<Coordinator>();
builder.Services.AddHostedService<Jobs>();
using var host = builder.Build();
await host.RunAsync();
