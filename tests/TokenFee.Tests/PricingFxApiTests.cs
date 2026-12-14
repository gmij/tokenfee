using System.Text.Json;
using TokenFee.Adapters.Testing;

namespace TokenFee.Tests;

public class PricingFxApiTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;

    private static FakeSourceAdapter NewFake() => new() { PlatformType = "fake", UnitsPerCurrency = 100m, SourceFxRate = 7.3m };

    [Fact]
    public async Task TC10_SiteFxChange_DoesNotRetroactivelyChangePublishedPricesOrConfirmedStatements()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        var t3 = T.AddDays(2);
        var t5 = T.AddDays(4);
        var t7 = T.AddDays(6);
        var windowEnd = T.AddDays(10);
        fake.Events.Add(new FakeEvent { SourceRecordId = "e1", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "e2", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = t3.AddHours(1), Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "e3", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = t5.AddHours(1), Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "e4", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = t7.AddHours(1), Quantity = 1000m });
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();

        var site = await client.CreateSite("Fx Billing", "fake");
        var siteId = site.Str("siteId");
        var fx1 = site.Str("fxVersionId");
        Assert.Equal("7", site.Str("fxRate"));
        var conn = await client.CreateConnection(siteId);
        var connId = conn.Str("connectionId");
        await client.Probe(connId);
        var sync = await client.Sync(connId, T, windowEnd);
        Assert.Equal(4, sync.Int("insertedCount"));
        await client.Assign("cust-1", siteId, "42", "101", T);

        var v1 = await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
        Assert.Equal("7", v1.Str("fxRate"));
        Assert.Equal(fx1, v1.Str("siteFxVersionId"));
        Assert.Equal("site", v1.Str("fxSource"));

        var fx2 = (await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "7.2", ["effectiveFrom"] = t3.ToString("o"), ["reason"] = "update 1" })).Ok(201, "fx2");
        var v2 = await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", t3);
        Assert.Equal("7.2", v2.Str("fxRate"));
        Assert.Equal(fx2.Str("id"), v2.Str("siteFxVersionId"));

        var fx3 = (await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "7.5", ["effectiveFrom"] = t5.ToString("o"), ["reason"] = "update 2" })).Ok(201, "fx3");
        var v3 = await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", t5);
        Assert.Equal("7.5", v3.Str("fxRate"));
        Assert.Equal(fx3.Str("id"), v3.Str("siteFxVersionId"));

        var p1 = await client.Preview("cust-1", "sale", T, t3);
        var l1 = p1.P("lines").EnumerateArray().Single();
        Assert.Equal(T.AddHours(1), DateTimeOffset.Parse(l1.Str("eventTime")));
        Assert.Equal("70", l1.Str("amount"));
        Assert.Equal("7", l1.Str("fxRate"));
        Assert.Equal(fx1, l1.Str("fxVersionId"));
        Assert.Equal(v1.Str("priceVersionId"), l1.Str("priceVersionId"));
        Assert.Equal("70", p1.Str("totalAmount"));
        Assert.Empty(p1.P("blockers").EnumerateArray());
        var c1 = await client.Confirm(p1.Str("statementId"), p1.Int("revision"), "tc10-confirm-1");
        Assert.Equal("70", c1.Str("totalAmount"));
        Assert.Equal(1, c1.P("ledgerIds").GetArrayLength());

        clock.AdvanceMinutes(10);
        var p2 = await client.Preview("cust-1", "sale", t3, t5);
        var l2 = p2.P("lines").EnumerateArray().Single();
        Assert.Equal("72", l2.Str("amount"));
        Assert.Equal("7.2", l2.Str("fxRate"));
        Assert.Equal(fx2.Str("id"), l2.Str("fxVersionId"));
        Assert.Equal(v2.Str("priceVersionId"), l2.Str("priceVersionId"));
        Assert.Equal("72", p2.Str("totalAmount"));
        var c2 = await client.Confirm(p2.Str("statementId"), p2.Int("revision"), "tc10-confirm-2");
        Assert.Equal("72", c2.Str("totalAmount"));

        clock.Advance(t5.AddMinutes(10) - clock.UtcNow);
        var p3 = await client.Preview("cust-1", "sale", t5, t7);
        var l3 = p3.P("lines").EnumerateArray().Single();
        Assert.Equal("75", l3.Str("amount"));
        Assert.Equal("7.5", l3.Str("fxRate"));
        Assert.Equal(fx3.Str("id"), l3.Str("fxVersionId"));
        Assert.Equal(v3.Str("priceVersionId"), l3.Str("priceVersionId"));
        Assert.Equal("75", p3.Str("totalAmount"));
        var c3 = await client.Confirm(p3.Str("statementId"), p3.Int("revision"), "tc10-confirm-3");
        Assert.Equal("75", c3.Str("totalAmount"));

        clock.Advance(t7.AddMinutes(10) - clock.UtcNow);
        var fx4 = (await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "7.8", ["effectiveFrom"] = t7.ToString("o"), ["reason"] = "update 3" })).Ok(201, "fx4");
        var v4 = await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", t7);
        Assert.Equal("7.8", v4.Str("fxRate"));
        Assert.Equal(fx4.Str("id"), v4.Str("siteFxVersionId"));
        var p4 = await client.Preview("cust-1", "sale", t7, windowEnd);
        var l4 = p4.P("lines").EnumerateArray().Single();
        Assert.Equal("78", l4.Str("amount"));
        Assert.Equal("7.8", l4.Str("fxRate"));
        Assert.Equal(fx4.Str("id"), l4.Str("fxVersionId"));
        Assert.Equal(v4.Str("priceVersionId"), l4.Str("priceVersionId"));
        Assert.Equal("78", p4.Str("totalAmount"));

        var prices = (await client.GetJson("/v1/prices?partyId=cust-1&layer=sale")).Ok(200, "prices").P("items").EnumerateArray().ToList();
        Assert.Equal(4, prices.Count);
        void AssertPrice(JsonElement expected, string expectedRate, string? expectedFxVersion)
        {
            var found = prices.Single(p => p.Str("priceVersionId") == expected.Str("priceVersionId"));
            Assert.Equal(expectedRate, found.Str("fxRate"));
            Assert.Equal(expectedFxVersion, found.StrOrNull("siteFxVersionId"));
        }
        AssertPrice(v1, "7", fx1);
        AssertPrice(v2, "7.2", fx2.Str("id"));
        AssertPrice(v3, "7.5", fx3.Str("id"));
        AssertPrice(v4, "7.8", fx4.Str("id"));

        async Task<JsonElement> GetStatement(string id) => (await client.GetJson($"/v1/statements/{id}")).Ok(200, "statement");
        var s1 = await GetStatement(p1.Str("statementId"));
        Assert.Equal("confirmed", s1.Str("status"));
        Assert.Equal(c1.Str("statementNo"), s1.Str("statementNo"));
        Assert.Equal("70", s1.Str("totalAmount"));
        var s1Line = s1.P("lines").EnumerateArray().Single();
        Assert.Equal("7", s1Line.Str("fxRate"));
        Assert.Equal(fx1, s1Line.Str("fxVersionId"));
        Assert.Equal(v1.Str("priceVersionId"), s1Line.Str("priceVersionId"));
        Assert.Equal(T.AddHours(1), DateTimeOffset.Parse(s1Line.Str("eventTime")));
        var s2 = await GetStatement(p2.Str("statementId"));
        Assert.Equal("72", s2.Str("totalAmount"));
        Assert.Equal("7.2", s2.P("lines").EnumerateArray().Single().Str("fxRate"));
        Assert.Equal(fx2.Str("id"), s2.P("lines").EnumerateArray().Single().Str("fxVersionId"));
        var s3 = await GetStatement(p3.Str("statementId"));
        Assert.Equal("75", s3.Str("totalAmount"));
        Assert.Equal("7.5", s3.P("lines").EnumerateArray().Single().Str("fxRate"));

        var replay = await client.Preview("cust-1", "sale", T, t3);
        Assert.Empty(replay.P("lines").EnumerateArray());
        Assert.Equal("0", replay.Str("totalAmount"));
        var excluded = replay.P("excludedSettledEventIds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(s1Line.Str("eventId"), excluded);

        var again = await client.PostJson($"/v1/statements/{p1.Str("statementId")}/confirm", new { revision = 1, basis = "retry" });
        Assert.Equal(409, again.Status);
        Assert.Equal("statement_already_confirmed", again.ErrorCode());
    }

    [Fact]
    public async Task TC11_FxPolicies_SiteFixedFollowSource_ResolveAndBlockWhenSnapshotMissing()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        var pre = T.AddHours(-1);
        var f1Time = T.AddHours(1);
        var f3Time = T.AddMinutes(40);
        var siteTime = T.AddHours(2);
        var fixedTime = T.AddHours(2);
        fake.Events.Add(new FakeEvent { SourceRecordId = "pre", AccountRef = "52", KeyRef = "301", Group = "gpt", Model = "gpt-4o", EventTime = pre, Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "f1", AccountRef = "52", KeyRef = "301", Group = "gpt", Model = "gpt-4o", EventTime = f1Time, Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "s1", AccountRef = "53", KeyRef = "401", Group = "gpt", Model = "gpt-4o", EventTime = siteTime, Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "x1", AccountRef = "54", KeyRef = "501", Group = "gpt", Model = "gpt-4o", EventTime = fixedTime, Quantity = 1000m });
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();

        var site = await client.CreateSite("Policy Site", "fake", fxRate: "7.2");
        var siteId = site.Str("siteId");
        var fx1 = site.Str("fxVersionId");
        var conn = await client.CreateConnection(siteId);
        var connId = conn.Str("connectionId");
        var probe1 = await client.Probe(connId);
        Assert.Equal("7.3", probe1.P("meter").Str("sourceFxRate"));
        var sync = await client.Sync(connId, T.AddDays(-1), T.AddDays(1));
        Assert.Equal("published", sync.Str("status"));
        Assert.Equal(4, sync.Int("insertedCount"));

        await client.Assign("cust-follow", siteId, "52", "301", T.AddDays(-1));
        await client.Assign("cust-site", siteId, "53", "401", T.AddDays(-1));
        await client.Assign("cust-fixed", siteId, "54", "501", T.AddDays(-1));

        var ps = await client.PublishPrice("cust-site", "sale", siteId, "gpt", "gpt-4o", T, fxPolicy: "site");
        Assert.Equal("7.2", ps.Str("fxRate"));
        Assert.Equal("site", ps.Str("fxSource"));
        Assert.Equal(fx1, ps.Str("siteFxVersionId"));

        var pfix = await client.PublishPrice("cust-fixed", "sale", siteId, "gpt", "gpt-4o", T, fxPolicy: "fixed", fxRate: "6.8");
        Assert.Equal("6.8", pfix.Str("fxRate"));
        Assert.Equal("fixed", pfix.Str("fxSource"));
        Assert.Null(pfix.StrOrNull("siteFxVersionId"));

        var pf = await client.PublishPrice("cust-follow", "sale", siteId, "gpt", "gpt-4o", T.AddDays(-1), fxPolicy: "follow_source");
        Assert.Null(pf.StrOrNull("fxRate"));
        Assert.Equal("source_site", pf.Str("fxSource"));
        Assert.Null(pf.StrOrNull("siteFxVersionId"));

        var followPreview = await client.Preview("cust-follow", "sale", T, T.AddHours(2));
        Assert.Empty(followPreview.P("blockers").EnumerateArray());
        var fline = followPreview.P("lines").EnumerateArray().Single();
        Assert.Equal("73", fline.Str("amount"));
        Assert.Equal("7.3", fline.Str("fxRate"));
        Assert.Equal("follow_source", fline.Str("fxPolicy"));
        Assert.Equal("source_site_snapshot", fline.Str("fxRateSource"));
        Assert.False(string.IsNullOrEmpty(fline.Str("fxSnapshotId")));
        Assert.Null(fline.StrOrNull("fxVersionId"));
        Assert.Equal("10", fline.Str("baseUsd"));
        Assert.Equal(pf.Str("priceVersionId"), fline.Str("priceVersionId"));
        Assert.Equal("73", followPreview.Str("totalAmount"));
        var snapshotIdFirst = fline.Str("fxSnapshotId");
        var followConfirm = await client.Confirm(followPreview.Str("statementId"), followPreview.Int("revision"), "tc11-follow-1");
        Assert.Equal("73", followConfirm.Str("totalAmount"));

        var blocked = await client.Preview("cust-follow", "sale", T.AddDays(-1), T);
        Assert.Empty(blocked.P("lines").EnumerateArray());
        Assert.Equal("0", blocked.Str("totalAmount"));
        var blocker = blocked.P("blockers").EnumerateArray().Single();
        Assert.Equal("source_fx_snapshot_missing", blocker.Str("code"));
        var blockedId = blocked.Str("statementId");
        var blockedConfirm = await client.PostJson("/v1/statements/" + blockedId + "/confirm", new { revision = blocked.Int("revision"), basis = "try" });
        Assert.Equal(409, blockedConfirm.Status);
        Assert.Equal("statement_has_blockers", blockedConfirm.ErrorCode());
        var blockedStmt = (await client.GetJson("/v1/statements/" + blockedId)).Ok(200, "blocked statement");
        Assert.Equal("draft", blockedStmt.Str("status"));
        Assert.Empty(blockedStmt.P("lines").EnumerateArray());

        var fx2 = (await client.PostJson($"/v1/sites/{siteId}/fx-versions", new Dictionary<string, object?> { ["rate"] = "7.5", ["effectiveFrom"] = T.AddDays(3).ToString("o"), ["reason"] = "site update" })).Ok(201, "fx2");
        var sitePreview = await client.Preview("cust-site", "sale", T.AddHours(1), T.AddHours(4));
        Assert.Empty(sitePreview.P("blockers").EnumerateArray());
        var sline = sitePreview.P("lines").EnumerateArray().Single();
        Assert.Equal("72", sline.Str("amount"));
        Assert.Equal("7.2", sline.Str("fxRate"));
        Assert.Equal(fx1, sline.Str("fxVersionId"));
        Assert.Equal("site", sline.Str("fxRateSource"));
        Assert.Equal("site", sline.Str("fxPolicy"));
        Assert.Equal(ps.Str("priceVersionId"), sline.Str("priceVersionId"));
        var siteConfirm = await client.Confirm(sitePreview.Str("statementId"), sitePreview.Int("revision"), "tc11-site-1");
        Assert.Equal("72", siteConfirm.Str("totalAmount"));
        var ps2 = await client.PublishPrice("cust-site", "sale", siteId, "gpt", "gpt-4o", T.AddDays(3), fxPolicy: "site");
        Assert.Equal("7.5", ps2.Str("fxRate"));
        Assert.Equal(fx2.Str("id"), ps2.Str("siteFxVersionId"));
        var sitePrices = (await client.GetJson("/v1/prices?partyId=cust-site&layer=sale")).Ok(200, "site prices").P("items").EnumerateArray().ToList();
        Assert.Equal(2, sitePrices.Count);
        var oldSitePrice = sitePrices.Single(p => p.Str("priceVersionId") == ps.Str("priceVersionId"));
        Assert.Equal("7.2", oldSitePrice.Str("fxRate"));
        Assert.Equal(fx1, oldSitePrice.Str("siteFxVersionId"));

        var fixedPreview = await client.Preview("cust-fixed", "sale", T.AddHours(1), T.AddHours(4));
        Assert.Empty(fixedPreview.P("blockers").EnumerateArray());
        var xline = fixedPreview.P("lines").EnumerateArray().Single();
        Assert.Equal("68", xline.Str("amount"));
        Assert.Equal("6.8", xline.Str("fxRate"));
        Assert.Equal("fixed", xline.Str("fxRateSource"));
        Assert.Equal("fixed", xline.Str("fxPolicy"));
        Assert.Null(xline.StrOrNull("fxVersionId"));
        Assert.Equal(pfix.Str("priceVersionId"), xline.Str("priceVersionId"));
        var fixedConfirm = await client.Confirm(fixedPreview.Str("statementId"), fixedPreview.Int("revision"), "tc11-fixed-1");
        Assert.Equal("68", fixedConfirm.Str("totalAmount"));

        clock.AdvanceMinutes(30);
        fake.SourceFxRate = 7.4m;
        var probe2 = await client.Probe(connId);
        Assert.Equal("7.4", probe2.P("meter").Str("sourceFxRate"));
        fake.Events.Add(new FakeEvent { SourceRecordId = "f3", AccountRef = "52", KeyRef = "301", Group = "gpt", Model = "gpt-4o", EventTime = f3Time, Quantity = 1000m });
        var sync2 = await client.Sync(connId, T, T.AddHours(2));
        Assert.Equal("published", sync2.Str("status"));
        Assert.Equal(1, sync2.Int("insertedCount"));
        var latePreview = await client.Preview("cust-follow", "sale", T.AddMinutes(35), T.AddMinutes(50));
        Assert.Empty(latePreview.P("blockers").EnumerateArray());
        var f3line = latePreview.P("lines").EnumerateArray().Single();
        Assert.Equal("74", f3line.Str("amount"));
        Assert.Equal("7.4", f3line.Str("fxRate"));
        Assert.Equal("source_site_snapshot", f3line.Str("fxRateSource"));
        Assert.NotEqual(snapshotIdFirst, f3line.Str("fxSnapshotId"));
        var lateConfirm = await client.Confirm(latePreview.Str("statementId"), latePreview.Int("revision"), "tc11-follow-2");
        Assert.Equal("74", lateConfirm.Str("totalAmount"));

        var adjustments = (await client.GetJson("/v1/adjustments?customerId=cust-follow")).Ok(200, "adjustments").P("items").EnumerateArray().ToList();
        var lateAdjustment = adjustments.Single(a => a.Str("kind") == "late_event" && a.Str("eventId") == f3line.Str("eventId"));
        Assert.Equal(followPreview.Str("statementId"), lateAdjustment.Str("statementId"));
        var oldFollowStatement = (await client.GetJson("/v1/statements/" + followPreview.Str("statementId"))).Ok(200, "old follow statement");
        Assert.Equal("73", oldFollowStatement.Str("totalAmount"));
        Assert.Equal(1, oldFollowStatement.P("lines").GetArrayLength());

        var missingFxPayload = new Dictionary<string, object?>
        {
            ["partyId"] = "cust-missing", ["layer"] = "sale", ["siteId"] = siteId, ["group"] = "gpt", ["model"] = "gpt-4o",
            ["basis"] = "source_deduction", ["factor"] = "1", ["fxPolicy"] = "site", ["validFrom"] = T.AddDays(-1).ToString("o")
        };
        var missingFx = await client.PostJson("/v1/prices", missingFxPayload);
        Assert.Equal(422, missingFx.Status);
        Assert.Equal("fx_not_configured", missingFx.ErrorCode());
        Assert.Empty((await client.GetJson("/v1/prices?partyId=cust-missing")).Ok(200, "missing prices").P("items").EnumerateArray());

        var noBasis = new Dictionary<string, object?>
        {
            ["partyId"] = "cust-missing", ["layer"] = "sale", ["siteId"] = siteId, ["group"] = "gpt", ["model"] = "gpt-4o",
            ["factor"] = "1", ["fxPolicy"] = "site", ["validFrom"] = T.ToString("o")
        };
        var noBasisResponse = await client.PostJson("/v1/prices", noBasis);
        Assert.Equal(422, noBasisResponse.Status);
        Assert.Equal("basis_required", noBasisResponse.ErrorCode());

        var fixedNoRate = new Dictionary<string, object?>
        {
            ["partyId"] = "cust-missing", ["layer"] = "sale", ["siteId"] = siteId, ["group"] = "gpt", ["model"] = "gpt-4o",
            ["basis"] = "source_deduction", ["factor"] = "1", ["fxPolicy"] = "fixed", ["validFrom"] = T.ToString("o")
        };
        var fixedNoRateResponse = await client.PostJson("/v1/prices", fixedNoRate);
        Assert.Equal(422, fixedNoRateResponse.Status);
        Assert.Equal("fx_rate_required", fixedNoRateResponse.ErrorCode());

        var badFactor = new Dictionary<string, object?>
        {
            ["partyId"] = "cust-missing", ["layer"] = "sale", ["siteId"] = siteId, ["group"] = "gpt", ["model"] = "gpt-4o",
            ["basis"] = "source_deduction", ["factor"] = "0.5", ["fxPolicy"] = "site", ["validFrom"] = T.ToString("o")
        };
        var badFactorResponse = await client.PostJson("/v1/prices", badFactor);
        Assert.Equal(422, badFactorResponse.Status);
        Assert.Equal("factor_must_be_one", badFactorResponse.ErrorCode());

        var duplicatePayload = new Dictionary<string, object?>
        {
            ["partyId"] = "cust-fixed", ["layer"] = "sale", ["siteId"] = siteId, ["group"] = "gpt", ["model"] = "gpt-4o",
            ["basis"] = "source_deduction", ["factor"] = "1", ["fxPolicy"] = "fixed", ["fxRate"] = "6.8", ["validFrom"] = T.ToString("o")
        };
        var duplicate = await client.PostJson("/v1/prices", duplicatePayload);
        Assert.Equal(409, duplicate.Status);
        Assert.Equal("price_version_conflict", duplicate.ErrorCode());

        var basisInvalid = new Dictionary<string, object?>
        {
            ["partyId"] = "cust-missing", ["layer"] = "sale", ["siteId"] = siteId, ["group"] = "gpt", ["model"] = "gpt-4o",
            ["basis"] = "magic", ["factor"] = "1", ["fxPolicy"] = "site", ["validFrom"] = T.ToString("o")
        };
        Assert.Equal(422, (await client.PostJson("/v1/prices", basisInvalid)).Status);
    }
}
