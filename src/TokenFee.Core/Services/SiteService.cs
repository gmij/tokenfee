using TokenFee.Core.Persistence;
using TokenFee.Core.State;

namespace TokenFee.Core.Services;

/// <summary>
/// FxRateSpecified is true only when the caller supplied the fxRate field (including an explicit JSON null).
/// Only an absent field (FxRateSpecified = false) falls back to the onboarding default rate of 7.
/// </summary>
public sealed record SiteCreateInput(string? Name, string? PlatformType, string? BaseUrl, string? FxRate, string Actor, bool FxRateSpecified = true);

public sealed record FxAppendInput(string? Rate, DateTimeOffset? EffectiveFrom, string? Reason, string Actor);

public sealed class SiteService
{
    private readonly BillingStore _store;
    private readonly AdapterRegistry _registry;
    private readonly IClock _clock;

    public SiteService(BillingStore store, AdapterRegistry registry, IClock clock)
    {
        _store = store;
        _registry = registry;
        _clock = clock;
    }

    public async Task<(SiteState Site, FxVersionState Fx)> CreateSiteAsync(SiteCreateInput input, CancellationToken ct = default)
    {
        var name = ServiceHelpers.RequireText(input.Name, "name");
        var platformType = ServiceHelpers.RequireText(input.PlatformType, "platformType").ToLowerInvariant();
        var descriptor = _registry.GetDescriptor(platformType);
        EnsurePlatformAvailable(descriptor);

        var baseUrl = ServiceHelpers.RequireText(input.BaseUrl, "baseUrl");
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new DomainException(400, "validation_error", "baseUrl must be an absolute http or https URL.", new { field = "baseUrl" });
        }
        baseUrl = baseUrl.TrimEnd('/');

        decimal rate;
        string source;
        if (!input.FxRateSpecified)
        {
            // Only a request that omits the fxRate field entirely falls back to the onboarding default.
            rate = TokenFeeOptions.DefaultSiteFxRate;
            source = "onboarding_default";
        }
        else
        {
            // A supplied field must be a positive decimal; explicit null, empty, zero, negative or non-numeric values are rejected.
            if (!DecimalText.TryParsePositive(input.FxRate, out rate))
            {
                throw new DomainException(400, "validation_error", "fxRate must be a decimal greater than 0 when provided; omit the field to use the onboarding default of 7.", new { field = "fxRate" });
            }
            source = "configured";
        }

        var now = _clock.UtcNow.ToUniversalTime();
        var site = new SiteState
        {
            Id = Ids.New("site"),
            Name = name,
            PlatformType = platformType,
            BaseUrl = baseUrl,
            CreatedAt = now,
            CreatedBy = input.Actor
        };
        var fx = new FxVersionState
        {
            Id = Ids.New("fx"),
            SiteId = site.Id,
            BaseCurrency = "USD",
            QuoteCurrency = "CNY",
            Rate = rate,
            EffectiveFrom = now,
            Source = source,
            CreatedBy = input.Actor,
            CreatedAt = now,
            Reason = source == "onboarding_default" ? "Site onboarding default" : "Site onboarding configured rate"
        };

        return await _store.WriteAsync(state =>
        {
            state.Sites[site.Id] = site;
            state.FxVersions.Add(fx);
            return (site, fx);
        }, ct);
    }

    public static void EnsurePlatformAvailable(AdapterDescriptor descriptor)
    {
        if (descriptor.Status == AdapterStatus.Available)
        {
            return;
        }
        string message;
        if (descriptor.Status == AdapterStatus.NotImplemented)
        {
            message = $"Platform '{descriptor.PlatformType}' is not available in this phase; adapter support is planned for a later phase.";
        }
        else if (descriptor.Status == AdapterStatus.Disabled)
        {
            message = $"Platform '{descriptor.PlatformType}' adapter is disabled in this deployment.";
        }
        else
        {
            message = $"Platform '{descriptor.PlatformType}' is not registered.";
        }
        throw new DomainException(422, "platform_not_available", message, new { platformType = descriptor.PlatformType, status = descriptor.Status.ToString(), reason = descriptor.Reason });
    }

    public async Task<FxVersionState> AppendFxVersionAsync(string siteId, FxAppendInput input, CancellationToken ct = default)
    {
        if (!DecimalText.TryParsePositive(input.Rate, out var rate))
        {
            throw new DomainException(400, "validation_error", "rate must be a decimal greater than 0.", new { field = "rate" });
        }
        if (input.EffectiveFrom == null)
        {
            throw new DomainException(400, "validation_error", "effectiveFrom is required.", new { field = "effectiveFrom" });
        }
        var effectiveFrom = input.EffectiveFrom.Value.ToUniversalTime();
        var now = _clock.UtcNow.ToUniversalTime();
        return await _store.WriteAsync(state =>
        {
            if (!state.Sites.ContainsKey(siteId))
            {
                throw new DomainException(404, "not_found", "Site was not found.");
            }
            var existing = state.FxVersions.Where(v => v.SiteId == siteId).OrderByDescending(v => v.EffectiveFrom).FirstOrDefault();
            if (existing != null && effectiveFrom <= existing.EffectiveFrom)
            {
                throw new DomainException(409, "fx_effective_from_not_monotonic", "effectiveFrom must be later than the latest fx version of this site.", new { latestEffectiveFrom = existing.EffectiveFrom });
            }
            var version = new FxVersionState
            {
                Id = Ids.New("fx"),
                SiteId = siteId,
                BaseCurrency = "USD",
                QuoteCurrency = "CNY",
                Rate = rate,
                EffectiveFrom = effectiveFrom,
                Source = "configured",
                CreatedBy = input.Actor,
                CreatedAt = now,
                Reason = input.Reason?.Trim() ?? ""
            };
            state.FxVersions.Add(version);
            return version;
        }, ct);
    }
}
