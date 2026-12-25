using System.Globalization;

namespace SignalLab;

/// <summary>离线验收入口。仅解析 bars.csv，不打开数据库、不读取预期结果。</summary>
public static class KReplay
{
    public static Bar[] Read(TextReader reader)
    {
        if (reader.ReadLine() != "openMs,open,high,low,close,quoteVolume,isClosed")
            throw new InvalidDataException("需要验收包 bars.csv 表头");
        var bars = new List<Bar>();
        while (reader.ReadLine() is string line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = line.Split(',');
            if (fields.Length != 7) throw new InvalidDataException($"第 {bars.Count + 2} 行字段不完整");
            decimal Price(int i) => decimal.Parse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            var bar = new Bar
            {
                T = long.Parse(fields[0], CultureInfo.InvariantCulture),
                O = Price(1), H = Price(2), L = Price(3), C = Price(4),
                Volume = decimal.TryParse(fields[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var q) && q >= 0 ? q : null,
                IsClosed = fields[6] == "1" || string.Equals(fields[6], "true", StringComparison.OrdinalIgnoreCase),
                Source = "csv"
            };
            if (!KRules.Valid(bar) || bars.Count > 0 && bar.T != bars[^1].T + Engine.Step)
                throw new InvalidDataException($"第 {bars.Count + 2} 行未收盘、价格异常或时间不连续");
            bars.Add(bar);
        }
        if (bars.Count <= 24) throw new InvalidDataException("验收需要 24 根预热行情和至少一个目标期");
        return bars.ToArray();
    }

    public static void Export(IEnumerable<Sample> samples, TextWriter output)
    {
        var rules = KRules.Templates();
        output.WriteLine("targetStartMs,FIRST_K,K,RUN3_Q,RUN4,BACK,R15,R_B,E_B,K_BOTH,regime");
        foreach (var sample in samples)
        {
            var frame = sample.Frame;
            var v = frame.Values;
            var regime = frame.Regime switch { "上涨" => "UP", "下跌" => "DOWN", _ => "RANGE" };
            var directions = string.Join(",", rules.Select(r => r.Predict(frame)?.ToString(CultureInfo.InvariantCulture)));
            output.WriteLine(FormattableString.Invariant($"{frame.Target},{directions},{v["R_B"]},{v["E_B"]},{v["K_BOTH"]},{regime}"));
        }
    }
}
