using TokenFee.Core.Persistence;
using TokenFee.Core.State;

namespace TokenFee.Core.Services;

public sealed record SyncOutcome(
    string Status,
    bool Published,
    bool Preview,
    bool SettlementEligible,
    string? SyncVersionId,
    int Version,
    string SiteId,
    string ConnectionId,
    DateTimeOffset From,
    DateTimeOffset To,
    string Coverage,
    IReadOnlyList<string> CoverageNotes,
    int EventCount,
    int InsertedCount,
    SourceErrorInfo? Error,
    SyncVersionState? PreviousSuccess,
    IReadOnlyList<string> AdjustmentIds);

public sealed class SyncService
{
    private readonly BillingStore _store;
    private readonly AdapterRegistry _registry;
    private readonly IClock _clock;

    public SyncService(BillingStore store, AdapterRegistry registry, IClock clock)
    {
        _store = store;
        _registry = registry;
        _clock = clock;
    }

    private static string ComputeFingerprint(NormalizedUsageEvent ev)
    {
        var parts = new[]
        {
            ev.AccountRef ?? "",
            ev.KeyRef ?? "",
            ev.Group ?? "",
            ev.Model ?? "",
            ev.Kind.ToString(),
            ev.EventTime.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            ev.Charge == null ? "" : DecimalText.Format(ev.Charge.Quantity),
            ev.Charge?.Currency ?? "",
            ev.StandardUsdAmount == null ? "" : DecimalText.Format(ev.StandardUsdAmount.Value),
            ev.Multiplier == null ? "" : DecimalText.Format(ev.Multiplier.Value),
            ev.BillingSource ?? "",
            ev.NeedsReview ? "1" : "0",
            ev.ReviewReason ?? ""
        };
        return Hashing.Sha256Hex(string.Join("\u001f", parts));
    }

    private sealed record PreparedEvent(NormalizedUsageEvent Event, string Fingerprint, string DedupKey, int DuplicateOrdinal);

    private static List<PreparedEvent> Prepare(IReadOnlyList<NormalizedUsageEvent> events, DateTimeOffset from, DateTimeOffset to)
    {
        var result = new List<PreparedEvent>();
        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ev in events)
        {
            var eventTime = ev.EventTime.ToUniversalTime();
            if (eventTime < from || eventTime >= to)
            {
                continue;
            }
            // Event content identity is the canonical fingerprint plus the occurrence ordinal inside the
            // same normalized result. The meter snapshot (units per currency) is a pricing input only and
            // is deliberately excluded, so the same source record observed through two connections or
            // after a re-probe maps to the same content key. Source record ids are used separately for
            // change detection and never become part of the content key.
            var fingerprint = !string.IsNullOrWhiteSpace(ev.Fingerprint) ? ev.Fingerprint! : ComputeFingerprint(ev);
            var ordinal = ordinals.TryGetValue(fingerprint, out var current) ? current : 0;
            ordinals[fingerprint] = ordinal + 1;
            var dedupKey = "f:" + fingerprint + "#" + ordinal;
            result.Add(new PreparedEvent(ev, fingerprint, dedupKey, ordinal));
        }
        return result;
    }

    private static SyncVersionState? FindPreviousSuccess(AppState state, string siteId, string connectionId, DateTimeOffset from, DateTimeOffset to, string? excludeId = null)
    {
        return state.SyncVersions
            .Where(v => v.SiteId == siteId && v.ConnectionId == connectionId && v.From == from && v.To == to
                        && v.Status == "published" && v.Id != excludeId)
            .OrderByDescending(v => v.Sequence)
            .FirstOrDefault();
    }

    public async Task<SyncOutcome> SyncAsync(string connectionId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default)
    {
        if (from == null || to == null)
        {
            throw new DomainException(400, "validation_error", "from and to are required.", new { field = "window" });
        }
        var f = from.Value.ToUniversalTime();
        var t = to.Value.ToUniversalTime();
        if (f >= t)
        {
            throw new DomainException(400, "validation_error", "from must be earlier than to.", new { field = "window" });
        }

        var (site, connection) = await _store.ReadAsync(state =>
        {
            if (!state.Connections.TryGetValue(connectionId, out var c))
            {
                throw new DomainException(404, "not_found", "Connection was not found.");
            }
            if (!state.Sites.TryGetValue(c.SiteId, out var s))
            {
                throw new DomainException(404, "not_found", "Site was not found.");
            }
            return (s, c);
        }, ct);

        var descriptor = _registry.GetDescriptor(site.PlatformType);
        SiteService.EnsurePlatformAvailable(descriptor);

        var probe = await _store.ReadAsync(state => ServiceHelpers.LatestProbe(state, connectionId), ct);
        if (probe == null)
        {
            throw new DomainException(409, "probe_required", "Probe the connection before syncing.");
        }
        // The probed principal is authoritative. A manually supplied principal that conflicts with it means
        // the credential now belongs to another subject; the account must be onboarded as a new connection.
        if (!string.IsNullOrWhiteSpace(connection.PrincipalRef) && !string.IsNullOrWhiteSpace(probe.PrincipalRef)
            && !string.Equals(connection.PrincipalRef, probe.PrincipalRef, StringComparison.Ordinal))
        {
            throw new DomainException(409, "principal_mismatch", "The principal bound to this connection does not match the principal observed by the latest probe; create a new connection for the changed account.", new { connectionId = connection.Id });
        }
        var detailStatus = ServiceHelpers.GetCapability(probe.Capabilities, Capabilities.UsageDetail);
        var exportStatus = ServiceHelpers.GetCapability(probe.Capabilities, Capabilities.UsageExport);
        var readable = detailStatus == CapabilityStatus.Available || exportStatus == CapabilityStatus.Available;
        if (!probe.Available || !readable)
        {
            throw new DomainException(409, "capability_unavailable",
                "The connection has no usable usage capability from its latest probe; collection was not attempted.",
                new { probe.Available, capabilities = probe.Capabilities, errors = probe.Errors });
        }

        var adapter = _registry.Resolve(site.PlatformType);
        if (adapter is not IUsageReader reader)
        {
            throw new DomainException(409, "capability_unavailable", "The adapter does not provide a usage reading port.");
        }
        var now = _clock.UtcNow.ToUniversalTime();
        var ctx = new AdapterCallContext(site.Id, connectionId, site.BaseUrl, connection.Credential, connection.AuthMode,
            probe.PrincipalRef ?? connection.PrincipalRef, now, probe.Meter, probe.Capabilities);

        UsageWindowReadResult read;
        try
        {
            read = await reader.ReadWindowAsync(ctx, new SourceWindow(f, t), ct);
        }
        catch (SourceAdapterException ex)
        {
            read = UsageWindowReadResult.Failed(ex.Code, ex.Message, ex.Capability);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            read = UsageWindowReadResult.Failed(SourceErrorCode.Transient, "The adapter usage read failed unexpectedly.");
        }

        // The principal observed by the probe is authoritative for scope; the manually supplied value is only a fallback.
        var scopePrincipal = probe.PrincipalRef ?? connection.PrincipalRef;
        var outcome = await _store.WriteAsync(state => Apply(state, site, connection, f, t, read, now, scopePrincipal), ct);
        return outcome;
    }

    private SyncOutcome Apply(AppState state, SiteState site, ConnectionState connection, DateTimeOffset f, DateTimeOffset t, UsageWindowReadResult read, DateTimeOffset now, string? personalScopeAccount)
    {
        var previousSuccess = FindPreviousSuccess(state, site.Id, connection.Id, f, t);

        if (!read.Success)
        {
            var error = read.Error ?? new SourceErrorInfo(SourceErrorCode.Transient, "Usage read failed.");
            var failed = new SyncVersionState
            {
                Id = Ids.New("sync"),
                Sequence = ++state.SyncCounter,
                ConnectionId = connection.Id,
                SiteId = site.Id,
                From = f,
                To = t,
                Status = "failed",
                Coverage = "unknown",
                CoverageNotes = read.CoverageNotes?.ToList() ?? new List<string>(),
                ErrorCode = error.Code.ToString(),
                ErrorMessage = error.Message,
                EventCount = 0,
                InsertedCount = 0,
                CreatedAt = now
            };
            state.SyncVersions.Add(failed);
            return new SyncOutcome("failed", false, false, false, failed.Id, failed.Sequence, site.Id, connection.Id, f, t,
                "unknown", failed.CoverageNotes, 0, 0, error, previousSuccess, Array.Empty<string>());
        }

        var prepared = Prepare(read.Events, f, t);
        var notes = read.CoverageNotes?.ToList() ?? new List<string>();

        if (read.Coverage == CoverageProof.Unprovable)
        {
            var version = new SyncVersionState
            {
                Id = Ids.New("sync"),
                Sequence = ++state.SyncCounter,
                ConnectionId = connection.Id,
                SiteId = site.Id,
                From = f,
                To = t,
                Status = "preview",
                Coverage = "unverifiable",
                CoverageNotes = notes,
                EventCount = prepared.Count,
                CreatedAt = now
            };
            // Replace the previous provisional preview of this window/scope as a whole.
            foreach (var key in state.UsageEvents.Where(kv => kv.Value.SiteId == site.Id && kv.Value.SyncStatus == "preview"
                         && kv.Value.EventTime >= f && kv.Value.EventTime < t && WithinScope(connection, personalScopeAccount, kv.Value))
                         .Select(kv => kv.Key).ToList())
            {
                state.UsageEvents.Remove(key);
            }
            var existingByKey = state.UsageEvents.Values
                .Where(e => e.SiteId == site.Id)
                .GroupBy(e => e.DedupKey, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            int inserted = 0;
            foreach (var p in prepared)
            {
                if (existingByKey.ContainsKey(p.DedupKey))
                {
                    continue;
                }
                var stored = NewEvent(site.Id, connection.Id, version.Id, p, now);
                stored.SyncStatus = "preview";
                state.UsageEvents[stored.Id] = stored;
                existingByKey[p.DedupKey] = stored;
                inserted++;
            }
            version.InsertedCount = inserted;
            state.SyncVersions.Add(version);
            return new SyncOutcome("preview_unverifiable", false, true, false, version.Id, version.Sequence, site.Id, connection.Id, f, t,
                "unverifiable", notes, prepared.Count, inserted, null, previousSuccess, Array.Empty<string>());
        }

        // Complete proof: publish atomically in this write.
        var published = new SyncVersionState
        {
            Id = Ids.New("sync"),
            Sequence = ++state.SyncCounter,
            ConnectionId = connection.Id,
            SiteId = site.Id,
            From = f,
            To = t,
            Status = "published",
            Coverage = "complete",
            CoverageNotes = notes,
            EventCount = prepared.Count,
            CreatedAt = now
        };

        // Preview events inside this now-proven window are superseded by published facts, but only within the
        // connection's visible scope: a personal connection replaces only its own account's preview events,
        // never another personal account's preview data. Admin connections cover the whole site.
        foreach (var key in state.UsageEvents.Where(kv => kv.Value.SiteId == site.Id && kv.Value.SyncStatus == "preview"
                     && kv.Value.EventTime >= f && kv.Value.EventTime < t
                     && WithinScope(connection, personalScopeAccount, kv.Value)).Select(kv => kv.Key).ToList())
        {
            state.UsageEvents.Remove(key);
        }

        var newKeys = new HashSet<string>(prepared.Select(p => p.DedupKey), StringComparer.Ordinal);
        var index = state.UsageEvents.Values.Where(e => e.SiteId == site.Id)
            .GroupBy(e => e.DedupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // Previously published events visible to this connection inside this window. Open (unsettled)
        // events are replaced as a whole window; closed events are immutable and only yield adjustments.
        var previousInScope = state.UsageEvents.Values
            .Where(e => e.SiteId == site.Id && e.SyncStatus == "published"
                        && e.EventTime >= f && e.EventTime < t
                        && WithinScope(connection, personalScopeAccount, e))
            .ToList();
        var bySourceId = new Dictionary<string, UsageEventState>(StringComparer.Ordinal);
        foreach (var e in previousInScope)
        {
            if (!string.IsNullOrWhiteSpace(e.SourceRecordId) && !bySourceId.ContainsKey(e.SourceRecordId!))
            {
                bySourceId[e.SourceRecordId!] = e;
            }
        }

        var adjustmentIds = new List<string>();
        int insertedCount = 0;
        var handled = new HashSet<string>(StringComparer.Ordinal);
        var skippedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in prepared)
        {
            var ev = p.Event;
            var eventTime = ev.EventTime.ToUniversalTime();
            if (skippedKeys.Contains(p.DedupKey))
            {
                continue;
            }
            if (index.TryGetValue(p.DedupKey, out var existing))
            {
                // Same canonical content already stored, possibly observed through another connection or
                // with a different meter snapshot: never count it twice.
                handled.Add(existing.Id);
                continue;
            }

            // A stable source record id whose content changed maps to the previously stored event even
            // though the content key differs.
            UsageEventState? changedExisting = null;
            var incomingSourceId = string.IsNullOrWhiteSpace(ev.SourceRecordId) ? null : ev.SourceRecordId!.Trim();
            if (incomingSourceId != null && bySourceId.TryGetValue(incomingSourceId, out var candidate)
                && candidate.DedupKey != p.DedupKey && !handled.Contains(candidate.Id))
            {
                changedExisting = candidate;
            }
            if (changedExisting != null)
            {
                handled.Add(changedExisting.Id);
                if (IsSettled(state, changedExisting.Id))
                {
                    // Closed data is immutable; report the difference instead of re-booking or replacing it.
                    skippedKeys.Add(p.DedupKey);
                    adjustmentIds.Add(AddAdjustment(state, site.Id, changedExisting.Id, "changed_on_resync",
                        $"Event {changedExisting.Id} changed in a later complete sync; the closed event was kept unchanged and the difference requires review.",
                        changedExisting.AccountRef, changedExisting.KeyRef, changedExisting.EventTime, now));
                    continue;
                }
                // Open event changed at source: remove the old version; the new version is stored below.
                state.UsageEvents.Remove(changedExisting.Id);
                if (index.TryGetValue(changedExisting.DedupKey, out var oldIndexed) && oldIndexed.Id == changedExisting.Id)
                {
                    index.Remove(changedExisting.DedupKey);
                }
                if (changedExisting.SourceRecordId != null && bySourceId.TryGetValue(changedExisting.SourceRecordId, out var mapped) && mapped.Id == changedExisting.Id)
                {
                    bySourceId.Remove(changedExisting.SourceRecordId);
                }
            }

            var stored = NewEvent(site.Id, connection.Id, published.Id, p, now);
            if (!string.IsNullOrEmpty(ev.RawEvidence))
            {
                var evidence = new EvidenceState
                {
                    Id = Ids.New("evd"),
                    SiteId = site.Id,
                    ConnectionId = connection.Id,
                    Payload = ev.RawEvidence!,
                    CreatedAt = now
                };
                state.Evidence.Add(evidence);
                stored.EvidenceId = evidence.Id;
            }
            state.UsageEvents[stored.Id] = stored;
            index[p.DedupKey] = stored;
            if (stored.SourceRecordId != null)
            {
                bySourceId[stored.SourceRecordId] = stored;
            }
            insertedCount++;

            var customerId = ServiceHelpers.AttributeCustomer(state, site.Id, stored.AccountRef, stored.KeyRef, eventTime);
            if (customerId != null)
            {
                foreach (var stmt in ConfirmedStatementsCovering(state, customerId, site.Id, stored.Group, eventTime))
                {
                    adjustmentIds.Add(AddAdjustment(state, site.Id, stored.Id, "late_event",
                        $"Event arrived after statement {stmt.StatementNo} was confirmed; the confirmed statement was not changed.", stored.AccountRef, stored.KeyRef, eventTime, now, stmt));
                }
            }
        }

        // Open events that disappeared from the source window are removed (whole-window replacement).
        // Closed events stay untouched and the difference goes to the adjustment list.
        foreach (var e in previousInScope)
        {
            if (handled.Contains(e.Id) || newKeys.Contains(e.DedupKey))
            {
                continue;
            }
            if (!state.UsageEvents.ContainsKey(e.Id))
            {
                continue;
            }
            if (IsSettled(state, e.Id))
            {
                adjustmentIds.Add(AddAdjustment(state, site.Id, e.Id, "missing_on_resync",
                    $"Previously published event was absent from a later complete sync of its window; the closed event was kept unchanged and the difference requires review.", e.AccountRef, e.KeyRef, e.EventTime, now));
            }
            else
            {
                state.UsageEvents.Remove(e.Id);
                if (index.TryGetValue(e.DedupKey, out var indexed) && indexed.Id == e.Id)
                {
                    index.Remove(e.DedupKey);
                }
            }
        }

        published.InsertedCount = insertedCount;
        state.SyncVersions.Add(published);
        return new SyncOutcome("published", true, false, true, published.Id, published.Sequence, site.Id, connection.Id, f, t,
            "complete", notes, prepared.Count, insertedCount, null, previousSuccess, adjustmentIds);
    }

    private static UsageEventState NewEvent(string siteId, string connectionId, string syncVersionId, PreparedEvent p, DateTimeOffset now)
    {
        var ev = p.Event;
        return new UsageEventState
        {
            Id = Ids.New("evt"),
            SiteId = siteId,
            ConnectionId = connectionId,
            SyncVersionId = syncVersionId,
            SourceRecordId = string.IsNullOrWhiteSpace(ev.SourceRecordId) ? null : ev.SourceRecordId!.Trim(),
            DedupKey = p.DedupKey,
            Fingerprint = p.Fingerprint,
            DuplicateOrdinal = p.DuplicateOrdinal,
            AccountRef = ev.AccountRef,
            KeyRef = string.IsNullOrWhiteSpace(ev.KeyRef) ? null : ev.KeyRef,
            Group = string.IsNullOrWhiteSpace(ev.Group) ? null : ev.Group,
            Model = string.IsNullOrWhiteSpace(ev.Model) ? null : ev.Model,
            Kind = ev.Kind,
            EventTime = ev.EventTime.ToUniversalTime(),
            Charge = ev.Charge,
            StandardUsdAmount = ev.StandardUsdAmount,
            Multiplier = ev.Multiplier,
            BillingSource = ev.BillingSource,
            NeedsReview = ev.NeedsReview,
            ReviewReason = ev.ReviewReason,
            SyncStatus = "published",
            CreatedAt = now
        };
    }

    private static IEnumerable<StatementState> ConfirmedStatementsCovering(AppState state, string customerId, string siteId, string? group, DateTimeOffset eventTime)
    {
        return state.Statements.Values.Where(s => s.Status == "confirmed" && s.CustomerId == customerId
            && s.From <= eventTime && eventTime < s.To
            && (s.SiteFilter == null || s.SiteFilter.Count == 0 || s.SiteFilter.Contains(siteId))
            && (s.GroupFilter == null || s.GroupFilter.Count == 0 || (group != null && s.GroupFilter.Contains(group))));
    }

    private static bool IsSettled(AppState state, string eventId) => state.LedgerEntries.Any(l => l.EventId == eventId);

    /// <summary>
    /// Visibility scope of a connection for whole-window replacement of open data. Admin connections can
    /// reconcile the whole site; personal connections only reconcile their own account (or their own
    /// previously published events when the principal is unknown), so they never delete other accounts' data.
    /// </summary>
    private static bool WithinScope(ConnectionState connection, string? personalScopeAccount, UsageEventState e)
    {
        if (connection.AuthMode == AuthMode.Admin)
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(personalScopeAccount))
        {
            return string.Equals(e.AccountRef, personalScopeAccount, StringComparison.Ordinal);
        }
        return e.ConnectionId == connection.Id;
    }

    private static string AddAdjustment(AppState state, string siteId, string eventId, string kind, string detail,
        string accountRef, string? keyRef, DateTimeOffset eventTime, DateTimeOffset now, StatementState? matchedStatement = null)
    {
        var ledger = matchedStatement == null
            ? state.LedgerEntries.FirstOrDefault(l => l.EventId == eventId)
            : state.LedgerEntries.FirstOrDefault(l => l.EventId == eventId && l.StatementId == matchedStatement.Id);
        var customerId = matchedStatement?.CustomerId ?? ledger?.CustomerId
            ?? ServiceHelpers.AttributeCustomer(state, siteId, accountRef, keyRef, eventTime);
        var statementId = matchedStatement?.Id ?? ledger?.StatementId;
        // Repeated resyncs of the same unchanged difference must not pile up duplicate pending adjustments.
        var existingAdjustment = state.Adjustments.FirstOrDefault(a => a.SiteId == siteId && a.EventId == eventId
            && a.Kind == kind && a.StatementId == statementId && a.Status == "pending");
        if (existingAdjustment != null)
        {
            return existingAdjustment.Id;
        }
        var adjustment = new AdjustmentState
        {
            Id = Ids.New("adj"),
            SiteId = siteId,
            EventId = eventId,
            StatementId = statementId,
            CustomerId = customerId,
            Kind = kind,
            Detail = detail,
            Status = "pending",
            CreatedAt = now
        };
        state.Adjustments.Add(adjustment);
        return adjustment.Id;
    }
}
