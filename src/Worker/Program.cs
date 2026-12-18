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
