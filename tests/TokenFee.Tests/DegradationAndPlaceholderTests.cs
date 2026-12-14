using System.Reflection;
using System.Text.Json;
using TokenFee.Adapters.Sub2Api;
using TokenFee.Adapters.Testing;
using TokenFee.Core;
using TokenFee.Core.Persistence;
using TokenFee.Core.State;

namespace TokenFee.Tests;

public class DegradationAndPlaceholderTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;
    private static readonly DateTimeOffset DayEnd = TestTimes.T0.AddDays(1);

    private static FakeSourceAdapter NewFake() => new() { PlatformType = "fake", UnitsPerCurrency = 100m, SourceFxRate = 7.3m };

    [Fact]
    public async Task TC08_Sub2Api_PlaceholderIsRegisteredButNotUsable_AndSiteCreationIsRejected()
    {
        var placeholder = new Sub2ApiAdapterPlaceholder();
        Assert.Equal("sub2api", placeholder.PlatformType);
        Assert.Equal(AdapterStatus.NotImplemented, placeholder.DefaultStatus);
        var registry = new AdapterRegistry(new ISourceAdapter[] { placeholder });
        Assert.Equal(AdapterStatus.NotImplemented, registry.GetDescriptor("sub2api").Status);
        Assert.Null(registry.Resolve("sub2api"));
        var ex = await Assert.ThrowsAsync<SourceAdapterException>(() => placeholder.ProbeAsync(new ProbeRequest("s", "c", "http://no.invalid", "cred", AuthMode.Admin, null, T)));
        Assert.Equal(SourceErrorCode.NotSupported, ex.Code);
        var ctx = new AdapterCallContext("s", "c", "http://no.invalid", "cred", AuthMode.Admin, null, T, null, null);
        var windowEx = await Assert.ThrowsAsync<SourceAdapterException>(() => ((IUsageReader)placeholder).ReadWindowAsync(ctx, new SourceWindow(T, DayEnd)));
        Assert.Equal(SourceErrorCode.NotSupported, windowEx.Code);
        var accountsEx = await Assert.ThrowsAsync<SourceAdapterException>(() => ((IAccountReader)placeholder).ReadAccountsAsync(ctx, new AccountQuery(null, 10)));
        Assert.Equal(SourceErrorCode.NotSupported, accountsEx.Code);
        Assert.DoesNotContain(typeof(Sub2ApiAdapterPlaceholder).GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic),
            f => typeof(HttpClient).IsAssignableFrom(f.FieldType) || f.FieldType.Name.Contains("Http", StringComparison.Ordinal));

        using var factory = new ApiFactory(new TestClock(T));
        var client = factory.CreateClient();
        var rejected = await client.PostJson("/v1/sites", new Dictionary<string, object?> { ["name"] = "Sub2API site", ["platformType"] = "sub2api", ["baseUrl"] = "http://sub2.test", ["fxRate"] = "7" });
        Assert.Equal(422, rejected.Status);
        Assert.Equal("platform_not_available", rejected.ErrorCode());
        Assert.Contains("later phase", rejected.Body.P("error").Str("message"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());

        var platforms = (await client.GetJson("/v1/platforms")).Ok(200, "platforms").P("platforms").EnumerateArray().ToList();
        var sub2 = platforms.Single(p => p.Str("platformType") == "sub2api");
        Assert.Equal("not_implemented", sub2.Str("status"));
        Assert.Contains(platforms, p => p.Str("platformType") == "newapi" && p.Str("status") == "available");
        Assert.Empty(factory.DefaultThrowingHandler!.Requests);

        // A direct connection attempt for the rejected platform/site cannot succeed either.
        var directConnection = await client.PostJson("/v1/connections", new Dictionary<string, object?> { ["siteId"] = "site_sub", ["authMode"] = "admin", ["credential"] = "x" });
        Assert.Equal(404, directConnection.Status);
        var directSync = await client.PostJson("/v1/connections/conn_sub/sync", new Dictionary<string, object?> { ["from"] = T.ToString("o"), ["to"] = DayEnd.ToString("o") });
        Assert.Equal(404, directSync.Status);
        Assert.Empty(factory.DefaultThrowingHandler!.Requests);
    }

    [Fact]
    public async Task TC08_Sub2Api_SeededSiteAndConnection_ProbeAndSyncAreRejected_WithoutNetworkOrBilling()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tokenfee-tests", Guid.NewGuid().ToString("N"));
        var dataFile = Path.Combine(tempDir, "state.json");
        try
        {
            var store = new BillingStore(dataFile);
            await store.WriteAsync(state =>
            {
                state.Sites["site_sub"] = new SiteState { Id = "site_sub", Name = "Sub", PlatformType = "sub2api", BaseUrl = "http://sub2.test", CreatedAt = T, CreatedBy = "seed" };
                state.Connections["conn_sub"] = new ConnectionState { Id = "conn_sub", SiteId = "site_sub", Name = "c", AuthMode = AuthMode.Admin, Credential = "unused", CreatedAt = T, CreatedBy = "seed" };
                state.FxVersions.Add(new FxVersionState { Id = "fx_sub", SiteId = "site_sub", Rate = 7m, EffectiveFrom = T, Source = "onboarding_default", CreatedBy = "seed", CreatedAt = T, Reason = "seed" });
                return 0;
            });
            using var factory = new ApiFactory(new TestClock(T), dataFile);
            var client = factory.CreateClient();
            var site = (await client.GetJson("/v1/sites/site_sub")).Ok(200, "site");
            Assert.False(site.Bool("adapterAvailable"));
            Assert.Equal("not_implemented", site.Str("adapterStatus"));

            var probe = (await client.PostRaw("/v1/connections/conn_sub/probe", "{}")).Ok(200, "probe");
            Assert.False(probe.Bool("adapterAvailable"));
            Assert.False(probe.Bool("available"));
            Assert.Equal("PlatformUnavailable", probe.P("errors").EnumerateArray().Single().Str("code"));
            Assert.Empty(probe.P("capabilities").EnumerateArray());

            var sync = await client.PostJson("/v1/connections/conn_sub/sync", new Dictionary<string, object?> { ["from"] = T.ToString("o"), ["to"] = DayEnd.ToString("o") });
            Assert.Equal(422, sync.Status);
            Assert.Equal("platform_not_available", sync.ErrorCode());
            Assert.Equal(0, (await client.GetJson("/v1/sites/site_sub/syncs")).Ok(200, "syncs").P("items").GetArrayLength());
            Assert.Equal(0, (await client.GetJson("/v1/usage?siteId=site_sub")).Ok(200, "usage").P("items").GetArrayLength());
            var usageCoverage = (await client.GetJson("/v1/usage?siteId=site_sub")).Ok(200, "usage").P("coverage");
            Assert.Equal("unavailable", usageCoverage.Str("status"));
            Assert.Empty(factory.DefaultThrowingHandler!.Requests);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task TC02_DisablingNewApiAdapter_DegradesOnlyNewApi_AndKeepsHistoricalBillsAndOtherPlatforms()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tokenfee-tests", Guid.NewGuid().ToString("N"));
        var dataFile = Path.Combine(tempDir, "state.json");
        var clock = new TestClock(T);
        var fake = NewFake();
        fake.Events.Add(new FakeEvent { AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        var fixture = new NewApiFixture();
        fixture.Logs.Add(new FixtureLog { Id = 3001, UserId = 42, CreatedAt = T.AddHours(1).ToUnixTimeSeconds(), Type = 2, Quota = 100000, ModelName = "gpt-4o", Group = "default", TokenId = 101, Other = "{\"group_ratio\":1}" });

        string fakeSiteId, fakeConnId, fakeStatementId;
        string newSiteId, newConnId, newStatementId, newStatementNo;
        string newEventId;
        try
        {
            using (var factoryA = new ApiFactory(clock, dataFile) { Fake = fake, NewApiHandler = fixture.CreateHandler() })
            {
                var clientA = factoryA.CreateClient();

                var fakeSite = await clientA.CreateSite("Fake site", "fake");
                fakeSiteId = fakeSite.Str("siteId");
                var fakeConn = await clientA.CreateConnection(fakeSiteId);
                fakeConnId = fakeConn.Str("connectionId");
                await clientA.Probe(fakeConnId);
                var fakeSync = await clientA.Sync(fakeConnId, T, DayEnd);
                Assert.Equal(1, fakeSync.Int("insertedCount"));
                await clientA.Assign("cust-f", fakeSiteId, "42", "101", T);
                await clientA.PublishPrice("cust-f", "sale", fakeSiteId, "gpt", "gpt-4o", T);
                var fakePreview = await clientA.Preview("cust-f", "sale", T, DayEnd);
                fakeStatementId = fakePreview.Str("statementId");
                var fakeConfirm = await clientA.Confirm(fakeStatementId, 1, "tc02-fake");
                Assert.Equal("70", fakeConfirm.Str("totalAmount"));

                var newSite = await clientA.CreateSite("New API site", "newapi");
                newSiteId = newSite.Str("siteId");
                Assert.Equal("7", newSite.Str("fxRate"));
                var newConn = await clientA.CreateConnection(newSiteId, "admin", "nap_admin_test");
                newConnId = newConn.Str("connectionId");
                var probe = await clientA.Probe(newConnId);
                Assert.True(probe.Bool("available"));
                Assert.Equal("v0.9.0-test", probe.Str("version"));
                var newSync = await clientA.Sync(newConnId, T, DayEnd);
                Assert.Equal("published", newSync.Str("status"));
                Assert.Equal(1, newSync.Int("insertedCount"));
                await clientA.Assign("cust-n", newSiteId, "42", "101", T);
                var newPrice = await clientA.PublishPrice("cust-n", "sale", newSiteId, "default", "gpt-4o", T);
                Assert.Equal("7", newPrice.Str("fxRate"));
                var newPreview = await clientA.Preview("cust-n", "sale", T, DayEnd);
                Assert.Equal("1.4", newPreview.Str("totalAmount"));
                newStatementId = newPreview.Str("statementId");
                newEventId = newPreview.P("lines").EnumerateArray().Single().Str("eventId");
                var newConfirm = await clientA.Confirm(newStatementId, 1, "tc02-new");
                Assert.Equal("1.4", newConfirm.Str("totalAmount"));
                newStatementNo = newConfirm.Str("statementNo");
                Assert.DoesNotContain(fixture.Requests, r => r.Method != "GET");
            }

            using (var factoryB = new ApiFactory(clock, dataFile) { Fake = fake, Disabled = new[] { "newapi" } })
            {
                var clientB = factoryB.CreateClient();
                var platformList = (await clientB.GetJson("/v1/platforms")).Ok(200, "platforms").P("platforms").EnumerateArray().ToList();
                Assert.Equal("disabled", platformList.Single(p => p.Str("platformType") == "newapi").Str("status"));
                Assert.Equal("available", platformList.Single(p => p.Str("platformType") == "fake").Str("status"));
                Assert.Equal("not_implemented", platformList.Single(p => p.Str("platformType") == "sub2api").Str("status"));

                var newSite = (await clientB.GetJson($"/v1/sites/{newSiteId}")).Ok(200, "site");
                Assert.False(newSite.Bool("adapterAvailable"));
                Assert.Equal("disabled", newSite.Str("adapterStatus"));
                Assert.Equal("adapter_disabled", newSite.Str("availabilityReason"));
                Assert.Equal("New API site", newSite.Str("name"));

                var probe = (await clientB.PostRaw($"/v1/connections/{newConnId}/probe", "{}")).Ok(200, "probe");
                Assert.False(probe.Bool("adapterAvailable"));
                Assert.False(probe.Bool("available"));
                Assert.Null(probe.StrOrNull("version"));
                Assert.Equal(JsonValueKind.Null, probe.P("meter").ValueKind);
                Assert.Equal("PlatformUnavailable", probe.P("errors").EnumerateArray().Single().Str("code"));
                Assert.Empty(probe.P("capabilities").EnumerateArray());

                var syncRejected = await clientB.PostJson($"/v1/connections/{newConnId}/sync", new Dictionary<string, object?> { ["from"] = T.ToString("o"), ["to"] = DayEnd.ToString("o") });
                Assert.Equal(422, syncRejected.Status);
                Assert.Equal("platform_not_available", syncRejected.ErrorCode());
                var syncVersions = (await clientB.GetJson($"/v1/sites/{newSiteId}/syncs")).Ok(200, "syncs").P("items").EnumerateArray().ToList();
                Assert.Single(syncVersions);
                Assert.Equal("published", syncVersions[0].Str("status"));

                var newConnectionRejected = await clientB.PostJson("/v1/connections", new Dictionary<string, object?> { ["siteId"] = newSiteId, ["authMode"] = "admin", ["credential"] = "nap_admin_test" });
                Assert.Equal(422, newConnectionRejected.Status);
                Assert.Equal("platform_not_available", newConnectionRejected.ErrorCode());

                // Disabled New API site is marked unavailable with its historical events intact, never reported as a complete zero.
                var newUsage = (await clientB.GetJson($"/v1/usage?siteId={newSiteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "new usage");
                Assert.Equal("unavailable", newUsage.P("coverage").Str("status"));
                var newSiteCov = newUsage.P("coverage").P("sites").EnumerateArray().Single();
                Assert.Equal("unavailable", newSiteCov.Str("status"));
                Assert.False(newSiteCov.Bool("adapterAvailable"));
                Assert.NotEqual("complete", newUsage.P("coverage").Str("status"));
                Assert.Equal(1, newUsage.P("items").GetArrayLength());
                Assert.Equal(newEventId, newUsage.P("items").EnumerateArray().Single().Str("eventId"));

                // Other platform data is unaffected.
                var fakeUsage = (await clientB.GetJson($"/v1/usage?siteId={fakeSiteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "fake usage");
                Assert.Equal("complete", fakeUsage.P("coverage").Str("status"));
                Assert.Equal(1, fakeUsage.P("items").GetArrayLength());
                var fakeSync2 = await clientB.Sync(fakeConnId, T, DayEnd);
                Assert.Equal("published", fakeSync2.Str("status"));
                Assert.Equal(0, fakeSync2.Int("insertedCount"));

                // Historical statements (including the New API one) remain queryable and unchanged.
                var newStatement = (await clientB.GetJson($"/v1/statements/{newStatementId}")).Ok(200, "new statement");
                Assert.Equal("confirmed", newStatement.Str("status"));
                Assert.Equal(newStatementNo, newStatement.Str("statementNo"));
                Assert.Equal("1.4", newStatement.Str("totalAmount"));
                Assert.Equal(1, newStatement.P("lines").GetArrayLength());
                var fakeStatement = (await clientB.GetJson($"/v1/statements/{fakeStatementId}")).Ok(200, "fake statement");
                Assert.Equal("confirmed", fakeStatement.Str("status"));
                Assert.Equal("70", fakeStatement.Str("totalAmount"));
                var fxVersions = (await clientB.GetJson($"/v1/sites/{newSiteId}/fx-versions")).Ok(200, "fx versions");
                Assert.Single(fxVersions.EnumerateArray());
                Assert.Equal("7", fxVersions.EnumerateArray().Single().Str("rate"));
                Assert.Empty(factoryB.DefaultThrowingHandler!.Requests);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }
}
