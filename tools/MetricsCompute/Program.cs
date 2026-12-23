// Spocita metriky z tabulky 7 (2.4.2) pro jeden pilotni/mereny beh, z:
// - k6 "--out json" casove rady (vsechny pozadavky, ne jen potvrzene zapisy) -> Downtime, podil neuspesnych, prvni selhani,
// - Promethea (verze-tagovana chybovost/provoz catalog-api, CPU/RAM podle procesu) -> doba nasazeni, doba obnovy, naroky na prostredky.
// Integrita dat se pocita samostatne v tools/IntegrityCheck (vyzaduje jine vstupy - primy pristup do DB).
//
// Pouziti:
//   MetricsCompute --run-metadata k6/run-metadata.json --k6-raw k6/raw-metrics.json
//     [--prometheus-url http://localhost:9090] [--original-version v1] [--threshold 0.01] [--node-cpu-cores <n>]
//
// Prvni verze - overena zatim jen na Recreate+S2 z pilotu, u Rolling/Blue-Green/Canary (postupny
// prechod provozu misto skokoveho) bude potreba zkontrolovat, jestli prahy pro "cela verze prevzala
// provoz" davaji smysl i tam.

using System.Globalization;
using System.Text.Json;

var options = ParseArgs(args);
if (options is null) return 1;

var metadata = JsonSerializer.Deserialize<RunMetadata>(
    await File.ReadAllTextAsync(options.RunMetadataPath),
    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
    ?? throw new InvalidOperationException("Nepodarilo se nacist run-metadata.json");

var referenceStart = DateTimeOffset.Parse(metadata.ReferenceStart, CultureInfo.InvariantCulture);
var deployStart = DateTimeOffset.Parse(metadata.DeployStart, CultureInfo.InvariantCulture);
var loadEnd = DateTimeOffset.Parse(metadata.LoadEnd, CultureInfo.InvariantCulture);

Console.WriteLine($"== Beh: strategie={metadata.Strategy}, nova verze={metadata.AppVersion}, puvodni verze={options.OriginalVersion} ==");
Console.WriteLine($"Referencni usek od: {referenceStart:O}");
Console.WriteLine($"Nasazeni spusteno:  {deployStart:O}");
Console.WriteLine($"Konec okna:         {loadEnd:O}");
Console.WriteLine();

// --- k6 casova rada (http_req_failed) ---
var k6Points = ReadK6RequestPoints(options.K6RawPath)
    .Where(p => p.Time >= referenceStart && p.Time <= loadEnd)
    .OrderBy(p => p.Time)
    .ToList();

if (k6Points.Count == 0)
{
    Console.Error.WriteLine("Varovani: v k6 raw-metrics.json nejsou zadne body s tagem 'op' v danem okne (jen setup()?).");
}

var totalRequests = k6Points.Count;
var failedRequests = k6Points.Count(p => p.Failed);
var failureRatio = totalRequests == 0 ? (double?)null : (double)failedRequests / totalRequests;

var secondsBySecond = k6Points
    .GroupBy(p => new DateTimeOffset(p.Time.UtcDateTime.Date, TimeSpan.Zero).AddSeconds(Math.Floor((p.Time - new DateTimeOffset(p.Time.UtcDateTime.Date, TimeSpan.Zero)).TotalSeconds)))
    .ToList();
var downtimeSeconds = secondsBySecond.Count(g => g.All(p => p.Failed));

Console.WriteLine("== Z k6 (pohled zateze) ==");
Console.WriteLine($"Pozadavku v okne: {totalRequests}, neuspesnych: {failedRequests}" +
    (failureRatio is null ? "" : $" ({failureRatio:P2})"));
Console.WriteLine($"Downtime (sekund bez jediného úspěšného požadavku): {downtimeSeconds} z {secondsBySecond.Count} sekund s daty");
Console.WriteLine();

// --- Prometheus ---
using var http = new HttpClient { BaseAddress = new Uri(options.PrometheusUrl) };

var trafficQueryStart = referenceStart;
var trafficStep = TimeSpan.FromSeconds(5);
var trafficByVersion = await QueryRangeAsync(http,
    "sum(rate(http_requests_total{app=\"catalog-api\"}[10s])) by (version)",
    trafficQueryStart, loadEnd, "5s");

var deployEnd = FindFullTakeoverTime(trafficByVersion, metadata.AppVersion, afterOrAt: deployStart,
    gridStart: trafficQueryStart, gridEnd: loadEnd, gridStep: trafficStep);
Console.WriteLine("== Doba nasazeni ==");
if (deployEnd is null)
{
    Console.WriteLine("Nepodarilo se z Promethea urcit okamzik, kdy cely provoz prevzala nova verze (zkontroluj rozsah okna / nazvy verzi).");
}
else
{
    Console.WriteLine($"Vsechen provoz na nove verzi od: {deployEnd:O}");
    Console.WriteLine($"Doba nasazeni: {(deployEnd.Value - deployStart).TotalSeconds:F1} s");
}
Console.WriteLine();

Console.WriteLine("== Naroky na prostredky (soucet pres catalog-api + orders-api pody) ==");
var cpuSeries = await QueryRangeAsync(http,
    "sum(rate(process_cpu_seconds_total{app=~\"catalog-api|orders-api\"}[1m]))",
    referenceStart, loadEnd, "5s");
var ramSeries = await QueryRangeAsync(http,
    "sum(system_runtime_dotnet_process_memory_working_set{app=~\"catalog-api|orders-api\"})",
    referenceStart, loadEnd, "5s");

ReportResourceMetric(cpuSeries, referenceStart, deployStart, loadEnd, "CPU", "jader",
    v => options.NodeCpuCores is null ? $"{v:F3}" : $"{v:F3} ({v / options.NodeCpuCores.Value:P1} kapacity uzlu)");
ReportResourceMetric(ramSeries, referenceStart, deployStart, loadEnd, "RAM", "MB",
    v => $"{v / 1024 / 1024:F1}");
Console.WriteLine();

// --- Doba obnovy / uspesnost obnovy ---
// Pozor: dolni mez hledani prvniho selhani NENI "deployEnd" (plne prevzeti provozu), ale uz prvni
// okamzik, kdy nova verze zacala obsluhovat JAKYKOLI provoz (CLAUDE.md: "od okamziku, kdy nova verze
// zacne obsluhovat provoz"). U Recreate muze byt rozdil v radu jednotek sekund - nova verze zacne
// dostavat provoz drive, nez stara verze definitivne zmizi z Promethea (rekonstrukce vzorku ma
// zpozdeni o 1 vzorek), a prave prvni selhani po jejim nabehnuti muze spadnout do tohohle useku.
Console.WriteLine("== Doba obnovy ==");
var newVersionFirstTraffic = FindFirstTrafficTime(trafficByVersion, metadata.AppVersion, afterOrAt: deployStart,
    gridStart: trafficQueryStart, gridEnd: loadEnd, gridStep: trafficStep);
var firstFaultTime = newVersionFirstTraffic is null
    ? (DateTimeOffset?)null
    : k6Points.Where(p => p.Failed && p.Time >= newVersionFirstTraffic.Value).Select(p => p.Time).Cast<DateTimeOffset?>().FirstOrDefault();

DateTimeOffset? originalRestored = null;
var recovered = false;

if (firstFaultTime is null)
{
    Console.WriteLine("Nebylo zjisteno zadne selhani po prevzeti provozu novou verzi (nebo chybi doba nasazeni) - neni z ceho pocitat.");
}
else
{
    originalRestored = FindFullTakeoverTime(trafficByVersion, options.OriginalVersion, afterOrAt: firstFaultTime.Value,
        gridStart: trafficQueryStart, gridEnd: loadEnd, gridStep: trafficStep);
    recovered = originalRestored is not null && IsFailureRateSustainedBelowThreshold(k6Points, originalRestored.Value, loadEnd, options.Threshold);

    Console.WriteLine($"Prvni selhani po nasazeni nove verze: {firstFaultTime:O}");
    if (!recovered)
    {
        Console.WriteLine("Uspesnost obnovy: NE (do konce okna se chybovost zatez trvale nevratila pod prah, nebo se provoz nevratil na puvodni verzi).");
    }
    else
    {
        Console.WriteLine($"Puvodni verze prevzala provoz zpet od: {originalRestored:O}");
        Console.WriteLine($"Doba obnovy: {(originalRestored!.Value - firstFaultTime.Value).TotalSeconds:F1} s");
        Console.WriteLine("Uspesnost obnovy: ANO");
    }
}

Console.WriteLine();
Console.WriteLine("Integrita dat se nepocita tady - spust zvlast: dotnet run --project tools/IntegrityCheck -- k6/confirmed-writes.ndjson");

if (options.ExportDir is not null)
{
    ExportTimeline(options.ExportDir, referenceStart, loadEnd, trafficStep, trafficByVersion, cpuSeries, ramSeries, k6Points,
        options.OriginalVersion, metadata.AppVersion);
    ExportSummary(options.ExportDir, metadata, options, referenceStart, deployStart, loadEnd, deployEnd,
        newVersionFirstTraffic, firstFaultTime, originalRestored, recovered, totalRequests, failedRequests, failureRatio, downtimeSeconds);
    Console.WriteLine();
    Console.WriteLine($"Casova rada a shrnuti pro graf zapsany do: {options.ExportDir}");
}

return 0;

static Options? ParseArgs(string[] args)
{
    string? runMetadata = null, k6Raw = null;
    string prometheusUrl = "http://localhost:9090";
    string originalVersion = "v1";
    double threshold = 0.01;
    double? nodeCpuCores = null;
    string? exportDir = null;

    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--run-metadata": runMetadata = args[++i]; break;
            case "--k6-raw": k6Raw = args[++i]; break;
            case "--prometheus-url": prometheusUrl = args[++i]; break;
            case "--original-version": originalVersion = args[++i]; break;
            case "--threshold": threshold = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
            case "--node-cpu-cores": nodeCpuCores = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
            case "--export-dir": exportDir = args[++i]; break;
            default:
                Console.Error.WriteLine($"Neznamy argument: {args[i]}");
                return null;
        }
    }

    if (runMetadata is null || k6Raw is null)
    {
        Console.Error.WriteLine("Pouziti: MetricsCompute --run-metadata <cesta> --k6-raw <cesta> [--prometheus-url url] [--original-version v1] [--threshold 0.01] [--node-cpu-cores <n>] [--export-dir <slozka>]");
        return null;
    }

    return new Options(runMetadata, k6Raw, prometheusUrl, originalVersion, threshold, nodeCpuCores, exportDir);
}

static IEnumerable<K6RequestPoint> ReadK6RequestPoints(string path)
{
    foreach (var line in File.ReadLines(path))
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{') continue;

        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (!root.TryGetProperty("metric", out var metricProp) || metricProp.GetString() != "http_req_failed") continue;
        if (!root.TryGetProperty("data", out var data)) continue;
        if (!data.TryGetProperty("tags", out var tags) || !tags.TryGetProperty("op", out _)) continue; // vynechat setup()

        var time = DateTimeOffset.Parse(data.GetProperty("time").GetString()!, CultureInfo.InvariantCulture);
        var failed = data.GetProperty("value").GetDouble() >= 0.5;
        yield return new K6RequestPoint(time, failed);
    }
}

static async Task<List<PromSeries>> QueryRangeAsync(HttpClient http, string query, DateTimeOffset start, DateTimeOffset end, string step)
{
    var url = $"/api/v1/query_range?query={Uri.EscapeDataString(query)}" +
        $"&start={start.ToUnixTimeSeconds()}&end={end.ToUnixTimeSeconds()}&step={step}";
    using var response = await http.GetAsync(url);
    response.EnsureSuccessStatusCode();
    using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());

    var result = new List<PromSeries>();
    foreach (var series in doc.RootElement.GetProperty("data").GetProperty("result").EnumerateArray())
    {
        var labels = series.GetProperty("metric").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
        var values = series.GetProperty("values").EnumerateArray()
            .Select(v => (
                Time: DateTimeOffset.FromUnixTimeMilliseconds((long)(v[0].GetDouble() * 1000)),
                Value: double.Parse(v[1].GetString()!, CultureInfo.InvariantCulture)))
            .ToList();
        result.Add(new PromSeries(labels, values));
    }
    return result;
}

// Najde PRVNI okamzik od "afterOrAt", kdy "risingVersion" trvale (aspon 2 po sobe jdouci
// vzorky, stejne jako pravidlo detekce) obsluhuje provoz SAMA - tedy risingVersion ma
// provoz > 0 a VSECHNY ostatni verze maji provoz ~0. Nestaci kontrolovat jen "stara verze
// zmizela": pri Recreate navratu se stara verze take smaze a nova zalozi, takze chvili
// nemusi bezet ZADNA verze (podobny vypadek jako u puvodniho nasazeni) - kdyby se kontrolovalo
// jen "nova verze zmizela", chytlo by se to uz v tomhle mezivypadku, driv nez stara verze
// skutecne zacala znovu obsluhovat provoz.
//
// Musi to byt PRVNI takovy okamzik, ne posledni v cele rade: po navratu muze byt puvodni
// verze se stejnym vysokym provozem po zbytek okna, a to by se nemelo plest s timhle prechodem.
//
// Kdyz pody nejake verze zmizi, Prometheus pro ne proste prestane vracet vzorky (mezera v
// rade, ne hodnota 0) - proto se tu vsechny ocekavane casy rekonstruuji z mrizky start/end/step
// POUZITE PRI DOTAZU (ne ze sjednoceni existujicich vzorku, to by mezeru, kdy nema vzorek
// zadna verze, proste preskocilo).
static DateTimeOffset? FindFullTakeoverTime(List<PromSeries> trafficByVersion, string risingVersion, DateTimeOffset afterOrAt,
    DateTimeOffset gridStart, DateTimeOffset gridEnd, TimeSpan gridStep)
{
    var valuesByVersion = trafficByVersion.ToDictionary(
        s => s.Labels.GetValueOrDefault("version", ""),
        s => s.Values.ToDictionary(v => v.Time, v => v.Value));

    if (!valuesByVersion.ContainsKey(risingVersion)) return null;

    var timestamps = new List<DateTimeOffset>();
    for (var t = gridStart; t <= gridEnd; t += gridStep)
    {
        if (t >= afterOrAt) timestamps.Add(t);
    }

    const double epsilon = 0.05;
    const int sustainedSamples = 2;

    bool OnlyRisingVersionServes(DateTimeOffset t) => valuesByVersion.All(kv =>
        kv.Key == risingVersion ? kv.Value.GetValueOrDefault(t, 0) > epsilon : kv.Value.GetValueOrDefault(t, 0) <= epsilon);

    for (var i = 0; i + sustainedSamples <= timestamps.Count; i++)
    {
        if (timestamps.Skip(i).Take(sustainedSamples).All(OnlyRisingVersionServes))
        {
            return timestamps[i];
        }
    }

    return null;
}

// Najde PRVNI okamzik od "afterOrAt", kdy ma "version" JAKYKOLI nenulovy provoz - na rozdil od
// FindFullTakeoverTime nevyzaduje, aby ostatni verze uz byly pryc. Pouziva se pro dolni mez "prvniho
// selhani kvuli nove verzi" (CLAUDE.md: "od okamziku, kdy nova verze zacne obsluhovat provoz").
static DateTimeOffset? FindFirstTrafficTime(List<PromSeries> trafficByVersion, string version, DateTimeOffset afterOrAt,
    DateTimeOffset gridStart, DateTimeOffset gridEnd, TimeSpan gridStep)
{
    var valueAt = (trafficByVersion.FirstOrDefault(s => s.Labels.GetValueOrDefault("version") == version)?.Values
        ?? new List<(DateTimeOffset Time, double Value)>()).ToDictionary(v => v.Time, v => v.Value);

    const double epsilon = 0.05;

    for (var t = gridStart; t <= gridEnd; t += gridStep)
    {
        if (t < afterOrAt) continue;
        if (valueAt.GetValueOrDefault(t, 0) > epsilon) return t;
    }

    return null;
}

static bool IsFailureRateSustainedBelowThreshold(List<K6RequestPoint> points, DateTimeOffset from, DateTimeOffset to, double threshold)
{
    var window = points.Where(p => p.Time >= from && p.Time <= to).ToList();
    if (window.Count == 0) return false;
    var failed = window.Count(p => p.Failed);
    return (double)failed / window.Count <= threshold;
}

static void ReportResourceMetric(List<PromSeries> series, DateTimeOffset referenceStart, DateTimeOffset deployStart, DateTimeOffset loadEnd,
    string name, string unit, Func<double, string> format)
{
    var allPoints = series.SelectMany(s => s.Values).OrderBy(v => v.Time).ToList();
    var referenceValues = allPoints.Where(v => v.Time >= referenceStart && v.Time < deployStart).Select(v => v.Value).ToList();
    var deploymentValues = allPoints.Where(v => v.Time >= deployStart && v.Time <= loadEnd).Select(v => v.Value).ToList();

    if (referenceValues.Count == 0 || deploymentValues.Count == 0)
    {
        Console.WriteLine($"{name}: nedostatek dat z Promethea v referencnim/nasazovacim useku.");
        return;
    }

    var referenceAvg = referenceValues.Average();
    var deploymentMax = deploymentValues.Max();

    Console.WriteLine($"{name}: referencni prumer = {format(referenceAvg)} {unit}, max behem nasazeni = {format(deploymentMax)} {unit}, " +
        $"rozdil (max - referencni prumer) = {format(deploymentMax - referenceAvg)} {unit}");
}

// Zapise podkladovou casovou radu (provoz podle verze, CPU, RAM, chybovost k6 po 10s) do CSV -
// pro ilustracni graf jednoho behu (viz scripts/plot-run-timeline.py), ne pro souhrnne cislo.
static void ExportTimeline(string dir, DateTimeOffset gridStart, DateTimeOffset gridEnd, TimeSpan step,
    List<PromSeries> trafficByVersion, List<PromSeries> cpuSeries, List<PromSeries> ramSeries,
    List<K6RequestPoint> k6Points, string originalVersion, string newVersion)
{
    Directory.CreateDirectory(dir);

    var originalAt = (trafficByVersion.FirstOrDefault(s => s.Labels.GetValueOrDefault("version") == originalVersion)?.Values
        ?? new List<(DateTimeOffset Time, double Value)>()).ToDictionary(v => v.Time, v => v.Value);
    var newAt = (trafficByVersion.FirstOrDefault(s => s.Labels.GetValueOrDefault("version") == newVersion)?.Values
        ?? new List<(DateTimeOffset Time, double Value)>()).ToDictionary(v => v.Time, v => v.Value);
    var cpuAt = cpuSeries.SelectMany(s => s.Values).ToDictionary(v => v.Time, v => v.Value);
    var ramAt = ramSeries.SelectMany(s => s.Values).ToDictionary(v => v.Time, v => v.Value);

    var k6Buckets = k6Points
        .GroupBy(p => gridStart + TimeSpan.FromSeconds(step.TotalSeconds * Math.Floor((p.Time - gridStart).TotalSeconds / step.TotalSeconds)))
        .ToDictionary(g => g.Key, g => (Total: g.Count(), Failed: g.Count(p => p.Failed)));

    using var writer = new StreamWriter(Path.Combine(dir, "timeline.csv"));
    writer.WriteLine($"time,{originalVersion}_req_per_s,{newVersion}_req_per_s,cpu_cores,ram_mb,k6_requests,k6_failed,k6_failure_ratio");
    for (var t = gridStart; t <= gridEnd; t += step)
    {
        var originalRate = originalAt.GetValueOrDefault(t);
        var newRate = newAt.GetValueOrDefault(t);
        var cpu = cpuAt.GetValueOrDefault(t);
        var ramMb = ramAt.GetValueOrDefault(t) / 1024 / 1024;
        var (total, failed) = k6Buckets.GetValueOrDefault(t);
        var ratio = total == 0 ? "" : ((double)failed / total).ToString("F4", CultureInfo.InvariantCulture);

        writer.WriteLine(string.Join(',',
            t.ToString("O", CultureInfo.InvariantCulture),
            originalRate.ToString("F4", CultureInfo.InvariantCulture),
            newRate.ToString("F4", CultureInfo.InvariantCulture),
            cpu.ToString("F4", CultureInfo.InvariantCulture),
            ramMb.ToString("F2", CultureInfo.InvariantCulture),
            total, failed, ratio));
    }
}

// Zapise spoctene okamziky (zacatek nasazeni, konec nasazeni, prvni selhani, navrat) a souhrnna
// cisla jako JSON - plot-run-timeline.py z toho kresli svisle znacky a popisky do grafu.
static void ExportSummary(string dir, RunMetadata metadata, Options options,
    DateTimeOffset referenceStart, DateTimeOffset deployStart, DateTimeOffset loadEnd, DateTimeOffset? deployEnd,
    DateTimeOffset? newVersionFirstTraffic, DateTimeOffset? firstFaultTime, DateTimeOffset? originalRestored, bool recovered,
    int totalRequests, int failedRequests, double? failureRatio, int downtimeSeconds)
{
    Directory.CreateDirectory(dir);
    var summary = new
    {
        strategy = metadata.Strategy,
        newVersion = metadata.AppVersion,
        originalVersion = options.OriginalVersion,
        referenceStart,
        deployStart,
        loadEnd,
        newVersionFirstTraffic,
        deployEnd,
        firstFaultTime,
        originalRestored,
        recovered,
        totalRequests,
        failedRequests,
        failureRatio,
        downtimeSeconds,
        threshold = options.Threshold
    };
    File.WriteAllText(Path.Combine(dir, "summary.json"),
        JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
}

record Options(string RunMetadataPath, string K6RawPath, string PrometheusUrl, string OriginalVersion, double Threshold, double? NodeCpuCores, string? ExportDir);
record RunMetadata(string Strategy, string Image, string AppVersion, string ReferenceStart, string DeployStart, string LoadEnd);
record K6RequestPoint(DateTimeOffset Time, bool Failed);
record PromSeries(Dictionary<string, string> Labels, List<(DateTimeOffset Time, double Value)> Values);
