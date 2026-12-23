using System.Text.Json;

namespace Upsert.Inwentaryzacja;

/// <summary>Pobiera z Upsert API jeden wspólny snapshot produktów dla całej inwentaryzacji.</summary>
internal sealed class SnapshotLoader(CountStore store, UpsertAdapter adapter, IHostApplicationLifetime lifetime,
    ILogger<SnapshotLoader> logger)
{
    private readonly Lock _gate = new();
    private SnapshotProgress _progress = new();
    private CancellationTokenSource? _cancellation;

    public SnapshotProgress Progress
    {
        get { lock (_gate) return _progress; }
    }

    public void Start() => Begin(startsActivity: true);

    public void Refresh() => Begin(startsActivity: false);

    public InventoryActivity EndActivity()
    {
        lock (_gate)
        {
            _cancellation?.Cancel();
            return store.EndActivity();
        }
    }

    private void Begin(bool startsActivity)
    {
        lock (_gate)
        {
            var activity = store.Activity();
            if (startsActivity && activity.Active)
                return;
            if (_progress.Running)
                throw new WorkflowException("Trwa już pobieranie produktów i stanów.", 409);
            Guid? activityId = startsActivity ? null : CountStore.RequireActivity(activity);
            _progress = new(Running: true, Starting: startsActivity);
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            var cancellation = _cancellation;
            _ = Task.Run(() => Load(activityId, cancellation));
        }
    }

    private async Task Load(Guid? activityId, CancellationTokenSource cancellation)
    {
        string? error = null;
        try
        {
            var snapshots = await adapter.ReadSnapshots((loaded, total) =>
            {
                lock (_gate)
                    _progress = _progress with { Loaded = Math.Max(loaded, _progress.Loaded), Total = total };
            }, cancellation.Token);
            if (activityId is { } id)
                store.ReplaceSnapshots(id, snapshots);
            else
                store.StartActivity(snapshots);
        }
        catch (WorkflowException ex)
        {
            error = ex.Message;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            error = "Przerwano pobieranie produktów i stanów.";
        }
        catch (Exception ex)
        {
            logger.LogWarning("Nie udało się pobrać produktów i stanów ({ExceptionType}).", ex.GetType().Name);
            error = ex is HttpRequestException or JsonException or OperationCanceledException
                ? "Nie udało się pobrać produktów i stanów z Upsert API. Spróbuj ponownie."
                : "Nie udało się zapisać produktów i stanów. Spróbuj ponownie.";
        }
        finally
        {
            lock (_gate)
            {
                _progress = _progress with { Running = false, Error = error };
                _cancellation = null;
            }
            cancellation.Dispose();
        }
    }
}
