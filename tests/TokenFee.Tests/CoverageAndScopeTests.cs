using System.Text.Json;
using TokenFee.Adapters.Testing;

namespace TokenFee.Tests;

public class CoverageAndScopeTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;
    private static readonly DateTimeOffset DayEnd = TestTimes.T0.AddDays(1);

    private static FakeSourceAdapter NewFake(bool exportEnabled = true) => new() { PlatformType = "fake", UnitsPerCurrency = 100m, SourceFxRate = 7.3m, ExportEnabled = exportEnabled };

    [Fact]
    public async Task TC07_DualPersonalConnections_PreviewOfAccountA_IsNotDeletedByCompleteSyncOfAccountB()
    {
        var clock = new TestClock(T);
        var fake = NewFake(exportEnabled: false);
        fake.Events.Add(new FakeEvent { SourceRecordId = "a1", AccountRef = "A", KeyRef = "kA", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "b1", AccountRef = "B", KeyRef = "kB", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(2), Quantity = 2000m });
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();
        var site = await client.CreateSite("Dual Personal Site", "fake");
        var siteId = site.Str("siteId");
        var connA = await client.CreateConnection(siteId, "personal", "cred-personal-a", principalRef: "A", name: "personal-a");
        var connB = await client.CreateConnection(siteId, "personal", "cred-personal-b", principalRef: "B", name: "personal-b");
        var idA = connA.Str("connectionId");
        var idB = connB.Str("connectionId");

        // A probes while export is disabled, then syncs: its data is only a provable-preview (unverifiable coverage) for account A.
        var probeA = await client.Probe(idA);
        Assert.Equal("not_supported", probeA.P("capabilities").EnumerateArray().Single(c => c.Str("name") == "usage.export").Str("status"));
        var previewSyncA = await client.Sync(idA, T, DayEnd);
        Assert.Equal("preview_unverifiable", previewSyncA.Str("status"));
        Assert.Equal(1, previewSyncA.Int("insertedCount"));

        // B probes after export is enabled, then completes a published sync for account B only.
        fake.ExportEnabled = true;
        var probeB = await client.Probe(idB);
        Assert.Equal("available", probeB.P("capabilities").EnumerateArray().Single(c => c.Str("name") == "usage.export").Str("status"));
        var syncB = await client.Sync(idB, T, DayEnd);
        Assert.Equal("published", syncB.Str("status"));
        Assert.Equal(1, syncB.Int("insertedCount"));

        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage");
        var items = usage.P("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        var itemA = items.Single(i => i.Str("accountRef") == "A");
        var itemB = items.Single(i => i.Str("accountRef") == "B");
        // Account A's preview data must survive B's complete sync; it stays provisional and cannot be settled automatically.
        Assert.Equal("unverifiable", itemA.Str("completeness"));
        Assert.False(itemA.Bool("settlementEligible"));
        Assert.Equal("1000", itemA.P("charge").Str("quantity"));
        Assert.Equal("complete", itemB.Str("completeness"));
        Assert.True(itemB.Bool("settlementEligible"));
        Assert.Equal("2000", itemB.P("charge").Str("quantity"));
        // Site coverage is only partial: B's personal sync proves account B only, and A's preview proves nothing yet.
        Assert.Equal("partial", usage.P("coverage").Str("status"));
        var siteCov = usage.P("coverage").P("sites").EnumerateArray().Single();
        Assert.False(siteCov.Bool("siteComplete"));
        Assert.Equal(new[] { "B" }, siteCov.P("provenAccounts").EnumerateArray().Select(a => a.GetString()).ToArray());
    }

    [Fact]
    public async Task TC07_PersonalOnlyCoverage_IsPartial_AndBlocksStatementConfirmation_UntilSiteWideAdminSync()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        fake.Events.Add(new FakeEvent { SourceRecordId = "a1", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "a2", AccountRef = "43", KeyRef = "201", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(2), Quantity = 500m });
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();
        var site = await client.CreateSite("Personal Only Site", "fake");
        var siteId = site.Str("siteId");
        var personal = await client.CreateConnection(siteId, "personal", "cred-personal", principalRef: "42", name: "personal");
        var personalId = personal.Str("connectionId");
        var probe = await client.Probe(personalId);
        Assert.Equal("42", probe.Str("principalRef"));
        var personalSync = await client.Sync(personalId, T, DayEnd);
        Assert.Equal("published", personalSync.Str("status"));
        Assert.Equal(1, personalSync.Int("insertedCount"));

        await client.Assign("cust-1", siteId, "42", "101", T);
        await client.Assign("cust-2", siteId, "43", "201", T);
        await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
        await client.PublishPrice("cust-2", "sale", siteId, "gpt", "gpt-4o", T);

        string UsageUrl(string query) => $"/v1/usage?{query}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}";
        var usage1 = (await client.GetJson(UsageUrl($"siteId={siteId}"))).Ok(200, "usage site");
        Assert.Equal("partial", usage1.P("coverage").Str("status"));
        var siteCov = usage1.P("coverage").P("sites").EnumerateArray().Single();
        Assert.Equal("partial", siteCov.Str("status"));
        Assert.False(siteCov.Bool("siteComplete"));
        Assert.Equal(new[] { "42" }, siteCov.P("provenAccounts").EnumerateArray().Select(a => a.GetString()).ToArray());
        // Only account 42 was collected; account 43 is not represented as zero consumption with complete coverage.
        Assert.Equal(1, usage1.P("items").GetArrayLength());
        var usage2 = (await client.GetJson(UsageUrl("customerId=cust-2"))).Ok(200, "usage cust2");
        Assert.Equal("partial", usage2.P("coverage").Str("status"));
        Assert.Equal(0, usage2.P("items").GetArrayLength());

        // Preview for the covered account still carries a partial-coverage blocker and cannot be confirmed.
        var preview1 = await client.Preview("cust-1", "sale", T, DayEnd);
        Assert.Equal("partial", preview1.Str("coverage"));
        Assert.NotEmpty(preview1.P("lines").EnumerateArray());
        var blocker1 = Assert.Single(preview1.P("blockers").EnumerateArray());
        Assert.Equal("coverage_partial", blocker1.Str("code"));
        Assert.Equal(siteId, blocker1.Str("siteId"));
        var confirm1 = await client.PostJson($"/v1/statements/{preview1.Str("statementId")}/confirm", new { revision = 1, basis = "auto" });
        Assert.Equal(409, confirm1.Status);
        Assert.Equal("statement_has_blockers", confirm1.ErrorCode());

        // Preview for the uncovered account is also blocked, not treated as a zero-consumption complete statement.
        var preview2 = await client.Preview("cust-2", "sale", T, DayEnd);
        Assert.Equal("partial", preview2.Str("coverage"));
        Assert.Empty(preview2.P("lines").EnumerateArray());
        Assert.Equal("coverage_partial", Assert.Single(preview2.P("blockers").EnumerateArray()).Str("code"));
        var confirm2 = await client.PostJson($"/v1/statements/{preview2.Str("statementId")}/confirm", new { revision = 1, basis = "auto" });
        Assert.Equal(409, confirm2.Status);
        Assert.Equal("statement_has_blockers", confirm2.ErrorCode());

        // A partial-window admin sync still leaves the full period unproven: partial coverage, blocked.
        var admin = await client.CreateConnection(siteId, "admin", "cred-admin");
        var adminId = admin.Str("connectionId");
        await client.Probe(adminId);
        var halfSync = await client.Sync(adminId, T, T.AddHours(12));
        Assert.Equal("published", halfSync.Str("status"));
        Assert.Equal(1, halfSync.Int("insertedCount")); // account 43 inserted; account 42 already stored by the personal sync
        var usageHalf = (await client.GetJson(UsageUrl($"siteId={siteId}"))).Ok(200, "usage half");
        Assert.Equal("partial", usageHalf.P("coverage").Str("status"));
        Assert.False(usageHalf.P("coverage").P("sites").EnumerateArray().Single().Bool("siteComplete"));
        var previewHalf = await client.Preview("cust-1", "sale", T, DayEnd);
        Assert.Equal("partial", previewHalf.Str("coverage"));
        Assert.Equal("coverage_partial", Assert.Single(previewHalf.P("blockers").EnumerateArray()).Str("code"));

        // Once a site-wide admin sync covers the whole period, the site is complete and statements can be confirmed.
        var fullSync = await client.Sync(adminId, T, DayEnd);
        Assert.Equal("published", fullSync.Str("status"));
        Assert.Equal(0, fullSync.Int("insertedCount"));
        var usageFull = (await client.GetJson(UsageUrl($"siteId={siteId}"))).Ok(200, "usage full");
        Assert.Equal("complete", usageFull.P("coverage").Str("status"));
        var fullCov = usageFull.P("coverage").P("sites").EnumerateArray().Single();
        Assert.Equal("complete", fullCov.Str("status"));
        Assert.True(fullCov.Bool("siteComplete"));
        var previewOk1 = await client.Preview("cust-1", "sale", T, DayEnd);
        Assert.Equal("complete", previewOk1.Str("coverage"));
        Assert.Empty(previewOk1.P("blockers").EnumerateArray());
        Assert.Equal(1, previewOk1.P("lines").GetArrayLength());
        var confirmOk = await client.Confirm(previewOk1.Str("statementId"), 1, "coverage-fixed-1");
        Assert.Equal("70", confirmOk.Str("totalAmount"));
        var previewOk2 = await client.Preview("cust-2", "sale", T, DayEnd);
        Assert.Empty(previewOk2.P("blockers").EnumerateArray());
        var line2 = Assert.Single(previewOk2.P("lines").EnumerateArray());
        Assert.Equal("201", line2.Str("keyRef"));
        Assert.Equal("35", previewOk2.Str("totalAmount"));
    }

    [Fact]
    public async Task TC04_ProbedRealPrincipal_IsAuthoritative_ManualMismatchIsRejected()
    {
        var fixture = new NewApiFixture();
        fixture.Logs.Add(new FixtureLog { Id = 7001, UserId = 42, CreatedAt = T.AddHours(1).ToUnixTimeSeconds(), Type = 2, Quota = 100000, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = "{\"group_ratio\":1}" });
        using var factory = new ApiFactory(new TestClock(T)) { NewApiHandler = fixture.CreateHandler() };
        var client = factory.CreateClient();
        var site = await client.CreateSite("Principal Site", "newapi");
        var siteId = site.Str("siteId");

        // A manually supplied principalRef that conflicts with the real subject from /api/user/self rejects the probe and persists nothing.
        var mismatched = await client.CreateConnection(siteId, "personal", "nap_personal_test", principalRef: "99", name: "mismatch");
        var mismatchId = mismatched.Str("connectionId");
        var rejected = await client.PostRaw($"/v1/connections/{mismatchId}/probe", "{}");
        Assert.Equal(409, rejected.Status);
        Assert.Equal("principal_mismatch", rejected.ErrorCode());
        var mismatchedAfter = (await client.GetJson($"/v1/connections/{mismatchId}")).Ok(200, "connection");
        Assert.Equal("99", mismatchedAfter.Str("principalRef"));
        Assert.Null(mismatchedAfter.StrOrNull("lastProbeAt"));
        var syncWithoutProbe = await client.PostJson($"/v1/connections/{mismatchId}/sync", new Dictionary<string, object?> { ["from"] = T.ToString("o"), ["to"] = DayEnd.ToString("o") });
        Assert.Equal(409, syncWithoutProbe.Status);
        Assert.Equal("probe_required", syncWithoutProbe.ErrorCode());

        // When principalRef is omitted, the real probed subject is adopted as the connection's principal.
        var auto = await client.CreateConnection(siteId, "personal", "nap_personal_test", principalRef: null, name: "auto");
        var autoId = auto.Str("connectionId");
        Assert.Null(auto.StrOrNull("principalRef"));
        var probe = await client.Probe(autoId);
        Assert.Equal("42", probe.Str("principalRef"));
        var autoAfter = (await client.GetJson($"/v1/connections/{autoId}")).Ok(200, "connection auto");
        Assert.Equal("42", autoAfter.Str("principalRef"));
        var sync = await client.Sync(autoId, T, DayEnd);
        Assert.Equal("published", sync.Str("status"));
        Assert.Equal(1, sync.Int("insertedCount"));
        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage");
        var cov = usage.P("coverage").P("sites").EnumerateArray().Single();
        Assert.Equal("partial", cov.Str("status"));
        Assert.Equal(new[] { "42" }, cov.P("provenAccounts").EnumerateArray().Select(a => a.GetString()).ToArray());
    }
}
