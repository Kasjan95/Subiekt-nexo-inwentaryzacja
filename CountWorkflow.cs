using System.Collections.Concurrent;
using System.Text.Json;

namespace Upsert.Inwentaryzacja;

internal sealed class CountWorkflow(CountStore store, UpsertAdapter adapter, ILogger<CountWorkflow> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, byte> _exports = new();

    public object CollectorView(CountState state)
    {
        var snapshot = store.GetSnapshot(state.Id);
        return new
        {
            State = new
            {
                state.Id, state.Author, state.Status, state.Location, state.Lines, Locations = state.KnownLocations(), state.ManagerNote,
                state.DocumentNumber, state.CreatedAt, state.Review, state.PrivateNote, state.ActivityId
            },
            snapshot.Warehouse,
            snapshot.TakenAt,
            Matching = ReviewLines(state, snapshot).Where(line => line.Difference == 0).Select(line => line.ProductId)
        };
    }

    public CountReview Review(Guid id)
    {
        var state = store.Get(id);
        var snapshot = store.GetSnapshot(id);
        return new(state with { ExportPayload = null, Locations = state.KnownLocations().ToArray() },
            snapshot.Warehouse, snapshot.TakenAt, ReviewLines(state, snapshot));
    }

    public void RequestReview(Guid id, ReturnCount request)
    {
        var reason = Checks.Reason(request.Reason);
        var kind = request.Kind ?? "correction";
        if (kind is not ("correction" or "recheck"))
            throw new WorkflowException("Wybierz poprawę lub ponowne sprawdzenie.");
        var targets = (request.Targets ?? [])
            .Select(target => target is null
                ? throw new WorkflowException("Wskaż pozycje spisu do sprawdzenia.")
                : new ReviewTarget(target.ProductId, Checks.Location(target.Location)))
            .Distinct()
            .ToArray();

        store.Update(id, null, current =>
        {
            if (current.Status != "submitted")
                throw new WorkflowException("Zwrócić można tylko spis oczekujący na zatwierdzenie.", 409);
            CountStore.RequireReviewVersion(current, request.PreviousReviewId);
            var positions = current.Lines.Select(line => new ReviewTarget(line.ProductId, line.Location)).ToHashSet();
            if (targets.Any(target => !positions.Contains(target)))
                throw new WorkflowException("Wybrana pozycja nie występuje w przekazanym spisie.", 409);
            return current with
            {
                Status = kind == "recheck" ? "recheck" : "returned",
                ManagerNote = reason,
                Review = new ReviewRequest(Guid.NewGuid(), kind, targets, DateTimeOffset.UtcNow)
            };
        }, requireActivity: true);
    }

    public async Task Delete(Guid id, bool deleteInErp, CancellationToken ct)
    {
        if (!_exports.TryAdd(id, 0))
            throw new WorkflowException("Trwa inna operacja dotycząca tego spisu.", 409);
        try
        {
            var state = store.Get(id);
            if (state.Status is "sending" or "failed")
                throw new WorkflowException("Najpierw potwierdź wynik wysyłki do Subiekta.", 409);
            if (deleteInErp)
            {
                if (state.Status != "sent")
                    throw new WorkflowException("Ten spis nie został zapisany w Subiekcie.", 409);
                await adapter.DeleteCount(state, ct);
            }
            store.Delete(id);
        }
        finally { _exports.TryRemove(id, out _); }
    }

    public async Task<ExportResult> Export(Guid id, CancellationToken ct)
    {
        if (!_exports.TryAdd(id, 0))
            return new(id, null, "Wysyłka tego spisu już trwa.");
        try
        {
            var state = store.Get(id);
            if (state.Status == "sent")
                return new(id, state.DocumentNumber, null);
            RequireExportable(state);

            var payload = state.ExportPayload;
            if (payload is null)
            {
                var snapshot = store.GetSnapshot(id);
                var configuration = await adapter.ConfigurationId(ct);
                state = store.Update(id, null, current =>
                {
                    if (current.Status != "submitted" || current.Review?.Id != state.Review?.Id)
                        throw new WorkflowException("Spis nie oczekuje już na zatwierdzenie.", 409);
                    return current with
                    {
                        Status = "sending", ExportError = null,
                        ExportPayload = BuildPayload(current, snapshot, configuration)
                    };
                });
                payload = state.ExportPayload!;
            }
            else
            {
                store.Update(id, null, current => current with { Status = "sending", ExportError = null });
            }

            try
            {
                var document = await adapter.SendCount(id, payload, ct);
                store.Update(id, null, current => current with
                    { Status = "sent", DocumentNumber = document.Number, ErpId = document.Id });
                return new(id, document.Number, null);
            }
            catch (Exception ex) when (ex is WorkflowException or HttpRequestException or OperationCanceledException or JsonException)
            {
                logger.LogWarning("Wysyłka spisu {CountId} nie została potwierdzona ({ExceptionType}).", id, ex.GetType().Name);
                var message = ex is WorkflowException ? ex.Message
                    : "Brak potwierdzenia z Upsert API. Ponów tę samą wysyłkę.";
                store.Update(id, null, current => current with { Status = "failed", ExportError = message });
                return new(id, null, message);
            }
        }
        catch (WorkflowException ex)
        {
            return new(id, null, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return new(id, null, "Nie udało się odczytać konfiguracji IS z Upsert API.");
        }
        finally
        {
            _exports.TryRemove(id, out _);
        }
    }

    private static void RequireExportable(CountState state)
    {
        if (state.Status is not ("submitted" or "failed" or "sending"))
            throw new WorkflowException("Najpierw przekaż spis kierownikowi.", 409);
    }

    private static string BuildPayload(CountState state, Snapshot snapshot, Guid configurationId)
    {
        var locations = state.KnownLocations().ToArray();
        var notes = $"Spis wykonał: {state.Author}\nUpsert Inwentaryzacja: {state.Id}";
        if (locations.Length > 0)
            notes += $"\nLokalizacje: {string.Join(", ", locations)}";
        return JsonSerializer.Serialize(new
        {
            ConfigurationId = configurationId,
            WarehouseId = snapshot.Warehouse.Id,
            Notes = notes,
            Positions = ReviewLines(state, snapshot).Select(l => new { ItemId = l.ProductId, l.Quantity })
        }, Json);
    }

    private static ReviewLine[] ReviewLines(CountState state, Snapshot snapshot)
    {
        var totals = state.Lines.GroupBy(l => l.ProductId).ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
        return snapshot.Products.Where(p => totals.ContainsKey(p.Id))
            .Select(p => new ReviewLine(p.Id, p.Sku, p.Name, p.Unit, totals[p.Id], p.Expected, totals[p.Id] - p.Expected))
            .ToArray();
    }
}
