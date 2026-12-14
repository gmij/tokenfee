using System.Text.Json;

namespace TokenFee.Tests;

public class NewApiApiIntegrationTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;
    private static readonly DateTimeOffset DayEnd = TestTimes.T0.AddDays(1);

    private static void AddLogs(NewApiFixture fixture)
    {
        long b = T.ToUnixTimeSeconds();
        fixture.Logs.Add(new FixtureLog { Id = 1001, UserId = 42, CreatedAt = b + 3600, Type = 2, Quota = 100000, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = "{\"group_ratio\":0.5,\"user_group_ratio\":-1}" });
        fixture.Logs.Add(new FixtureLog { Id = 1002, UserId = 42, CreatedAt = b + 3700, Type = 2, Quota = 50000, ModelName = "gpt-4o", Group = "vip", TokenId = 102, Other = "{\"group_ratio\":1.0,\"user_group_ratio\":0.2}" });
        fixture.Logs.Add(new FixtureLog { Id = 1003, UserId = 43, CreatedAt = b + 4000, Type = 2, Quota = 30000, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = "{\"group_ratio\":0.5}" });
    }

    [Fact]
    public async Task TC04_MissingPermissionConnection_IsMarkedMissingPermission_AndBlockedBeforeCollection()
    {
        var fixture = new NewApiFixture();
        AddLogs(fixture);
        fixture.AdminScopes.Clear();
        fixture.AdminScopes.Add("user:read");
        using var factory = new ApiFactory(new TestClock(T)) { NewApiHandler = fixture.CreateHandler() };
        var client = factory.CreateClient();
        var site = await client.CreateSite("New API limited", "newapi");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId, "admin", "nap_limited_test");
        var connId = conn.Str("connectionId");
        Assert.Equal("test", conn.Str("credentialLast4"));
        Assert.Null(conn.StrOrNull("credential"));

        var probe = await client.Probe(connId);
        Assert.True(probe.Bool("available"));
        var caps = probe.P("capabilities").EnumerateArray().ToDictionary(c => c.Str("name"), c => c.Str("status"));
        Assert.Equal("available", caps["accounts"]);
        Assert.Equal("missing_permission", caps["usage.detail"]);
        Assert.Equal("missing_permission", caps["usage.export"]);
        Assert.Equal("missing_permission", caps["usage.stats"]);
        Assert.Equal("missing_permission", caps["groups"]);
        Assert.Contains(probe.P("errors").EnumerateArray(), e => e.Str("code") == "PermissionDenied" && e.StrOrNull("capability") == "usage.detail");
        Assert.DoesNotContain(fixture.Requests, r => r.Method != "GET");
        Assert.DoesNotContain(fixture.Requests, r => r.PathAndQuery.Contains("export", StringComparison.OrdinalIgnoreCase));

        var requestCountAfterProbe = fixture.Requests.Count;
        var sync = await client.PostJson($"/v1/connections/{connId}/sync", new Dictionary<string, object?> { ["from"] = T.ToString("o"), ["to"] = DayEnd.ToString("o") });
        Assert.Equal(409, sync.Status);
        Assert.Equal("capability_unavailable", sync.ErrorCode());
        Assert.Equal(requestCountAfterProbe, fixture.Requests.Count); // no collection call was attempted

        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}")).Ok(200, "usage");
        Assert.Equal(0, usage.P("items").GetArrayLength());
        Assert.Equal("no_data", usage.P("coverage").Str("status"));
        Assert.Equal(0, (await client.GetJson($"/v1/sites/{siteId}/syncs")).Ok(200, "syncs").P("items").GetArrayLength());
    }

    [Fact]
    public async Task TC03_TC04_PersonalConnection_ThroughApi_ProbesAndSyncsOnlySelfLogs()
    {
        var fixture = new NewApiFixture();
        AddLogs(fixture);
        fixture.FixturePageSize = 1;
        using var factory = new ApiFactory(new TestClock(T)) { NewApiHandler = fixture.CreateHandler() };
        var client = factory.CreateClient();
        var site = await client.CreateSite("New API personal", "newapi");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId, "personal", "nap_personal_test", principalRef: "42");
        var connId = conn.Str("connectionId");

        var probe = await client.Probe(connId);
        Assert.True(probe.Bool("available"));
        Assert.Equal("42", probe.Str("principalRef"));
        Assert.Equal("personal", probe.Str("authMode"));
        Assert.Equal("v0.9.0-test", probe.Str("version"));
        Assert.Equal(T, DateTimeOffset.Parse(probe.Str("lastVerifiedAt")));
        var caps = probe.P("capabilities").EnumerateArray().ToDictionary(c => c.Str("name"), c => c.Str("status"));
        Assert.Equal("available", caps["identity"]);
        Assert.Equal("available", caps["usage.detail"]);
        Assert.Equal("available", caps["usage.export"]);
        Assert.Equal("available", caps["usage.stats"]);
        Assert.Equal("not_supported", caps["accounts"]);
        Assert.Equal("not_supported", caps["groups"]);
        Assert.Equal("not_supported", caps["keys"]);
        Assert.Equal("500000", probe.P("meter").Str("unitsPerCurrency"));
        Assert.Equal("7.3", probe.P("meter").Str("sourceFxRate"));
        Assert.Empty(probe.P("errors").EnumerateArray());

        // Probe only used self endpoints.
        var probePaths = fixture.Requests.Select(r => r.PathAndQuery.Split('?')[0]).Distinct().ToList();
        string[] personalEndpoints = { "/api/status", "/api/user/self", "/api/log/self/stat", "/api/log/self" };
        Assert.All(probePaths, p => Assert.Contains(p, personalEndpoints));
        Assert.DoesNotContain("/api/log/", probePaths);
        Assert.DoesNotContain("/api/user/", probePaths);
        Assert.DoesNotContain("/api/log/export", probePaths);
        Assert.DoesNotContain("/api/group/", probePaths);

        fixture.Requests.Clear();
        var sync = await client.Sync(connId, T, DayEnd);
        Assert.Equal("published", sync.Str("status"));
        Assert.Equal(2, sync.Int("insertedCount"));
        Assert.Equal(2, sync.Int("eventCount"));
        Assert.Single(fixture.Requests);
        Assert.Equal("GET", fixture.Requests[0].Method);
        Assert.StartsWith("/api/log/self/export?", fixture.Requests[0].PathAndQuery);

        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage");
        usage.AssertNoForbiddenPlatformFields("usage from New API fixture");
        // A personal connection only proves its own account; the site is not complete without a site-wide admin sync.
        Assert.Equal("partial", usage.P("coverage").Str("status"));
        var personalCoverage = usage.P("coverage").P("sites").EnumerateArray().Single();
        Assert.Equal("partial", personalCoverage.Str("status"));
        Assert.False(personalCoverage.Bool("siteComplete"));
        Assert.Equal(new[] { "42" }, personalCoverage.P("provenAccounts").EnumerateArray().Select(a => a.GetString()).ToArray());
        Assert.Equal(2, usage.P("items").GetArrayLength());
        var items = usage.P("items").EnumerateArray().ToList();
        Assert.All(items, i => Assert.Equal("42", i.Str("accountRef")));
        Assert.All(items, i => Assert.Equal("consume", i.Str("eventKind")));
        Assert.Equal(new[] { "101", "102" }, items.Select(i => i.Str("keyRef")).OrderBy(k => k).ToArray());
        var withKey101 = items.Single(i => i.Str("keyRef") == "101");
        Assert.Equal("100000", withKey101.P("charge").Str("quantity"));
        Assert.Equal("500000", withKey101.P("charge").Str("unitsPerCurrency"));
        Assert.Equal("0.2", withKey101.P("charge").Str("amount"));
        Assert.Equal("0.5", withKey101.Str("multiplier"));
        var withKey102 = items.Single(i => i.Str("keyRef") == "102");
        Assert.Equal("0.2", withKey102.Str("multiplier"));
        Assert.Equal("0.1", withKey102.P("charge").Str("amount"));
        Assert.DoesNotContain(fixture.Requests, r => r.Method != "GET");
    }

    [Fact]
    public async Task TC05_RawSourceErrorMessages_AreNotEchoedInProbeOrSyncResponses()
    {
        var fixture = new NewApiFixture();
        AddLogs(fixture);
        fixture.AdminScopes.Add("group:read");
        fixture.GroupBusinessFailureMessage = "UPSTREAM-RAW-PROBE-SECRET-8";
        long b = T.ToUnixTimeSeconds();
        var rawLines = string.Join("\n", fixture.Logs
            .Where(l => l.CreatedAt >= b && l.CreatedAt <= DayEnd.ToUnixTimeSeconds() - 1)
            .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
            .Select(l => l.ToJson()));
        fixture.ExportBodyOverride = rawLines + "\n" + "{\"success\":false,\"message\":\"UPSTREAM-RAW-EXPORT-SECRET-9\"}";
        using var factory = new ApiFactory(new TestClock(T)) { NewApiHandler = fixture.CreateHandler() };
        var client = factory.CreateClient();
        var site = await client.CreateSite("Redaction Site", "newapi");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId, "admin", "nap_admin_test");
        var connId = conn.Str("connectionId");

        // Probe: the raw source business message is not echoed; the capability error uses a mapped message.
        var probeResponse = await client.PostRaw($"/v1/connections/{connId}/probe", "{}");
        Assert.Equal(200, probeResponse.Status);
        Assert.DoesNotContain("UPSTREAM-RAW", probeResponse.Raw, StringComparison.Ordinal);
        var groupsCap = probeResponse.Body.P("capabilities").EnumerateArray().Single(c => c.Str("name") == "groups");
        Assert.Equal("error", groupsCap.Str("status"));
        var groupsError = probeResponse.Body.P("errors").EnumerateArray().Single(e => e.StrOrNull("capability") == "groups");
        Assert.Equal("InvalidResponse", groupsError.Str("code"));
        Assert.Equal("The source platform reported a business failure.", groupsError.Str("message"));

        // Sync: the raw export failure message is not echoed in the sync result nor in the sync history.
        var syncResponse = await client.PostJson($"/v1/connections/{connId}/sync", new Dictionary<string, object?> { ["from"] = T.ToString("o"), ["to"] = DayEnd.ToString("o") });
        Assert.Equal(200, syncResponse.Status);
        Assert.Equal("failed", syncResponse.Body.Str("status"));
        Assert.Equal("IncompleteExport", syncResponse.Body.P("error").Str("code"));
        Assert.Equal("The source platform reported an export failure.", syncResponse.Body.P("error").Str("message"));
        Assert.DoesNotContain("UPSTREAM-RAW", syncResponse.Raw, StringComparison.Ordinal);
        var syncsResponse = await client.GetJson($"/v1/sites/{siteId}/syncs");
        Assert.Equal(200, syncsResponse.Status);
        Assert.DoesNotContain("UPSTREAM-RAW", syncsResponse.Raw, StringComparison.Ordinal);
        var failedVersion = syncsResponse.Body.P("items").EnumerateArray().Single();
        Assert.Equal("IncompleteExport", failedVersion.Str("errorCode"));
        Assert.Equal("The source platform reported an export failure.", failedVersion.Str("errorMessage"));
        Assert.Equal(0, (await client.GetJson($"/v1/usage?siteId={siteId}")).Ok(200, "usage").P("items").GetArrayLength());
    }

    [Fact]
    public async Task TC07_NewApiAdmin_ChangedAfterClose_ProducesChangedOnResync_AndKeepsClosedData()
    {
        var fixture = new NewApiFixture();
        AddLogs(fixture);
        using var factory = new ApiFactory(new TestClock(T)) { NewApiHandler = fixture.CreateHandler() };
        var client = factory.CreateClient();
        var site = await client.CreateSite("New API changed site", "newapi");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId, "admin", "nap_admin_test");
        var connId = conn.Str("connectionId");
        var probe = await client.Probe(connId);
        Assert.True(probe.Bool("available"));
        var sync = await client.Sync(connId, T, DayEnd);
        Assert.Equal("published", sync.Str("status"));
        Assert.Equal(3, sync.Int("insertedCount"));

        await client.Assign("cust-n", siteId, "42", "101", T);
        await client.PublishPrice("cust-n", "sale", siteId, "default", "gpt-4o", T);
        var preview = await client.Preview("cust-n", "sale", T, DayEnd);
        var line = Assert.Single(preview.P("lines").EnumerateArray());
        var eventId = line.Str("eventId");
        Assert.Equal("1.4", preview.Str("totalAmount"));
        var statementId = preview.Str("statementId");
        var confirmed = await client.Confirm(statementId, 1, "newapi-changed-close");
        Assert.Equal("1.4", confirmed.Str("totalAmount"));

        // Change the quota of the same admin log row (stable row id 1001) after the statement is confirmed.
        fixture.Logs.Single(l => l.Id == 1001).Quota = 200000m;
        var resync = await client.Sync(connId, T, DayEnd);
        Assert.Equal("published", resync.Str("status"));
        Assert.Equal(0, resync.Int("insertedCount"));
        Assert.NotEmpty(resync.P("adjustmentIds").EnumerateArray());
        var adjustments = (await client.GetJson("/v1/adjustments?customerId=cust-n")).Ok(200, "adjustments").P("items").EnumerateArray().ToList();
        var changed = Assert.Single(adjustments);
        Assert.Equal("changed_on_resync", changed.Str("kind"));
        Assert.Equal(eventId, changed.Str("eventId"));
        Assert.Equal(statementId, changed.Str("statementId"));
        Assert.Equal("pending", changed.Str("status"));

        // Closed statement and stored event stay as originally booked; the changed version is never inserted.
        var statement = (await client.GetJson($"/v1/statements/{statementId}")).Ok(200, "statement");
        Assert.Equal("confirmed", statement.Str("status"));
        Assert.Equal("1.4", statement.Str("totalAmount"));
        Assert.Equal(1, statement.P("lines").GetArrayLength());
        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage");
        Assert.Equal(3, usage.P("items").GetArrayLength());
        var item = usage.P("items").EnumerateArray().Single(i => i.Str("eventId") == eventId);
        Assert.Equal("100000", item.P("charge").Str("quantity"));
        var after = await client.Preview("cust-n", "sale", T, DayEnd);
        Assert.Empty(after.P("lines").EnumerateArray());
        Assert.Equal("0", after.Str("totalAmount"));
    }
}
