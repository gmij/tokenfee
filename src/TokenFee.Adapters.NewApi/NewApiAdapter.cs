using System.Text.Json;
using TokenFee.Core;

namespace TokenFee.Adapters.NewApi;

/// <summary>
/// Read-only adapter for the New API dashboard API (baseline submodule commit 65e80c796).
/// It only issues GET requests to an explicit allowlist: admin scope may read /api/status,
/// /api/user/, /api/log/, /api/log/stat, /api/log/export and /api/group/; personal scope may
/// only read the self endpoints. Platform-specific log types and fields never leave this class.
/// </summary>
public sealed class NewApiAdapter :
    ISourceAdapter, IUsageReader, IAccountReader, IGroupCatalogReader,
    IPricingReferenceReader, IChannelMapReader, IWalletReader
{
    public const string PlatformTypeKey = "newapi";

    private static readonly HashSet<string> AdminPaths = new(StringComparer.Ordinal)
    {
        "/api/status", "/api/user/", "/api/log/", "/api/log/stat", "/api/log/export", "/api/group/"
    };

    private static readonly HashSet<string> PersonalPaths = new(StringComparer.Ordinal)
    {
        "/api/status", "/api/user/self", "/api/log/self", "/api/log/self/stat", "/api/log/self/export"
    };

    private readonly HttpClient _http;

    public NewApiAdapter(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    public string PlatformType => PlatformTypeKey;

    public AdapterStatus DefaultStatus => AdapterStatus.Available;

    private static SourceAdapterException Invalid(string message) => new(SourceErrorCode.InvalidResponse, message);

    private static void EnsureAllowed(string path, AuthMode authMode)
    {
        var allowed = authMode == AuthMode.Personal ? PersonalPaths : AdminPaths;
        if (!allowed.Contains(path))
        {
            throw new SourceAdapterException(SourceErrorCode.NotSupported, "The endpoint is not on the read-only allowlist for this connection scope.");
        }
    }

    private async Task<string> GetRawAsync(AdapterCallContext ctx, string pathAndQuery, CancellationToken ct)
    {
        var q = pathAndQuery.IndexOf('?');
        var path = q >= 0 ? pathAndQuery[..q] : pathAndQuery;
        EnsureAllowed(path, ctx.AuthMode);
        var baseUri = new Uri(ctx.BaseUrl.TrimEnd('/') + "/");
        var uri = new Uri(baseUri, pathAndQuery.TrimStart('/'));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + ctx.Credential);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new SourceAdapterException(SourceErrorCode.Transient, "The source platform could not be reached.");
        }
        using (response)
        {
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (status >= 300 && status < 400)
            {
                throw new SourceAdapterException(SourceErrorCode.InvalidResponse, "Redirect responses from the source platform are not accepted.");
            }
            if (status == 401) throw new SourceAdapterException(SourceErrorCode.AuthExpired, "The source platform rejected the credential.");
            if (status == 403) throw new SourceAdapterException(SourceErrorCode.PermissionDenied, "The source platform denied the requested read capability.");
            if (status == 429) throw new SourceAdapterException(SourceErrorCode.RateLimited, "The source platform rate limited the read request.");
            if (status is 404 or 405 or 501) throw new SourceAdapterException(SourceErrorCode.NotSupported, "The source platform does not provide this read endpoint.");
            // Source error bodies are never echoed into platform-neutral responses; only mapped messages are used.
            if (status == 400) throw new SourceAdapterException(SourceErrorCode.WindowRejected, "The source platform rejected the requested time window or parameters.");
            if (status >= 500) throw new SourceAdapterException(SourceErrorCode.Transient, "The source platform returned a server error.");
            if (status != 200) throw new SourceAdapterException(SourceErrorCode.InvalidResponse, $"The source platform returned unexpected HTTP status {status}.");
            return body;
        }
    }

    private async Task<JsonElement> GetEnvelopeAsync(AdapterCallContext ctx, string pathAndQuery, CancellationToken ct)
    {
        var body = await GetRawAsync(ctx, pathAndQuery, ct).ConfigureAwait(false);
        return ParseEnvelope(body);
    }

    private static JsonElement ParseEnvelope(string body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw Invalid("The source response is not valid JSON.");
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var successEl)
                || (successEl.ValueKind != JsonValueKind.True && successEl.ValueKind != JsonValueKind.False))
            {
                throw Invalid("The source response envelope is malformed.");
            }
            var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (successEl.ValueKind == JsonValueKind.False)
            {
                throw MapBusinessError(message);
            }
            if (!root.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
            {
                throw Invalid("The source response envelope does not contain a usable result.");
            }
            return data.Clone();
        }
    }

    private static SourceAdapterException MapBusinessError(string? message)
    {
        var text = (message ?? string.Empty).ToLowerInvariant();
        if (text.Contains("permission") || text.Contains("forbidden") || text.Contains("unauthorized") || text.Contains("无权") || text.Contains("not allowed") || text.Contains("access denied"))
        {
            return new SourceAdapterException(SourceErrorCode.PermissionDenied, "The source platform denied the requested read capability.");
        }
        if (text.Contains("another log export") || text.Contains("export is running") || text.Contains("export is in progress"))
        {
            return new SourceAdapterException(SourceErrorCode.ExportBusy, "Another export is already running on the source platform.");
        }
        if (text.Contains("export is disabled") || text.Contains("export disabled"))
        {
            return new SourceAdapterException(SourceErrorCode.NotSupported, "Log export is disabled on the source platform.");
        }
        if (text.Contains("time range") || text.Contains("too long") || text.Contains("exceed"))
        {
            return new SourceAdapterException(SourceErrorCode.WindowRejected, "The source platform rejected the requested time window.");
        }
        if (text.Contains("rate limit") || text.Contains("too many"))
        {
            return new SourceAdapterException(SourceErrorCode.RateLimited, "The source platform rate limited the request.");
        }
        return new SourceAdapterException(SourceErrorCode.InvalidResponse, "The source platform reported a business failure.");
    }

    private static decimal? ReadDecimal(JsonElement obj, string name, bool required = false)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            if (required)
            {
                throw Invalid("The source response is missing a required numeric value.");
            }
            return null;
        }
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDecimal(out var value))
        {
            throw Invalid("The source response contains a value with an unexpected format.");
        }
        return value;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (el.ValueKind != JsonValueKind.String)
        {
            throw Invalid("The source response contains a value with an unexpected format.");
        }
        return el.GetString();
    }

    private static void RequireObject(JsonElement data, string label)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The source response structure is unexpected.");
        }
    }

    private static void RequireItemsArray(JsonElement data, string label)
    {
        RequireObject(data, label);
        if (!data.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("The source response structure is unexpected.");
        }
        if (!data.TryGetProperty("total", out var total) || total.ValueKind != JsonValueKind.Number || !total.TryGetInt64(out _))
        {
            throw Invalid("The source response structure is unexpected.");
        }
    }

    private static MeterSnapshot ParseMeter(JsonElement status, DateTimeOffset now)
    {
        RequireObject(status, "Status data");
        var units = ReadDecimal(status, "quota_per_unit");
        var fx = ReadDecimal(status, "usd_exchange_rate");
        string? displayMode = null;
        if (status.TryGetProperty("quota_display_type", out var qdt) && qdt.ValueKind == JsonValueKind.String)
        {
            displayMode = qdt.GetString();
        }
        if (displayMode == null && status.TryGetProperty("display_in_currency", out var dic) && (dic.ValueKind == JsonValueKind.True || dic.ValueKind == JsonValueKind.False))
        {
            displayMode = dic.GetBoolean() ? "currency" : "tokens";
        }
        string? displayCurrency = null;
        if (status.TryGetProperty("display_currency", out var dc) && dc.ValueKind == JsonValueKind.String)
        {
            displayCurrency = dc.GetString();
        }
        return new MeterSnapshot(units, displayMode, displayCurrency, fx, "USD", "CNY", now);
    }

    private static List<CapabilityState> OrderedCaps(Dictionary<string, CapabilityState> caps)
    {
        var list = new List<CapabilityState>();
        foreach (var name in Capabilities.All)
        {
            if (caps.TryGetValue(name, out var state))
            {
                list.Add(state);
            }
        }
        return list;
    }

    public async Task<ProbeResult> ProbeAsync(ProbeRequest request, CancellationToken ct = default)
    {
        var ctx = new AdapterCallContext(request.SiteId, request.ConnectionId, request.BaseUrl, request.Credential, request.AuthMode, request.PrincipalRef, request.Now, null, null);
        var now = request.Now;
        var caps = new Dictionary<string, CapabilityState>(StringComparer.Ordinal);
        var errors = new List<SourceErrorInfo>();
        void DefaultCaps(CapabilityStatus status)
        {
            foreach (var name in Capabilities.All)
            {
                caps[name] = new CapabilityState(name, status, null);
            }
        }
        void Set(string name, CapabilityStatus status, string? detail = null) => caps[name] = new CapabilityState(name, status, detail);
        DefaultCaps(CapabilityStatus.NotSupported);
        void ApplyFailure(string name, SourceAdapterException ex)
        {
            var status = ex.Code switch
            {
                SourceErrorCode.PermissionDenied or SourceErrorCode.AuthExpired => CapabilityStatus.MissingPermission,
                SourceErrorCode.NotSupported => CapabilityStatus.NotSupported,
                _ => CapabilityStatus.Error
            };
            caps[name] = new CapabilityState(name, status, ex.Code.ToString());
            errors.Add(new SourceErrorInfo(ex.Code, ex.Message, name));
        }
        ProbeResult FailAll(SourceAdapterException ex)
        {
            foreach (var name in Capabilities.All)
            {
                caps[name] = new CapabilityState(name, CapabilityStatus.Error, ex.Code.ToString());
            }
            errors.Add(new SourceErrorInfo(ex.Code, ex.Message, Capabilities.Identity));
            return new ProbeResult(PlatformType, request.AuthMode, false, request.PrincipalRef, null, null, OrderedCaps(caps), errors, now);
        }

        JsonElement statusData;
        try
        {
            statusData = await GetEnvelopeAsync(ctx, "/api/status", ct).ConfigureAwait(false);
        }
        catch (SourceAdapterException ex)
        {
            return FailAll(ex);
        }
        RequireObject(statusData, "Status data");
        string? version = null;
        try
        {
            version = ReadString(statusData, "version");
        }
        catch (SourceAdapterException ex)
        {
            return FailAll(ex);
        }
        MeterSnapshot meter;
        try
        {
            meter = ParseMeter(statusData, now);
        }
        catch (SourceAdapterException ex)
        {
            return FailAll(ex);
        }
        Set(Capabilities.Identity, CapabilityStatus.Available);
        string? principalRef = request.PrincipalRef;
        long start = now.AddHours(-1).ToUnixTimeSeconds();
        long end = now.ToUnixTimeSeconds();
        async Task<JsonElement?> ProbeEndpoint(string name, string path, Action<JsonElement> validate)
        {
            try
            {
                var data = await GetEnvelopeAsync(ctx, path, ct).ConfigureAwait(false);
                validate(data);
                Set(name, CapabilityStatus.Available);
                return data;
            }
            catch (SourceAdapterException ex)
            {
                ApplyFailure(name, ex);
                return null;
            }
        }

        if (request.AuthMode == AuthMode.Personal)
        {
            Set(Capabilities.Accounts, CapabilityStatus.NotSupported, "personal_scope");
            Set(Capabilities.Groups, CapabilityStatus.NotSupported, "personal_scope");
            Set(Capabilities.Keys, CapabilityStatus.NotSupported, "personal_scope");
            var self = await ProbeEndpoint(Capabilities.Identity, "/api/user/self", data =>
            {
                RequireObject(data, "Profile data");
                if (!data.TryGetProperty("id", out var idEl) || (idEl.ValueKind != JsonValueKind.Number && idEl.ValueKind != JsonValueKind.String))
                {
                    throw Invalid("The source response structure is unexpected.");
                }
            }).ConfigureAwait(false);
            if (self != null && self.Value.TryGetProperty("id", out var idEl))
            {
                principalRef = idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : idEl.GetString();
            }
            await ProbeEndpoint(Capabilities.UsageStats, $"/api/log/self/stat?start_timestamp={start}&end_timestamp={end}", data =>
            {
                RequireObject(data, "Log stat data");
            }).ConfigureAwait(false);
            await ProbeEndpoint(Capabilities.UsageDetail, $"/api/log/self?p=1&page_size=1&start_timestamp={start}&end_timestamp={end}", data =>
            {
                RequireItemsArray(data, "Log page data");
            }).ConfigureAwait(false);
            var detailCap = caps[Capabilities.UsageDetail];
            if (detailCap.Status == CapabilityStatus.Available)
            {
                bool? exportEnabled = null;
                if (statusData.TryGetProperty("log_export_enabled", out var le) && (le.ValueKind == JsonValueKind.True || le.ValueKind == JsonValueKind.False))
                {
                    exportEnabled = le.GetBoolean();
                }
                if (exportEnabled == true)
                {
                    Set(Capabilities.UsageExport, CapabilityStatus.Available);
                }
                else
                {
                    Set(Capabilities.UsageExport, CapabilityStatus.NotSupported, exportEnabled == false ? "export_disabled" : "export_flag_unavailable");
                }
            }
            else
            {
                caps[Capabilities.UsageExport] = new CapabilityState(Capabilities.UsageExport, detailCap.Status, detailCap.Detail);
            }
        }
        else
        {
            await ProbeEndpoint(Capabilities.Accounts, "/api/user/?p=1&page_size=1", data => RequireItemsArray(data, "Account page data")).ConfigureAwait(false);
            await ProbeEndpoint(Capabilities.UsageDetail, $"/api/log/?p=1&page_size=1&start_timestamp={start}&end_timestamp={end}", data => RequireItemsArray(data, "Log page data")).ConfigureAwait(false);
            await ProbeEndpoint(Capabilities.UsageStats, $"/api/log/stat?start_timestamp={start}&end_timestamp={end}", data =>
            {
                RequireObject(data, "Log stat data");
                var quota = ReadDecimal(data, "quota", required: true);
                _ = quota;
            }).ConfigureAwait(false);
            await ProbeEndpoint(Capabilities.Groups, "/api/group/", data =>
            {
                if (data.ValueKind != JsonValueKind.Array)
                {
                    throw Invalid("The source response structure is unexpected.");
                }
            }).ConfigureAwait(false);
            var detailCap = caps[Capabilities.UsageDetail];
            caps[Capabilities.UsageExport] = new CapabilityState(Capabilities.UsageExport, detailCap.Status, detailCap.Detail);
            Set(Capabilities.Keys, CapabilityStatus.NotSupported);
        }

        var authExpired = errors.Any(e => e.Code == SourceErrorCode.AuthExpired);
        return new ProbeResult(PlatformType, request.AuthMode, !authExpired, principalRef, version, meter, OrderedCaps(caps), errors, now);
    }

    // ---------- usage reading ----------

    private async Task<UsageWindowReadResult> SafeReadAsync(AdapterCallContext ctx, SourceWindow window, CancellationToken ct)
    {
        var f = window.From.ToUniversalTime();
        var t = window.To.ToUniversalTime();
        if (f >= t)
        {
            return UsageWindowReadResult.Failed(SourceErrorCode.WindowRejected, "The requested window is empty or inverted.", Capabilities.UsageDetail);
        }
        long start = f.ToUnixTimeSeconds();
        // Source timestamps are whole Unix seconds and the source window end is inclusive. The core window
        // is half-open [f, t): the last second that can contain records with created_at < t is the second of
        // (t - 1 tick), so a non-whole-second `to` does not lose records at floor(to).
        long end = t.AddTicks(-1).ToUnixTimeSeconds();
        if (end < start)
        {
            return UsageWindowReadResult.Failed(SourceErrorCode.WindowRejected, "The requested window is shorter than one second.", Capabilities.UsageDetail);
        }
        var exportCap = ctx.Capabilities?.FirstOrDefault(c => c.Name == Capabilities.UsageExport);
        bool tryExport = exportCap == null || exportCap.Status == CapabilityStatus.Available;
        var notes = new List<string>();
        if (tryExport)
        {
            try
            {
                var events = await ReadExportAsync(ctx, start, end, f, t, ct).ConfigureAwait(false);
                return UsageWindowReadResult.Complete(events);
            }
            catch (SourceAdapterException ex) when (ex.Code == SourceErrorCode.NotSupported)
            {
                notes.Add(ex.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase) ? "export_disabled" : "export_unavailable");
                notes.Add("pagination_fallback");
            }
            catch (SourceAdapterException ex)
            {
                return UsageWindowReadResult.Failed(ex.Code, ex.Message, ex.Capability ?? Capabilities.UsageExport);
            }
        }
        else
        {
            if (exportCap!.Status == CapabilityStatus.NotSupported && exportCap.Detail == "export_disabled")
            {
                notes.Add("export_disabled");
            }
            else
            {
                notes.Add("export_unavailable");
            }
            notes.Add("pagination_fallback");
        }
        try
        {
            var events = await ReadPagedAsync(ctx, start, end, f, t, ct).ConfigureAwait(false);
            return UsageWindowReadResult.Unprovable(events, notes);
        }
        catch (SourceAdapterException ex)
        {
            return UsageWindowReadResult.Failed(ex.Code, ex.Message, ex.Capability ?? Capabilities.UsageDetail);
        }
    }

    public async Task<UsageWindowReadResult> ReadWindowAsync(AdapterCallContext context, SourceWindow window, CancellationToken ct = default)
    {
        return await SafeReadAsync(context, window, ct).ConfigureAwait(false);
    }

    private async Task<List<NormalizedUsageEvent>> ReadExportAsync(AdapterCallContext ctx, long start, long end, DateTimeOffset f, DateTimeOffset t, CancellationToken ct)
    {
        var path = (ctx.AuthMode == AuthMode.Personal ? "/api/log/self/export" : "/api/log/export") + $"?start_timestamp={start}&end_timestamp={end}";
        var body = await GetRawAsync(ctx, path, ct).ConfigureAwait(false);
        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n')
            .Where(l => l.Length > 0).ToList();
        if (lines.Count == 0)
        {
            throw new SourceAdapterException(SourceErrorCode.IncompleteExport, "Export response was empty; no trailer was received.");
        }
        var trailerText = lines[^1];
        JsonDocument trailer;
        try
        {
            trailer = JsonDocument.Parse(trailerText);
        }
        catch (JsonException)
        {
            throw new SourceAdapterException(SourceErrorCode.IncompleteExport, "Export trailer was missing or truncated.");
        }
        int declaredCount;
        using (trailer)
        {
            var root = trailer.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var successEl)
                || (successEl.ValueKind != JsonValueKind.True && successEl.ValueKind != JsonValueKind.False))
            {
                throw new SourceAdapterException(SourceErrorCode.IncompleteExport, "Export trailer was missing.");
            }
            var message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (successEl.ValueKind == JsonValueKind.False)
            {
                var lower = (message ?? string.Empty).ToLowerInvariant();
                if (lower.Contains("another log export") || lower.Contains("export is running") || lower.Contains("export is in progress"))
                {
                    throw new SourceAdapterException(SourceErrorCode.ExportBusy, "Another export is already running on the source platform.");
                }
                if (lower.Contains("disabled"))
                {
                    throw new SourceAdapterException(SourceErrorCode.NotSupported, "Log export is disabled on the source platform.");
                }
                if (lower.Contains("time range") || lower.Contains("too long") || lower.Contains("exceed"))
                {
                    throw new SourceAdapterException(SourceErrorCode.WindowRejected, "The source platform rejected the requested time window.");
                }
                throw new SourceAdapterException(SourceErrorCode.IncompleteExport, "The source platform reported an export failure.");
            }
            if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Object
                || !dataEl.TryGetProperty("count", out var countEl) || countEl.ValueKind != JsonValueKind.Number || !countEl.TryGetInt32(out declaredCount))
            {
                throw new SourceAdapterException(SourceErrorCode.IncompleteExport, "Export trailer is incomplete.");
            }
        }
        var logLines = lines.Count - 1;
        if (declaredCount != logLines)
        {
            throw new SourceAdapterException(SourceErrorCode.IncompleteExport, $"Export count mismatch: declared {declaredCount}, received {logLines}.");
        }
        var events = new List<NormalizedUsageEvent>();
        for (int i = 0; i < logLines; i++)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(lines[i]);
            }
            catch (JsonException)
            {
                throw new SourceAdapterException(SourceErrorCode.InvalidResponse, "An export line is not valid JSON.");
            }
            using (doc)
            {
                var ev = MapLog(doc.RootElement, ctx);
                if (ev != null && ev.EventTime >= f && ev.EventTime < t)
                {
                    events.Add(ev);
                }
            }
        }
        return events;
    }

    private async Task<List<NormalizedUsageEvent>> ReadPagedAsync(AdapterCallContext ctx, long start, long end, DateTimeOffset f, DateTimeOffset t, CancellationToken ct)
    {
        const int pageSize = 100;
        var events = new List<NormalizedUsageEvent>();
        var basePath = ctx.AuthMode == AuthMode.Personal ? "/api/log/self" : "/api/log/";
        long collected = 0;
        int page = 1;
        int pages = 0;
        while (true)
        {
            if (++pages > 5000)
            {
                throw Invalid("Pagination did not terminate within the safety limit.");
            }
            var path = $"{basePath}?p={page}&page_size={pageSize}&start_timestamp={start}&end_timestamp={end}";
            var data = await GetEnvelopeAsync(ctx, path, ct).ConfigureAwait(false);
            RequireItemsArray(data, "Log page data");
            var items = data.GetProperty("items");
            var total = data.GetProperty("total").GetInt64();
            int itemCount = items.GetArrayLength();
            foreach (var item in items.EnumerateArray())
            {
                var ev = MapLog(item, ctx);
                if (ev != null && ev.EventTime >= f && ev.EventTime < t)
                {
                    events.Add(ev);
                }
            }
            collected += itemCount;
            if (itemCount == 0 || collected >= total)
            {
                break;
            }
            page++;
        }
        return events;
    }

    /// <summary>Maps one New API log record to the platform-neutral event or returns null for non-usage log kinds.</summary>
    private static NormalizedUsageEvent? MapLog(JsonElement log, AdapterCallContext ctx)
    {
        if (log.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A source record has an unexpected structure.");
        }
        if (!log.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.Number || !typeEl.TryGetInt32(out var logType))
        {
            throw Invalid("A source record has an unexpected structure.");
        }
        if (!log.TryGetProperty("created_at", out var createdEl) || createdEl.ValueKind != JsonValueKind.Number || !createdEl.TryGetInt64(out var createdAt))
        {
            throw Invalid("A source record has an unexpected structure.");
        }
        if (!log.TryGetProperty("user_id", out var userEl) || userEl.ValueKind != JsonValueKind.Number || !userEl.TryGetInt64(out var userId))
        {
            throw Invalid("A source record has an unexpected structure.");
        }

        UsageEventKind kind;
        switch (logType)
        {
            case 2:
                kind = UsageEventKind.Consume;
                break;
            case 6:
                kind = UsageEventKind.Refund;
                break;
            case 1:
            case 3:
            case 4:
            case 5:
            case 7:
                return null;
            default:
                kind = UsageEventKind.Other;
                break;
        }

        var group = ReadString(log, "group");
        var model = ReadString(log, "model_name");
        var quota = ReadDecimal(log, "quota");
        decimal? tokenId = ReadDecimal(log, "token_id");
        string? keyRef = tokenId != null && tokenId.Value > 0m ? DecimalText.Format(tokenId.Value) : null;

        bool needsReview = logType != 2 && logType != 6;
        string? reviewReason = needsReview ? "unknown_event_type" : null;

        decimal? multiplier = null;
        var otherRaw = ReadString(log, "other");
        if (!string.IsNullOrWhiteSpace(otherRaw))
        {
            try
            {
                using var otherDoc = JsonDocument.Parse(otherRaw);
                var other = otherDoc.RootElement;
                if (other.ValueKind != JsonValueKind.Object)
                {
                    needsReview = true;
                    reviewReason ??= "multiplier_invalid";
                }
                else
                {
                    bool badField = false;
                    decimal? groupRatio = null;
                    decimal? userGroupRatio = null;
                    if (other.TryGetProperty("group_ratio", out var gEl) && gEl.ValueKind != JsonValueKind.Null)
                    {
                        if (gEl.ValueKind == JsonValueKind.Number && gEl.TryGetDecimal(out var gv)) groupRatio = gv;
                        else badField = true;
                    }
                    if (other.TryGetProperty("user_group_ratio", out var uEl) && uEl.ValueKind != JsonValueKind.Null)
                    {
                        if (uEl.ValueKind == JsonValueKind.Number && uEl.TryGetDecimal(out var uv)) userGroupRatio = uv;
                        else badField = true;
                    }
                    if (badField)
                    {
                        needsReview = true;
                        reviewReason ??= "multiplier_invalid";
                    }
                    else if (userGroupRatio != null && userGroupRatio.Value != -1m)
                    {
                        // Exclusive group ratio replaces the ordinary ratio; the two are never multiplied.
                        multiplier = userGroupRatio.Value;
                    }
                    else if (groupRatio != null)
                    {
                        multiplier = groupRatio.Value;
                    }
                }
            }
            catch (JsonException)
            {
                needsReview = true;
                reviewReason ??= "multiplier_invalid";
            }
        }

        MeasuredCharge? charge = null;
        if (quota != null)
        {
            decimal? units = ctx.Meter?.UnitsPerCurrency;
            if (units != null && units.Value <= 0m)
            {
                units = null;
            }
            charge = new MeasuredCharge(quota.Value, units, "USD");
        }

        // Admin views/exports expose the real log row id, which is stable and can be used only for change
        // detection. Personal views/exports assign display ids per page/export (1..N), so they are never
        // used as a source identifier. The content key never contains the source id.
        string? sourceRecordId = null;
        if (ctx.AuthMode == AuthMode.Admin && log.TryGetProperty("id", out var idEl))
        {
            if (idEl.ValueKind == JsonValueKind.Number)
            {
                sourceRecordId = idEl.GetRawText();
            }
            else if (idEl.ValueKind == JsonValueKind.String)
            {
                sourceRecordId = idEl.GetString();
            }
            if (string.IsNullOrWhiteSpace(sourceRecordId))
            {
                sourceRecordId = null;
            }
        }

        return new NormalizedUsageEvent(
            sourceRecordId,
            userId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            keyRef,
            string.IsNullOrWhiteSpace(group) ? null : group,
            string.IsNullOrWhiteSpace(model) ? null : model,
            kind,
            DateTimeOffset.FromUnixTimeSeconds(createdAt),
            charge,
            null,
            multiplier,
            "metered_usage",
            needsReview,
            reviewReason,
            log.GetRawText(),
            null);
    }

    // ---------- other read ports ----------

    private static AdapterCallContext AsContext(AdapterCallContext ctx) => ctx;

    public async Task<IReadOnlyList<AccountSnapshot>> ReadAccountsAsync(AdapterCallContext context, AccountQuery query, CancellationToken ct = default)
    {
        if (context.AuthMode != AuthMode.Admin)
        {
            throw new SourceAdapterException(SourceErrorCode.NotSupported, "Personal connections cannot enumerate accounts.", Capabilities.Accounts);
        }
        int limit = query.Limit <= 0 ? 100 : Math.Min(query.Limit, 100);
        var data = await GetEnvelopeAsync(context, $"/api/user/?p=1&page_size={limit}", ct).ConfigureAwait(false);
        RequireItemsArray(data, "Account page data");
        var accounts = new List<AccountSnapshot>();
        foreach (var item in data.GetProperty("items").EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("An account record has an unexpected structure.");
            }
            var id = ReadDecimal(item, "id", required: true)!.Value;
            var accountRef = DecimalText.Format(id);
            var displayName = ReadString(item, "username");
            var group = ReadString(item, "group");
            var quota = ReadDecimal(item, "quota");
            var used = ReadDecimal(item, "used_quota");
            long? requests = null;
            if (item.TryGetProperty("request_count", out var rc) && rc.ValueKind == JsonValueKind.Number && rc.TryGetInt64(out var rcValue))
            {
                requests = rcValue;
            }
            accounts.Add(new AccountSnapshot(accountRef, displayName, group, quota, used, requests));
        }
        return accounts;
    }

    public async Task<IReadOnlyList<GroupInfo>> ReadGroupsAsync(AdapterCallContext context, CancellationToken ct = default)
    {
        if (context.AuthMode != AuthMode.Admin)
        {
            throw new SourceAdapterException(SourceErrorCode.NotSupported, "Personal connections cannot read the site-wide catalog.", Capabilities.Groups);
        }
        var data = await GetEnvelopeAsync(context, "/api/group/", ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Array)
        {
            throw Invalid("The source response structure is unexpected.");
        }
        var groups = new List<GroupInfo>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var name = item.GetString();
                if (!string.IsNullOrWhiteSpace(name)) groups.Add(new GroupInfo(name!, null));
            }
            else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
            {
                groups.Add(new GroupInfo(n.GetString()!, null));
            }
            else
            {
                throw Invalid("The source response structure is unexpected.");
            }
        }
        return groups;
    }

    public Task<IReadOnlyList<PricingReference>> ReadPricingReferencesAsync(AdapterCallContext context, CancellationToken ct = default) =>
        throw new SourceAdapterException(SourceErrorCode.NotSupported, "Pricing references are not probed in this phase.", Capabilities.PricingReference);

    public Task<IReadOnlyList<ChannelMapEntry>> ReadChannelMapAsync(AdapterCallContext context, CancellationToken ct = default) =>
        throw new SourceAdapterException(SourceErrorCode.NotSupported, "This mapping capability is not read in this phase.", Capabilities.ChannelMap);

    public Task<WalletSnapshot> ReadWalletAsync(AdapterCallContext context, string accountRef, CancellationToken ct = default) =>
        throw new SourceAdapterException(SourceErrorCode.NotSupported, "Wallet reading is not implemented in this phase.", Capabilities.Wallet);
}
