using TokenFee.Core.Persistence;
using TokenFee.Core.State;

namespace TokenFee.Core.Services;

public sealed record AssignmentCreateInput(string? SiteId, string? AccountId, string? KeyId, DateTimeOffset? ValidFrom, DateTimeOffset? ValidTo, string Actor);

public sealed class AssignmentService
{
    private readonly BillingStore _store;
    private readonly IClock _clock;

    public AssignmentService(BillingStore store, IClock clock)
    {
        _store = store;
        _clock = clock;
    }

    public async Task<AssignmentState> CreateAssignmentAsync(string customerId, AssignmentCreateInput input, CancellationToken ct = default)
    {
        ServiceHelpers.RequireText(customerId, "customerId");
        var siteId = ServiceHelpers.RequireText(input.SiteId, "siteId");
        var accountRef = ServiceHelpers.RequireText(input.AccountId, "accountId");
        var keyId = string.IsNullOrWhiteSpace(input.KeyId) ? null : input.KeyId!.Trim();
        if (input.ValidFrom == null)
        {
            throw new DomainException(400, "validation_error", "validFrom is required.", new { field = "validFrom" });
        }
        var validFrom = input.ValidFrom.Value.ToUniversalTime();
        DateTimeOffset? validTo = input.ValidTo?.ToUniversalTime();
        if (validTo != null && validTo.Value <= validFrom)
        {
            throw new DomainException(400, "validation_error", "validTo must be later than validFrom.", new { field = "validTo" });
        }
        var now = _clock.UtcNow.ToUniversalTime();
        return await _store.WriteAsync(state =>
        {
            if (!state.Sites.ContainsKey(siteId))
            {
                throw new DomainException(404, "not_found", "Site was not found.");
            }
            var overlapping = state.Assignments.Where(a => a.SiteId == siteId && a.AccountRef == accountRef
                && ServiceHelpers.Overlaps(a.ValidFrom, a.ValidTo, validFrom, validTo));
            foreach (var existing in overlapping)
            {
                var sameKeyScope = existing.KeyId == keyId;
                var wholeAccountConflict = existing.KeyId == null || keyId == null;
                if (sameKeyScope || wholeAccountConflict)
                {
                    throw new DomainException(409, "assignment_conflict", "The requested assignment overlaps an existing assignment for the same site/account/key scope.", new { existingAssignmentId = existing.Id, existingCustomerId = existing.CustomerId });
                }
            }
            var assignment = new AssignmentState
            {
                Id = Ids.New("asn"),
                CustomerId = customerId.Trim(),
                SiteId = siteId,
                AccountRef = accountRef,
                KeyId = keyId,
                ValidFrom = validFrom,
                ValidTo = validTo,
                CreatedAt = now,
                CreatedBy = input.Actor
            };
            state.Assignments.Add(assignment);
            return assignment;
        }, ct);
    }
}

public sealed record PriceCreateInput(
    string? PartyId, string? Layer, string? SiteId, string? Group, string? Model, string? Basis,
    string? Factor, string? FxPolicy, string? FxRate, DateTimeOffset? ValidFrom, string Actor);

public sealed class PricingService
{
    private readonly BillingStore _store;
    private readonly IClock _clock;

    public PricingService(BillingStore store, IClock clock)
    {
        _store = store;
        _clock = clock;
    }

    public static readonly string[] Layers = { "sale", "supply", "purchase" };
    public static readonly string[] Bases = { "source_deduction", "standard_price" };
    public static readonly string[] FxPolicies = { "site", "fixed", "follow_source" };

    public async Task<PriceVersionState> PublishPriceAsync(PriceCreateInput input, CancellationToken ct = default)
    {
        var partyId = ServiceHelpers.RequireText(input.PartyId, "partyId");
        var layer = ServiceHelpers.RequireText(input.Layer, "layer").ToLowerInvariant();
        if (!Layers.Contains(layer))
        {
            throw new DomainException(400, "validation_error", "layer must be one of sale, supply, purchase.", new { field = "layer" });
        }
        var siteId = ServiceHelpers.RequireText(input.SiteId, "siteId");
        var group = ServiceHelpers.RequireText(input.Group, "group");
        var model = ServiceHelpers.RequireText(input.Model, "model");
        if (string.IsNullOrWhiteSpace(input.Basis))
        {
            throw new DomainException(422, "basis_required", "basis is required (source_deduction or standard_price).", new { field = "basis" });
        }
        var basis = input.Basis!.Trim().ToLowerInvariant();
        if (!Bases.Contains(basis))
        {
            throw new DomainException(422, "basis_invalid", "basis must be source_deduction or standard_price.", new { field = "basis" });
        }
        if (!DecimalText.TryParse(input.Factor, out var factor) || factor <= 0m)
        {
            throw new DomainException(400, "validation_error", "factor must be a decimal greater than 0.", new { field = "factor" });
        }
        if (basis == "source_deduction" && factor != 1m)
        {
            throw new DomainException(422, "factor_must_be_one", "source_deduction basis requires factor 1 (settlement on source deduction).", new { field = "factor" });
        }
        var fxPolicy = ServiceHelpers.RequireText(input.FxPolicy, "fxPolicy").ToLowerInvariant();
        if (!FxPolicies.Contains(fxPolicy))
        {
            throw new DomainException(400, "validation_error", "fxPolicy must be site, fixed or follow_source.", new { field = "fxPolicy" });
        }
        if (input.ValidFrom == null)
        {
            throw new DomainException(400, "validation_error", "validFrom is required.", new { field = "validFrom" });
        }
        var validFrom = input.ValidFrom.Value.ToUniversalTime();
        var now = _clock.UtcNow.ToUniversalTime();

        decimal? fixedRate = null;
        if (fxPolicy == "fixed")
        {
            if (!DecimalText.TryParsePositive(input.FxRate, out var parsed))
            {
                throw new DomainException(422, "fx_rate_required", "fxPolicy fixed requires a positive fxRate.", new { field = "fxRate" });
            }
            fixedRate = parsed;
        }
        else if (!string.IsNullOrWhiteSpace(input.FxRate))
        {
            throw new DomainException(400, "validation_error", "fxRate is only accepted when fxPolicy is fixed.", new { field = "fxRate" });
        }

        return await _store.WriteAsync(state =>
        {
            if (!state.Sites.ContainsKey(siteId))
            {
                throw new DomainException(404, "not_found", "Site was not found.");
            }
            var sameKey = state.PriceVersions.Where(p => p.PartyId == partyId && p.Layer == layer && p.SiteId == siteId && p.Group == group && p.Model == model);
            var conflict = sameKey.FirstOrDefault(p => p.ValidFrom >= validFrom);
            if (conflict != null)
            {
                throw new DomainException(409, "price_version_conflict", "Another price version for the same key is effective at or after the requested validFrom.", new { field = "validFrom", existingPriceVersionId = conflict.Id });
            }

            decimal? resolved = null;
            string? siteFxVersionId = null;
            string fxSource;
            if (fxPolicy == "site")
            {
                var fx = ServiceHelpers.ResolveSiteFx(state, siteId, validFrom);
                if (fx == null)
                {
                    throw new DomainException(422, "fx_not_configured", "No site fx version is effective at the price validFrom; configure a site fx version first.", new { field = "validFrom" });
                }
                resolved = fx.Rate;
                siteFxVersionId = fx.Id;
                fxSource = "site";
            }
            else if (fxPolicy == "fixed")
            {
                resolved = fixedRate;
                fxSource = "fixed";
            }
            else
            {
                fxSource = "source_site";
            }

            var version = new PriceVersionState
            {
                Id = Ids.New("price"),
                PartyId = partyId,
                Layer = layer,
                SiteId = siteId,
                Group = group,
                Model = model,
                Basis = basis,
                Factor = factor,
                FxPolicy = fxPolicy,
                FxRate = resolved,
                SiteFxVersionId = siteFxVersionId,
                FxSource = fxSource,
                ResolvedFxRate = resolved,
                ValidFrom = validFrom,
                CreatedAt = now,
                CreatedBy = input.Actor
            };
            state.PriceVersions.Add(version);
            return version;
        }, ct);
    }
}
