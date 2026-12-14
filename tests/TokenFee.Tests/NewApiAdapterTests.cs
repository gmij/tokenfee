using TokenFee.Adapters.NewApi;
using TokenFee.Core;

namespace TokenFee.Tests;

public class NewApiAdapterTests
{
    private static readonly DateTimeOffset T0 = TestTimes.T0;
    private static readonly DateTimeOffset WindowEnd = T0.AddDays(1);

    private static void AddLogs(NewApiFixture f)
    {
        long b = T0.ToUnixTimeSeconds();
        f.Logs.Add(new FixtureLog { Id = 1001, UserId = 42, CreatedAt = b + 3600, Type = 2, Quota = 100000, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = "{\"group_ratio\":0.5,\"user_group_ratio\":-1}" });
        f.Logs.Add(new FixtureLog { Id = 1002, UserId = 42, CreatedAt = b + 3700, Type = 2, Quota = 50000, ModelName = "gpt-4o", Group = "vip", TokenId = 102, Other = "{\"group_ratio\":1.0,\"user_group_ratio\":0.2}" });
        f.Logs.Add(new FixtureLog { Id = 1003, UserId = 43, CreatedAt = b + 4000, Type = 6, Quota = -20000, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = "{\"group_ratio\":0.5}" });
        f.Logs.Add(new FixtureLog { Id = 1004, UserId = 43, CreatedAt = b + 4100, Type = 5, Quota = 0, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = "" });
        f.Logs.Add(new FixtureLog { Id = 1005, UserId = 43, CreatedAt = b + 4200, Type = 2, Quota = 0, ModelName = "gpt-4o", Group = "default", TokenId = 0, Other = "" });
        f.Logs.Add(new FixtureLog { Id = 1006, UserId = 43, CreatedAt = b + 4300, Type = 2, Quota = 30000, ModelName = "gpt-4o", Group = "default", TokenId = 103, Other = "{\"group_ratio\":0}" });
        f.Logs.Add(new FixtureLog { Id = 1007, UserId = 43, CreatedAt = b + 4400, Type = 2, Quota = null, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = null });
    }

    private static (NewApiFixture Fixture, NewApiAdapter Adapter) CreateSystem()
    {
        var fixture = new NewApiFixture();
        AddLogs(fixture);
        var adapter = new NewApiAdapter(new HttpClient(fixture.CreateHandler(), disposeHandler: false));
        return (fixture, adapter);
    }

    private static ProbeRequest AdminProbeRequest() => new("site-1", "conn-1", "http://source.test", "nap_admin_test", AuthMode.Admin, null, T0);

    private static ProbeRequest PersonalProbeRequest() => new("site-1", "conn-2", "http://source.test", "nap_personal_test", AuthMode.Personal, "42", T0);

    private static AdapterCallContext AdminCtx(ProbeResult p) => new("site-1", "conn-1", "http://source.test", "nap_admin_test", AuthMode.Admin, null, p.ProbedAt, p.Meter, p.Capabilities);

    private static AdapterCallContext PersonalCtx(ProbeResult p) => new("site-1", "conn-2", "http://source.test", "nap_personal_test", AuthMode.Personal, "42", p.ProbedAt, p.Meter, p.Capabilities);

    private static Dictionary<string, CapabilityStatus> CapMap(ProbeResult p) => p.Capabilities.ToDictionary(c => c.Name, c => c.Status);

    private static List<string> Paths(NewApiFixture f) => f.Requests.Select(r => r.PathAndQuery.Split('?')[0]).ToList();

    private static readonly HashSet<string> AdminAllowed = new(StringComparer.Ordinal)
    {
        "/api/status", "/api/user/", "/api/log/", "/api/log/stat", "/api/log/export", "/api/group/"
    };

    private static readonly HashSet<string> PersonalAllowed = new(StringComparer.Ordinal)
    {
        "/api/status", "/api/user/self", "/api/log/self", "/api/log/self/stat", "/api/log/self/export"
    };

    private static string ExportLines(NewApiFixture f, bool personal = false)
    {
        long start = T0.ToUnixTimeSeconds();
        long end = WindowEnd.ToUnixTimeSeconds() - 1;
        var logs = f.Logs.Where(l => l.CreatedAt >= start && l.CreatedAt <= end)
            .Where(l => !personal || l.UserId == f.PersonalUserId)
            .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id).ToList();
        if (personal) logs = logs.Select((l, i) => l.CloneWithId(i + 1)).ToList();
        return string.Join("\n", logs.Select(l => l.ToJson()));
    }

    [Fact]
    public async Task AdminProbe_ReturnsVersionMeterAndCapabilities_UsingReadOnlyAllowlistedRequests()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(AdminProbeRequest());

        Assert.True(probe.Available);
        Assert.Equal("newapi", probe.Platform);
        Assert.Equal("v0.9.0-test", probe.Version);
        Assert.NotNull(probe.Meter);
        Assert.Equal(500000m, probe.Meter!.UnitsPerCurrency);
        Assert.Equal(7.3m, probe.Meter.SourceFxRate);
        Assert.Equal("USD", probe.Meter.SourceCurrency);
        Assert.Equal("CNY", probe.Meter.QuoteCurrency);
        Assert.Equal(T0, probe.Meter.CapturedAt);

        var caps = CapMap(probe);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.Identity]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.Accounts]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageDetail]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageExport]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageStats]);
        Assert.Equal(CapabilityStatus.MissingPermission, caps[Capabilities.Groups]);
        Assert.Equal(CapabilityStatus.NotSupported, caps[Capabilities.PricingReference]);
        Assert.Equal(CapabilityStatus.NotSupported, caps[Capabilities.ChannelMap]);
        Assert.Equal(CapabilityStatus.NotSupported, caps[Capabilities.Wallet]);
        Assert.Contains(probe.Errors, e => e.Code == SourceErrorCode.PermissionDenied && e.Capability == Capabilities.Groups);

        Assert.NotEmpty(fixture.Requests);
        Assert.All(fixture.Requests, r =>
        {
            Assert.Equal("GET", r.Method);
            Assert.StartsWith("Bearer ", r.Authorization);
        });
        var paths = Paths(fixture);
        Assert.All(paths, p => Assert.Contains(p, AdminAllowed));
        Assert.Contains("/api/status", paths);
        Assert.Contains("/api/user/", paths);
        Assert.Contains("/api/log/", paths);
        Assert.Contains("/api/log/stat", paths);
        Assert.DoesNotContain("/api/log/export", paths);
        Assert.DoesNotContain(paths, p => p.Contains("channel", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.Contains("self", StringComparison.OrdinalIgnoreCase));
        Assert.All(fixture.Requests, r => Assert.Equal("Bearer nap_admin_test", r.Authorization));
    }

    [Fact]
    public async Task AdminProbe_MissingLogPermission_MarksUsageCapabilitiesMissingPermission()
    {
        var (fixture, adapter) = CreateSystem();
        fixture.AdminScopes.Clear();
        fixture.AdminScopes.Add("user:read");

        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        var caps = CapMap(probe);
        Assert.True(probe.Available);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.Accounts]);
        Assert.Equal(CapabilityStatus.MissingPermission, caps[Capabilities.UsageDetail]);
        Assert.Equal(CapabilityStatus.MissingPermission, caps[Capabilities.UsageStats]);
        Assert.Equal(CapabilityStatus.MissingPermission, caps[Capabilities.UsageExport]);
        Assert.Equal(CapabilityStatus.MissingPermission, caps[Capabilities.Groups]);
        Assert.Contains(probe.Errors, e => e.Code == SourceErrorCode.PermissionDenied && e.Capability == Capabilities.UsageDetail);
        Assert.Contains(probe.Errors, e => e.Code == SourceErrorCode.PermissionDenied && e.Capability == Capabilities.UsageStats);
        Assert.DoesNotContain(Paths(fixture), p => p == "/api/log/export");
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task AdminProbe_AuthExpired_ReportsAuthExpiredAndUnavailable()
    {
        var (fixture, adapter) = CreateSystem();
        fixture.AuthExpired = true;
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        Assert.False(probe.Available);
        Assert.Contains(probe.Errors, e => e.Code == SourceErrorCode.AuthExpired);
        Assert.All(probe.Capabilities, c => Assert.NotEqual(CapabilityStatus.Available, c.Status));
    }

    [Fact]
    public async Task AdminSync_CompleteExport_ValidatesTrailerAndNormalizesPlatformValues()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        fixture.Requests.Clear();

        var result = await ((IUsageReader)adapter).ReadWindowAsync(AdminCtx(probe), new SourceWindow(T0, WindowEnd));

        Assert.True(result.Success);
        Assert.Equal(CoverageProof.Complete, result.Coverage);
        Assert.Null(result.Error);
        Assert.Equal(6, result.Events.Count);
        Assert.Equal(5, result.Events.Count(e => e.Kind == UsageEventKind.Consume));
        Assert.Equal(1, result.Events.Count(e => e.Kind == UsageEventKind.Refund));

        // Only the export endpoint is requested for a complete sync.
        Assert.Single(fixture.Requests);
        var request = fixture.Requests[0];
        Assert.Equal("GET", request.Method);
        Assert.Equal("Bearer nap_admin_test", request.Authorization);
        Assert.StartsWith("/api/log/export?", request.PathAndQuery);
        Assert.Contains($"start_timestamp={T0.ToUnixTimeSeconds()}", request.PathAndQuery);
        Assert.Contains($"end_timestamp={WindowEnd.ToUnixTimeSeconds() - 1}", request.PathAndQuery);

        // l1: ordinary group ratio, exclusive ratio -1 means no exclusive hit.
        var e1 = result.Events.Single(e => e.AccountRef == "42" && e.KeyRef == "101" && e.Multiplier == 0.5m);
        Assert.Equal("default", e1.Group);
        Assert.Equal("gpt-4o", e1.Model);
        Assert.Equal(UsageEventKind.Consume, e1.Kind);
        Assert.Equal(100000m, e1.Charge!.Quantity);
        Assert.Equal(500000m, e1.Charge.UnitsPerCurrency);
        Assert.Equal("USD", e1.Charge.Currency);
        Assert.Equal(T0.AddSeconds(3600), e1.EventTime);
        Assert.Equal("1001", e1.SourceRecordId); // admin export exposes the stable log row id
        Assert.NotNull(e1.RawEvidence);
        Assert.Contains("secret-channel-name", e1.RawEvidence);
        Assert.Contains("10.9.8.7", e1.RawEvidence);

        // l2: exclusive group ratio replaces the ordinary ratio and is never multiplied by it.
        var e2 = result.Events.Single(e => e.KeyRef == "102");
        Assert.Equal(0.2m, e2.Multiplier);
        Assert.Equal(50000m, e2.Charge!.Quantity);

        // l3: refund (type 6) becomes Refund kind and keeps the negative source quantity.
        var e3 = result.Events.Single(e => e.Kind == UsageEventKind.Refund);
        Assert.Equal("43", e3.AccountRef);
        Assert.Equal(-20000m, e3.Charge!.Quantity);
        Assert.Equal(0.5m, e3.Multiplier);

        // l4 is an error log (type 5) and is not a usage event; l5 has zero quota (not missing).
        var zeroQuota = result.Events.Single(e => e.Charge != null && e.Charge.Quantity == 0m);
        Assert.Equal("43", zeroQuota.AccountRef);
        Assert.Null(zeroQuota.KeyRef);
        Assert.Null(zeroQuota.Multiplier);
        Assert.Equal(UsageEventKind.Consume, zeroQuota.Kind);

        // l6 has an explicit zero multiplier, distinct from a missing multiplier.
        var zeroMultiplier = result.Events.Single(e => e.Charge != null && e.Charge.Quantity == 30000m);
        Assert.Equal(0m, zeroMultiplier.Multiplier);
        Assert.Equal("103", zeroMultiplier.KeyRef);

        // l7 has no quota field: the charge is missing, never zero-filled.
        var missingCharge = result.Events.Single(e => e.Charge == null);
        Assert.Equal("43", missingCharge.AccountRef);
        Assert.Null(missingCharge.Multiplier);
        Assert.Equal(UsageEventKind.Consume, missingCharge.Kind);
        Assert.Equal(6, result.Events.Count);
    }

    [Fact]
    public async Task AdminReaders_AccountsAndGroups_UseAllowlistedReads()
    {
        var (fixture, adapter) = CreateSystem();
        var ctx = new AdapterCallContext("site-1", "conn-1", "http://source.test", "nap_admin_test", AuthMode.Admin, null, T0, null, null);

        var accounts = await ((IAccountReader)adapter).ReadAccountsAsync(ctx, new AccountQuery(null, 10));
        Assert.Equal(2, accounts.Count);
        var alice = accounts.Single(a => a.AccountRef == "42");
        Assert.Equal("alice", alice.DisplayName);
        Assert.Equal("default", alice.Group);
        Assert.Equal(1200000m, alice.RemainingAmount);
        Assert.Equal(300000m, alice.UsedAmount);
        Assert.Equal(12, alice.RequestCount);

        var denied = await Assert.ThrowsAsync<SourceAdapterException>(() => ((IGroupCatalogReader)adapter).ReadGroupsAsync(ctx));
        Assert.Equal(SourceErrorCode.PermissionDenied, denied.Code);

        fixture.AdminScopes.Add("group:read");
        var groups = await ((IGroupCatalogReader)adapter).ReadGroupsAsync(ctx);
        Assert.Equal(new[] { "default", "vip" }, groups.Select(g => g.Name).ToArray());
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
        Assert.All(Paths(fixture), p => Assert.Contains(p, AdminAllowed));
    }

    [Fact]
    public async Task PersonalProbe_UsesOnlySelfEndpoints_AndReturnsLimitedCapabilities()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(PersonalProbeRequest());

        Assert.True(probe.Available);
        Assert.Equal("42", probe.PrincipalRef);
        Assert.Equal(AuthMode.Personal, probe.AuthMode);
        var caps = CapMap(probe);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.Identity]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageDetail]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageExport]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageStats]);
        Assert.Equal(CapabilityStatus.NotSupported, caps[Capabilities.Accounts]);
        Assert.Equal(CapabilityStatus.NotSupported, caps[Capabilities.Groups]);
        Assert.Equal(CapabilityStatus.NotSupported, caps[Capabilities.Keys]);
        Assert.Empty(probe.Errors);

        var paths = Paths(fixture);
        Assert.NotEmpty(paths);
        Assert.All(paths, p => Assert.Contains(p, PersonalAllowed));
        Assert.DoesNotContain("/api/user/", paths);
        Assert.DoesNotContain("/api/log/", paths);
        Assert.DoesNotContain("/api/log/stat", paths);
        Assert.DoesNotContain("/api/group/", paths);
        Assert.DoesNotContain("/api/log/export", paths);
        Assert.All(fixture.Requests, r =>
        {
            Assert.Equal("GET", r.Method);
            Assert.Equal("Bearer nap_personal_test", r.Authorization);
        });
    }

    [Fact]
    public async Task PersonalSync_ReadsOnlySelfLogs_AndPersonalAccountEnumerationIsRejected()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(PersonalProbeRequest());
        fixture.Requests.Clear();

        var result = await ((IUsageReader)adapter).ReadWindowAsync(PersonalCtx(probe), new SourceWindow(T0, WindowEnd));
        Assert.True(result.Success);
        Assert.Equal(CoverageProof.Complete, result.Coverage);
        Assert.Equal(2, result.Events.Count);
        Assert.All(result.Events, e => Assert.Equal("42", e.AccountRef));
        Assert.Contains(result.Events, e => e.KeyRef == "101" && e.Multiplier == 0.5m);
        Assert.Contains(result.Events, e => e.KeyRef == "102" && e.Multiplier == 0.2m);
        Assert.All(result.Events, e => Assert.Equal(UsageEventKind.Consume, e.Kind));
        Assert.All(result.Events, e => Assert.Null(e.SourceRecordId)); // personal display ids are not stable
        Assert.Single(fixture.Requests);
        Assert.StartsWith("/api/log/self/export?", fixture.Requests[0].PathAndQuery);

        var before = fixture.Requests.Count;
        var ex = await Assert.ThrowsAsync<SourceAdapterException>(() => ((IAccountReader)adapter).ReadAccountsAsync(PersonalCtx(probe), new AccountQuery(null, 10)));
        Assert.Equal(SourceErrorCode.NotSupported, ex.Code);
        Assert.Equal(before, fixture.Requests.Count);
        var ex2 = await Assert.ThrowsAsync<SourceAdapterException>(() => ((IGroupCatalogReader)adapter).ReadGroupsAsync(PersonalCtx(probe)));
        Assert.Equal(SourceErrorCode.NotSupported, ex2.Code);
        Assert.Equal(before, fixture.Requests.Count);
    }

    [Fact]
    public async Task PersonalExportDisabled_ProbeMarksExportNotSupported_AndSyncFallsBackToPagination()
    {
        var (fixture, adapter) = CreateSystem();
        fixture.UserExportEnabled = false;
        fixture.FixturePageSize = 1;
        var probe = await adapter.ProbeAsync(PersonalProbeRequest());
        var caps = CapMap(probe);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageDetail]);
        Assert.Equal(CapabilityStatus.NotSupported, caps[Capabilities.UsageExport]);
        var exportCap = probe.Capabilities.Single(c => c.Name == Capabilities.UsageExport);
        Assert.Equal("export_disabled", exportCap.Detail);
        fixture.Requests.Clear();

        var result = await ((IUsageReader)adapter).ReadWindowAsync(PersonalCtx(probe), new SourceWindow(T0, WindowEnd));
        Assert.True(result.Success);
        Assert.Equal(CoverageProof.Unprovable, result.Coverage);
        Assert.Null(result.Error);
        Assert.Contains("export_disabled", result.CoverageNotes!);
        Assert.Contains("pagination_fallback", result.CoverageNotes!);
        Assert.Equal(2, result.Events.Count);
        Assert.All(result.Events, e => Assert.Equal("42", e.AccountRef));
        Assert.DoesNotContain(fixture.Requests, r => r.PathAndQuery.Contains("export", StringComparison.OrdinalIgnoreCase));
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
        var paged = fixture.Requests.Where(r => r.PathAndQuery.StartsWith("/api/log/self?")).ToList();
        Assert.Equal(2, paged.Count);
        Assert.Contains(paged, r => r.PathAndQuery.Contains("p=1"));
        Assert.Contains(paged, r => r.PathAndQuery.Contains("p=2"));
        Assert.All(Paths(fixture), p => Assert.Contains(p, PersonalAllowed));
    }

    [Fact]
    public async Task AdminExportEndpointMissing_FallsBackToPagedReads_WithUnprovableCoverage()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        fixture.ExportEndpointMissing = true;
        fixture.FixturePageSize = 2;
        fixture.Requests.Clear();

        var result = await ((IUsageReader)adapter).ReadWindowAsync(AdminCtx(probe), new SourceWindow(T0, WindowEnd));
        Assert.True(result.Success);
        Assert.Equal(CoverageProof.Unprovable, result.Coverage);
        Assert.Contains("export_unavailable", result.CoverageNotes!);
        Assert.Contains("pagination_fallback", result.CoverageNotes!);
        Assert.Equal(6, result.Events.Count);
        Assert.Equal(5, result.Events.Count(e => e.Kind == UsageEventKind.Consume));
        Assert.Contains(fixture.Requests, r => r.PathAndQuery.StartsWith("/api/log/export?"));
        var paged = fixture.Requests.Where(r => r.PathAndQuery.StartsWith("/api/log/?")).ToList();
        Assert.Equal(4, paged.Count); // 7 raw log rows (including the non-usage error log) in pages of 2
        Assert.All(paged, r => Assert.Contains("page_size=100", r.PathAndQuery));
        Assert.Contains(paged, r => r.PathAndQuery.Contains("p=1"));
        Assert.Contains(paged, r => r.PathAndQuery.Contains("p=2"));
        Assert.Contains(paged, r => r.PathAndQuery.Contains("p=3"));
        Assert.Contains(paged, r => r.PathAndQuery.Contains("p=4"));
        Assert.All(fixture.Requests, r => Assert.Equal("GET", r.Method));
    }

    [Fact]
    public async Task AdminExportDisabledBusinessResponse_FallsBackToPagination()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        fixture.ExportBodyOverride = "{\"success\":false,\"message\":\"Log export is disabled\"}";
        fixture.Requests.Clear();

        var result = await ((IUsageReader)adapter).ReadWindowAsync(AdminCtx(probe), new SourceWindow(T0, WindowEnd));
        Assert.True(result.Success);
        Assert.Equal(CoverageProof.Unprovable, result.Coverage);
        Assert.Contains(result.CoverageNotes!, n => n == "export_disabled" || n == "export_unavailable");
        Assert.Contains("pagination_fallback", result.CoverageNotes!);
        Assert.Equal(6, result.Events.Count);
        Assert.Contains(fixture.Requests, r => r.PathAndQuery.StartsWith("/api/log/?"));
    }

    [Theory]
    [InlineData("missing-trailer", SourceErrorCode.IncompleteExport)]
    [InlineData("count-mismatch", SourceErrorCode.IncompleteExport)]
    [InlineData("success-false", SourceErrorCode.IncompleteExport)]
    [InlineData("export-busy", SourceErrorCode.ExportBusy)]
    [InlineData("truncated", SourceErrorCode.IncompleteExport)]
    [InlineData("empty", SourceErrorCode.IncompleteExport)]
    [InlineData("rate-limited", SourceErrorCode.RateLimited)]
    [InlineData("server-error", SourceErrorCode.Transient)]
    [InlineData("permission-revoked", SourceErrorCode.PermissionDenied)]
    public async Task ExportFailures_AreClassified_AndProduceNoEvents(string mode, SourceErrorCode expected)
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        var lines = ExportLines(fixture);
        switch (mode)
        {
            case "missing-trailer":
                fixture.ExportBodyOverride = lines;
                break;
            case "count-mismatch":
                fixture.ExportBodyOverride = lines + "\n" + "{\"success\":true,\"message\":\"\",\"data\":{\"count\":99}}";
                break;
            case "success-false":
                fixture.ExportBodyOverride = lines + "\n" + "{\"success\":false,\"message\":\"Failed to export logs\"}";
                break;
            case "export-busy":
                fixture.ExportBodyOverride = lines + "\n" + "{\"success\":false,\"message\":\"Another log export is running. Try again after it finishes.\"}";
                break;
            case "truncated":
                var full = lines + "\n" + "{\"success\":true,\"message\":\"\",\"data\":{\"count\":6}}";
                fixture.ExportBodyOverride = full[..^8];
                break;
            case "empty":
                fixture.ExportBodyOverride = "";
                break;
            case "rate-limited":
                fixture.ExportStatusCodeOverride = 429;
                break;
            case "server-error":
                fixture.ExportStatusCodeOverride = 500;
                break;
            case "permission-revoked":
                fixture.AdminScopes.Clear();
                fixture.AdminScopes.Add("user:read");
                break;
        }

        var result = await ((IUsageReader)adapter).ReadWindowAsync(AdminCtx(probe), new SourceWindow(T0, WindowEnd));
        Assert.False(result.Success);
        Assert.Empty(result.Events);
        Assert.NotNull(result.Error);
        Assert.Equal(expected, result.Error!.Code);
        if (mode == "count-mismatch")
        {
            Assert.Contains("count mismatch", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        }
        if (mode == "missing-trailer" || mode == "truncated")
        {
            Assert.Contains("trailer", result.Error.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ReadWindow_RejectsInvertedWindow()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        fixture.Requests.Clear();
        var result = await ((IUsageReader)adapter).ReadWindowAsync(AdminCtx(probe), new SourceWindow(WindowEnd, T0));
        Assert.False(result.Success);
        Assert.Equal(SourceErrorCode.WindowRejected, result.Error!.Code);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task ExportAndPagination_HonorHalfOpenSubSecondWindowBounds()
    {
        var fixture = new NewApiFixture();
        long b = T0.ToUnixTimeSeconds();
        fixture.Logs.Add(new FixtureLog { Id = 5001, UserId = 42, CreatedAt = b + 3600, Type = 2, Quota = 10000, ModelName = "m", Group = "default", TokenId = 101, Other = "{\"group_ratio\":1}" });
        fixture.Logs.Add(new FixtureLog { Id = 5002, UserId = 42, CreatedAt = b + 3601, Type = 2, Quota = 20000, ModelName = "m", Group = "default", TokenId = 101, Other = "{\"group_ratio\":1}" });
        fixture.Logs.Add(new FixtureLog { Id = 5003, UserId = 42, CreatedAt = b + 7200, Type = 2, Quota = 30000, ModelName = "m", Group = "default", TokenId = 101, Other = "{\"group_ratio\":1}" });
        var adapter = new NewApiAdapter(new HttpClient(fixture.CreateHandler(), disposeHandler: false));
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        var ctx = AdminCtx(probe);
        var b1 = T0.AddHours(1);

        // to has a fractional second: [T0, b1 + 0.5s) includes the record created at floor(to) == b1.
        var toFractional = b1.AddMilliseconds(500);
        fixture.Requests.Clear();
        var export = await ((IUsageReader)adapter).ReadWindowAsync(ctx, new SourceWindow(T0, toFractional));
        Assert.True(export.Success);
        Assert.Equal(CoverageProof.Complete, export.Coverage);
        var exportEvent = Assert.Single(export.Events);
        Assert.Equal(b1, exportEvent.EventTime);
        Assert.Equal(10000m, exportEvent.Charge!.Quantity);
        var exportRequest = fixture.Requests.Single(r => r.PathAndQuery.StartsWith("/api/log/export?"));
        Assert.Contains($"start_timestamp={b}", exportRequest.PathAndQuery);
        Assert.Contains($"end_timestamp={b + 3600}", exportRequest.PathAndQuery);

        // Pagination fallback uses the same inclusive source end for a fractional to.
        fixture.ExportEndpointMissing = true;
        fixture.FixturePageSize = 2;
        fixture.Requests.Clear();
        var paged = await ((IUsageReader)adapter).ReadWindowAsync(ctx, new SourceWindow(T0, toFractional));
        Assert.True(paged.Success);
        Assert.Equal(CoverageProof.Unprovable, paged.Coverage);
        var pagedEvent = Assert.Single(paged.Events);
        Assert.Equal(b1, pagedEvent.EventTime);
        var pageRequest = fixture.Requests.First(r => r.PathAndQuery.StartsWith("/api/log/?"));
        Assert.Contains($"end_timestamp={b + 3600}", pageRequest.PathAndQuery);
        fixture.ExportEndpointMissing = false;

        // A fractional from excludes records in the same second that are before from (b1 < b1.5),
        // while keeping the next whole second that is >= from.
        var fromFractional = await ((IUsageReader)adapter).ReadWindowAsync(ctx, new SourceWindow(b1.AddMilliseconds(500), T0.AddHours(2)));
        Assert.True(fromFractional.Success);
        Assert.Equal(CoverageProof.Complete, fromFractional.Coverage);
        Assert.Equal(new[] { b + 3601L }, fromFractional.Events.Select(e => e.EventTime.ToUnixTimeSeconds()).ToArray());

        // Exact whole-second, half-open end: record at to (b + 3601) is excluded, record at b + 3600 is included.
        var exactTo = await ((IUsageReader)adapter).ReadWindowAsync(ctx, new SourceWindow(b1, b1.AddSeconds(1)));
        Assert.True(exactTo.Success);
        Assert.Equal(new[] { b + 3600L }, exactTo.Events.Select(e => e.EventTime.ToUnixTimeSeconds()).ToArray());

        // Window fully inside one second: the whole-second record at b1 is outside [b1.1, b1.9); success with no events.
        var subSecond = await ((IUsageReader)adapter).ReadWindowAsync(ctx, new SourceWindow(b1.AddMilliseconds(100), b1.AddMilliseconds(900)));
        Assert.True(subSecond.Success);
        Assert.Empty(subSecond.Events);
        Assert.Equal(CoverageProof.Complete, subSecond.Coverage);
    }

    [Fact]
    public async Task ExportFailure_DoesNotEchoRawSourceMessage()
    {
        var (fixture, adapter) = CreateSystem();
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        var lines = ExportLines(fixture);
        fixture.ExportBodyOverride = lines + "\n" + "{\"success\":false,\"message\":\"UPSTREAM-SECRET-RAW-EXPORT-9f3a\"}";
        var result = await ((IUsageReader)adapter).ReadWindowAsync(AdminCtx(probe), new SourceWindow(T0, WindowEnd));
        Assert.False(result.Success);
        Assert.Equal(SourceErrorCode.IncompleteExport, result.Error!.Code);
        Assert.Equal("The source platform reported an export failure.", result.Error.Message);
        Assert.DoesNotContain("UPSTREAM-SECRET", result.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("success", result.Error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Probe_BusinessFailure_DoesNotEchoRawSourceMessage()
    {
        var (fixture, adapter) = CreateSystem();
        fixture.AdminScopes.Add("group:read");
        fixture.GroupBusinessFailureMessage = "UPSTREAM-SECRET-RAW-PROBE-77";
        var probe = await adapter.ProbeAsync(AdminProbeRequest());
        var error = probe.Errors.Single(e => e.Capability == Capabilities.Groups);
        Assert.Equal(SourceErrorCode.InvalidResponse, error.Code);
        Assert.Equal("The source platform reported a business failure.", error.Message);
        Assert.DoesNotContain("UPSTREAM-SECRET", error.Message, StringComparison.Ordinal);
        var caps = CapMap(probe);
        Assert.Equal(CapabilityStatus.Error, caps[Capabilities.Groups]);
        Assert.Equal(CapabilityStatus.Available, caps[Capabilities.UsageDetail]);
    }

    [Fact]
    public async Task StructuralValidationErrors_UseGenericMessages_WithoutPlatformFieldNames()
    {
        string[] forbidden = { "quota", "created_at", "user_id", "type", "token_id", "token_name", "model_name", "group_ratio", "user_group_ratio", "other", "channel", "ip", "success", "data", "items", "total" };
        void AssertGeneric(string message)
        {
            Assert.False(string.IsNullOrWhiteSpace(message));
            foreach (var token in forbidden)
            {
                Assert.DoesNotContain(token, message, StringComparison.OrdinalIgnoreCase);
            }
            Assert.DoesNotContain("Field '", message, StringComparison.OrdinalIgnoreCase);
        }

        var trailer = "{\"success\":true,\"message\":\"\",\"data\":{\"count\":1}}";
        string[] malformedLines =
        {
            "{\"id\":1,\"user_id\":42,\"created_at\":1765670400,\"type\":2,\"quota\":\"bad\",\"model_name\":\"m\",\"group\":\"g\",\"token_id\":101,\"other\":\"{}\"}",
            "{\"id\":1,\"user_id\":42,\"type\":2,\"quota\":100,\"model_name\":\"m\",\"group\":\"g\",\"token_id\":101,\"other\":\"{}\"}",
            "{\"id\":1,\"created_at\":1765670400,\"type\":2,\"quota\":100,\"model_name\":\"m\",\"group\":\"g\",\"token_id\":101,\"other\":\"{}\"}",
            "{\"id\":1,\"user_id\":42,\"created_at\":1765670400,\"quota\":100,\"model_name\":\"m\",\"group\":\"g\",\"token_id\":101,\"other\":\"{}\"}",
            "{\"id\":1,\"user_id\":42,\"created_at\":1765670400,\"type\":2,\"quota\":100,\"model_name\":42,\"group\":\"g\",\"token_id\":101,\"other\":\"{}\"}",
            "{\"id\":1,\"user_id\":42,\"created_at\":1765670400,\"type\":2,\"quota\":100,\"model_name\":\"m\",\"group\":\"g\",\"token_id\":\"bad\",\"other\":\"{}\"}"
        };
        foreach (var line in malformedLines)
        {
            var (fixture, adapter) = CreateSystem();
            fixture.ExportBodyOverride = line + "\n" + trailer;
            var probe = await adapter.ProbeAsync(AdminProbeRequest());
            var result = await ((IUsageReader)adapter).ReadWindowAsync(AdminCtx(probe), new SourceWindow(T0, WindowEnd));
            Assert.False(result.Success);
            Assert.Equal(SourceErrorCode.InvalidResponse, result.Error!.Code);
            AssertGeneric(result.Error.Message);
        }

        // A malformed status payload (units value has an unexpected format) yields a generic probe error.
        {
            var (fixture, adapter) = CreateSystem();
            fixture.StatusDataOverrideJson = "{\"version\":\"v\",\"quota_per_unit\":\"bad\",\"usd_exchange_rate\":7.3}";
            var probe = await adapter.ProbeAsync(AdminProbeRequest());
            Assert.False(probe.Available);
            var error = Assert.Single(probe.Errors);
            Assert.Equal(SourceErrorCode.InvalidResponse, error.Code);
            AssertGeneric(error.Message);
        }
    }
}
