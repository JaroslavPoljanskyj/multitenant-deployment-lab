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

var (totalRequests, failedRequests, failureRatio, downtimeSeconds, secondsWithData) = ComputeAvailability(k6Points);

Console.WriteLine("== Z k6 (pohled zateze) ==");
Console.WriteLine($"Pozadavku v okne: {totalRequests}, neuspesnych: {failedRequests}" +
    (failureRatio is null ? "" : $" ({failureRatio:P2})"));
Console.WriteLine($"Downtime (sekund bez jediného úspěšného požadavku): {downtimeSeconds} z {secondsWithData} sekund s daty");

// --- rozpad dostupnosti po tenantech (viz osnova.md: "pozadavky za 3 tenanty... vyhodnoceni i po
// tenantech") - jen metriky cistě z pohledu k6 (klienta); CPU/RAM a doba obnovy se tenantum
// nedaji smysluplne priradit (sdilena infrastruktura / stav sluzby, ne tenanta).
var perTenant = k6Points
    .GroupBy(p => p.TenantId ?? "")
    .Where(g => g.Key != "")
    .Select(g => (TenantId: g.Key, Availability: ComputeAvailability(g.ToList())))
    .OrderBy(t => t.TenantId)
    .ToList();

Console.WriteLine();
Console.WriteLine("== Z k6 po tenantech ==");
foreach (var (tenantId, (tTotal, tFailed, tRatio, tDowntime, tSecondsWithData)) in perTenant)
{
    Console.WriteLine($"Tenant {tenantId}: pozadavku {tTotal}, neuspesnych {tFailed}" +
        (tRatio is null ? "" : $" ({tRatio:P2})") + $", downtime {tDowntime} z {tSecondsWithData} s");
}
Console.WriteLine();

// --- Prometheus (nebo, s --traffic-timeline, uz drive exportovany timeline.csv stejneho behu -
// pro zpetny prepocet historickych behu, u kterych uz VM/Prometheus nejsou dostupne; sloupce
// maji presne stejny format, jaky zapisuje ExportTimeline nize). ---
using var http = options.TrafficTimelinePath is null ? new HttpClient { BaseAddress = new Uri(options.PrometheusUrl) } : null;

var trafficQueryStart = referenceStart;
var trafficStep = TimeSpan.FromSeconds(5);
(List<PromSeries> TrafficByVersion, List<PromSeries> Cpu, List<PromSeries> Ram)? timelineFromCsv = options.TrafficTimelinePath is null
    ? null : ReadTimelineCsv(options.TrafficTimelinePath, options.OriginalVersion, metadata.AppVersion);
var trafficByVersion = timelineFromCsv?.TrafficByVersion ?? await QueryRangeAsync(http!,
    "sum(rate(http_requests_total{app=\"catalog-api\"}[10s])) by (version)",
    trafficQueryStart, loadEnd, "5s");

// U Canary muze stara verze vypadnout ze zdravi (NotReady) drive, nez rollout doopravdy
// doběhne na 100 % - provoz na ni v Prometheu pak klesne na 0 driv, nez je nasazeni skutecne
// hotove, a odhad z provozu by hlasil falesne kratkou dobu nasazeni. --deployment-complete-at
// (čas zjisteny primo z Arga, ne odvozeny z provozu) ma vzdy prednost, kdyz je zadany.
DateTimeOffset? deployEnd = options.DeploymentCompleteAt
    ?? (string.IsNullOrEmpty(metadata.DeploymentCompleteAt) ? null : DateTimeOffset.Parse(metadata.DeploymentCompleteAt, CultureInfo.InvariantCulture));
var deployEndFromTraffic = FindFullTakeoverTime(trafficByVersion, metadata.AppVersion, afterOrAt: deployStart,
    gridStart: trafficQueryStart, gridEnd: loadEnd, gridStep: trafficStep);
deployEnd ??= deployEndFromTraffic;

Console.WriteLine("== Doba nasazeni ==");
if (deployEnd is null)
{
    Console.WriteLine("Nepodarilo se urcit okamzik, kdy cely provoz prevzala nova verze (zkontroluj rozsah okna / nazvy verzi, pripadne pouzij --deployment-complete-at).");
}
else
{
    var zdroj = options.DeploymentCompleteAt is not null ? "zadano --deployment-complete-at"
        : !string.IsNullOrEmpty(metadata.DeploymentCompleteAt) ? "z run-metadata.json (kubectl argo rollouts status)"
        : "odhad z provozu v Prometheu";
    Console.WriteLine($"Vsechen provoz na nove verzi od: {deployEnd:O} ({zdroj})");
    Console.WriteLine($"Doba nasazeni: {(deployEnd.Value - deployStart).TotalSeconds:F1} s");
}
Console.WriteLine();

Console.WriteLine("== Naroky na prostredky (soucet pres catalog-api + orders-api pody) ==");
// [15s], ne [1m] - minutove okno rozmazavalo kratke spicky CPU pres celou minutu a spicku
// podhodnocovalo (nalez auditu 28. 12.); 15s odpovida scrape intervalu Promethea (5s, tedy 3
// vzorky) - staci na stabilni odhad CPU spicky, nezavisle na oknu pravidla detekce (30s -
// jina velicina, jiny duvod volby, schvalne se nemeni spolu).
var cpuSeries = timelineFromCsv?.Cpu ?? await QueryRangeAsync(http!,
    "sum(rate(process_cpu_seconds_total{app=~\"catalog-api|orders-api\"}[15s]))",
    referenceStart, loadEnd, "5s");
var ramSeries = timelineFromCsv?.Ram ?? await QueryRangeAsync(http!,
    "sum(system_runtime_dotnet_process_memory_working_set{app=~\"catalog-api|orders-api\"})",
    referenceStart, loadEnd, "5s");

var cpuMetric = ReportResourceMetric(cpuSeries, referenceStart, deployStart, loadEnd, "CPU", "jader",
    v => options.NodeCpuCores is null ? $"{v:F3}" : $"{v:F3} ({v / options.NodeCpuCores.Value:P1} kapacity uzlu)");
var ramMetric = ReportResourceMetric(ramSeries, referenceStart, deployStart, loadEnd, "RAM", "MB",
    v => $"{v / 1024 / 1024:F1}");
Console.WriteLine();

// --- Doba obnovy / uspesnost obnovy ---
// Puvodne se prvni selhani hledalo az od "newVersionFirstTraffic" (prvni provoz nove verze
// v Prometheu) - ten je ale zpozdeny o 5-20 s (scrape + rate() okno). U Canary se kvuli tomu
// obe selhani zpusobena vlozenou chybou nekdy stihla odehrat JESTE PRED touhle hranici - nastroj
// pak nenasel zadne selhani a beh vysel jako "neobnoveno", presto se Canary realne vratil (nalez
// kontroly dat kampane v2, 29. 12. - 3 z 10 behu Canary v S2+S4; u ostatnich strategii stejna
// pricina jen podhodnocovala dobu obnovy o 4-22 s, misto aby cely beh oznacila spatne).
//
// Misto toho se selhani zpusobene vlozenou chybou pozna primo ze signatury v datech k6: vzdy jde
// o pozadavek s op=="order" a status=="502" (overeno na vsech 72 bezich kampane v2 - v S1 bez
// vlozene chyby tahle kombinace nikdy nenastane; ojedinely sum ma vzdy status 0, a "list" pri
// vypadku Recreate hlasi 503, ne 502, takze se neplete s "order"). Samotny vypadek Recreate ale
// generuje 502/503 na VSECH operacich (katalog je cely dole) - kdyby se tam hledalo jen podle
// op=="order", prvni selhani by spadlo uz do vypadku samotneho, ne do chyby nove verze. Proto se
// u Recreate hledani posouva az za konec vypadku (FindRecreateFaultDetectionFloor).
Console.WriteLine("== Doba obnovy ==");
var newVersionFirstTraffic = FindFirstTrafficTime(trafficByVersion, metadata.AppVersion, afterOrAt: deployStart,
    gridStart: trafficQueryStart, gridEnd: loadEnd, gridStep: trafficStep);
var faultDetectionFloor = metadata.Strategy.Equals("recreate", StringComparison.OrdinalIgnoreCase)
    ? FindRecreateFaultDetectionFloor(k6Points, deployStart)
    : deployStart;
// Kdyz zadna objednavka s kodem 502 neni (muze se stat pri malem objemu provozu na nove verzi,
// napr. u Canary v prvnich krocich - S2 Canary, beh 3 mel jedinou neuspesnou objednavku a ta
// skoncila klientskym timeoutem, ne 502), vezme se misto toho prvni neuspesna objednavka jakehokoli
// druhu selhani - lepsi priblizny odhad nez zadny.
var firstFaultTime = faultDetectionFloor is null
    ? (DateTimeOffset?)null
    : k6Points.Where(p => p.Op == "order" && p.StatusCode == "502" && p.Time >= faultDetectionFloor.Value)
        .Select(p => p.Time).Cast<DateTimeOffset?>().FirstOrDefault()
      ?? k6Points.Where(p => p.Op == "order" && p.Failed && p.Time >= faultDetectionFloor.Value)
        .Select(p => p.Time).Cast<DateTimeOffset?>().FirstOrDefault();

DateTimeOffset? originalRestored = null;
DateTimeOffset? recoveryConfirmedAt = null;
var recovered = false;

if (firstFaultTime is null)
{
    Console.WriteLine("Nebylo zjisteno zadne selhani po prevzeti provozu novou verzi (nebo chybi doba nasazeni) - neni z ceho pocitat.");
}
else
{
    // originalRestored je jen NEJDRIVEJSI mozny kandidat (prvni okamzik, kdy VESKERY provoz
    // uz obsluhuje puvodni verze) - podminka "a" z osnova.md. Samotne obnoveni ale vyzaduje
    // i podminku "b" (chybovost za poslednich 30 s <= prah, stejne okno jako pravidlo
    // detekce) - ta muze byt splnena az pozdeji,
    // pokud tesne po prevzeti jeste dobihaji chyby z predchoziho stavu.
    //
    // Hledat od "firstFaultTime" samotneho nestaci - to je cas z k6 (presny na ms), zatimco
    // trafficByVersion je z Promethea na 5s mrizce se zpozdenim; kdyby firstFaultTime vysel
    // DRIV, nez Prometheus vubec ukaze provoz nove verze, FindFullTakeoverTime by tenhle usek
    // (kdy "cely provoz" je puvodni verze proste proto, ze nova verze jeste v Prometheu vubec
    // neni videt) chybne vyhodnotil jako jiz hotovy navrat (S2 Canary, behy 2 a 5). Proto se
    // hleda az od pozdejsiho z dvojice firstFaultTime / newVersionFirstTraffic.
    var originalRestoredSearchFloor = newVersionFirstTraffic is not null && newVersionFirstTraffic.Value > firstFaultTime.Value
        ? newVersionFirstTraffic.Value : firstFaultTime.Value;
    originalRestored = FindFullTakeoverTime(trafficByVersion, options.OriginalVersion, afterOrAt: originalRestoredSearchFloor,
        gridStart: trafficQueryStart, gridEnd: loadEnd, gridStep: trafficStep);
    // osnova.md/tabulka 7: "obnoven A VYDRZEL do konce mericiho okna" - nehleda tedy jen PRVNI
    // okamzik pod prahem (to by potvrdilo jen docasny pokles, ne trvale obnoveni - nalez auditu
    // 28. 12.), ale prvni okamzik, od ktereho uz chybovost az do konce okna neprekroci prah ani
    // jednou. Kdyby doslo k docasnemu obnoveni, pak k relapsu a az pak k trvalemu obnoveni, tahle
    // funkce preskoci ten nestabilni prvni pokus a najde az ten skutecne trvaly (nalez 3. auditu
    // 28. 12. - puvodni verze teto opravy by naopak cely beh oznacila jako neobnoveny).
    recoveryConfirmedAt = originalRestored is null
        ? null
        : FindFirstSustainedRecovery(k6Points, from: originalRestored.Value, to: loadEnd,
            window: TimeSpan.FromSeconds(30), threshold: options.Threshold);
    recovered = recoveryConfirmedAt is not null;

    Console.WriteLine($"Prvni selhani po nasazeni nove verze: {firstFaultTime:O}");
    if (!recovered)
    {
        Console.WriteLine("Uspesnost obnovy: NE (do konce okna se chybovost zatez trvale nevratila pod prah za poslednich 30 s, nebo se provoz nevratil na puvodni verzi).");
    }
    else
    {
        Console.WriteLine($"Puvodni verze prevzala provoz zpet od: {originalRestored:O}");
        Console.WriteLine($"Obnoveni potvrzeno (chybovost za poslednich 30 s <= {options.Threshold:P0}) od: {recoveryConfirmedAt:O}");
        Console.WriteLine($"Doba obnovy: {(recoveryConfirmedAt!.Value - firstFaultTime.Value).TotalSeconds:F1} s");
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
        newVersionFirstTraffic, firstFaultTime, originalRestored, recoveryConfirmedAt, recovered, totalRequests, failedRequests, failureRatio, downtimeSeconds);
    Console.WriteLine();
    Console.WriteLine($"Casova rada a shrnuti pro graf zapsany do: {options.ExportDir}");
}

if (options.SummaryCsv is not null)
{
    var deploymentDurationSeconds = deployEnd is null ? (double?)null : (deployEnd.Value - deployStart).TotalSeconds;
    var recoveryDurationSeconds = !recovered || firstFaultTime is null
        ? (double?)null
        : (recoveryConfirmedAt!.Value - firstFaultTime.Value).TotalSeconds;
    AppendRunSummary(options.SummaryCsv, metadata, deployStart, downtimeSeconds, totalRequests, failedRequests, failureRatio,
        deploymentDurationSeconds, cpuMetric, ramMetric, options.NodeCpuCores, recovered, recoveryDurationSeconds);

    var tenantSummaryPath = Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(options.SummaryCsv))!,
        Path.GetFileNameWithoutExtension(options.SummaryCsv) + "-tenant" + Path.GetExtension(options.SummaryCsv));
    foreach (var (tenantId, availability) in perTenant)
    {
        AppendTenantRunSummary(tenantSummaryPath, metadata, deployStart, tenantId, availability);
    }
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
    string? summaryCsv = null;
    DateTimeOffset? deploymentCompleteAt = null;
    string? trafficTimeline = null;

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
            case "--summary-csv": summaryCsv = args[++i]; break;
            case "--deployment-complete-at": deploymentCompleteAt = DateTimeOffset.Parse(args[++i], CultureInfo.InvariantCulture); break;
            case "--traffic-timeline": trafficTimeline = args[++i]; break;
            default:
                Console.Error.WriteLine($"Neznamy argument: {args[i]}");
                return null;
        }
    }

    if (runMetadata is null || k6Raw is null)
    {
        Console.Error.WriteLine("Pouziti: MetricsCompute --run-metadata <cesta> --k6-raw <cesta> [--prometheus-url url] [--original-version v1] [--threshold 0.01] [--node-cpu-cores <n>] [--export-dir <slozka>] [--summary-csv <cesta>] [--deployment-complete-at <cas>] [--traffic-timeline <cesta k timeline.csv>]");
        return null;
    }

    return new Options(runMetadata, k6Raw, prometheusUrl, originalVersion, threshold, nodeCpuCores, exportDir, summaryCsv, deploymentCompleteAt, trafficTimeline);
}

// osnova.md/prace: "pozadavek patri do okna podle okamziku zahajeni" - k6 ale u http_req_failed
// zaznamenava "time" jako okamzik DOKONCENI pozadavku (v tu chvili se teprve pozna, jestli uspel).
// Okamzik zahajeni se dopocita jako (cas dokonceni - trvani z http_req_duration), ktere k6 pro
// stejny pozadavek zaznamenava se stejnym tenant+op+time (overeno na realnych datech - 100% shoda).
// Bez tohohle muze pozadavek, co se kvuli zvysene latenci (napr. behem vypadku Recreate) dokonci
// az TESNE PO konci okna, ze souctu zcela vypadnout, i kdyz zacal jeste v okne (nalez auditu 28. 12.,
// 2 ze 72 behu mely presne o 2 pozadavky min nez vlastni soucet k6).
static IEnumerable<K6RequestPoint> ReadK6RequestPoints(string path)
{
    var durationByKey = new Dictionary<(string? Tenant, string Op, string Time), double>();
    var failedEntries = new List<(string? Tenant, string Op, string Time, DateTimeOffset CompletedAt, bool Failed, string? StatusCode)>();

    foreach (var line in File.ReadLines(path))
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{') continue;

        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (!root.TryGetProperty("metric", out var metricProp)) continue;
        var metric = metricProp.GetString();
        if (metric != "http_req_failed" && metric != "http_req_duration") continue;
        if (!root.TryGetProperty("data", out var data)) continue;
        if (!data.TryGetProperty("tags", out var tags) || !tags.TryGetProperty("op", out var opProp)) continue; // vynechat setup()

        var timeText = data.GetProperty("time").GetString()!;
        var tenantId = tags.TryGetProperty("tenant", out var tenantProp) ? tenantProp.GetString() : null;
        var key = (tenantId, opProp.GetString()!, timeText);

        if (metric == "http_req_duration")
        {
            durationByKey[key] = data.GetProperty("value").GetDouble();
        }
        else
        {
            var completedAt = DateTimeOffset.Parse(timeText, CultureInfo.InvariantCulture);
            var failed = data.GetProperty("value").GetDouble() >= 0.5;
            var statusCode = tags.TryGetProperty("status", out var statusProp) ? statusProp.GetString() : null;
            failedEntries.Add((tenantId, key.Item2, timeText, completedAt, failed, statusCode));
        }
    }

    foreach (var entry in failedEntries)
    {
        var key = (entry.Tenant, entry.Op, entry.Time);
        var startedAt = durationByKey.TryGetValue(key, out var durationMs)
            ? entry.CompletedAt - TimeSpan.FromMilliseconds(durationMs)
            : entry.CompletedAt; // zaznam bez parujici http_req_duration (nemelo by nastat) - radeji dokoncovaci cas nez nic
        yield return new K6RequestPoint(startedAt, entry.Failed, entry.Tenant, entry.Op, entry.StatusCode);
    }
}

static (int Total, int Failed, double? Ratio, int DowntimeSeconds, int SecondsWithData) ComputeAvailability(List<K6RequestPoint> points)
{
    var total = points.Count;
    var failed = points.Count(p => p.Failed);
    var ratio = total == 0 ? (double?)null : (double)failed / total;

    var secondsBySecond = points
        .GroupBy(p => new DateTimeOffset(p.Time.UtcDateTime.Date, TimeSpan.Zero).AddSeconds(Math.Floor((p.Time - new DateTimeOffset(p.Time.UtcDateTime.Date, TimeSpan.Zero)).TotalSeconds)))
        .ToList();
    var downtimeSeconds = secondsBySecond.Count(g => g.All(p => p.Failed));

    return (total, failed, ratio, downtimeSeconds, secondsBySecond.Count);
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

// Nacte uz drive exportovanou timeline.csv (ExportTimeline nize) misto zivych dotazu do Promethea -
// pro zpetny prepocet historickych behu, u kterych uz VM/Prometheus nejsou dostupne. Sloupce:
// time,{originalVersion}_req_per_s,{newVersion}_req_per_s,cpu_cores,ram_mb,k6_requests,k6_failed,k6_failure_ratio.
static (List<PromSeries> TrafficByVersion, List<PromSeries> Cpu, List<PromSeries> Ram) ReadTimelineCsv(string path, string originalVersion, string newVersion)
{
    var originalValues = new List<(DateTimeOffset Time, double Value)>();
    var newValues = new List<(DateTimeOffset Time, double Value)>();
    var cpuValues = new List<(DateTimeOffset Time, double Value)>();
    var ramValues = new List<(DateTimeOffset Time, double Value)>();

    foreach (var line in File.ReadLines(path).Skip(1))
    {
        if (string.IsNullOrWhiteSpace(line)) continue;
        var cols = line.Split(',');
        var time = DateTimeOffset.Parse(cols[0], CultureInfo.InvariantCulture);
        originalValues.Add((time, double.Parse(cols[1], CultureInfo.InvariantCulture)));
        newValues.Add((time, double.Parse(cols[2], CultureInfo.InvariantCulture)));
        cpuValues.Add((time, double.Parse(cols[3], CultureInfo.InvariantCulture)));
        ramValues.Add((time, double.Parse(cols[4], CultureInfo.InvariantCulture) * 1024 * 1024)); // MB -> B, stejne jednotky jako zivy dotaz
    }

    var trafficByVersion = new List<PromSeries>
    {
        new(new Dictionary<string, string> { ["version"] = originalVersion }, originalValues),
        new(new Dictionary<string, string> { ["version"] = newVersion }, newValues),
    };
    var cpu = new List<PromSeries> { new(new Dictionary<string, string>(), cpuValues) };
    var ram = new List<PromSeries> { new(new Dictionary<string, string>(), ramValues) };
    return (trafficByVersion, cpu, ram);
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
// selhani kvuli nove verzi" (viz osnova.md: "od okamziku, kdy nova verze zacne obsluhovat provoz").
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

// Najde PRVNI okamzik T (kandidati = casy jednotlivych pozadavku k6 >= "from", presnejsi nez
// mrizka Promethea), od ktereho uz chybovost pozadavku zateze za POSLEDNICH "window" (trailing)
// neprekroci "threshold" az do "to" (konec mericiho okna) - presne pravidlo z osnova.md/tabulky 7
// ("obnoven A VYDRZEL do konce okna"). Kdyby doslo k docasnemu poklesu pod prah, pak k relapsu a
// az pak k trvalemu obnoveni, tahle funkce preskoci ten nestabilni prvni pokus a vrati az okamzik
// skutecne trvaleho obnoveni (nalez 3. auditu 28. 12. - drivejsi dvoufazova verze teto opravy by
// takovy beh chybne oznacila jako neobnoveny, protoze uvizla na tom prvnim, nestabilnim pokusu).
static DateTimeOffset? FindFirstSustainedRecovery(List<K6RequestPoint> points, DateTimeOffset from, DateTimeOffset to, TimeSpan window, double threshold)
{
    var candidates = points.Where(p => p.Time >= from && p.Time <= to).Select(p => p.Time).Distinct().OrderBy(t => t).ToList();
    foreach (var t in candidates)
    {
        var trailing = points.Where(p => p.Time > t - window && p.Time <= t).ToList();
        if (trailing.Count == 0) continue;
        var failed = trailing.Count(p => p.Failed);
        if ((double)failed / trailing.Count > threshold) continue;
        if (IsRecoverySustainedUntilEnd(points, from: t, to: to, window: window, threshold: threshold)) return t;
    }
    return null;
}

// Overi, ze od "from" (= kandidat na obnoveni) do "to" (= loadEnd) uz zadne dalsi trailing "window"
// okno neprekroci "threshold" - tabulka 7/osnova.md vyzaduje, aby obnoveny provoz "vydrzel do konce
// mericiho okna", ne jen ze v jednom okamziku byla chybovost docasne pod prahem (nalez auditu 28. 12.).
static bool IsRecoverySustainedUntilEnd(List<K6RequestPoint> points, DateTimeOffset from, DateTimeOffset to, TimeSpan window, double threshold)
{
    var candidates = points.Where(p => p.Time > from && p.Time <= to).Select(p => p.Time).Distinct().OrderBy(t => t).ToList();
    foreach (var t in candidates)
    {
        var trailing = points.Where(p => p.Time > t - window && p.Time <= t).ToList();
        if (trailing.Count == 0) continue;
        var failed = trailing.Count(p => p.Failed);
        if ((double)failed / trailing.Count > threshold) return false;
    }
    return true;
}

// Pro Recreate najde konec samotneho vypadku, aby se 502/503 generovane primo jim (katalog je
// cely dole, hlasi to kazda operace, ne jen "order") nepletly se signaturou vlozene chyby.
// Na urovni jednotlivych pozadavku (ne po celych sekundach - zaokrouhleni na sekundu zavadelo
// zbytecnou neprenost): 1) najde prvni SELHANI (jakekoli, od deployStart) - to je zacatek
// vypadku, 2) od nej najde prvni USPESNY pozadavek s op != "order" - uspesne "list"/"create-
// product"/"update-product" znamenaji, ze katalog uz zase bezi, zatimco prvni uspesna
// "order" muze prijit pozdeji nahodou (zavisi, jestli practice padla na postizeny produkt), a
// posunula by tak hranici zbytecne pozde do stedy-state faze vlozene chyby.
static DateTimeOffset? FindRecreateFaultDetectionFloor(List<K6RequestPoint> points, DateTimeOffset deployStart)
{
    var ordered = points.Where(p => p.Time >= deployStart).OrderBy(p => p.Time).ToList();
    var outageStart = ordered.Where(p => p.Failed).Select(p => (DateTimeOffset?)p.Time).FirstOrDefault();
    if (outageStart is null) return null;

    return ordered.Where(p => p.Time >= outageStart.Value && !p.Failed && p.Op != "order")
        .Select(p => (DateTimeOffset?)p.Time).FirstOrDefault();
}

// Steady-state cast referencniho useku: "referenceStart" je okamzik spusteni k6 procesu, tedy
// JESTE PRED jeho setup() (k6/load-test.js - vytvoreni testovacich produktu pro tenanty), ne
// okamzik, kdy zacne ustalena zatez. Prvnich ~15-20 s referencniho useku tak muze mit nulovy nebo
// jen nabihajici provoz (overeno na datech), coz umele snizuje referencni prumer CPU/RAM. Misto
// celych "referenceStart..deployStart" se proto bere jen poslednich 15 s pred "deployStart", kdy je
// provoz uz prokazatelne ustaleny (nezavisle na oknu pravidla detekce, ktere je od 28. 12. 30s -
// zde jde jen o to, mit dost ustalenych vzorku na prumer CPU/RAM, 15s pro to staci).
static (double? ReferenceAvg, double? DeploymentMax) ReportResourceMetric(List<PromSeries> series, DateTimeOffset referenceStart, DateTimeOffset deployStart, DateTimeOffset loadEnd,
    string name, string unit, Func<double, string> format)
{
    var steadyReferenceWindow = TimeSpan.FromSeconds(15);
    var allPoints = series.SelectMany(s => s.Values).OrderBy(v => v.Time).ToList();
    var steadyReferenceStart = deployStart - steadyReferenceWindow;
    var referenceValues = allPoints.Where(v => v.Time >= steadyReferenceStart && v.Time < deployStart).Select(v => v.Value).ToList();
    var deploymentValues = allPoints.Where(v => v.Time >= deployStart && v.Time <= loadEnd).Select(v => v.Value).ToList();

    if (referenceValues.Count == 0 || deploymentValues.Count == 0)
    {
        Console.WriteLine($"{name}: nedostatek dat z Promethea v referencnim/nasazovacim useku.");
        return (null, null);
    }

    var referenceAvg = referenceValues.Average();
    var deploymentMax = deploymentValues.Max();

    Console.WriteLine($"{name}: referencni prumer = {format(referenceAvg)} {unit}, max behem nasazeni = {format(deploymentMax)} {unit}, " +
        $"rozdil (max - referencni prumer) = {format(deploymentMax - referenceAvg)} {unit}");

    return (referenceAvg, deploymentMax);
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
    DateTimeOffset? newVersionFirstTraffic, DateTimeOffset? firstFaultTime, DateTimeOffset? originalRestored,
    DateTimeOffset? recoveryConfirmedAt, bool recovered,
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
        recoveryConfirmedAt,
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

// Prida jeden radek za tenhle beh do trvaleho CSV pres vsechna opakovani (pro medias/rozsah tabulky 8) -
// na rozdil od ExportSummary/ExportTimeline, ktere pisou soubory per-beh do --export-dir.
// Oddelovac strednik a desetinna carka kvuli ceskemu Excelu; cisla se pocitaji s teckou (InvariantCulture)
// a az na konci se teckа nahradi carkou, aby se nepletly desetinne a tisicove oddelovace.
static void AppendRunSummary(string path, RunMetadata metadata, DateTimeOffset deployStart,
    int downtimeSeconds, int totalRequests, int failedRequests, double? failureRatio, double? deploymentDurationSeconds,
    (double? ReferenceAvg, double? DeploymentMax) cpuMetric, (double? ReferenceAvg, double? DeploymentMax) ramMetric,
    double? nodeCpuCores, bool recovered, double? recoveryDurationSeconds)
{
    static string Num(double? v, string format) => v is null ? "" : v.Value.ToString(format, CultureInfo.InvariantCulture).Replace('.', ',');

    var scenario = metadata.Image.Contains(':') ? metadata.Image.Split(':')[^1].ToUpperInvariant() : metadata.Image.ToUpperInvariant();
    var strategy = metadata.Strategy;
    var deployStartText = deployStart.ToString("O", CultureInfo.InvariantCulture);

    // osnova.md/tabulka 7: naroky na CPU se vykazuji jako % kapacity uzlu, ne surova jadra -
    // cpu_*_cores se necha jako surova data pro kontrolu, ale *_pct je ta hodnota, co jde do prace.
    const string header = "scenario;strategy;run_id;deploy_start;downtime_s;requests_total;requests_failed;failure_ratio;" +
        "deployment_duration_s;cpu_ref_avg_cores;cpu_max_cores;cpu_diff_cores;cpu_ref_avg_pct;cpu_max_pct;cpu_diff_pct;" +
        "ram_ref_avg_mb;ram_max_mb;ram_diff_mb;recovered;recovery_duration_s";

    var existingLines = File.Exists(path) ? File.ReadAllLines(path) : [];
    var dataLines = existingLines.Length > 0 ? existingLines[1..] : existingLines;

    foreach (var line in dataLines)
    {
        var cols = line.Split(';');
        if (cols.Length > 3 && cols[0] == scenario && cols[1] == strategy && cols[3] == deployStartText)
        {
            Console.WriteLine($"Radek pro {scenario}/{strategy}/{deployStartText} uz v {path} existuje, preskakuji zapis (nejspis opakovane spusteni na stejny beh).");
            return;
        }
    }

    var runId = dataLines.Count(line => line.Split(';') is { Length: > 1 } cols && cols[0] == scenario && cols[1] == strategy) + 1;

    var cpuRefAvg = cpuMetric.ReferenceAvg;
    var cpuMax = cpuMetric.DeploymentMax;
    var cpuDiff = cpuRefAvg is not null && cpuMax is not null ? cpuMax - cpuRefAvg : (double?)null;

    var cpuRefAvgPct = cpuRefAvg is not null && nodeCpuCores is not null ? cpuRefAvg / nodeCpuCores * 100 : (double?)null;
    var cpuMaxPct = cpuMax is not null && nodeCpuCores is not null ? cpuMax / nodeCpuCores * 100 : (double?)null;
    var cpuDiffPct = cpuDiff is not null && nodeCpuCores is not null ? cpuDiff / nodeCpuCores * 100 : (double?)null;

    var ramRefAvgMb = ramMetric.ReferenceAvg is null ? (double?)null : ramMetric.ReferenceAvg / 1024 / 1024;
    var ramMaxMb = ramMetric.DeploymentMax is null ? (double?)null : ramMetric.DeploymentMax / 1024 / 1024;
    var ramDiffMb = ramRefAvgMb is not null && ramMaxMb is not null ? ramMaxMb - ramRefAvgMb : (double?)null;

    var row = string.Join(';',
        scenario, strategy, runId, deployStartText,
        downtimeSeconds, totalRequests, failedRequests, Num(failureRatio, "F4"),
        Num(deploymentDurationSeconds, "F1"), Num(cpuRefAvg, "F3"), Num(cpuMax, "F3"), Num(cpuDiff, "F3"),
        Num(cpuRefAvgPct, "F1"), Num(cpuMaxPct, "F1"), Num(cpuDiffPct, "F1"),
        Num(ramRefAvgMb, "F1"), Num(ramMaxMb, "F1"), Num(ramDiffMb, "F1"),
        recovered, Num(recoveryDurationSeconds, "F1"));

    var isNewFile = existingLines.Length == 0;
    using var writer = new StreamWriter(path, append: true);
    if (isNewFile) writer.WriteLine(header);
    writer.WriteLine(row);

    Console.WriteLine($"Pripsan radek do {path} (scenario={scenario}, strategy={strategy}, run_id={runId}).");
}

// Rozpad dostupnosti (pohled k6) po tenantech - doplnek k AppendRunSummary, ne nahrada (CPU/RAM
// a doba obnovy se tenantum smysluplne neprirazuji, viz komentar u vypoctu perTenant vyse).
static void AppendTenantRunSummary(string path, RunMetadata metadata, DateTimeOffset deployStart, string tenantId,
    (int Total, int Failed, double? Ratio, int DowntimeSeconds, int SecondsWithData) availability)
{
    static string Num(double? v, string format) => v is null ? "" : v.Value.ToString(format, CultureInfo.InvariantCulture).Replace('.', ',');

    var scenario = metadata.Image.Contains(':') ? metadata.Image.Split(':')[^1].ToUpperInvariant() : metadata.Image.ToUpperInvariant();
    var strategy = metadata.Strategy;
    var deployStartText = deployStart.ToString("O", CultureInfo.InvariantCulture);

    const string header = "scenario;strategy;run_id;deploy_start;tenant_id;downtime_s;requests_total;requests_failed;failure_ratio";

    var existingLines = File.Exists(path) ? File.ReadAllLines(path) : [];
    var dataLines = existingLines.Length > 0 ? existingLines[1..] : existingLines;

    foreach (var line in dataLines)
    {
        var cols = line.Split(';');
        if (cols.Length > 4 && cols[0] == scenario && cols[1] == strategy && cols[3] == deployStartText && cols[4] == tenantId)
        {
            Console.WriteLine($"Radek pro {scenario}/{strategy}/{deployStartText}/{tenantId} uz v {path} existuje, preskakuji zapis.");
            return;
        }
    }

    var runId = dataLines.Count(line => line.Split(';') is { Length: > 4 } cols && cols[0] == scenario && cols[1] == strategy && cols[4] == tenantId) + 1;

    var row = string.Join(';',
        scenario, strategy, runId, deployStartText, tenantId,
        availability.DowntimeSeconds, availability.Total, availability.Failed, Num(availability.Ratio, "F4"));

    var isNewFile = existingLines.Length == 0;
    using var writer = new StreamWriter(path, append: true);
    if (isNewFile) writer.WriteLine(header);
    writer.WriteLine(row);
}

record Options(string RunMetadataPath, string K6RawPath, string PrometheusUrl, string OriginalVersion, double Threshold, double? NodeCpuCores, string? ExportDir, string? SummaryCsv, DateTimeOffset? DeploymentCompleteAt, string? TrafficTimelinePath);
record RunMetadata(string Strategy, string Image, string AppVersion, string ReferenceStart, string DeployStart, string LoadEnd, string? DeploymentCompleteAt = null);
record K6RequestPoint(DateTimeOffset Time, bool Failed, string? TenantId, string? Op, string? StatusCode);
record PromSeries(Dictionary<string, string> Labels, List<(DateTimeOffset Time, double Value)> Values);
