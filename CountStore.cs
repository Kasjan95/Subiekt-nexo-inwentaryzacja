using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace Upsert.Inwentaryzacja;

internal sealed class CountStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;
    private readonly IMemoryCache _cache;

    public CountStore(InventoryOptions options, IMemoryCache cache)
    {
        _cache = cache;
        SQLitePCL.Batteries_V2.Init();
        var folder = options.DataPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Upsert", "Inwentaryzacja");
        Directory.CreateDirectory(folder);
        var file = options.Demo ? "demo.db" : "inventory.db";
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, file) }.ToString();
        using var db = Open();
        using var command = Command(db, null, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS counts (
                id TEXT PRIMARY KEY, device TEXT NOT NULL, state TEXT NOT NULL, snapshot TEXT NOT NULL,
                status TEXT NOT NULL, created TEXT NOT NULL, warehouse TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS counts_device ON counts(device, created);
            CREATE TABLE IF NOT EXISTS applied_changes (
                count_id TEXT NOT NULL, change_id TEXT NOT NULL, PRIMARY KEY (count_id, change_id)
            );
            CREATE TABLE IF NOT EXISTS inventory_activity (id INTEGER PRIMARY KEY CHECK (id = 1), state TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS activity_snapshots (
                warehouse_id INTEGER PRIMARY KEY, activity_id TEXT NOT NULL, warehouse TEXT NOT NULL,
                snapshot TEXT NOT NULL, taken TEXT NOT NULL, products INTEGER NOT NULL
            );
            """);
        command.ExecuteNonQuery();
    }

    public InventoryActivity Activity()
    {
        using var db = Open();
        return ReadActivity(db, null);
    }

    public InventoryActivity StartActivity(IReadOnlyList<Snapshot> snapshots)
    {
        var rows = SnapshotRows(snapshots);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var state = ReadActivity(db, transaction);
        if (state.Active)
            return state;
        state = new InventoryActivity(Guid.NewGuid(), DateTimeOffset.UtcNow);
        SaveActivity(db, transaction, state);
        SaveSnapshots(db, transaction, state.Id!.Value, rows);
        transaction.Commit();
        return state;
    }

    public InventoryActivity EndActivity()
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var state = ReadActivity(db, transaction);
        if (!state.Active)
            return state;
        state = state with { EndedAt = DateTimeOffset.UtcNow };
        SaveActivity(db, transaction, state);
        transaction.Commit();
        return state;
    }

    public void ReplaceSnapshots(Guid activityId, IReadOnlyList<Snapshot> snapshots)
    {
        var rows = SnapshotRows(snapshots);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        RequireActivity(ReadActivity(db, transaction), activityId);
        SaveSnapshots(db, transaction, activityId, rows);
        transaction.Commit();
    }

    public SnapshotInfo SnapshotInfo()
    {
        using var db = Open();
        if (ReadActivity(db, null) is not { Active: true, Id: { } activityId })
            return new(null, 0);
        using var command = Command(db, null,
            "SELECT taken, products FROM activity_snapshots WHERE activity_id = $activity LIMIT 1",
            ("$activity", Key(activityId)));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new(DateTimeOffset.Parse(reader.GetString(0), CultureInfo.InvariantCulture), reader.GetInt32(1))
            : new(null, 0);
    }

    public Warehouse[] Warehouses()
    {
        using var db = Open();
        var activityId = RequireActivity(ReadActivity(db, null));
        using var command = Command(db, null,
            "SELECT warehouse FROM activity_snapshots WHERE activity_id = $activity ORDER BY rowid",
            ("$activity", Key(activityId)));
        using var reader = command.ExecuteReader();
        var warehouses = new List<Warehouse>();
        while (reader.Read())
            warehouses.Add(Parse<Warehouse>(reader.GetString(0)));
        return warehouses.Count > 0 ? warehouses.ToArray() : throw MissingSnapshot();
    }

    public CountState Create(string device, string author, int warehouseId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var activityId = RequireActivity(ReadActivity(db, transaction));
        var (snapshot, content) = ReadActivitySnapshot(db, transaction, activityId, warehouseId);
        var state = new CountState(Guid.NewGuid(), author, "draft", "", [], DateTimeOffset.UtcNow, ActivityId: activityId);
        using var command = Command(db, transaction, """
            INSERT INTO counts (id, device, state, snapshot, status, created, warehouse)
            VALUES ($id, $device, $state, $snapshot, $status, $created, $warehouse)
            """, ("$id", Key(state.Id)), ("$device", device), ("$state", Serialize(state)),
            ("$snapshot", content), ("$status", state.Status),
            ("$created", state.CreatedAt.ToString("O")), ("$warehouse", snapshot.Warehouse.Symbol));
        command.ExecuteNonQuery();
        transaction.Commit();
        Cache(state.Id, snapshot);
        return state;
    }

    public object[] List(string? device, string? author = null)
    {
        using var db = Open();
        using var command = device is null
            ? Command(db, null, "SELECT state, warehouse FROM counts ORDER BY created DESC")
            : Command(db, null, "SELECT state, warehouse FROM counts WHERE device = $device ORDER BY created DESC",
                ("$device", device));
        using var reader = command.ExecuteReader();
        var results = new List<object>();
        while (reader.Read())
        {
            var state = Parse<CountState>(reader.GetString(0));
            if (author is not null && !string.Equals(state.Author, author, StringComparison.OrdinalIgnoreCase))
                continue;
            results.Add(new
            {
                state.Id, state.Author, state.Status, state.CreatedAt, state.DocumentNumber, state.ActivityId,
                Warehouse = reader.GetString(1), Positions = state.Lines.Select(l => l.ProductId).Distinct().Count(),
                Review = device is not null && state.RequiresReview() ? state.Review : null
            });
        }
        return results.ToArray();
    }

    public CountState Get(Guid id, string? device = null)
    {
        using var db = Open();
        return ReadState(db, null, id, device);
    }

    public Snapshot GetSnapshot(Guid id)
    {
        if (_cache.TryGetValue<Snapshot>(id, out var cached) && cached is not null)
            return cached;
        using var db = Open();
        using var command = Command(db, null, "SELECT snapshot FROM counts WHERE id = $id", ("$id", Key(id)));
        var snapshot = command.ExecuteScalar() is string content ? Parse<Snapshot>(content) : throw NotFound();
        Cache(id, snapshot);
        return snapshot;
    }

    public CountState Change(Guid id, string device, Change change)
    {
        _ = Get(id, device);
        var snapshot = GetSnapshot(id);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var state = ReadState(db, transaction, id, device);
        using var add = Command(db, transaction, """
            INSERT OR IGNORE INTO applied_changes (count_id, change_id) VALUES ($id, $change)
            """, ("$id", Key(id)), ("$change", Key(change.Id)));
        if (add.ExecuteNonQuery() == 0)
            return state;
        var activityId = RequireActivity(ReadActivity(db, transaction), state.ActivityId);
        state = state with { ActivityId = activityId };
        RequireEditable(state);
        RequireReviewVersion(state, change.ReviewId);

        if (change.PrivateNote is not null)
        {
            if (change.ProductId is not null || change.Location is not null || change.Quantity is not null || change.Increment)
                throw new WorkflowException("Uwagi zapisz osobno.");
            state = state with { PrivateNote = Checks.PrivateNote(change.PrivateNote) };
            Save(db, transaction, state);
            transaction.Commit();
            return state;
        }

        var location = Checks.Location(change.Location);
        var locations = state.KnownLocations().ToList();
        if (location.Length > 0 && !locations.Contains(location, StringComparer.Ordinal))
            locations.Add(location);
        state = state with { Locations = locations.ToArray() };
        if (change.ProductId is { } productId)
        {
            if (state.Review is { Targets.Length: > 0 } review &&
                !review.Targets.Contains(new ReviewTarget(productId, location)))
                throw new WorkflowException("Ta pozycja nie została wskazana do ponownego sprawdzenia.", 409);
            if (!snapshot.Products.Any(p => p.Id == productId))
                throw new WorkflowException("Towar nie należy do katalogu spisu.", 409);
            var index = state.Lines.FindIndex(l => l.ProductId == productId && l.Location == location);
            var amount = change.Increment ? (index < 0 ? 1 : state.Lines[index].Quantity + 1) : change.Quantity;
            if (amount is not null && (amount < 0 || amount > 999999999 || decimal.Round(amount.Value, 4) != amount))
                throw new WorkflowException("Wpisz ilość od 0 do 999 999 999 z maksymalnie 4 miejscami po przecinku.");
            if (index >= 0)
                state.Lines.RemoveAt(index);
            if (amount is { } quantity)
                state.Lines.Add(new(productId, location, quantity));
        }
        else
        {
            state = state with { Location = location };
        }
        Save(db, transaction, state);
        transaction.Commit();
        return state;
    }

    public CountState Update(Guid id, string? device, Func<CountState, CountState> update, bool requireActivity = false)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var original = ReadState(db, transaction, id, device);
        if (requireActivity)
            original = original with { ActivityId = RequireActivity(ReadActivity(db, transaction), original.ActivityId) };
        var state = update(original);
        Save(db, transaction, state);
        transaction.Commit();
        return state;
    }

    public static void RequireEditable(CountState state)
    {
        if (state.Status != "draft" && !state.RequiresReview())
            throw new WorkflowException("Ten spis jest już przekazany kierownikowi.", 409);
    }

    public void Delete(Guid id)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = Command(db, transaction, """
            DELETE FROM applied_changes WHERE count_id = $id;
            DELETE FROM counts WHERE id = $id;
            """, ("$id", Key(id)));
        command.ExecuteNonQuery();
        transaction.Commit();
        _cache.Remove(id);
    }

    public static Guid RequireActivity(InventoryActivity activity, Guid? expectedId = null)
    {
        if (!activity.Active || activity.Id is not Guid id)
            throw new WorkflowException("Inwentaryzacja jest nieaktywna. Poczekaj na kierownika.", 409);
        if (expectedId is Guid expected && id != expected)
            throw new WorkflowException("Spis należy do zakończonej inwentaryzacji.", 409);
        return id;
    }

    public static void RequireReviewVersion(CountState state, Guid? reviewId)
    {
        if (state.Review?.Id != reviewId)
            throw new WorkflowException("Zlecenie sprawdzenia zmieniło się. Otwórz ponownie aktualny spis.", 409);
    }

    private void Cache(Guid id, Snapshot snapshot) =>
        _cache.Set(id, snapshot, TimeSpan.FromMinutes(10));

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private static CountState ReadState(SqliteConnection db, SqliteTransaction? transaction, Guid id, string? device)
    {
        using var command = Command(db, transaction,
            "SELECT state FROM counts WHERE id = $id AND ($device IS NULL OR device = $device)",
            ("$id", Key(id)), ("$device", device));
        return command.ExecuteScalar() is string content ? Parse<CountState>(content) : throw NotFound();
    }

    private static InventoryActivity ReadActivity(SqliteConnection db, SqliteTransaction? transaction)
    {
        using var command = Command(db, transaction, "SELECT state FROM inventory_activity WHERE id = 1");
        return command.ExecuteScalar() is string content ? Parse<InventoryActivity>(content) : new();
    }

    private static void SaveActivity(SqliteConnection db, SqliteTransaction transaction, InventoryActivity state)
    {
        using var command = Command(db, transaction, """
            INSERT INTO inventory_activity (id, state) VALUES (1, $state)
            ON CONFLICT(id) DO UPDATE SET state = excluded.state
            """, ("$state", Serialize(state)));
        command.ExecuteNonQuery();
    }

    private static (Snapshot Snapshot, string Content)[] SnapshotRows(IReadOnlyList<Snapshot> snapshots) =>
        snapshots.Select(snapshot => (snapshot, Serialize(snapshot))).ToArray();

    private static void SaveSnapshots(SqliteConnection db, SqliteTransaction transaction, Guid activityId,
        (Snapshot Snapshot, string Content)[] rows)
    {
        using var clear = Command(db, transaction, "DELETE FROM activity_snapshots");
        clear.ExecuteNonQuery();
        foreach (var (snapshot, content) in rows)
        {
            using var command = Command(db, transaction, """
                INSERT INTO activity_snapshots (warehouse_id, activity_id, warehouse, snapshot, taken, products)
                VALUES ($id, $activity, $warehouse, $snapshot, $taken, $products)
                """, ("$id", snapshot.Warehouse.Id), ("$activity", Key(activityId)),
                ("$warehouse", Serialize(snapshot.Warehouse)), ("$snapshot", content),
                ("$taken", snapshot.TakenAt.ToString("O")), ("$products", snapshot.Products.Length));
            command.ExecuteNonQuery();
        }
    }

    private static (Snapshot Snapshot, string Content) ReadActivitySnapshot(SqliteConnection db,
        SqliteTransaction transaction, Guid activityId, int warehouseId)
    {
        using var command = Command(db, transaction, """
            SELECT warehouse_id, snapshot FROM activity_snapshots WHERE activity_id = $activity
            ORDER BY warehouse_id = $warehouse DESC LIMIT 1
            """, ("$activity", Key(activityId)), ("$warehouse", warehouseId));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw MissingSnapshot();
        if (reader.GetInt32(0) != warehouseId)
            throw new WorkflowException("Nie znaleziono wybranego magazynu.", 404);
        var content = reader.GetString(1);
        return (Parse<Snapshot>(content), content);
    }

    private static void Save(SqliteConnection db, SqliteTransaction transaction, CountState state)
    {
        using var command = Command(db, transaction, """
            UPDATE counts SET state = $state, status = $status WHERE id = $id
            """, ("$state", Serialize(state)), ("$status", state.Status), ("$id", Key(state.Id)));
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static WorkflowException MissingSnapshot() =>
        new("Brak pobranych produktów. Kierownik musi wybrać w panelu Aktualizuj stany.", 409);
    private static WorkflowException NotFound() => new("Nie znaleziono spisu.", 404);
    private static string Key(Guid id) => id.ToString("N");
    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T Parse<T>(string value) => JsonSerializer.Deserialize<T>(value, Json)!;
}

internal static class Checks
{
    public static string Author(string? value) => Required(value, 120, "Podaj imię i nazwisko.");
    public static string Reason(string? value)
    {
        var reason = value?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500 || HasInvalidTextCharacters(reason))
            throw new WorkflowException("Podaj powód zwrotu w maksymalnie 500 znakach.");
        return reason;
    }
    public static string PrivateNote(string value)
    {
        if (value.Length > 2000 || HasInvalidTextCharacters(value))
            throw new WorkflowException("Uwagi dla kierownika mogą mieć do 2000 znaków.");
        return value.Trim();
    }
    private static bool HasInvalidTextCharacters(string value) =>
        value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'));
    public static string Location(string? value)
    {
        var location = value?.Trim() ?? "";
        if (location.Length > 80 || location.Any(char.IsControl))
            throw new WorkflowException("Lokalizacja może mieć maksymalnie 80 znaków.");
        return location;
    }
    private static string Required(string? value, int maxLength, string message)
    {
        var cleaned = value?.Trim();
        if (string.IsNullOrEmpty(cleaned) || cleaned.Length > maxLength || cleaned.Any(char.IsControl))
            throw new WorkflowException(message);
        return cleaned;
    }
}
