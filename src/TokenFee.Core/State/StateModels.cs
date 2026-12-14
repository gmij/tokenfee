namespace TokenFee.Core.State;

public sealed class AppState
{
    public Dictionary<string, SiteState> Sites { get; set; } = new();
    public Dictionary<string, ConnectionState> Connections { get; set; } = new();
    public List<FxVersionState> FxVersions { get; set; } = new();
    public List<ProbeSnapshotState> ProbeSnapshots { get; set; } = new();
    public List<AssignmentState> Assignments { get; set; } = new();
    public List<PriceVersionState> PriceVersions { get; set; } = new();
    public List<SyncVersionState> SyncVersions { get; set; } = new();
    public Dictionary<string, UsageEventState> UsageEvents { get; set; } = new();
    public List<EvidenceState> Evidence { get; set; } = new();
    public Dictionary<string, StatementState> Statements { get; set; } = new();
    public List<LedgerEntryState> LedgerEntries { get; set; } = new();
    public List<AdjustmentState> Adjustments { get; set; } = new();
    public Dictionary<string, IdempotencyRecordState> Idempotency { get; set; } = new();
    public int StatementCounter { get; set; }
    public int SyncCounter { get; set; }
}

public sealed class SiteState
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string PlatformType { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed class ConnectionState
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Name { get; set; } = "";
    public AuthMode AuthMode { get; set; }
    public string Credential { get; set; } = "";
    public string? PrincipalRef { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset? LastProbeAt { get; set; }
    public bool? LastProbeAvailable { get; set; }
}

public sealed class FxVersionState
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string BaseCurrency { get; set; } = "USD";
    public string QuoteCurrency { get; set; } = "CNY";
    public decimal Rate { get; set; }
    public DateTimeOffset EffectiveFrom { get; set; }
    public string Source { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class ProbeSnapshotState
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string ConnectionId { get; set; } = "";
    public DateTimeOffset ProbedAt { get; set; }
    public bool AdapterAvailable { get; set; }
    public bool Available { get; set; }
    public string Platform { get; set; } = "";
    public AuthMode AuthMode { get; set; }
    public string? PrincipalRef { get; set; }
    public string? Version { get; set; }
    public MeterSnapshot? Meter { get; set; }
    public List<CapabilityState> Capabilities { get; set; } = new();
    public List<SourceErrorInfo> Errors { get; set; } = new();
    public int Sequence { get; set; }
}

public sealed class AssignmentState
{
    public string Id { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string AccountRef { get; set; } = "";
    public string? KeyId { get; set; }
    public DateTimeOffset ValidFrom { get; set; }
    public DateTimeOffset? ValidTo { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed class PriceVersionState
{
    public string Id { get; set; } = "";
    public string PartyId { get; set; } = "";
    public string Layer { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Group { get; set; } = "";
    public string Model { get; set; } = "";
    public string Basis { get; set; } = "";
    public decimal Factor { get; set; }
    public string FxPolicy { get; set; } = "";
    public decimal? FxRate { get; set; }
    public string? SiteFxVersionId { get; set; }
    public string? FxSource { get; set; }
    public decimal? ResolvedFxRate { get; set; }
    public DateTimeOffset ValidFrom { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed class SyncVersionState
{
    public string Id { get; set; } = "";
    public int Sequence { get; set; }
    public string ConnectionId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public string Status { get; set; } = "";
    public string Coverage { get; set; } = "";
    public List<string> CoverageNotes { get; set; } = new();
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int EventCount { get; set; }
    public int InsertedCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class UsageEventState
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string ConnectionId { get; set; } = "";
    public string SyncVersionId { get; set; } = "";
    public string? SourceRecordId { get; set; }
    public string DedupKey { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public int DuplicateOrdinal { get; set; }
    public string AccountRef { get; set; } = "";
    public string? KeyRef { get; set; }
    public string? Group { get; set; }
    public string? Model { get; set; }
    public UsageEventKind Kind { get; set; }
    public DateTimeOffset EventTime { get; set; }
    public MeasuredCharge? Charge { get; set; }
    public decimal? StandardUsdAmount { get; set; }
    public decimal? Multiplier { get; set; }
    public string? BillingSource { get; set; }
    public bool NeedsReview { get; set; }
    public string? ReviewReason { get; set; }
    public string SyncStatus { get; set; } = "published";
    public string? EvidenceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class EvidenceState
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string ConnectionId { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class StatementLineState
{
    public string EventId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string AccountRef { get; set; } = "";
    public string? KeyRef { get; set; }
    public string? Group { get; set; }
    public string? Model { get; set; }
    public string EventKind { get; set; } = "consume";
    public DateTimeOffset EventTime { get; set; }
    public string Basis { get; set; } = "";
    public decimal Factor { get; set; }
    public string FxPolicy { get; set; } = "";
    public decimal FxRate { get; set; }
    public string FxRateSource { get; set; } = "";
    public string? FxVersionId { get; set; }
    public string? FxSnapshotId { get; set; }
    public string PriceVersionId { get; set; } = "";
    public decimal? Quantity { get; set; }
    public decimal? UnitsPerCurrency { get; set; }
    public decimal? StandardUsd { get; set; }
    public decimal? BaseUsd { get; set; }
    public decimal? Multiplier { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "CNY";
    public string Formula { get; set; } = "";
}

public sealed class StatementBlockerState
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public string? EventId { get; set; }
    public string? SiteId { get; set; }
    public string? Detail { get; set; }
}

public sealed class StatementState
{
    public string Id { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string Direction { get; set; } = "";
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public int Revision { get; set; } = 1;
    public string Status { get; set; } = "draft";
    public string Currency { get; set; } = "CNY";
    public decimal TotalAmount { get; set; }
    public List<StatementLineState> Lines { get; set; } = new();
    public List<StatementBlockerState> Blockers { get; set; } = new();
    public List<string> ExcludedSettledEventIds { get; set; } = new();
    public List<string>? SiteFilter { get; set; }
    public List<string>? GroupFilter { get; set; }
    public string Coverage { get; set; } = "complete";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public string? StatementNo { get; set; }
    public string? Basis { get; set; }
    public string? ConfirmedBy { get; set; }
}

public sealed class LedgerEntryState
{
    public string Id { get; set; } = "";
    public string StatementId { get; set; } = "";
    public string StatementNo { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string Direction { get; set; } = "";
    public string EventId { get; set; } = "";
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "CNY";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AdjustmentState
{
    public string Id { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string? EventId { get; set; }
    public string? StatementId { get; set; }
    public string? CustomerId { get; set; }
    public string Kind { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Status { get; set; } = "pending";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class IdempotencyRecordState
{
    public string Scope { get; set; } = "";
    public string Key { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public int StatusCode { get; set; }
    public string ResponseBody { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
