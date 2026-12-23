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

using System.Text.Json;
using Npgsql;

if (args.Length < 1)
{
    Console.Error.WriteLine("Použití: IntegrityCheck <cesta k NDJSON souboru s potvrzenými zápisy>");
    return 1;
}

var writesPath = args[0];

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

var dbProducts = await ReadCountsAndPricesAsync(catalogConnectionString, "Products");
var dbOrders = await ReadCountsAndPricesAsync(ordersConnectionString, "Orders");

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

return violations.Count == 0 ? 0 : 1;

static async Task<Dictionary<Guid, (decimal Price, int Count)>> ReadCountsAndPricesAsync(string connectionString, string table)
{
    var result = new Dictionary<Guid, (decimal Price, int Count)>();
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand($"SELECT \"Id\", \"Price\" FROM \"{table}\"", connection);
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
