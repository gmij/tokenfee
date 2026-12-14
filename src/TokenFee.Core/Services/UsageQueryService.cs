using TokenFee.Core.Persistence;
using TokenFee.Core.State;

namespace TokenFee.Core.Services;

public sealed record UsageQueryInput(
    string? CustomerId, string? SiteId, string? Group, string? Model, string? EventKind,
    DateTimeOffset? From, DateTimeOffset? To, string? Cursor, int? Limit);

public sealed record UsageItem(UsageEventState Event, string? CustomerId);

public sealed record UsageSiteCoverage(
    string SiteId, string Status, bool AdapterAvailable, DateTimeOffset? LastSuccessAt, string? Reason,
    bool SiteComplete = false, IReadOnlyList<string>? ProvenAccounts = null);

public sealed class UsageQueryResult
{
    public List<UsageItem> Items { get; set; } = new();
    public string? NextCursor { get; set; }
    public string CoverageStatus { get; set; } = "no_data";
    public List<UsageSiteCoverage> Sites { get; set; } = new();
    public DateTimeOffset AsOf { get; set; }
}

public sealed class UsageQueryService
{
    private readonly BillingStore _store;
    private readonly AdapterRegistry _registry;
    private readonly IClock _clock;

    public UsageQueryService(BillingStore store, AdapterRegistry registry, IClock clock)
    {
        _store = store;
        _registry = registry;
        _clock = clock;
    }

    public static UsageSiteCoverage ComputeSiteCoverage(AppState state, AdapterRegistry registry, SiteState site, DateTimeOffset? from, DateTimeOffset? to)
    {
        var descriptor = registry.GetDescriptor(site.PlatformType);
        if (descriptor.Status != AdapterStatus.Available)
        {
            return new UsageSiteCoverage(site.Id, "unavailable", false, null, descriptor.Reason, false, Array.Empty<string>());
        }

        var versions = state.SyncVersions.Where(v => v.SiteId == site.Id).ToList();
        var lastSuccess = versions.Where(v => v.Status == "published").OrderByDescending(v => v.Sequence).Select(v => (DateTimeOffset?)v.CreatedAt).FirstOrDefault();

        bool IsAdminConnection(string connectionId) =>
            state.Connections.TryGetValue(connectionId, out var c) && c.AuthMode == AuthMode.Admin;
        string? PersonalAccount(string connectionId) =>
            state.Connections.TryGetValue(connectionId, out var c) && c.AuthMode == AuthMode.Personal && !string.IsNullOrWhiteSpace(c.PrincipalRef)
                ? c.PrincipalRef
                : null;

        var hasWindow = from != null && to != null;
        // Versions that can say anything about the requested window.
        var scopeVersions = hasWindow
            ? versions.Where(v => v.From < to!.Value && from!.Value < v.To).ToList()
            : versions;
        bool Covers(SyncVersionState v) => !hasWindow || (v.From <= from!.Value && v.To >= to!.Value);
        var anyPublished = scopeVersions.Any(v => v.Status == "published");

        // Only a complete published sync of a site-wide admin connection covering the whole window proves the
        // whole site. Personal connections prove just their own account, and an admin sync covering only part
        // of the window leaves the rest unproven: both are partial coverage.
        var siteComplete = scopeVersions.Any(v => v.Status == "published" && Covers(v) && IsAdminConnection(v.ConnectionId));
        var provenAccounts = scopeVersions
            .Where(v => v.Status == "published" && Covers(v) && !IsAdminConnection(v.ConnectionId))
            .Select(v => PersonalAccount(v.ConnectionId))
            .Where(a => a != null)
            .Select(a => a!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(a => a, StringComparer.Ordinal)
            .ToList();

        string status;
        if (siteComplete)
        {
            status = "complete";
        }
        else if (anyPublished)
        {
            status = "partial";
        }
        else if (scopeVersions.Any(v => v.Status == "preview"))
        {
            status = "unverifiable";
        }
        else
        {
            status = "no_data";
        }
        return new UsageSiteCoverage(site.Id, status, true, lastSuccess, null, siteComplete, provenAccounts);
    }

    public static string CombineCoverage(IReadOnlyList<UsageSiteCoverage> sites)
    {
        if (sites.Count == 0)
        {
            return "no_data";
        }
        if (sites.Any(s => s.Status == "unavailable"))
        {
            return "unavailable";
        }
        if (sites.Any(s => s.Status == "unverifiable"))
        {
            return "unverifiable";
        }
        var complete = sites.Count(s => s.Status == "complete");
        var noData = sites.Count(s => s.Status == "no_data");
        if (sites.Any(s => s.Status == "partial") || (complete > 0 && noData > 0 && complete < sites.Count))
        {
            return "partial";
        }
        if (complete > 0)
        {
            return "complete";
        }
        return "no_data";
    }

    public async Task<UsageQueryResult> QueryAsync(UsageQueryInput input, CancellationToken ct = default)
    {
        var from = input.From?.ToUniversalTime();
        var to = input.To?.ToUniversalTime();
        if (from != null && to != null && from.Value >= to.Value)
        {
            throw new DomainException(400, "validation_error", "from must be earlier than to.", new { field = "from" });
        }
        var eventKind = input.EventKind?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(eventKind) && eventKind is not ("consume" or "refund" or "other"))
        {
            throw new DomainException(400, "validation_error", "eventKind must be consume, refund or other.", new { field = "eventKind" });
        }
        var limit = input.Limit ?? 50;
        if (limit < 1 || limit > 200)
        {
            throw new DomainException(400, "validation_error", "limit must be between 1 and 200.", new { field = "limit" });
        }
        var customerId = string.IsNullOrWhiteSpace(input.CustomerId) ? null : input.CustomerId!.Trim();
        var siteFilter = string.IsNullOrWhiteSpace(input.SiteId) ? null : input.SiteId!.Trim();
        var groupFilter = string.IsNullOrWhiteSpace(input.Group) ? null : input.Group;
        var modelFilter = string.IsNullOrWhiteSpace(input.Model) ? null : input.Model;
        var now = _clock.UtcNow.ToUniversalTime();

        return await _store.ReadAsync(state =>
        {
            List<SiteState> sites;
            if (siteFilter != null)
            {
                if (!state.Sites.TryGetValue(siteFilter, out var only))
                {
                    throw new DomainException(404, "not_found", "Site was not found.");
                }
                sites = new List<SiteState> { only };
            }
            else if (customerId != null)
            {
                var siteIds = state.Assignments.Where(a => a.CustomerId == customerId).Select(a => a.SiteId).Distinct().ToList();
                sites = state.Sites.Values.Where(s => siteIds.Contains(s.Id)).ToList();
            }
            else
            {
                sites = state.Sites.Values.ToList();
            }
            var siteIdsInScope = sites.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

            var candidates = state.UsageEvents.Values
                .Where(e => siteIdsInScope.Contains(e.SiteId))
                .Where(e => groupFilter == null || e.Group == groupFilter)
                .Where(e => modelFilter == null || e.Model == modelFilter)
                .Where(e => from == null || e.EventTime >= from.Value)
                .Where(e => to == null || e.EventTime < to.Value)
                .Where(e => string.IsNullOrEmpty(eventKind) || EventKindName(e.Kind) == eventKind)
                .OrderBy(e => e.EventTime).ThenBy(e => e.Id, StringComparer.Ordinal)
                .Select(e => new UsageItem(e, ServiceHelpers.AttributeCustomer(state, e.SiteId, e.AccountRef, e.KeyRef, e.EventTime)))
                .Where(i => customerId == null || i.CustomerId == customerId)
                .ToList();

            int start = 0;
            if (!string.IsNullOrWhiteSpace(input.Cursor))
            {
                var idx = candidates.FindIndex(i => i.Event.Id == input.Cursor);
                if (idx < 0)
                {
                    throw new DomainException(400, "invalid_cursor", "The cursor does not identify a returned item.", new { field = "cursor" });
                }
                start = idx + 1;
            }
            var page = candidates.Skip(start).Take(limit).ToList();
            string? nextCursor = start + limit < candidates.Count && page.Count > 0 ? page[^1].Event.Id : null;

            var coverage = sites.Select(s => ComputeSiteCoverage(state, _registry, s, from, to)).ToList();
            return new UsageQueryResult
            {
                Items = page,
                NextCursor = nextCursor,
                Sites = coverage,
                CoverageStatus = CombineCoverage(coverage),
                AsOf = now
            };
        }, ct);
    }

    public static string EventKindName(UsageEventKind kind) => kind switch
    {
        UsageEventKind.Consume => "consume",
        UsageEventKind.Refund => "refund",
        _ => "other"
    };
}
