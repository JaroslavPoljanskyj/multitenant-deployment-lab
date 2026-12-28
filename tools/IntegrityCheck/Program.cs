// Kontrola integrity dat po běhu měření.
//
// Vstup: NDJSON soubor s potvrzenými zápisy zaznamenanými k6 (viz k6/load-test.js),
// jedna z jeho stderr řádek na řádek.
//
// Vyžaduje přímý přístup do Postgres pod rolí, která obchází RLS (vlastník tabulek),
// typicky přes `kubectl port-forward svc/postgres 5432:5432`.
//
// Použití:
//   IntegrityCheck <cesta k NDJSON souboru>
//   (připojovací řetězce povinně přes CATALOG_DB_CONNECTION / ORDERS_DB_CONNECTION -
//   heslo je v k8s/.env, který se do gitu necommituje, viz k8s/.env.example)
//
// Pozor: pokud na stejném stroji zároveň běží lokální docker-compose Postgres
// (vývojové prostředí z dřívějších milníků), obsazuje stejný port 5432 a připojení
// přes "localhost" pak může mířit na něj místo na cluster - v tom případě přesměrovat
// na jiný lokální port a nastavit CATALOG_DB_CONNECTION/ORDERS_DB_CONNECTION odpovídajícím způsobem.

using System.Globalization;
using System.Text.Json;
using Npgsql;

if (args.Length < 1)
{
    Console.Error.WriteLine("Použití: IntegrityCheck <cesta k NDJSON souboru s potvrzenými zápisy> [--run-metadata <cesta>] [--summary-csv <cesta>]");
    return 1;
}

var writesPath = args[0];

string? runMetadataPath = null;
string? summaryCsvPath = null;
var catalogPriceColumn = "Price";
for (var i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--run-metadata": runMetadataPath = args[++i]; break;
        case "--summary-csv": summaryCsvPath = args[++i]; break;
        // S3 prejmenovava sloupec Price -> UnitPrice (viz osnova.md); bez tohohle by SELECT
        // proti Products po migraci spadl na "column Price does not exist".
        case "--catalog-price-column": catalogPriceColumn = args[++i]; break;
    }
}

var catalogConnectionString = Environment.GetEnvironmentVariable("CATALOG_DB_CONNECTION")
    ?? throw new InvalidOperationException("Chybí proměnná CATALOG_DB_CONNECTION (viz k8s/.env.example).");
var ordersConnectionString = Environment.GetEnvironmentVariable("ORDERS_DB_CONNECTION")
    ?? throw new InvalidOperationException("Chybí proměnná ORDERS_DB_CONNECTION (viz k8s/.env.example).");

var productWrites = new List<ProductWrite>();
var orderWrites = new List<OrderWrite>();

foreach (var line in File.ReadLines(writesPath))
{
    // k6 píše na stejný stderr proud i svoje vlastní chybové hlášky (např. "Request Failed"
    // + stack trace při selhání check()) vedle řádků, které si tiskne sám skript - a těch
    // bude v bězích se selháními (S2-S4) vždy dost. Potvrzený zápis je vždy jeden řádek
    // začínající "{", takže cokoli jiného přeskočíme místo pádu na neplatném JSONu.
    if (string.IsNullOrWhiteSpace(line) || line[0] != '{')
    {
        continue;
    }

    using var doc = JsonDocument.Parse(line);
    var root = doc.RootElement;
    switch (root.GetProperty("type").GetString())
    {
        case "product":
            productWrites.Add(new ProductWrite(
                root.GetProperty("productId").GetGuid(),
                root.GetProperty("price").GetDecimal(),
                root.GetProperty("timestamp").GetInt64()));
            break;
        case "order":
            orderWrites.Add(new OrderWrite(
                root.GetProperty("orderId").GetGuid(),
                root.GetProperty("productId").GetGuid(),
                root.GetProperty("expectedPrice").GetDecimal()));
            break;
    }
}

var lastConfirmedProductPrice = productWrites
    .GroupBy(w => w.ProductId)
    .ToDictionary(g => g.Key, g => g.OrderByDescending(w => w.Timestamp).First().Price);

var dbProducts = await ReadCountsAndPricesAsync(catalogConnectionString, "Products", catalogPriceColumn);
var dbOrders = await ReadCountsAndPricesAsync(ordersConnectionString, "Orders", "Price");

var violations = new List<string>();

foreach (var (productId, expectedPrice) in lastConfirmedProductPrice)
{
    if (!dbProducts.TryGetValue(productId, out var actual))
    {
        violations.Add($"produkt {productId}: potvrzený zápis chybí v databázi (očekávaná cena {expectedPrice})");
        continue;
    }
    if (actual.Count > 1)
    {
        violations.Add($"produkt {productId}: duplicitní záznam v databázi ({actual.Count}x)");
    }
    if (actual.Price != expectedPrice)
    {
        violations.Add($"produkt {productId}: cena v databázi ({actual.Price}) neodpovídá poslednímu potvrzenému zápisu ({expectedPrice})");
    }
}

foreach (var write in orderWrites.DistinctBy(w => w.OrderId))
{
    if (!dbOrders.TryGetValue(write.OrderId, out var actual))
    {
        violations.Add($"objednávka {write.OrderId}: potvrzený zápis chybí v databázi");
        continue;
    }
    if (actual.Count > 1)
    {
        violations.Add($"objednávka {write.OrderId}: duplicitní záznam v databázi ({actual.Count}x)");
    }
    if (actual.Price != write.ExpectedPrice)
    {
        violations.Add($"objednávka {write.OrderId}: cena v databázi ({actual.Price}) neodpovídá ceně objednaného produktu ({write.ExpectedPrice})");
    }
    if (actual.Price <= 0)
    {
        violations.Add($"objednávka {write.OrderId}: nulová nebo záporná cena");
    }
}

foreach (var violation in violations)
{
    Console.WriteLine(violation);
}

Console.WriteLine();
Console.WriteLine($"Počet porušení: {violations.Count}");

if (summaryCsvPath is not null)
{
    if (runMetadataPath is null)
    {
        Console.Error.WriteLine("--summary-csv vyžaduje i --run-metadata (potřebuje scénář/strategii/čas nasazení).");
        return 1;
    }
    var metadataJson = JsonDocument.Parse(File.ReadAllText(runMetadataPath)).RootElement;
    var image = metadataJson.GetProperty("image").GetString()!;
    var scenario = image.Contains(':') ? image.Split(':')[^1].ToUpperInvariant() : image.ToUpperInvariant();
    var strategy = metadataJson.GetProperty("strategy").GetString()!;
    var deployStartText = DateTimeOffset.Parse(metadataJson.GetProperty("deployStart").GetString()!, CultureInfo.InvariantCulture)
        .ToString("O", CultureInfo.InvariantCulture);
    AppendIntegritySummary(summaryCsvPath, scenario, strategy, deployStartText, violations.Count);
}

return violations.Count == 0 ? 0 : 1;

static void AppendIntegritySummary(string path, string scenario, string strategy, string deployStartText, int violationCount)
{
    const string header = "scenario;strategy;run_id;deploy_start;violations_count";

    var existingLines = File.Exists(path) ? File.ReadAllLines(path) : [];
    var dataLines = existingLines.Length > 0 ? existingLines[1..] : existingLines;

    foreach (var line in dataLines)
    {
        var cols = line.Split(';');
        if (cols.Length > 3 && cols[0] == scenario && cols[1] == strategy && cols[3] == deployStartText)
        {
            Console.WriteLine($"Radek pro {scenario}/{strategy}/{deployStartText} uz v {path} existuje, preskakuji zapis.");
            return;
        }
    }

    var runId = dataLines.Count(line => line.Split(';') is { Length: > 1 } cols && cols[0] == scenario && cols[1] == strategy) + 1;
    var row = string.Join(';', scenario, strategy, runId, deployStartText, violationCount);

    var isNewFile = existingLines.Length == 0;
    using var writer = new StreamWriter(path, append: true);
    if (isNewFile) writer.WriteLine(header);
    writer.WriteLine(row);

    Console.WriteLine($"Pripsan radek do {path} (scenario={scenario}, strategy={strategy}, run_id={runId}, violations={violationCount}).");
}

static async Task<Dictionary<Guid, (decimal Price, int Count)>> ReadCountsAndPricesAsync(string connectionString, string table, string priceColumn)
{
    var result = new Dictionary<Guid, (decimal Price, int Count)>();
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand($"SELECT \"Id\", \"{priceColumn}\" FROM \"{table}\"", connection);
    await using var reader = await command.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
        var id = reader.GetGuid(0);
        var price = reader.GetDecimal(1);
        var count = result.TryGetValue(id, out var existing) ? existing.Count + 1 : 1;
        result[id] = (price, count);
    }
    return result;
}

internal readonly record struct ProductWrite(Guid ProductId, decimal Price, long Timestamp);

internal readonly record struct OrderWrite(Guid OrderId, Guid ProductId, decimal ExpectedPrice);
