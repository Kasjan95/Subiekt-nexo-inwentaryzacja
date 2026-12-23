using System.Net;
using System.Text.Json;
using Upsert.Inwentaryzacja;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
var options = builder.Configuration.GetSection("Inventory").Get<InventoryOptions>()
    ?? throw new InvalidOperationException("Brak konfiguracji Inventory.");
if (options.CollectorPort is < 1 or > 65535 || options.ManagerPort is < 1 or > 65535
    || options.CollectorPort == options.ManagerPort || options.ProductPageSize is < 1 or > 1000)
    throw new InvalidOperationException("Sprawdź porty i Inventory:ProductPageSize.");
if (!options.Demo && (!Uri.TryCreate(options.AdapterUrl, UriKind.Absolute, out var address)
    || address.Scheme is not ("http" or "https")))
    throw new InvalidOperationException("Ustaw poprawny Inventory:AdapterUrl.");

builder.WebHost.ConfigureKestrel(server =>
{
    server.ListenAnyIP(options.CollectorPort);
    server.ListenLocalhost(options.ManagerPort);
    server.Limits.MaxRequestBodySize = 32 * 1024;
});
builder.Services.AddSingleton(options);
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<CountStore>();
builder.Services.AddHttpClient("upsert", client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
    if (!options.Demo)
        client.BaseAddress = new Uri(options.AdapterUrl.TrimEnd('/') + "/");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton(sp => new UpsertAdapter(sp.GetRequiredService<IHttpClientFactory>()
    .CreateClient("upsert"), options));
builder.Services.AddSingleton<CountWorkflow>();
builder.Services.AddSingleton<SnapshotLoader>();

var app = builder.Build();
_ = app.Services.GetRequiredService<CountStore>();

app.Use(async (context, next) =>
{
    var managerPort = context.Connection.LocalPort == options.ManagerPort;
    var managerHost = context.Request.Host.Host.Trim('[', ']');
    var loopbackHost = managerHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(managerHost, out var hostAddress) && IPAddress.IsLoopback(hostAddress);
    if (managerPort && (!loopbackHost || context.Connection.RemoteIpAddress is not { } remote
        || !IPAddress.IsLoopback(remote)))
    {
        context.Response.StatusCode = 404;
        return;
    }

    var managerPath = context.Request.Path.StartsWithSegments("/manager")
        || context.Request.Path.StartsWithSegments("/api/manager");
    var collectorPath = context.Request.Path.StartsWithSegments("/api/collector");
    if (managerPath && !managerPort || collectorPath && managerPort)
    {
        context.Response.StatusCode = 404;
        return;
    }
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers["X-Upsert-Request"] != "1")
        {
            context.Response.StatusCode = 403;
            return;
        }
    }

    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    try
    {
        await next(context);
    }
    catch (WorkflowException ex)
    {
        await Results.Problem(ex.Message, statusCode: ex.Status).ExecuteAsync(context);
    }
    catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
    {
        if (!context.RequestAborted.IsCancellationRequested)
            await Results.Problem("Nie udało się pobrać danych z Upsert API.", statusCode: 502).ExecuteAsync(context);
    }
});

app.UseStaticFiles(new StaticFileOptions
{
    // Przeglądarka ma sprawdzać wersję plików, żeby po aktualizacji aplikacji nie używać starego panelu.
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache"
});
app.MapGet("/", (HttpContext http) => http.Connection.LocalPort == options.ManagerPort
    ? Results.Redirect("/manager") : Page("collector.html"));
app.MapGet("/manager", () => Page("manager.html"));
app.MapGet("/api/info", () => new { options.Demo });

var collector = app.MapGroup("/api/collector");
collector.MapGet("/activity", (CountStore store) => store.Activity());
collector.MapGet("/warehouses", (CountStore store) => store.Warehouses());
collector.MapGet("/counts", (HttpContext http, CountStore store, string? author) =>
    store.List(Device(http), Checks.Author(author)));
collector.MapPost("/counts", (StartCount request, HttpContext http, CountStore store, CountWorkflow workflow) =>
    workflow.CollectorView(store.Create(Device(http), Checks.Author(request.Author), request.WarehouseId)));
collector.MapGet("/counts/{id:guid}", (Guid id, HttpContext http, CountStore store, CountWorkflow workflow) =>
    workflow.CollectorView(store.Get(id, Device(http))));
collector.MapGet("/counts/{id:guid}/catalog", (Guid id, HttpContext http, CountStore store) =>
{
    _ = store.Get(id, Device(http));
    return store.GetSnapshot(id).Products.Select(p => new { p.Id, p.Sku, p.Name, p.Ean, p.Unit });
});
collector.MapPost("/counts/{id:guid}/changes", (Guid id, Change change, HttpContext http,
    CountStore store, CountWorkflow workflow) =>
{
    if (change.Id == Guid.Empty)
        throw new WorkflowException("Brak identyfikatora zmiany.");
    return workflow.CollectorView(store.Change(id, Device(http), change));
});
collector.MapPost("/counts/{id:guid}/submit", (Guid id, SubmitCount? request, HttpContext http, CountStore store,
    CountWorkflow workflow) =>
    workflow.CollectorView(store.Update(id, Device(http), current =>
    {
        if (current.Status is "submitted" or "sending" or "sent" or "failed")
            return current;
        CountStore.RequireEditable(current);
        CountStore.RequireReviewVersion(current, request?.ReviewId);
        if (current.Lines.Count == 0)
            throw new WorkflowException("Spis musi zawierać co najmniej jedną policzoną pozycję.");
        return current with { Status = "submitted", ManagerNote = null };
    }, requireActivity: true)));

var manager = app.MapGroup("/api/manager");
manager.MapGet("/activity", (CountStore store) => store.Activity());
manager.MapPost("/activity/start", (SnapshotLoader loader) =>
{
    loader.Start();
    return Results.Accepted();
});
manager.MapPost("/activity/end", (SnapshotLoader loader) => loader.EndActivity());
manager.MapGet("/snapshot", (SnapshotLoader loader, CountStore store) =>
{
    var progress = loader.Progress;
    var info = store.SnapshotInfo();
    return new { progress.Running, progress.Starting, progress.Loaded, progress.Total, progress.Error,
        info.TakenAt, info.Products };
});
manager.MapPost("/snapshot/refresh", (SnapshotLoader loader) =>
{
    loader.Refresh();
    return Results.Accepted();
});
manager.MapGet("/connection", (UpsertAdapter adapter) => new
{
    options.Demo,
    Address = options.Demo ? null : options.AdapterUrl,
    HasKey = adapter.HasKey
});
manager.MapPost("/connection", async (AdapterConnection request, UpsertAdapter adapter, CancellationToken ct) =>
{
    var warehouses = await adapter.Connect(request.ApiKey, ct);
    return new { Warehouses = warehouses.Length };
});
manager.MapGet("/counts", (CountStore store) => store.List(null));
manager.MapGet("/counts/{id:guid}", (Guid id, CountWorkflow workflow) => workflow.Review(id));
manager.MapPost("/counts/{id:guid}/delete", async (Guid id, DeleteCount request, CountWorkflow workflow, CancellationToken ct) =>
{
    await workflow.Delete(id, request.DeleteInErp, ct);
    return Results.NoContent();
});
manager.MapPost("/counts/{id:guid}/return", (Guid id, ReturnCount request, CountWorkflow workflow) =>
{
    workflow.RequestReview(id, request);
    return Results.NoContent();
});
manager.MapPost("/exports", async (ExportCounts request, CountWorkflow workflow, CancellationToken ct) =>
{
    if (request.Ids is not { Length: > 0 and <= 100 })
        throw new WorkflowException("Wybierz od 1 do 100 spisów.");
    var results = new List<ExportResult>();
    foreach (var id in request.Ids.Distinct())
        results.Add(await workflow.Export(id, ct));
    return results;
});
app.Run();

IResult Page(string name) =>
    Results.File(Path.Combine(app.Environment.ContentRootPath, "Pages", name), "text/html; charset=utf-8");

static string Device(HttpContext http) =>
    Guid.TryParseExact(http.Request.Headers["X-Upsert-Device"], "N", out var id) && id != Guid.Empty
        ? id.ToString("N") : throw new WorkflowException("Brak sesji urządzenia.", 401);
