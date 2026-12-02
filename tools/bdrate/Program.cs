using SicBdRate;

if (args.Length != 2)
{
    Console.Error.WriteLine("用法: sic-bdrate <基线.csv> <候选.csv>");
    Console.Error.WriteLine("CSV 格式: 每行 quality,bytes,psnr（注释行以 # 开头）");
    return 2;
}

static List<RdPoint> Load(string path)
{
    var points = new List<RdPoint>();
    foreach (string line in File.ReadLines(path))
    {
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
        string[] parts = line.Split(',');
        if (parts.Length < 3) continue;
        if (double.TryParse(parts[1], out double bytes) && double.TryParse(parts[2], out double psnr))
            points.Add(new RdPoint(bytes, psnr));
    }
    return points;
}

try
{
    var baseline = Load(args[0]);
    var candidate = Load(args[1]);
    double rate = BdRateCalculator.Compute(baseline, candidate);
    Console.WriteLine($"BD-rate(候选 vs 基线) = {rate:+0.00;-0.00;0.00}%");
    Console.WriteLine(rate < 0 ? "候选在相同 PSNR 下更省码率" : "候选在相同 PSNR 下更费码率");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"计算失败: {ex.Message}");
    return 1;
}
