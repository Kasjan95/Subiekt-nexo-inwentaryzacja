using System.Text;
using System.Text.Json;

namespace Upsert.Inwentaryzacja;

internal sealed class UpsertAdapter(HttpClient http, InventoryOptions options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string? _apiKey = options.ApiKey;
    private static readonly Warehouse[] DemoWarehouses =
        [new(1, "MAG", "Magazyn główny"), new(2, "SKL", "Magazyn sklepu")];
    private static readonly Product[] DemoProducts =
    [
        new(1, "OP-060", "Taśma pakowa 60 mm", "5900000000001", "szt.", 4),
        new(2, "OP-210", "Karton 300 × 200 mm", "5900000000002", "szt.", 8),
        new(3, "MA-014", "Marker permanentny", "5900000000003", "szt.", 2),
        new(4, "OP-110", "Folia stretch", "5900000000004", "szt.", 0),
        new(5, "MA-006", "Nóż magazynowy", "5900000000005", "szt.", 3)
    ];

    public bool HasKey => !string.IsNullOrWhiteSpace(Volatile.Read(ref _apiKey));

    public Task<Warehouse[]> Warehouses(CancellationToken ct) =>
        options.Demo ? Task.FromResult(DemoWarehouses) : Get<Warehouse[]>("Warehouses", ct);

    public async Task<Warehouse[]> Connect(string? apiKey, CancellationToken ct)
    {
        if (options.Demo)
            throw new WorkflowException("Aplikacja działa w trybie demonstracyjnym.", 409);

        var key = apiKey?.Trim();
        if (string.IsNullOrEmpty(key) || key.Length > 1024 || key.Any(c => c is < '!' or > '~'))
            throw new WorkflowException("Wpisz poprawny klucz Upsert API.");

        var warehouses = await Get<Warehouse[]>("Warehouses", ct, key);
        Volatile.Write(ref _apiKey, key);
        return warehouses;
    }

    /// <summary>Pobiera katalog i stany raz, a wynik dzieli na magazyny.</summary>
    public async Task<Snapshot[]> ReadSnapshots(Action<int, int> progress, CancellationToken ct)
    {
        var warehouses = await Warehouses(ct);
        if (warehouses.Length == 0)
            throw new WorkflowException("Upsert API nie zwróciło żadnych magazynów.", 502);
        var takenAt = DateTimeOffset.UtcNow;
        if (options.Demo)
            return warehouses.Select(warehouse => new Snapshot(warehouse, takenAt, DemoProducts.Select(p => warehouse.Id == 1
                ? p : p with { Expected = p.Expected * 2 }).ToArray())).ToArray();

        var catalog = new Dictionary<int, CatalogProduct>();
        for (var page = 1; ; page++)
        {
            var products = await Get<CatalogProduct[]>($"Products?page={page}&pageSize={options.ProductPageSize}", ct);
            foreach (var product in products)
            {
                if (!catalog.TryAdd(product.Id, product))
                    throw new WorkflowException("Katalog zmienił się podczas odczytu. Spróbuj ponownie.", 502);
            }
            if (products.Length < options.ProductPageSize)
                break;
        }

        var ordered = catalog.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var details = new ProductDetails[ordered.Length];
        var loaded = 0;
        progress(0, ordered.Length);
        await Parallel.ForEachAsync(Enumerable.Range(0, ordered.Length),
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 6 },
            async (index, token) =>
            {
                details[index] = await Get<ProductDetails>($"Products/details?id={ordered[index].Id}", token);
                progress(Interlocked.Increment(ref loaded), ordered.Length);
            });
        return warehouses.Select(warehouse => new Snapshot(warehouse, takenAt, ordered.Select((product, index) =>
        {
            var expected = details[index].Stocks.Where(s => s.WarehouseSymbol == warehouse.Symbol)
                .Sum(s => s.AvailableStock + s.ReservedStock);
            return new Product(product.Id, product.Sku, product.Name, product.Ean, details[index].StockUnit, expected);
        }).ToArray())).ToArray();
    }

    public async Task<Guid> ConfigurationId(CancellationToken ct)
    {
        if (options.Demo)
            return Guid.Parse("da68414a-a8b4-4e16-b9f0-7eacc4f17f84");
        if (options.CountConfigurationId is { } configured && configured != Guid.Empty)
            return configured;
        var catalog = await Get<DocumentCatalog>("document-catalog", ct);
        var configs = catalog.DocumentTypes.Where(t => t.Value == 65536 && !t.IsAggregate)
            .SelectMany(t => t.Configurations).ToArray();
        var chosen = configs.SingleOrDefault(c => c.IsDefault)
            ?? configs.SingleOrDefault(c => c.Symbol.Equals("IS", StringComparison.OrdinalIgnoreCase));
        return chosen?.Id ?? throw new WorkflowException("Ustaw Inventory__CountConfigurationId dla spisów IS.", 502);
    }

    public async Task<ErpCount> SendCount(Guid countId, string payload, CancellationToken ct)
    {
        if (options.Demo)
            return new(null, $"IS DEMO/{countId.ToString("N")[..8].ToUpperInvariant()}");
        using var request = new HttpRequestMessage(HttpMethod.Post, "inventory-counts");
        AddApiKey(request, Volatile.Read(ref _apiKey));
        request.Headers.Add("Idempotency-Key", countId.ToString("N"));
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, ct);
        var result = await Read<CreatedCount>(response, ct);
        return string.IsNullOrWhiteSpace(result.Header.Number)
            ? throw new WorkflowException("Upsert API nie zwróciło numeru spisu. Sprawdź zapis w nexo.", 502)
            : new(result.Header.Id > 0 ? result.Header.Id : null, result.Header.Number);
    }

    public async Task DeleteCount(CountState state, CancellationToken ct)
    {
        if (options.Demo)
            return;

        var target = state.ErpId is int erpId
            ? await FindCount(erpId, ct)
            : await FindLegacyCount(state, ct);
        if (target is null)
            return;
        if (!IsCountFromApp(target, state))
            throw new WorkflowException("Nie udało się potwierdzić, że dokument w Subiekcie odpowiada temu spisowi.", 409);

        var path = $"inventory-counts/{target.Header.Id}";
        using var request = new HttpRequestMessage(HttpMethod.Delete, path);
        request.Headers.Add("Idempotency-Key", $"delete-is-{state.Id:N}");
        AddApiKey(request, Volatile.Read(ref _apiKey));
        using var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode)
            return;
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound && await FindCount(target.Header.Id, ct) is null)
            return;
        if (response.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
            throw new WorkflowException("Zainstalowany Upsert API nie udostępnia usuwania spisów IS. Zaktualizuj adapter.", 502);
        _ = await Read<JsonElement>(response, ct);
    }

    private async Task<CreatedCount?> FindCount(int id, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"inventory-counts/{id}");
        AddApiKey(request, Volatile.Read(ref _apiKey));
        using var response = await http.SendAsync(request, ct);
        return response.StatusCode == System.Net.HttpStatusCode.NotFound ? null : await Read<CreatedCount>(response, ct);
    }

    private async Task<CreatedCount> FindLegacyCount(CountState state, CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            var headers = await Get<CountHeader[]>($"inventory-counts?page={page}&pageSize={options.ProductPageSize}", ct);
            foreach (var header in headers.Where(header => header.Number == state.DocumentNumber))
            {
                var candidate = await FindCount(header.Id, ct);
                if (candidate is not null && IsCountFromApp(candidate, state))
                    return candidate;
            }
            if (headers.Length < options.ProductPageSize)
                throw new WorkflowException("Nie znaleziono w Subiekcie dokumentu odpowiadającego temu spisowi.", 409);
        }
    }

    private static bool IsCountFromApp(CreatedCount count, CountState state) =>
        count.Header.Id > 0 && count.Header.Number == state.DocumentNumber &&
        (count.Notes ?? "").Split('\n').Any(line => line.Trim() == $"Upsert Inwentaryzacja: {state.Id}");

    private async Task<T> Get<T>(string path, CancellationToken ct, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        AddApiKey(request, key ?? Volatile.Read(ref _apiKey));
        using var response = await http.SendAsync(request, ct);
        return await Read<T>(response, ct);
    }

    private static void AddApiKey(HttpRequestMessage request, string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new WorkflowException("Podaj klucz Upsert API w panelu kierownika na komputerze z aplikacją.", 503);
        request.Headers.Add("X-Api-Key", key);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new WorkflowException("Upsert API zwróciło pustą odpowiedź.", 502);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new WorkflowException("Upsert API odrzuciło klucz. Podaj klucz z uprawnieniami biznesowymi w panelu kierownika.", 502);
        string? detail = null;
        if (response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                var problem = await response.Content.ReadFromJsonAsync<ApiProblem>(Json, ct);
                detail = problem?.Detail ?? problem?.Title;
            }
            catch (JsonException) { }
        }
        throw new WorkflowException($"Upsert API ({(int)response.StatusCode}). {detail}".TrimEnd(), 502);
    }

    private sealed record CatalogProduct(int Id, string Sku, string Name, string? Ean);
    private sealed record ProductDetails(Stock[] Stocks, string? StockUnit);
    private sealed record Stock(string WarehouseSymbol, decimal AvailableStock, decimal ReservedStock);
    private sealed record DocumentCatalog(DocumentType[] DocumentTypes);
    private sealed record DocumentType(int Value, bool IsAggregate, Configuration[] Configurations);
    private sealed record Configuration(Guid Id, string Symbol, bool IsDefault);
    private sealed record CreatedCount(CountHeader Header, string? Notes);
    private sealed record CountHeader(int Id, string? Number);
    private sealed record ApiProblem(string? Detail, string? Title);
}
