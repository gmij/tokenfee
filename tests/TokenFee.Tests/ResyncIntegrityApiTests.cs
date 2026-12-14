using System.Text.Json;
using TokenFee.Adapters.Testing;
using TokenFee.Core;

namespace TokenFee.Tests;

public class ResyncIntegrityApiTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;
    private static readonly DateTimeOffset DayEnd = TestTimes.T0.AddDays(1);

    private static FakeSourceAdapter NewFake() => new() { PlatformType = "fake", UnitsPerCurrency = 100m, SourceFxRate = 7.3m };

    private static async Task<(ApiFactory Factory, HttpClient Client, string SiteId, string ConnId)> SetupAsync(TestClock clock, FakeSourceAdapter fake)
    {
        var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();
        var site = await client.CreateSite("Resync Site", "fake");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId);
        var connId = conn.Str("connectionId");
        await client.Probe(connId);
        return (factory, client, siteId, connId);
    }

    private static string UsageUrl(string siteId) => $"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}";

    [Fact]
    public async Task ChangedClosedEvent_OnResync_ReportsChangedOnResync_AndNeverRebooks()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        fake.Events.Add(new FakeEvent { SourceRecordId = "s1", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        var (factory, client, siteId, connId) = await SetupAsync(clock, fake);
        using (factory)
        {
            var sync = await client.Sync(connId, T, DayEnd);
            Assert.Equal(1, sync.Int("insertedCount"));
            await client.Assign("cust-1", siteId, "42", "101", T);
            await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
            var preview = await client.Preview("cust-1", "sale", T, DayEnd);
            var line = preview.P("lines").EnumerateArray().Single();
            var oldEventId = line.Str("eventId");
            Assert.Equal("70", preview.Str("totalAmount"));
            var statementId = preview.Str("statementId");
            var confirmed = await client.Confirm(statementId, 1, "resync-close-1");
            Assert.Equal("70", confirmed.Str("totalAmount"));

            // Source content changes for the same stable source record after the statement is confirmed.
            fake.Events.Single(e => e.SourceRecordId == "s1").Quantity = 1500m;
            var resync = await client.Sync(connId, T, DayEnd);
            Assert.Equal("published", resync.Str("status"));
            Assert.Equal(1, resync.Int("eventCount"));
            Assert.Equal(0, resync.Int("insertedCount"));
            Assert.NotEmpty(resync.P("adjustmentIds").EnumerateArray());

            var adjustments = (await client.GetJson("/v1/adjustments?customerId=cust-1")).Ok(200, "adjustments").P("items").EnumerateArray().ToList();
            var changed = Assert.Single(adjustments);
            Assert.Equal("changed_on_resync", changed.Str("kind"));
            Assert.Equal(oldEventId, changed.Str("eventId"));
            Assert.Equal(statementId, changed.Str("statementId"));
            Assert.Equal("cust-1", changed.Str("customerId"));
            Assert.Equal("pending", changed.Str("status"));
            Assert.DoesNotContain(adjustments, a => a.Str("kind") == "missing_on_resync");
            Assert.DoesNotContain(adjustments, a => a.Str("kind") == "late_event");

            // Usage still holds exactly the closed event version, never the new version and never both.
            var usage = (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage");
            var item = usage.P("items").EnumerateArray().Single();
            Assert.Equal(oldEventId, item.Str("eventId"));
            Assert.Equal("1000", item.P("charge").Str("quantity"));

            // The confirmed statement is unchanged.
            var statement = (await client.GetJson($"/v1/statements/{statementId}")).Ok(200, "statement");
            Assert.Equal("confirmed", statement.Str("status"));
            Assert.Equal("70", statement.Str("totalAmount"));
            Assert.Equal(1, statement.P("lines").GetArrayLength());
            Assert.Equal("70", statement.P("lines").EnumerateArray().Single().Str("amount"));

            // A new preview of the closed period does not charge the changed record again.
            var after = await client.Preview("cust-1", "sale", T, DayEnd);
            Assert.Empty(after.P("lines").EnumerateArray());
            Assert.Equal("0", after.Str("totalAmount"));
            Assert.Contains(oldEventId, after.P("excludedSettledEventIds").EnumerateArray().Select(e => e.GetString()));

            // Repeating the same resync does not pile up duplicate adjustments or events.
            var resyncAgain = await client.Sync(connId, T, DayEnd);
            Assert.Equal(0, resyncAgain.Int("insertedCount"));
            var adjustmentsAgain = (await client.GetJson("/v1/adjustments?customerId=cust-1")).Ok(200, "adjustments again").P("items").EnumerateArray().ToList();
            Assert.Single(adjustmentsAgain);
            Assert.Single((await client.GetJson(UsageUrl(siteId))).Ok(200, "usage again").P("items").EnumerateArray());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangedOpenEvent_OnResync_ReplacesOldVersion_WithoutDoubleCounting(bool stableSourceId)
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        var fakeEvent = new FakeEvent { SourceRecordId = stableSourceId ? "s1" : null, AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m };
        fake.Events.Add(fakeEvent);
        var (factory, client, siteId, connId) = await SetupAsync(clock, fake);
        using (factory)
        {
            var first = await client.Sync(connId, T, DayEnd);
            Assert.Equal(1, first.Int("insertedCount"));
            var oldEventId = (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage1").P("items").EnumerateArray().Single().Str("eventId");
            await client.Assign("cust-1", siteId, "42", "101", T);
            await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
            var previewBefore = await client.Preview("cust-1", "sale", T, DayEnd);
            Assert.Equal("70", previewBefore.Str("totalAmount"));

            // The open (unsettled) window is replaced when the source content changes.
            fakeEvent.Quantity = 1500m;
            var second = await client.Sync(connId, T, DayEnd);
            Assert.Equal("published", second.Str("status"));
            Assert.Equal(1, second.Int("insertedCount"));
            Assert.Empty(second.P("adjustmentIds").EnumerateArray());
            var usage2 = (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage2");
            var item = Assert.Single(usage2.P("items").EnumerateArray());
            Assert.NotEqual(oldEventId, item.Str("eventId"));
            Assert.Equal("1500", item.P("charge").Str("quantity"));
            Assert.Empty((await client.GetJson("/v1/adjustments")).Ok(200, "adjustments").P("items").EnumerateArray());

            // Only the new version is billable: 1500 / 100 * 7 = 105 (never 70 + 105).
            var previewAfter = await client.Preview("cust-1", "sale", T, DayEnd);
            var line = Assert.Single(previewAfter.P("lines").EnumerateArray());
            Assert.Equal("105", line.Str("amount"));
            Assert.Equal("105", previewAfter.Str("totalAmount"));
        }
    }

    [Fact]
    public async Task ReprobeWithChangedMeterUnits_DoesNotDuplicateOrRepriceExistingEvents()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        fake.Events.Add(new FakeEvent { SourceRecordId = "s1", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        var (factory, client, siteId, connId) = await SetupAsync(clock, fake);
        using (factory)
        {
            var first = await client.Sync(connId, T, DayEnd);
            Assert.Equal(1, first.Int("insertedCount"));
            var usage1Item = (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage1").P("items").EnumerateArray().Single();
            var oldEventId = usage1Item.Str("eventId");
            Assert.Equal("100", usage1Item.P("charge").Str("unitsPerCurrency"));

            // Reprobe with a different meter snapshot (units per currency 100 -> 200) and resync: same record, not duplicated.
            clock.AdvanceMinutes(5);
            fake.UnitsPerCurrency = 200m;
            var probe2 = await client.Probe(connId);
            Assert.Equal("200", probe2.P("meter").Str("unitsPerCurrency"));
            var resync = await client.Sync(connId, T, DayEnd);
            Assert.Equal("published", resync.Str("status"));
            Assert.Equal(1, resync.Int("eventCount"));
            Assert.Equal(0, resync.Int("insertedCount"));
            var item = (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage2").P("items").EnumerateArray().Single();
            Assert.Equal(oldEventId, item.Str("eventId"));
            Assert.Equal("1000", item.P("charge").Str("quantity"));
            Assert.Equal("100", item.P("charge").Str("unitsPerCurrency"));

            // The stored event keeps its original meter as the pricing input; no double charge.
            await client.Assign("cust-1", siteId, "42", "101", T);
            await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
            var preview = await client.Preview("cust-1", "sale", T, DayEnd);
            var line = Assert.Single(preview.P("lines").EnumerateArray());
            Assert.Equal("100", line.Str("unitsPerCurrency"));
            Assert.Equal("70", line.Str("amount"));
            Assert.Equal("70", preview.Str("totalAmount"));
        }
    }

    [Fact]
    public async Task DualConnections_WithDifferentMeters_AndResync_CountEachRecordOnce()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        var e42 = new FakeEvent { SourceRecordId = "s42", AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m };
        var e43 = new FakeEvent { SourceRecordId = "s43", AccountRef = "43", KeyRef = "201", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(2), Quantity = 500m };
        fake.Events.Add(e42);
        fake.Events.Add(e43);
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();
        var site = await client.CreateSite("Dual Site", "fake");
        var siteId = site.Str("siteId");
        var admin = await client.CreateConnection(siteId, "admin", "cred-admin");
        var personal = await client.CreateConnection(siteId, "personal", "cred-personal", principalRef: "42", name: "personal");
        var adminId = admin.Str("connectionId");
        var personalId = personal.Str("connectionId");

        // Admin probes while meter units per currency is 100; the meter then changes and the personal connection probes with 200.
        var adminProbe = await client.Probe(adminId);
        Assert.Equal("100", adminProbe.P("meter").Str("unitsPerCurrency"));
        clock.AdvanceMinutes(1);
        fake.UnitsPerCurrency = 200m;
        var personalProbe = await client.Probe(personalId);
        Assert.Equal("200", personalProbe.P("meter").Str("unitsPerCurrency"));

        var adminSync = await client.Sync(adminId, T, DayEnd);
        Assert.Equal(2, adminSync.Int("insertedCount"));
        // The personal connection observes the same account-42 record with a different meter snapshot; it must dedupe.
        var personalSync = await client.Sync(personalId, T, DayEnd);
        Assert.Equal("published", personalSync.Str("status"));
        Assert.Equal(1, personalSync.Int("eventCount"));
        Assert.Equal(0, personalSync.Int("insertedCount"));
        var usage = (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage");
        Assert.Equal(2, usage.P("items").GetArrayLength());
        var e42Item = usage.P("items").EnumerateArray().Single(i => i.Str("accountRef") == "42");
        Assert.Equal("1000", e42Item.P("charge").Str("quantity"));
        Assert.Equal("100", e42Item.P("charge").Str("unitsPerCurrency")); // original stored meter is kept

        // Re-probe both connections with the new meter and re-sync both: still no duplicate events.
        await client.Probe(adminId);
        var adminResync = await client.Sync(adminId, T, DayEnd);
        Assert.Equal(0, adminResync.Int("insertedCount"));
        var personalResync = await client.Sync(personalId, T, DayEnd);
        Assert.Equal(0, personalResync.Int("insertedCount"));
        Assert.Equal(2, (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage after resync").P("items").GetArrayLength());

        // Source content changes for the open account-42 record. Admin replaces it; personal resync must neither duplicate it nor delete account 43.
        e42.Quantity = 1500m;
        var adminResyncChanged = await client.Sync(adminId, T, DayEnd);
        Assert.Equal("published", adminResyncChanged.Str("status"));
        Assert.Equal(1, adminResyncChanged.Int("insertedCount"));
        var afterChange = (await client.GetJson(UsageUrl(siteId))).Ok(200, "usage after change");
        Assert.Equal(2, afterChange.P("items").GetArrayLength());
        var changed42 = afterChange.P("items").EnumerateArray().Single(i => i.Str("accountRef") == "42");
        Assert.Equal("1500", changed42.P("charge").Str("quantity"));
        Assert.Equal("200", changed42.P("charge").Str("unitsPerCurrency")); // replacement was synced after the re-probe (meter 200)
        var personalAfterChange = await client.Sync(personalId, T, DayEnd);
        Assert.Equal("published", personalAfterChange.Str("status"));
        Assert.Equal(0, personalAfterChange.Int("insertedCount"));
        var finalUsage = (await client.GetJson(UsageUrl(siteId))).Ok(200, "final usage");
        Assert.Equal(2, finalUsage.P("items").GetArrayLength());
        Assert.Contains(finalUsage.P("items").EnumerateArray(), i => i.Str("accountRef") == "43" && i.P("charge").Str("quantity") == "500");

        // Billing sees only the replaced version. It was synced after the re-probe (meter 200), so it is
        // priced as 1500 / 200 * 7 = 52.5; the old 70 version was removed and is never billed as well.
        await client.Assign("cust-1", siteId, "42", "101", T);
        await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
        var preview = await client.Preview("cust-1", "sale", T, DayEnd);
        Assert.Empty(preview.P("blockers").EnumerateArray());
        var line = Assert.Single(preview.P("lines").EnumerateArray());
        Assert.Equal("1500", line.Str("quantity"));
        Assert.Equal("200", line.Str("unitsPerCurrency"));
        Assert.Equal("52.5", line.Str("amount"));
        Assert.Equal("52.5", preview.Str("totalAmount"));
    }
}
