using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using TokenFee.Core;
using TokenFee.Core.Persistence;
using TokenFee.Core.Services;
using TokenFee.Core.State;

namespace TokenFee.Api;

public static class ApiEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static void MapTokenFeeEndpoints(this WebApplication app)
    {
        // Framework body-binding failures (malformed JSON, empty body, unsupported content type) bypass
        // endpoint handlers. Normalize them into the same { error: { code, message, details } } envelope.
        app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
                // Some framework binding failures (for example an unsupported content type) complete with an
                // empty 400/415 response instead of throwing. Fill in the same envelope before anything is sent.
                if (!context.Response.HasStarted
                    && (context.Response.StatusCode == 400 || context.Response.StatusCode == 415)
                    && context.Response.ContentType == null
                    && (context.Response.ContentLength == null || context.Response.ContentLength == 0))
                {
                    context.Response.ContentType = "application/json; charset=utf-8";
                    var payload = Serialize(new { Error = new { Code = "invalid_request", Message = "The request body is missing or is not valid JSON for this endpoint.", Details = (object?)null } });
                    await context.Response.WriteAsync(payload);
                }
            }
            catch (BadHttpRequestException ex)
            {
                if (context.Response.HasStarted)
                {
                    throw;
                }
                var status = ex.StatusCode is >= 400 and <= 599 ? ex.StatusCode : 400;
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json; charset=utf-8";
                var payload = Serialize(new { Error = new { Code = "invalid_request", Message = "The request body is missing or is not valid JSON for this endpoint.", Details = (object?)null } });
                await context.Response.WriteAsync(payload);
            }
        });

        app.MapGet("/health", () => JsonResult(200, new { Status = "ok" }));
        app.MapGet("/v1/platforms", (AdapterRegistry registry) => JsonResult(200, new
        {
            Platforms = registry.List().Select(d => new { PlatformType = d.PlatformType, Status = AdapterStatusText(d.Status), Reason = d.Reason })
        }));

        MapSites(app);
        MapConnections(app);
        MapAssignments(app);
        MapPrices(app);
        MapUsage(app);
        MapStatements(app);
    }

    // ---------------- sites & fx ----------------
    private static void MapSites(WebApplication app)
    {
        app.MapPost("/v1/sites", (HttpContext http, JsonElement body, BillingStore store, SiteService sites, AdapterRegistry registry, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                // Presence of the fxRate property matters: an explicit null is invalid input, while an absent property uses the default.
                var fxRateSpecified = body.TryGetProperty("fxRate", out _);
                var input = new SiteCreateInput(
                    OptString(body, "name"), OptString(body, "platformType"), OptString(body, "baseUrl"),
                    fxRateSpecified ? OptDecimalText(body, "fxRate") : null, Actor(http), FxRateSpecified: fxRateSpecified);
                var scope = "POST /v1/sites";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var (site, fx) = await sites.CreateSiteAsync(input, ct);
                    var descriptor = registry.GetDescriptor(site.PlatformType);
                    return new StoredResponse(201, Serialize(new
                    {
                        SiteId = site.Id,
                        Name = site.Name,
                        PlatformType = site.PlatformType,
                        BaseUrl = site.BaseUrl,
                        FxVersionId = fx.Id,
                        FxRate = DecimalText.Format(fx.Rate),
                        FxVersion = MapFx(fx),
                        AdapterStatus = AdapterStatusText(descriptor.Status),
                        CreatedAt = site.CreatedAt,
                        CreatedBy = site.CreatedBy
                    }));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapGet("/v1/sites", async (BillingStore store, AdapterRegistry registry) =>
        {
            var list = await store.ReadAsync(state => state.Sites.Values.OrderBy(s => s.CreatedAt).Select(s => MapSite(s, registry)).ToList());
            return JsonResult(200, new { Sites = list });
        });

        app.MapGet("/v1/sites/{id}", async (string id, BillingStore store, AdapterRegistry registry) =>
        {
            var site = await store.ReadAsync(state => state.Sites.TryGetValue(id, out var s) ? s : null);
            if (site == null) return ErrorResult(404, "not_found", "Site was not found.");
            return JsonResult(200, MapSite(site, registry));
        });

        app.MapGet("/v1/sites/{id}/fx-versions", async (string id, BillingStore store) =>
        {
            return await GuardAsync(async () =>
            {
                var versions = await store.ReadAsync(state =>
                {
                    if (!state.Sites.ContainsKey(id)) throw new DomainException(404, "not_found", "Site was not found.");
                    return state.FxVersions.Where(v => v.SiteId == id).OrderBy(v => v.EffectiveFrom).Select(MapFx).ToList();
                });
                return JsonResult(200, versions);
            });
        });

        app.MapPost("/v1/sites/{id}/fx-versions", (string id, HttpContext http, JsonElement body, BillingStore store, SiteService sites, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                var input = new FxAppendInput(OptDecimalText(body, "rate"), OptDate(body, "effectiveFrom"), OptString(body, "reason"), Actor(http));
                var scope = $"POST /v1/sites/{id}/fx-versions";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var version = await sites.AppendFxVersionAsync(id, input, ct);
                    return new StoredResponse(201, Serialize(MapFx(version)));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapGet("/v1/sites/{id}/syncs", async (string id, BillingStore store) =>
        {
            return await GuardAsync(async () =>
            {
                var list = await store.ReadAsync(state =>
                {
                    if (!state.Sites.ContainsKey(id)) throw new DomainException(404, "not_found", "Site was not found.");
                    return state.SyncVersions.Where(v => v.SiteId == id).OrderByDescending(v => v.Sequence).Select(MapSyncVersion).ToList();
                });
                return JsonResult(200, new { Items = list });
            });
        });
    }

    // ---------------- connections ----------------
    private static void MapConnections(WebApplication app)
    {
        app.MapPost("/v1/connections", (HttpContext http, JsonElement body, BillingStore store, ConnectionService connections, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                var input = new ConnectionCreateInput(
                    OptString(body, "siteId"), OptString(body, "name"), OptString(body, "authMode"),
                    OptString(body, "credential"), OptString(body, "principalRef"), Actor(http));
                var scope = "POST /v1/connections";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var connection = await connections.CreateConnectionAsync(input, ct);
                    return new StoredResponse(201, Serialize(MapConnection(connection)));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapGet("/v1/connections/{id}", async (string id, BillingStore store) =>
        {
            var connection = await store.ReadAsync(state => state.Connections.TryGetValue(id, out var c) ? c : null);
            if (connection == null) return ErrorResult(404, "not_found", "Connection was not found.");
            return JsonResult(200, MapConnection(connection));
        });

        app.MapPost("/v1/connections/{id}/probe", (string id, HttpContext http, BillingStore store, ProbeService probes, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                var scope = $"POST /v1/connections/{id}/probe";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, EmptyBody()), async _ =>
                {
                    var snapshot = await probes.ProbeAsync(id, ct);
                    return new StoredResponse(200, Serialize(MapProbe(snapshot)));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapPost("/v1/connections/{id}/sync", (string id, HttpContext http, JsonElement body, BillingStore store, SyncService sync, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                var from = OptDate(body, "from");
                var to = OptDate(body, "to");
                var scope = $"POST /v1/connections/{id}/sync";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var outcome = await sync.SyncAsync(id, from, to, ct);
                    return new StoredResponse(200, Serialize(MapSyncOutcome(outcome)));
                }, ct);
                return StoredResult(stored);
            }));
    }

    // ---------------- assignments ----------------
    private static void MapAssignments(WebApplication app)
    {
        app.MapPost("/v1/customers/{customerId}/assignments", (string customerId, HttpContext http, JsonElement body, BillingStore store, AssignmentService assignments, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                var input = new AssignmentCreateInput(
                    OptString(body, "siteId"), OptString(body, "accountId"), OptString(body, "keyId"),
                    OptDate(body, "validFrom"), OptDate(body, "validTo"), Actor(http));
                var scope = $"POST /v1/customers/{customerId}/assignments";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var assignment = await assignments.CreateAssignmentAsync(customerId, input, ct);
                    return new StoredResponse(201, Serialize(MapAssignment(assignment)));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapGet("/v1/customers/{customerId}/assignments", async (string customerId, BillingStore store) =>
        {
            var list = await store.ReadAsync(state => state.Assignments.Where(a => a.CustomerId == customerId).OrderBy(a => a.ValidFrom).Select(MapAssignment).ToList());
            return JsonResult(200, new { Items = list });
        });
    }

    // ---------------- prices ----------------
    private static void MapPrices(WebApplication app)
    {
        app.MapPost("/v1/prices", (HttpContext http, JsonElement body, BillingStore store, PricingService prices, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                var input = new PriceCreateInput(
                    OptString(body, "partyId"), OptString(body, "layer"), OptString(body, "siteId"),
                    OptString(body, "group"), OptString(body, "model"), OptString(body, "basis"),
                    OptDecimalText(body, "factor"), OptString(body, "fxPolicy"), OptDecimalText(body, "fxRate"),
                    OptDate(body, "validFrom"), Actor(http));
                var scope = "POST /v1/prices";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var version = await prices.PublishPriceAsync(input, ct);
                    return new StoredResponse(201, Serialize(MapPrice(version)));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapGet("/v1/prices", async (HttpContext http, BillingStore store) =>
        {
            var q = http.Request.Query;
            var partyId = q["partyId"].ToString();
            var layer = q["layer"].ToString();
            var siteId = q["siteId"].ToString();
            var group = q["group"].ToString();
            var model = q["model"].ToString();
            var list = await store.ReadAsync(state => state.PriceVersions
                .Where(p => string.IsNullOrEmpty(partyId) || p.PartyId == partyId)
                .Where(p => string.IsNullOrEmpty(layer) || p.Layer == layer)
                .Where(p => string.IsNullOrEmpty(siteId) || p.SiteId == siteId)
                .Where(p => string.IsNullOrEmpty(group) || p.Group == group)
                .Where(p => string.IsNullOrEmpty(model) || p.Model == model)
                .OrderBy(p => p.CreatedAt).Select(MapPrice).ToList());
            return JsonResult(200, new { Items = list });
        });
    }

    // ---------------- usage ----------------
    private static void MapUsage(WebApplication app)
    {
        app.MapGet("/v1/usage", (HttpContext http, UsageQueryService usage) =>
            GuardAsync(async () =>
            {
                var q = http.Request.Query;
                var group = q["group"].ToString();
                if (string.IsNullOrEmpty(group)) group = q["groupId"].ToString();
                int? limit = null;
                var limitText = q["limit"].ToString();
                if (!string.IsNullOrWhiteSpace(limitText))
                {
                    if (!int.TryParse(limitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLimit))
                    {
                        throw new DomainException(400, "validation_error", "limit must be an integer.", new { field = "limit" });
                    }
                    limit = parsedLimit;
                }
                var input = new UsageQueryInput(
                    q["customerId"].ToString(), q["siteId"].ToString(), group,
                    q["model"].ToString(), q["eventKind"].ToString(),
                    QueryDate(q, "from"), QueryDate(q, "to"), q["cursor"].ToString(), limit);
                var result = await usage.QueryAsync(input);
                return JsonResult(200, new
                {
                    Items = result.Items.Select(MapUsageItem).ToList(),
                    NextCursor = result.NextCursor,
                    AsOf = result.AsOf,
                    Coverage = new
                    {
                        Status = result.CoverageStatus,
                        AsOf = result.AsOf,
                        Sites = result.Sites.Select(s => new
                        {
                            SiteId = s.SiteId,
                            Status = s.Status,
                            AdapterAvailable = s.AdapterAvailable,
                            LastSuccessAt = s.LastSuccessAt,
                            Reason = s.Reason,
                            SiteComplete = s.SiteComplete,
                            ProvenAccounts = s.ProvenAccounts ?? Array.Empty<string>()
                        }).ToList()
                    }
                });
            }));
    }

    // ---------------- statements ----------------
    private static void MapStatements(WebApplication app)
    {
        app.MapPost("/v1/statements/preview", (HttpContext http, JsonElement body, BillingStore store, StatementService statements, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                var input = new StatementPreviewInput(
                    OptString(body, "customerId"), OptString(body, "direction"),
                    OptDate(body, "from"), OptDate(body, "to"),
                    OptStringArray(body, "siteIds"), OptStringArray(body, "groups"), Actor(http));
                var scope = "POST /v1/statements/preview";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var statement = await statements.PreviewAsync(input, ct);
                    return new StoredResponse(201, Serialize(MapStatement(statement, http)));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapPost("/v1/statements/{id}/confirm", (string id, HttpContext http, JsonElement body, BillingStore store, StatementService statements, CancellationToken ct) =>
            GuardAsync(async () =>
            {
                RequireObject(body);
                var input = new StatementConfirmInput(OptInt(body, "revision"), OptString(body, "basis"), Actor(http));
                var scope = $"POST /v1/statements/{id}/confirm";
                var stored = await store.ExecuteIdempotentAsync(scope, IdemKey(http), RequestHash(http, scope, body), async _ =>
                {
                    var outcome = await statements.ConfirmAsync(id, input, ct);
                    var s = outcome.Statement;
                    return new StoredResponse(200, Serialize(new
                    {
                        StatementId = s.Id,
                        StatementNo = s.StatementNo,
                        Status = s.Status,
                        Revision = s.Revision,
                        Currency = s.Currency,
                        TotalAmount = DecimalText.FormatMoney(s.TotalAmount),
                        ConfirmedAt = s.ConfirmedAt,
                        Basis = s.Basis,
                        ConfirmedBy = s.ConfirmedBy,
                        LedgerIds = outcome.LedgerIds
                    }));
                }, ct);
                return StoredResult(stored);
            }));

        app.MapGet("/v1/statements/{id}", async (string id, HttpContext http, BillingStore store) =>
        {
            var statement = await store.ReadAsync(state => state.Statements.TryGetValue(id, out var s) ? s : null);
            if (statement == null) return ErrorResult(404, "not_found", "Statement was not found.");
            return JsonResult(200, MapStatement(statement, http));
        });

        app.MapGet("/v1/adjustments", async (HttpContext http, BillingStore store) =>
        {
            var q = http.Request.Query;
            var customerId = q["customerId"].ToString();
            var siteId = q["siteId"].ToString();
            var statementId = q["statementId"].ToString();
            var list = await store.ReadAsync(state => state.Adjustments
                .Where(a => string.IsNullOrEmpty(customerId) || a.CustomerId == customerId)
                .Where(a => string.IsNullOrEmpty(siteId) || a.SiteId == siteId)
                .Where(a => string.IsNullOrEmpty(statementId) || a.StatementId == statementId)
                .OrderBy(a => a.CreatedAt).Select(a => new
                {
                    AdjustmentId = a.Id,
                    a.SiteId,
                    a.EventId,
                    a.StatementId,
                    a.CustomerId,
                    a.Kind,
                    a.Detail,
                    a.Status,
                    a.CreatedAt
                }).ToList());
            return JsonResult(200, new { Items = list });
        });
    }

    // ---------------- mapping ----------------
    private static string AdapterStatusText(AdapterStatus status) => status switch
    {
        AdapterStatus.Available => "available",
        AdapterStatus.Disabled => "disabled",
        AdapterStatus.NotImplemented => "not_implemented",
        _ => "unknown"
    };

    private static string AuthModeText(AuthMode mode) => mode == AuthMode.Personal ? "personal" : "admin";

    private static string CapabilityStatusText(CapabilityStatus status) => status switch
    {
        CapabilityStatus.Available => "available",
        CapabilityStatus.MissingPermission => "missing_permission",
        CapabilityStatus.NotSupported => "not_supported",
        CapabilityStatus.Disabled => "disabled",
        _ => "error"
    };

    private static string? FormatNullable(decimal? value) => value.HasValue ? DecimalText.Format(value.Value) : null;

    private static object MapSite(SiteState site, AdapterRegistry registry)
    {
        var descriptor = registry.GetDescriptor(site.PlatformType);
        return new
        {
            SiteId = site.Id,
            site.Name,
            site.PlatformType,
            site.BaseUrl,
            AdapterAvailable = descriptor.Status == AdapterStatus.Available,
            AdapterStatus = AdapterStatusText(descriptor.Status),
            AvailabilityReason = descriptor.Reason,
            site.CreatedAt,
            site.CreatedBy
        };
    }

    private static object MapFx(FxVersionState v) => new
    {
        Id = v.Id,
        SiteId = v.SiteId,
        Rate = DecimalText.Format(v.Rate),
        BaseCurrency = v.BaseCurrency,
        QuoteCurrency = v.QuoteCurrency,
        EffectiveFrom = v.EffectiveFrom,
        Source = v.Source,
        CreatedBy = v.CreatedBy,
        CreatedAt = v.CreatedAt,
        Reason = v.Reason
    };

    private static object MapConnection(ConnectionState c) => new
    {
        ConnectionId = c.Id,
        SiteId = c.SiteId,
        Name = c.Name,
        AuthMode = AuthModeText(c.AuthMode),
        PrincipalRef = c.PrincipalRef,
        CredentialLast4 = ConnectionService.CredentialLast4(c.Credential),
        CreatedAt = c.CreatedAt,
        CreatedBy = c.CreatedBy,
        LastProbeAt = c.LastProbeAt,
        LastProbeAvailable = c.LastProbeAvailable
    };

    private static object MapProbe(ProbeSnapshotState s)
    {
        object? meter = null;
        if (s.Meter != null)
        {
            meter = new
            {
                UnitsPerCurrency = FormatNullable(s.Meter.UnitsPerCurrency),
                DisplayMode = s.Meter.DisplayMode,
                DisplayCurrency = s.Meter.DisplayCurrency,
                SourceFxRate = FormatNullable(s.Meter.SourceFxRate),
                SourceCurrency = s.Meter.SourceCurrency,
                QuoteCurrency = s.Meter.QuoteCurrency,
                CapturedAt = s.Meter.CapturedAt
            };
        }
        return new
        {
            ConnectionId = s.ConnectionId,
            SiteId = s.SiteId,
            Platform = s.Platform,
            AdapterAvailable = s.AdapterAvailable,
            Available = s.Available,
            Version = s.Version,
            AuthMode = AuthModeText(s.AuthMode),
            PrincipalRef = s.PrincipalRef,
            Meter = meter,
            Capabilities = s.Capabilities.Select(c => new { Name = c.Name, Status = CapabilityStatusText(c.Status), Detail = c.Detail }).ToList(),
            Errors = s.Errors.Select(e => new { Code = e.Code.ToString(), Message = e.Message, Capability = e.Capability }).ToList(),
            LastVerifiedAt = s.ProbedAt
        };
    }

    private static object MapAssignment(AssignmentState a) => new
    {
        AssignmentId = a.Id,
        CustomerId = a.CustomerId,
        SiteId = a.SiteId,
        AccountId = a.AccountRef,
        KeyId = a.KeyId,
        ValidFrom = a.ValidFrom,
        ValidTo = a.ValidTo,
        CreatedAt = a.CreatedAt,
        CreatedBy = a.CreatedBy
    };

    private static object MapPrice(PriceVersionState p) => new
    {
        PriceVersionId = p.Id,
        p.PartyId,
        p.Layer,
        p.SiteId,
        Group = p.Group,
        p.Model,
        p.Basis,
        Factor = DecimalText.Format(p.Factor),
        p.FxPolicy,
        FxRate = FormatNullable(p.ResolvedFxRate),
        p.SiteFxVersionId,
        FxSource = p.FxSource,
        p.ValidFrom,
        p.CreatedAt,
        p.CreatedBy
    };

    private static object MapSyncVersion(SyncVersionState v) => new
    {
        SyncVersionId = v.Id,
        Version = v.Sequence,
        ConnectionId = v.ConnectionId,
        SiteId = v.SiteId,
        From = v.From,
        To = v.To,
        Status = v.Status,
        Coverage = v.Coverage,
        CoverageNotes = v.CoverageNotes,
        ErrorCode = v.ErrorCode,
        ErrorMessage = v.ErrorMessage,
        EventCount = v.EventCount,
        InsertedCount = v.InsertedCount,
        CreatedAt = v.CreatedAt
    };

    private static object MapSyncOutcome(SyncOutcome o)
    {
        object? error = null;
        if (o.Error != null)
        {
            error = new { Code = o.Error.Code.ToString(), Message = o.Error.Message };
        }
        object? previous = null;
        if (o.PreviousSuccess != null)
        {
            previous = new
            {
                SyncVersionId = o.PreviousSuccess.Id,
                Version = o.PreviousSuccess.Sequence,
                EventCount = o.PreviousSuccess.EventCount,
                CreatedAt = o.PreviousSuccess.CreatedAt
            };
        }
        return new
        {
            Status = o.Status,
            Published = o.Published,
            Preview = o.Preview,
            SettlementEligible = o.SettlementEligible,
            SyncVersionId = o.SyncVersionId,
            Version = o.Version,
            SiteId = o.SiteId,
            ConnectionId = o.ConnectionId,
            From = o.From,
            To = o.To,
            Coverage = o.Coverage,
            CoverageNotes = o.CoverageNotes,
            EventCount = o.EventCount,
            InsertedCount = o.InsertedCount,
            Error = error,
            PreviousSuccess = previous,
            AffectedRange = new { From = o.From, To = o.To },
            AdjustmentIds = o.AdjustmentIds
        };
    }

    private static object MapUsageItem(UsageItem item)
    {
        var e = item.Event;
        object? charge = null;
        if (e.Charge != null)
        {
            string? converted = null;
            if (e.Charge.UnitsPerCurrency != null && e.Charge.UnitsPerCurrency.Value > 0m)
            {
                converted = DecimalText.Format(e.Charge.Quantity / e.Charge.UnitsPerCurrency.Value);
            }
            charge = new
            {
                Quantity = DecimalText.Format(e.Charge.Quantity),
                UnitsPerCurrency = FormatNullable(e.Charge.UnitsPerCurrency),
                e.Charge.Currency,
                Amount = converted
            };
        }
        return new
        {
            EventId = e.Id,
            e.SiteId,
            CustomerId = item.CustomerId,
            e.AccountRef,
            e.KeyRef,
            e.Group,
            e.Model,
            EventKind = UsageQueryService.EventKindName(e.Kind),
            e.EventTime,
            Charge = charge,
            StandardUsd = FormatNullable(e.StandardUsdAmount),
            Multiplier = FormatNullable(e.Multiplier),
            e.BillingSource,
            Completeness = e.SyncStatus == "published" ? "complete" : "unverifiable",
            SettlementEligible = e.SyncStatus == "published",
            e.NeedsReview
        };
    }

    private static object MapStatement(StatementState s, HttpContext http)
    {
        return new
        {
            StatementId = s.Id,
            PreviewId = s.Id,
            s.CustomerId,
            s.Direction,
            s.From,
            s.To,
            s.Revision,
            s.Status,
            s.Currency,
            TotalAmount = DecimalText.FormatMoney(s.TotalAmount),
            Totals = new { Amount = DecimalText.FormatMoney(s.TotalAmount), LineCount = s.Lines.Count },
            Lines = s.Lines.Select(l => new
            {
                l.EventId,
                l.SiteId,
                l.AccountRef,
                l.KeyRef,
                l.Group,
                l.Model,
                l.EventKind,
                l.EventTime,
                l.Basis,
                Factor = DecimalText.Format(l.Factor),
                l.FxPolicy,
                FxRate = DecimalText.Format(l.FxRate),
                l.FxRateSource,
                l.FxVersionId,
                l.FxSnapshotId,
                l.PriceVersionId,
                Quantity = FormatNullable(l.Quantity),
                UnitsPerCurrency = FormatNullable(l.UnitsPerCurrency),
                StandardUsd = FormatNullable(l.StandardUsd),
                BaseUsd = FormatNullable(l.BaseUsd),
                Multiplier = FormatNullable(l.Multiplier),
                Amount = DecimalText.FormatMoney(l.Amount),
                l.Currency,
                l.Formula
            }).ToList(),
            Blockers = s.Blockers.Select(b => new { b.Code, b.Message, b.EventId, b.SiteId, b.Detail }).ToList(),
            ExcludedSettledEventIds = s.ExcludedSettledEventIds,
            s.Coverage,
            s.SiteFilter,
            s.GroupFilter,
            s.CreatedAt,
            s.CreatedBy,
            s.ExpiresAt,
            s.ConfirmedAt,
            s.StatementNo,
            s.Basis,
            s.ConfirmedBy
        };
    }

    // ---------------- HTTP helpers ----------------
    private static string Serialize(object body) => JsonSerializer.Serialize(body, JsonOpts);

    private static IResult JsonResult(int status, object body) =>
        Results.Text(Serialize(body), "application/json; charset=utf-8", Encoding.UTF8, status);

    private static IResult StoredResult(StoredResponse stored) =>
        Results.Text(stored.Body, "application/json; charset=utf-8", Encoding.UTF8, stored.StatusCode);

    private static IResult ErrorResult(int status, string code, string message, object? details = null) =>
        JsonResult(status, new { Error = new { Code = code, Message = message, Details = details } });

    private static IResult ErrorResult(DomainException ex) => ErrorResult(ex.StatusCode, ex.Code, ex.Message, ex.Details);

    private static async Task<IResult> GuardAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (DomainException ex)
        {
            return ErrorResult(ex);
        }
        catch (IdempotencyConflictException ex)
        {
            return ErrorResult(409, "idempotency_key_conflict", ex.Message);
        }
    }

    private static string Actor(HttpContext http)
    {
        var header = http.Request.Headers["X-Operator-Id"].ToString();
        return string.IsNullOrWhiteSpace(header) ? "platform-admin" : header.Trim();
    }

    private static string? IdemKey(HttpContext http)
    {
        var header = http.Request.Headers["Idempotency-Key"].ToString();
        return string.IsNullOrWhiteSpace(header) ? null : header.Trim();
    }

    private static string RequestHash(HttpContext http, string scope, JsonElement body)
    {
        return Hashing.Sha256Hex(scope + "\n" + body.GetRawText());
    }

    private static JsonElement EmptyBody()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private static void RequireObject(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new DomainException(400, "validation_error", "Request body must be a JSON object.");
        }
    }

    private static bool TryGet(JsonElement body, string name, out JsonElement value)
    {
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out value))
        {
            return true;
        }
        value = default;
        return false;
    }

    private static string? OptString(JsonElement body, string name)
    {
        if (!TryGet(body, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            throw new DomainException(400, "validation_error", $"{name} must be a string.", new { field = name });
        }
        return el.GetString();
    }

    private static string? OptDecimalText(JsonElement body, string name)
    {
        if (!TryGet(body, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }
        if (el.ValueKind == JsonValueKind.Number)
        {
            return el.GetRawText();
        }
        throw new DomainException(400, "validation_error", $"{name} must be a decimal string or number.", new { field = name });
    }

    private static DateTimeOffset? OptDate(JsonElement body, string name)
    {
        if (!TryGet(body, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            throw new DomainException(400, "validation_error", $"{name} must be an ISO 8601 date/time string.", new { field = name });
        }
        if (!DateTimeOffset.TryParse(el.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
        {
            throw new DomainException(400, "validation_error", $"{name} must be an ISO 8601 date/time string.", new { field = name });
        }
        return value;
    }

    private static int? OptInt(JsonElement body, string name)
    {
        if (!TryGet(body, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var value))
        {
            throw new DomainException(400, "validation_error", $"{name} must be an integer.", new { field = name });
        }
        return value;
    }

    private static List<string>? OptStringArray(JsonElement body, string name)
    {
        if (!TryGet(body, name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new DomainException(400, "validation_error", $"{name} must be an array of strings.", new { field = name });
        }
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new DomainException(400, "validation_error", $"{name} must be an array of strings.", new { field = name });
            }
            var s = item.GetString();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
        }
        return list;
    }

    private static DateTimeOffset? QueryDate(IQueryCollection q, string name)
    {
        var text = q[name].ToString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var value))
        {
            throw new DomainException(400, "validation_error", $"{name} must be an ISO 8601 date/time string.", new { field = name });
        }
        return value;
    }
}
