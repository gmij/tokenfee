using TokenFee.Core.Persistence;
using TokenFee.Core.State;

namespace TokenFee.Core.Services;

public sealed record StatementPreviewInput(string? CustomerId, string? Direction, DateTimeOffset? From, DateTimeOffset? To, IReadOnlyList<string>? SiteIds, IReadOnlyList<string>? Groups, string Actor);

public sealed record StatementConfirmInput(int? Revision, string? Basis, string Actor);

public sealed record ConfirmOutcome(StatementState Statement, IReadOnlyList<string> LedgerIds);

public sealed class StatementService
{
    private readonly BillingStore _store;
    private readonly IClock _clock;
    private readonly TokenFeeOptions _options;
    private readonly AdapterRegistry _registry;

    public StatementService(BillingStore store, IClock clock, TokenFeeOptions options, AdapterRegistry registry)
    {
        _store = store;
        _clock = clock;
        _options = options;
        _registry = registry;
    }

    public async Task<StatementState> PreviewAsync(StatementPreviewInput input, CancellationToken ct = default)
    {
        var customerId = ServiceHelpers.RequireText(input.CustomerId, "customerId");
        var direction = ServiceHelpers.RequireText(input.Direction, "direction").ToLowerInvariant();
        if (direction is not ("sale" or "supply"))
        {
            throw new DomainException(400, "validation_error", "direction must be sale or supply.", new { field = "direction" });
        }
        if (input.From == null || input.To == null)
        {
            throw new DomainException(400, "validation_error", "from and to are required.", new { field = "window" });
        }
        var from = input.From.Value.ToUniversalTime();
        var to = input.To.Value.ToUniversalTime();
        if (from >= to)
        {
            throw new DomainException(400, "validation_error", "from must be earlier than to.", new { field = "window" });
        }
        var siteFilter = input.SiteIds?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList();
        var groupFilter = input.Groups?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList();
        if (siteFilter is { Count: 0 }) siteFilter = null;
        if (groupFilter is { Count: 0 }) groupFilter = null;
        var layer = direction;
        var now = _clock.UtcNow.ToUniversalTime();

        return await _store.WriteAsync(state =>
        {
            var statement = new StatementState
            {
                Id = Ids.New("stmt"),
                CustomerId = customerId,
                Direction = direction,
                From = from,
                To = to,
                Revision = 1,
                Status = "draft",
                Currency = "CNY",
                SiteFilter = siteFilter,
                GroupFilter = groupFilter,
                CreatedAt = now,
                CreatedBy = input.Actor,
                ExpiresAt = now + _options.PreviewTtl
            };

            var events = state.UsageEvents.Values
                .Where(e => e.EventTime >= from && e.EventTime < to)
                .Where(e => siteFilter == null || siteFilter.Contains(e.SiteId))
                .Where(e => groupFilter == null || (e.Group != null && groupFilter.Contains(e.Group)))
                .OrderBy(e => e.EventTime).ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            decimal total = 0m;
            foreach (var ev in events)
            {
                var attributed = ServiceHelpers.AttributeCustomer(state, ev.SiteId, ev.AccountRef, ev.KeyRef, ev.EventTime);
                if (attributed != customerId)
                {
                    continue;
                }
                if (state.LedgerEntries.Any(l => l.EventId == ev.Id && l.Direction == direction))
                {
                    statement.ExcludedSettledEventIds.Add(ev.Id);
                    continue;
                }
                if (ev.SyncStatus != "published")
                {
                    statement.Blockers.Add(new StatementBlockerState
                    {
                        Code = "coverage_unverifiable",
                        Message = "The event was collected through an unverifiable coverage path and cannot be settled automatically.",
                        EventId = ev.Id,
                        SiteId = ev.SiteId
                    });
                    continue;
                }
                string? blockerCode = null;
                string? blockerMessage = null;
                if (ev.Kind == UsageEventKind.Refund)
                {
                    blockerCode = "refund_pending_review";
                    blockerMessage = "Refund events require review and are not settled automatically.";
                }
                else if (ev.Kind == UsageEventKind.Other)
                {
                    blockerCode = "event_requires_review";
                    blockerMessage = "The event kind is not a billable usage event and requires review.";
                }
                else if (ev.NeedsReview)
                {
                    blockerCode = string.IsNullOrWhiteSpace(ev.ReviewReason) ? "event_requires_review" : ev.ReviewReason!;
                    blockerMessage = "The event carries unresolved review flags and is not settled automatically.";
                }
                if (blockerCode != null)
                {
                    statement.Blockers.Add(new StatementBlockerState { Code = blockerCode, Message = blockerMessage!, EventId = ev.Id, SiteId = ev.SiteId });
                    continue;
                }
                if (string.IsNullOrWhiteSpace(ev.Group))
                {
                    statement.Blockers.Add(new StatementBlockerState { Code = "group_missing", Message = "The event group is missing; price matching is blocked.", EventId = ev.Id, SiteId = ev.SiteId });
                    continue;
                }
                if (string.IsNullOrWhiteSpace(ev.Model))
                {
                    statement.Blockers.Add(new StatementBlockerState { Code = "model_missing", Message = "The event model is missing; price matching is blocked.", EventId = ev.Id, SiteId = ev.SiteId });
                    continue;
                }

                var price = ServiceHelpers.ResolvePrice(state, customerId, layer, ev.SiteId, ev.Group!, ev.Model!, ev.EventTime);
                if (price == null)
                {
                    statement.Blockers.Add(new StatementBlockerState { Code = "price_missing", Message = "No price version matches the event site, group, model and party at event time.", EventId = ev.Id, SiteId = ev.SiteId });
                    continue;
                }

                decimal baseUsd;
                if (price.Basis == "source_deduction")
                {
                    if (ev.Charge == null || ev.Charge.UnitsPerCurrency == null || ev.Charge.UnitsPerCurrency <= 0m)
                    {
                        statement.Blockers.Add(new StatementBlockerState { Code = "meter_missing", Message = "The source meter (units per currency) is missing or not positive; conversion is blocked.", EventId = ev.Id, SiteId = ev.SiteId });
                        continue;
                    }
                    baseUsd = ev.Charge.Quantity / ev.Charge.UnitsPerCurrency.Value;
                }
                else if (price.Basis == "standard_price")
                {
                    if (ev.StandardUsdAmount == null)
                    {
                        statement.Blockers.Add(new StatementBlockerState { Code = "standard_amount_missing", Message = "No verified standard USD amount exists for the event; pricing is blocked.", EventId = ev.Id, SiteId = ev.SiteId });
                        continue;
                    }
                    baseUsd = ev.StandardUsdAmount.Value;
                }
                else
                {
                    statement.Blockers.Add(new StatementBlockerState { Code = "basis_unknown", Message = "The price version basis is unknown; pricing is blocked.", EventId = ev.Id, SiteId = ev.SiteId });
                    continue;
                }

                decimal fxRate;
                string fxRateSource;
                string? fxVersionId = null;
                string? fxSnapshotId = null;
                if (price.FxPolicy == "follow_source")
                {
                    var snapshot = ServiceHelpers.LatestProbeForSiteAtOrBefore(state, ev.SiteId, ev.EventTime);
                    if (snapshot?.Meter?.SourceFxRate == null || snapshot.Meter.SourceFxRate <= 0m)
                    {
                        statement.Blockers.Add(new StatementBlockerState { Code = "source_fx_snapshot_missing", Message = "No source fx snapshot is provable at the event time for follow_source; pricing is blocked.", EventId = ev.Id, SiteId = ev.SiteId });
                        continue;
                    }
                    fxRate = snapshot.Meter.SourceFxRate.Value;
                    fxRateSource = "source_site_snapshot";
                    fxSnapshotId = snapshot.Id;
                }
                else
                {
                    if (price.ResolvedFxRate == null || price.ResolvedFxRate <= 0m)
                    {
                        statement.Blockers.Add(new StatementBlockerState { Code = "fx_not_configured", Message = "The price version has no fixed fx rate; pricing is blocked.", EventId = ev.Id, SiteId = ev.SiteId });
                        continue;
                    }
                    fxRate = price.ResolvedFxRate.Value;
                    fxRateSource = price.FxPolicy == "site" ? "site" : "fixed";
                    fxVersionId = price.FxPolicy == "site" ? price.SiteFxVersionId : null;
                }

                var factor = price.Factor;
                var amount = DecimalText.RoundMoney(baseUsd * factor * fxRate);
                var line = new StatementLineState
                {
                    EventId = ev.Id,
                    SiteId = ev.SiteId,
                    AccountRef = ev.AccountRef,
                    KeyRef = ev.KeyRef,
                    Group = ev.Group,
                    Model = ev.Model,
                    EventKind = "consume",
                    EventTime = ev.EventTime,
                    Basis = price.Basis,
                    Factor = factor,
                    FxPolicy = price.FxPolicy,
                    FxRate = fxRate,
                    FxRateSource = fxRateSource,
                    FxVersionId = fxVersionId,
                    FxSnapshotId = fxSnapshotId,
                    PriceVersionId = price.Id,
                    Quantity = ev.Charge?.Quantity,
                    UnitsPerCurrency = ev.Charge?.UnitsPerCurrency,
                    StandardUsd = ev.StandardUsdAmount,
                    BaseUsd = baseUsd,
                    Multiplier = ev.Multiplier,
                    Amount = amount,
                    Currency = "CNY",
                    Formula = price.Basis == "source_deduction"
                        ? "(quantity / unitsPerCurrency) * factor * fxRate"
                        : "standardUsd * factor * fxRate"
                };
                statement.Lines.Add(line);
                total += amount;
            }

            // Coverage blockers: a statement is only confirmable when every site on which this customer has
            // assignments overlapping the period is proven complete by a site-wide admin published sync covering
            // the whole period. Personal connections prove only their own account (partial site coverage), and an
            // admin sync covering only part of the period leaves the rest unproven; both block confirmation.
            var coverageSiteIds = state.Assignments
                .Where(a => a.CustomerId == customerId && ServiceHelpers.Overlaps(a.ValidFrom, a.ValidTo, from, to))
                .Select(a => a.SiteId)
                .Where(sid => siteFilter == null || siteFilter.Contains(sid))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var sid in coverageSiteIds)
            {
                if (!state.Sites.TryGetValue(sid, out var coverageSite))
                {
                    continue;
                }
                var coverage = UsageQueryService.ComputeSiteCoverage(state, _registry, coverageSite, from, to);
                if (coverage.Status == "complete")
                {
                    continue;
                }
                // Event-level preview blockers already make this site non-confirmable; do not duplicate them.
                if (statement.Blockers.Any(b => b.SiteId == sid && b.Code.StartsWith("coverage_", StringComparison.Ordinal)))
                {
                    continue;
                }
                var code = coverage.Status switch
                {
                    "partial" => "coverage_partial",
                    "unverifiable" => "coverage_unverifiable",
                    "unavailable" => "coverage_unavailable",
                    _ => "coverage_missing"
                };
                statement.Blockers.Add(new StatementBlockerState
                {
                    Code = code,
                    Message = $"Coverage for the period is '{coverage.Status}'; only a complete site-wide admin sync covering the whole period can prove the statement.",
                    SiteId = sid
                });
            }

            var coverageBlockers = statement.Blockers.Where(b => b.Code.StartsWith("coverage_", StringComparison.Ordinal)).ToList();
            if (coverageBlockers.Any(b => b.Code == "coverage_unverifiable"))
            {
                statement.Coverage = "unverifiable";
            }
            else if (coverageBlockers.Count > 0)
            {
                statement.Coverage = coverageBlockers.Any(b => b.Code == "coverage_unavailable") ? "unavailable" : "partial";
            }
            else
            {
                statement.Coverage = "complete";
            }
            statement.TotalAmount = DecimalText.RoundMoney(total);
            state.Statements[statement.Id] = statement;
            return statement;
        }, ct);
    }

    public async Task<ConfirmOutcome> ConfirmAsync(string statementId, StatementConfirmInput input, CancellationToken ct = default)
    {
        if (input.Revision == null)
        {
            throw new DomainException(400, "validation_error", "revision is required.", new { field = "revision" });
        }
        var now = _clock.UtcNow.ToUniversalTime();
        return await _store.WriteAsync(state =>
        {
            if (!state.Statements.TryGetValue(statementId, out var statement))
            {
                throw new DomainException(404, "not_found", "Statement was not found.");
            }
            if (statement.Status == "confirmed")
            {
                throw new DomainException(409, "statement_already_confirmed", "The statement is already confirmed and cannot be changed.", new { statementId, statementNo = statement.StatementNo });
            }
            if (now >= statement.ExpiresAt)
            {
                throw new DomainException(409, "preview_expired", "The preview has expired; create a new preview before confirming.", new { expiresAt = statement.ExpiresAt });
            }
            if (statement.Revision != input.Revision.Value)
            {
                throw new DomainException(409, "revision_conflict", "The revision does not match the current preview revision.", new { currentRevision = statement.Revision, suppliedRevision = input.Revision });
            }
            if (statement.Blockers.Count > 0)
            {
                throw new DomainException(409, "statement_has_blockers", "The statement has unresolved blockers and cannot be confirmed.", new { blockers = statement.Blockers });
            }
            foreach (var line in statement.Lines)
            {
                if (state.LedgerEntries.Any(l => l.EventId == line.EventId && l.Direction == statement.Direction))
                {
                    throw new DomainException(409, "event_already_settled", "An event in this statement was already settled for this direction.", new { eventId = line.EventId });
                }
            }

            var statementNo = $"ST-{++state.StatementCounter:000000}";
            statement.Status = "confirmed";
            statement.ConfirmedAt = now;
            statement.StatementNo = statementNo;
            statement.Basis = string.IsNullOrWhiteSpace(input.Basis) ? null : input.Basis!.Trim();
            statement.ConfirmedBy = input.Actor;
            var ledgerIds = new List<string>();
            foreach (var line in statement.Lines)
            {
                var ledger = new LedgerEntryState
                {
                    Id = Ids.New("ledger"),
                    StatementId = statement.Id,
                    StatementNo = statementNo,
                    CustomerId = statement.CustomerId,
                    Direction = statement.Direction,
                    EventId = line.EventId,
                    Amount = line.Amount,
                    Currency = statement.Currency,
                    CreatedAt = now
                };
                state.LedgerEntries.Add(ledger);
                ledgerIds.Add(ledger.Id);
            }
            return new ConfirmOutcome(statement, ledgerIds);
        }, ct);
    }
}
