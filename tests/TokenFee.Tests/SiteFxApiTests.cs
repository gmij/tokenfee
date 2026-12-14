using System.Text.Json;
using TokenFee.Adapters.Testing;
using TokenFee.Core;
using TokenFee.Core.Persistence;
using TokenFee.Core.Services;

namespace TokenFee.Tests;

public class SiteFxApiTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;

    [Fact]
    public async Task TC09_CreateSite_DefaultsToSeven_ValidatesRate_AndPersistsSingleOnboardingVersion()
    {
        var clock = new TestClock(T);
        using var factory = new ApiFactory(clock);
        var client = factory.CreateClient();

        var site = await client.CreateSite("New API A", "newapi", actor: "ops-1");
        Assert.Equal("7", site.Str("fxRate"));
        Assert.StartsWith("site_", site.Str("siteId"));
        Assert.StartsWith("fx_", site.Str("fxVersionId"));
        var siteId = site.Str("siteId");
        var fxVersionId = site.Str("fxVersionId");
        var fx = site.P("fxVersion");
        Assert.Equal(fxVersionId, fx.Str("id"));
        Assert.Equal("7", fx.Str("rate"));
        Assert.Equal(T, DateTimeOffset.Parse(fx.Str("effectiveFrom")));
        Assert.Equal("onboarding_default", fx.Str("source"));
        Assert.Equal("ops-1", fx.Str("createdBy"));
        Assert.False(string.IsNullOrWhiteSpace(fx.Str("reason")));
        Assert.Equal("newapi", site.Str("platformType"));

        var versionsResponse = (await client.GetJson($"/v1/sites/{siteId}/fx-versions")).Ok(200, "fx versions");
        Assert.Equal(JsonValueKind.Array, versionsResponse.ValueKind);
        var versions = versionsResponse.EnumerateArray().ToList();
        Assert.Single(versions);
        Assert.Equal(fxVersionId, versions[0].Str("id"));
        Assert.Equal("7", versions[0].Str("rate"));
        Assert.Equal(T, DateTimeOffset.Parse(versions[0].Str("effectiveFrom")));
        Assert.Equal("onboarding_default", versions[0].Str("source"));
        Assert.Equal("ops-1", versions[0].Str("createdBy"));
        Assert.False(string.IsNullOrWhiteSpace(versions[0].Str("reason")));
        Assert.Equal("USD", versions[0].Str("baseCurrency"));
        Assert.Equal("CNY", versions[0].Str("quoteCurrency"));

        var configured = await client.CreateSite("New API B", "newapi", fxRate: "7.2", actor: "ops-2");
        Assert.Equal("7.2", configured.Str("fxRate"));
        Assert.Equal("configured", configured.P("fxVersion").Str("source"));
        Assert.Equal("ops-2", configured.P("fxVersion").Str("createdBy"));
        var configuredVersions = (await client.GetJson($"/v1/sites/{configured.Str("siteId")}/fx-versions")).Ok(200, "fx versions b").EnumerateArray().ToList();
        Assert.Single(configuredVersions);
        Assert.Equal("7.2", configuredVersions[0].Str("rate"));
        Assert.Equal("configured", configuredVersions[0].Str("source"));

        string[] invalidRates = { "", "0", "0.0", "-1", "-7.2", "abc", "   ", "NaN", "1e3" };
        foreach (var invalid in invalidRates)
        {
            var payload = new Dictionary<string, object?> { ["name"] = "Bad Site", ["platformType"] = "newapi", ["baseUrl"] = "http://source.test", ["fxRate"] = invalid };
            var r = await client.PostJson("/v1/sites", payload);
            Assert.Equal(400, r.Status);
            Assert.Equal("validation_error", r.ErrorCode());
        }
        var zeroNumber = new Dictionary<string, object?> { ["name"] = "Bad Site", ["platformType"] = "newapi", ["baseUrl"] = "http://source.test", ["fxRate"] = 0 };
        var rn = await client.PostJson("/v1/sites", zeroNumber);
        Assert.Equal(400, rn.Status);
        Assert.Equal("validation_error", rn.ErrorCode());
        var boolRate = new Dictionary<string, object?> { ["name"] = "Bad Site", ["platformType"] = "newapi", ["baseUrl"] = "http://source.test", ["fxRate"] = true };
        Assert.Equal(400, (await client.PostJson("/v1/sites", boolRate)).Status);

        // Invalid attempts persisted nothing.
        var sites = (await client.GetJson("/v1/sites")).Ok(200, "sites");
        Assert.Equal(2, sites.P("sites").GetArrayLength());

        // No outbound HTTP request was made while creating sites or reading fx versions.
        Assert.Empty(factory.DefaultThrowingHandler!.Requests);
    }

    [Fact]
    public async Task TC09_CreateSite_ExplicitNullFxRate_IsRejected_WhileAbsentPropertyUsesDefaultSeven()
    {
        var clock = new TestClock(T);
        using var factory = new ApiFactory(clock);
        var client = factory.CreateClient();

        // Explicit JSON null: property is present but has no value -> 400 validation_error, nothing persisted.
        var explicitNull = await client.PostRaw("/v1/sites", "{\"name\":\"Null Rate Site\",\"platformType\":\"newapi\",\"baseUrl\":\"http://source.test\",\"fxRate\":null}");
        Assert.Equal(400, explicitNull.Status);
        Assert.Equal("validation_error", explicitNull.ErrorCode());
        Assert.Equal("fxRate", explicitNull.Body.P("error").P("details").Str("field"));
        Assert.Equal(0, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());

        // Dictionary payload with a null value also serializes to an explicit JSON null.
        var explicitNullFromObject = await client.PostJson("/v1/sites", new Dictionary<string, object?> { ["name"] = "Null Rate Site", ["platformType"] = "newapi", ["baseUrl"] = "http://source.test", ["fxRate"] = null });
        Assert.Equal(400, explicitNullFromObject.Status);
        Assert.Equal("validation_error", explicitNullFromObject.ErrorCode());
        Assert.Equal(0, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());

        // A rejected explicit null is not stored under its Idempotency-Key; the same key can be used for a valid request.
        var nullWithKey = await client.PostRaw("/v1/sites", "{\"name\":\"Keyed Site\",\"platformType\":\"newapi\",\"baseUrl\":\"http://source.test\",\"fxRate\":null}", idemKey: "null-fx-key");
        Assert.Equal(400, nullWithKey.Status);
        var validWithSameKey = await client.PostRaw("/v1/sites", "{\"name\":\"Keyed Site\",\"platformType\":\"newapi\",\"baseUrl\":\"http://source.test\"}", idemKey: "null-fx-key");
        Assert.Equal(201, validWithSameKey.Status);
        Assert.Equal("7", validWithSameKey.Body.Str("fxRate"));
        Assert.Equal("onboarding_default", validWithSameKey.Body.P("fxVersion").Str("source"));
        Assert.Equal(1, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());

        // Property absent: onboarding default 7 applies.
        var absent = await client.PostRaw("/v1/sites", "{\"name\":\"Omitted Rate Site\",\"platformType\":\"newapi\",\"baseUrl\":\"http://source.test\"}");
        Assert.Equal(201, absent.Status);
        Assert.Equal("7", absent.Body.Str("fxRate"));
        Assert.Equal("onboarding_default", absent.Body.P("fxVersion").Str("source"));
        var absentSiteId = absent.Body.Str("siteId");
        var versions = (await client.GetJson($"/v1/sites/{absentSiteId}/fx-versions")).Ok(200, "versions").EnumerateArray().ToList();
        Assert.Single(versions);
        Assert.Equal("7", versions[0].Str("rate"));
        Assert.Equal("onboarding_default", versions[0].Str("source"));

        // Explicit null remains rejected after other sites exist and never changes the site count.
        var nullAfter = await client.PostRaw("/v1/sites", "{\"name\":\"Null Again\",\"platformType\":\"newapi\",\"baseUrl\":\"http://source.test\",\"fxRate\":null}");
        Assert.Equal(400, nullAfter.Status);
        Assert.Equal("validation_error", nullAfter.ErrorCode());
        Assert.Equal(2, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());
        Assert.Empty(factory.DefaultThrowingHandler!.Requests);
    }

    [Fact]
    public async Task SiteService_DistinguishesExplicitNull_FromAbsentFxRateField()
    {
        var store = new BillingStore();
        var registry = new AdapterRegistry(new ISourceAdapter[] { new FakeSourceAdapter() });
        var service = new SiteService(store, registry, new TestClock(T));

        // FxRateSpecified = true with a null value (explicit null) is rejected and persists nothing.
        var rejected = await Assert.ThrowsAsync<DomainException>(() => service.CreateSiteAsync(new SiteCreateInput("Site", "fake", "http://source.test", null, "tester", FxRateSpecified: true)));
        Assert.Equal(400, rejected.StatusCode);
        Assert.Equal("validation_error", rejected.Code);
        Assert.Empty(await store.ReadAsync(state => state.Sites.Values.ToList()));

        // FxRateSpecified = false with no value (field absent) uses the onboarding default 7.
        var created = await service.CreateSiteAsync(new SiteCreateInput("Site", "fake", "http://source.test", null, "tester", FxRateSpecified: false));
        Assert.Equal(7m, created.Fx.Rate);
        Assert.Equal("onboarding_default", created.Fx.Source);
        Assert.Equal(1, await store.ReadAsync(state => state.Sites.Count));

        // FxRateSpecified = true with a valid value uses the configured rate.
        var configured = await service.CreateSiteAsync(new SiteCreateInput("Site 2", "fake", "http://source.test", "7.2", "tester", FxRateSpecified: true));
        Assert.Equal(7.2m, configured.Fx.Rate);
        Assert.Equal("configured", configured.Fx.Source);
    }

    [Fact]
    public async Task TC09_SiteCreation_IsIdempotent_AndConflictsOnSameKeyDifferentParameters()
    {
        var clock = new TestClock(T);
        using var factory = new ApiFactory(clock);
        var client = factory.CreateClient();
        var body = new Dictionary<string, object?> { ["name"] = "Idem Site", ["platformType"] = "newapi", ["baseUrl"] = "http://source.test" };

        var first = await client.PostJson("/v1/sites", body, idemKey: "site-idem-1");
        var second = await client.PostJson("/v1/sites", body, idemKey: "site-idem-1");
        Assert.Equal(201, first.Status);
        Assert.Equal(201, second.Status);
        Assert.Equal(first.Body.Str("siteId"), second.Body.Str("siteId"));
        Assert.Equal(1, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());

        var different = new Dictionary<string, object?> { ["name"] = "Other Site", ["platformType"] = "newapi", ["baseUrl"] = "http://source.test" };
        var conflict = await client.PostJson("/v1/sites", different, idemKey: "site-idem-1");
        Assert.Equal(409, conflict.Status);
        Assert.Equal("idempotency_key_conflict", conflict.ErrorCode());
        Assert.Equal(1, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());
    }

    [Fact]
    public async Task TC09_AppendFxVersion_IsAppendOnly_Monotonic_AndValidated()
    {
        var clock = new TestClock(T);
        using var factory = new ApiFactory(clock);
        var client = factory.CreateClient();
        var site = await client.CreateSite("Fx Site", "newapi");
        var siteId = site.Str("siteId");
        var fx1 = site.Str("fxVersionId");

        var appended = await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "7.5", ["effectiveFrom"] = T.AddDays(1).ToString("o"), ["reason"] = "contract update" }, actor: "ops-2");
        appended.Ok(201, "append fx");
        Assert.NotEqual(fx1, appended.Body.Str("id"));
        Assert.Equal("7.5", appended.Body.Str("rate"));
        Assert.Equal(T.AddDays(1), DateTimeOffset.Parse(appended.Body.Str("effectiveFrom")));
        Assert.Equal("configured", appended.Body.Str("source"));
        Assert.Equal("ops-2", appended.Body.Str("createdBy"));
        Assert.Equal("contract update", appended.Body.Str("reason"));
        var fx2 = appended.Body.Str("id");

        var list = (await client.GetJson($"/v1/sites/{siteId}/fx-versions")).Ok(200, "versions").EnumerateArray().ToList();
        Assert.Equal(2, list.Count);
        Assert.Equal(fx1, list[0].Str("id"));
        Assert.Equal("7", list[0].Str("rate"));
        Assert.Equal("onboarding_default", list[0].Str("source"));
        Assert.Equal(fx2, list[1].Str("id"));
        Assert.Equal("7.5", list[1].Str("rate"));

        // Equal or earlier effectiveFrom overlaps the previous interval and is rejected.
        foreach (var effective in new[] { T.AddDays(1), T, T.AddDays(-1) })
        {
            var r = await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "8", ["effectiveFrom"] = effective.ToString("o"), ["reason"] = "overlap" });
            Assert.Equal(409, r.Status);
            Assert.Equal("fx_effective_from_not_monotonic", r.ErrorCode());
        }
        // Invalid rates and missing fields are rejected without persisting.
        string?[] badRates = { "0", "-1", "abc", null };
        foreach (var bad in badRates)
        {
            var payload = new Dictionary<string, object?> { ["effectiveFrom"] = T.AddDays(2).ToString("o"), ["reason"] = "bad" };
            if (bad != null) payload["rate"] = bad;
            var r = await client.PostJson($"/v1/sites/{siteId}/fx-versions", payload);
            Assert.Equal(400, r.Status);
            Assert.Equal("validation_error", r.ErrorCode());
        }
        var missingEffective = await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "8" });
        Assert.Equal(400, missingEffective.Status);
        Assert.Equal(2, (await client.GetJson($"/v1/sites/{siteId}/fx-versions")).Ok(200, "versions").GetArrayLength());

        var third = await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "8", ["effectiveFrom"] = T.AddDays(2).ToString("o"), ["reason"] = "second update" }, actor: "ops-3");
        third.Ok(201, "append third");
        var finalList = (await client.GetJson($"/v1/sites/{siteId}/fx-versions")).Ok(200, "versions").EnumerateArray().ToList();
        Assert.Equal(3, finalList.Count);
        Assert.Equal("7", finalList[0].Str("rate"));
        Assert.Equal("7.5", finalList[1].Str("rate"));
        Assert.Equal("8", finalList[2].Str("rate"));
        Assert.Equal("ops-3", finalList[2].Str("createdBy"));
        Assert.Equal("configured", finalList[2].Str("source"));

        // Unknown site.
        var notFound = await client.PostJson("/v1/sites/site_missing/fx-versions", new Dictionary<string, object?> { ["rate"] = "7", ["effectiveFrom"] = T.AddDays(3).ToString("o") });
        Assert.Equal(404, notFound.Status);

        // Idempotent append replay + conflict.
        var body = new Dictionary<string, object?> { ["rate"] = "9", ["effectiveFrom"] = T.AddDays(3).ToString("o"), ["reason"] = "idem" };
        var a1 = await client.PostJson($"/v1/sites/{siteId}/fx-versions", body, idemKey: "fx-idem-1");
        var a2 = await client.PostJson($"/v1/sites/{siteId}/fx-versions", body, idemKey: "fx-idem-1");
        Assert.Equal(201, a1.Status);
        Assert.Equal(201, a2.Status);
        Assert.Equal(a1.Body.Str("id"), a2.Body.Str("id"));
        var changed = new Dictionary<string, object?> { ["rate"] = "9.5", ["effectiveFrom"] = T.AddDays(3).ToString("o"), ["reason"] = "idem" };
        var a3 = await client.PostJson($"/v1/sites/{siteId}/fx-versions", changed, idemKey: "fx-idem-1");
        Assert.Equal(409, a3.Status);
        Assert.Equal("idempotency_key_conflict", a3.ErrorCode());
        Assert.Equal(4, (await client.GetJson($"/v1/sites/{siteId}/fx-versions")).Ok(200, "versions").GetArrayLength());
    }
}
