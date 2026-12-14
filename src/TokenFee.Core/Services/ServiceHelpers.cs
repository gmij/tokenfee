using TokenFee.Core.State;

namespace TokenFee.Core.Services;

public sealed class TokenFeeOptions
{
    public TimeSpan PreviewTtl { get; set; } = TimeSpan.FromMinutes(30);
    public string DefaultOperator { get; set; } = "platform-admin";
    public const decimal DefaultSiteFxRate = 7m;
}

public static class Ids
{
    public static string New(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..16];
}

public static class ServiceHelpers
{
    public static string RequireText(string? value, string field, int statusCode = 400)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainException(statusCode, "validation_error", $"{field} is required.", new { field });
        }
        return value.Trim();
    }

    public static DateTimeOffset NormalizeUtc(DateTimeOffset value) => value.ToUniversalTime();

    public static ProbeSnapshotState? LatestProbe(AppState state, string connectionId)
    {
        return state.ProbeSnapshots
            .Where(s => s.ConnectionId == connectionId)
            .OrderByDescending(s => s.Sequence)
            .FirstOrDefault();
    }

    public static ProbeSnapshotState? LatestProbeForSiteAtOrBefore(AppState state, string siteId, DateTimeOffset at)
    {
        return state.ProbeSnapshots
            .Where(s => s.SiteId == siteId && s.ProbedAt <= at && s.Meter != null && s.Meter.SourceFxRate != null && s.Meter.SourceFxRate > 0)
            .OrderByDescending(s => s.ProbedAt)
            .ThenByDescending(s => s.Sequence)
            .FirstOrDefault();
    }

    public static FxVersionState? ResolveSiteFx(AppState state, string siteId, DateTimeOffset at)
    {
        return state.FxVersions
            .Where(v => v.SiteId == siteId && v.EffectiveFrom <= at)
            .OrderByDescending(v => v.EffectiveFrom)
            .FirstOrDefault();
    }

    public static string? AttributeCustomer(AppState state, string siteId, string accountRef, string? keyRef, DateTimeOffset at)
    {
        var active = state.Assignments
            .Where(a => a.SiteId == siteId && a.AccountRef == accountRef && a.ValidFrom <= at && (a.ValidTo == null || at < a.ValidTo.Value))
            .ToList();
        if (keyRef != null)
        {
            var byKey = active.FirstOrDefault(a => a.KeyId == keyRef);
            if (byKey != null)
            {
                return byKey.CustomerId;
            }
            return active.FirstOrDefault(a => a.KeyId == null)?.CustomerId;
        }
        return active.FirstOrDefault(a => a.KeyId == null)?.CustomerId;
    }

    public static PriceVersionState? ResolvePrice(AppState state, string partyId, string layer, string siteId, string group, string model, DateTimeOffset at)
    {
        var candidates = state.PriceVersions
            .Where(p => p.PartyId == partyId && p.Layer == layer && p.SiteId == siteId && p.Group == group
                        && (p.Model == model || p.Model == "*") && p.ValidFrom <= at)
            .ToList();
        return candidates
            .OrderByDescending(p => p.Model == model ? 1 : 0)
            .ThenByDescending(p => p.ValidFrom)
            .ThenByDescending(p => p.CreatedAt)
            .FirstOrDefault();
    }

    public static CapabilityStatus? GetCapability(IReadOnlyList<CapabilityState>? capabilities, string name)
    {
        return capabilities?.FirstOrDefault(c => c.Name == name)?.Status;
    }

    public static string CapabilitySummary(IReadOnlyList<CapabilityState>? capabilities, string name)
    {
        var status = GetCapability(capabilities, name);
        return status?.ToString() ?? "missing";
    }

    public static bool Overlaps(DateTimeOffset aFrom, DateTimeOffset? aTo, DateTimeOffset bFrom, DateTimeOffset? bTo)
    {
        var aEnd = aTo ?? DateTimeOffset.MaxValue;
        var bEndValue = bTo ?? DateTimeOffset.MaxValue;
        return aFrom < bEndValue && bFrom < aEnd;
    }

    public static SourceErrorInfo? FindError(IReadOnlyList<SourceErrorInfo> errors, SourceErrorCode code)
    {
        return errors.FirstOrDefault(e => e.Code == code);
    }
}
