namespace Upsert.Inwentaryzacja;

internal sealed class InventoryOptions
{
    public bool Demo { get; set; }
    public int CollectorPort { get; set; }
    public int ManagerPort { get; set; }
    public string AdapterUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string? DataPath { get; set; }
    public int ProductPageSize { get; set; } = 100;
    public Guid? CountConfigurationId { get; set; }
}

internal sealed record Warehouse(int Id, string Symbol, string Name);
internal sealed record AdapterConnection(string? ApiKey);
internal sealed record Product(int Id, string Sku, string Name, string? Ean, string? Unit, decimal Expected);
internal sealed record Snapshot(Warehouse Warehouse, DateTimeOffset TakenAt, Product[] Products);
internal sealed record SnapshotProgress(bool Running = false, bool Starting = false, int Loaded = 0, int Total = 0,
    string? Error = null);
internal sealed record SnapshotInfo(DateTimeOffset? TakenAt, int Products);
internal sealed record StartCount(string? Author, int WarehouseId);
internal sealed record InventoryActivity(Guid? Id = null, DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null)
{
    public bool Active => Id is not null && EndedAt is null;
}
internal sealed record DeleteCount(bool DeleteInErp);
internal sealed record ErpCount(int? Id, string Number);
internal sealed record Change(Guid Id, int? ProductId, string? Location, decimal? Quantity, bool Increment,
    string? PrivateNote = null, Guid? ReviewId = null);
internal sealed record Line(int ProductId, string Location, decimal Quantity);
internal sealed record ReviewTarget(int ProductId, string Location);
internal sealed record ReviewRequest(Guid Id, string Kind, ReviewTarget[] Targets, DateTimeOffset RequestedAt);
internal sealed record CountState(Guid Id, string Author, string Status, string Location, List<Line> Lines,
    DateTimeOffset CreatedAt, string? ManagerNote = null, string? DocumentNumber = null,
    string? ExportError = null, string? ExportPayload = null, string[]? Locations = null,
    ReviewRequest? Review = null, string? PrivateNote = null, Guid? ActivityId = null, int? ErpId = null)
{
    public bool RequiresReview() => Status is "returned" or "recheck";

    public IEnumerable<string> KnownLocations() =>
        (Locations ?? []).Concat(Lines.Select(line => line.Location)).Append(Location)
            .Where(location => location.Length > 0).Distinct(StringComparer.Ordinal);
}

internal sealed record CountReview(CountState State, Warehouse Warehouse, DateTimeOffset TakenAt,
    IReadOnlyList<ReviewLine> Lines);
internal sealed record ReviewLine(int ProductId, string Sku, string Name, string? Unit, decimal Quantity,
    decimal Expected, decimal Difference);
internal sealed record ReturnCount(string? Reason, string? Kind = null, ReviewTarget?[]? Targets = null,
    Guid? PreviousReviewId = null);
internal sealed record SubmitCount(Guid? ReviewId);
internal sealed record ExportCounts(Guid[]? Ids);
internal sealed record ExportResult(Guid Id, string? Number, string? Error);
internal sealed class WorkflowException(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}
