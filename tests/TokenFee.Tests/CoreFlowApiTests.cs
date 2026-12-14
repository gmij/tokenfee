using System.Text.Json;
using TokenFee.Adapters.Testing;
using TokenFee.Core;

namespace TokenFee.Tests;

public class CoreFlowApiTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;
    private static readonly DateTimeOffset DayEnd = TestTimes.T0.AddDays(1);

    private static FakeSourceAdapter NewFake(string platformType = "fake")
        => new() { PlatformType = platformType, UnitsPerCurrency = 100m, SourceFxRate = 7.3m };

    [Fact]
    public async Task TC01_FakeAdapter_RunsFullVerticalSlice_WithoutPlatformSpecificFields()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        fake.Events.Add(new FakeEvent { SourceRecordId = "a1", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "a2", AccountRef = "42", KeyRef = "102", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(2), Quantity = 500m });
        fake.Events.Add(new FakeEvent { SourceRecordId = "a3", AccountRef = "43", KeyRef = "201", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(3), Quantity = 200m });
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();

        var siteResponse = await client.CreateSite("Fake Site", "fake", actor: "ops-1");
        siteResponse.AssertNoForbiddenPlatformFields("site");
        var siteId = siteResponse.Str("siteId");
        var fx1 = siteResponse.Str("fxVersionId");
        Assert.Equal("7", siteResponse.Str("fxRate"));

        var conn = await client.CreateConnection(siteId, "admin", "fake-credential-0001");
        var connId = conn.Str("connectionId");
        var probe = await client.Probe(connId);
        Assert.True(probe.Bool("available"));
        Assert.Equal("fake", probe.Str("platform"));
        Assert.Equal("fake-1.0", probe.Str("version"));
        Assert.Equal(T, DateTimeOffset.Parse(probe.Str("lastVerifiedAt")));
        probe.AssertNoForbiddenPlatformFields("probe");

        var sync = await client.Sync(connId, T, DayEnd);
        Assert.Equal("published", sync.Str("status"));
        Assert.True(sync.Bool("published"));
        Assert.Equal(3, sync.Int("eventCount"));
        Assert.Equal(3, sync.Int("insertedCount"));
        Assert.Equal("complete", sync.Str("coverage"));
        Assert.Equal(1, sync.Int("version"));

        await client.Assign("cust-1", siteId, "42", "101", T);
        await client.Assign("cust-2", siteId, "42", "102", T);
        var p1 = await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
        var p2 = await client.PublishPrice("cust-2", "sale", siteId, "gpt", "gpt-4o", T);
        Assert.Equal("7", p1.Str("fxRate"));
        Assert.Equal("site", p1.Str("fxSource"));
        Assert.Equal(fx1, p1.Str("siteFxVersionId"));
        Assert.Equal(p1.Str("fxRate"), p2.Str("fxRate"));

        // Usage query: neutral fields, attribution and coverage.
        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage");
        usage.AssertNoForbiddenPlatformFields("usage");
        Assert.Equal("complete", usage.P("coverage").Str("status"));
        Assert.Equal(3, usage.P("items").GetArrayLength());
        Assert.Equal(T, DateTimeOffset.Parse(usage.Str("asOf")));

        var usageCust1 = (await client.GetJson($"/v1/usage?customerId=cust-1&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage cust1");
        usageCust1.AssertNoForbiddenPlatformFields("usage cust1");
        var item1 = usageCust1.P("items").EnumerateArray().Single();
        Assert.Equal("cust-1", item1.Str("customerId"));
        Assert.Equal("101", item1.Str("keyRef"));
        Assert.Equal("consume", item1.Str("eventKind"));
        Assert.Equal("complete", item1.Str("completeness"));
        Assert.True(item1.Bool("settlementEligible"));
        Assert.Equal("1000", item1.P("charge").Str("quantity"));
        Assert.Equal("100", item1.P("charge").Str("unitsPerCurrency"));

        // Preview and confirm for customer 1.
        var preview = await client.Preview("cust-1", "sale", T, DayEnd);
        preview.AssertNoForbiddenPlatformFields("preview");
        Assert.Empty(preview.P("blockers").EnumerateArray());
        Assert.Equal(1, preview.P("lines").GetArrayLength());
        Assert.Equal("70", preview.Str("totalAmount"));
        Assert.Equal("70", preview.P("totals").Str("amount"));
        var line = preview.P("lines").EnumerateArray().Single();
        Assert.Equal("7", line.Str("fxRate"));
        Assert.Equal("site", line.Str("fxPolicy"));
        Assert.Equal("site", line.Str("fxRateSource"));
        Assert.Equal(fx1, line.Str("fxVersionId"));
        Assert.Equal(p1.Str("priceVersionId"), line.Str("priceVersionId"));
        Assert.Equal("source_deduction", line.Str("basis"));
        Assert.Equal("1", line.Str("factor"));
        Assert.Equal("70", line.Str("amount"));
        var event1Id = line.Str("eventId");

        var confirmed = await client.Confirm(preview.Str("statementId"), preview.Int("revision"), "confirm-key-1");
        Assert.Equal("confirmed", confirmed.Str("status"));
        Assert.StartsWith("ST-", confirmed.Str("statementNo"));
        Assert.Equal(1, confirmed.P("ledgerIds").GetArrayLength());
        Assert.Equal("70", confirmed.Str("totalAmount"));

        var statement = (await client.GetJson($"/v1/statements/{preview.Str("statementId")}")).Ok(200, "statement");
        statement.AssertNoForbiddenPlatformFields("statement");
        Assert.Equal("confirmed", statement.Str("status"));
        Assert.Equal("70", statement.Str("totalAmount"));
        Assert.Equal(event1Id, statement.P("lines").EnumerateArray().Single().Str("eventId"));

        // Already settled events are excluded from later previews of the same direction.
        var secondPreview = await client.Preview("cust-1", "sale", T, DayEnd);
        Assert.Empty(secondPreview.P("lines").EnumerateArray());
        Assert.Equal("0", secondPreview.Str("totalAmount"));
        Assert.Contains(event1Id, secondPreview.P("excludedSettledEventIds").EnumerateArray().Select(e => e.GetString()));

        // Customer 2 sees only key 102 and is priced separately.
        var preview2 = await client.Preview("cust-2", "sale", T, DayEnd);
        preview2.AssertNoForbiddenPlatformFields("preview cust2");
        var line2 = preview2.P("lines").EnumerateArray().Single();
        Assert.Equal("102", line2.Str("keyRef"));
        Assert.Equal("35", preview2.Str("totalAmount"));
        Assert.Equal(p2.Str("priceVersionId"), line2.Str("priceVersionId"));
    }
}
