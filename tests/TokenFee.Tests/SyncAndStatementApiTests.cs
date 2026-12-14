using System.Text.Json;
using TokenFee.Adapters.Testing;
using TokenFee.Core;

namespace TokenFee.Tests;

public class SyncAndStatementApiTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;
    private static readonly DateTimeOffset DayEnd = TestTimes.T0.AddDays(1);

    private static FakeSourceAdapter NewFake(string platformType = "fake")
        => new() { PlatformType = platformType, UnitsPerCurrency = 100m, SourceFxRate = 7.3m };

    private static FakeEvent Consume(string account, string? key, DateTimeOffset time, decimal quantity, string group = "gpt", string model = "gpt-4o", string? id = null)
        => new() { SourceRecordId = id, AccountRef = account, KeyRef = key, Group = group, Model = model, EventTime = time, Quantity = quantity };

    [Fact]
    public async Task TC05_FailedSync_KeepsPreviousPublishedVersion_RecordsReasonAndDoesNotPublishEvents()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        fake.Events.Add(Consume("42", "101", T.AddHours(1), 1000m, id: "e1"));
        fake.Events.Add(Consume("42", "101", T.AddHours(2), 500m, id: "e2"));
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();

        var site = await client.CreateSite("Sync Site", "fake");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId);
        var connId = conn.Str("connectionId");
        await client.Probe(connId);
        var first = await client.Sync(connId, T, DayEnd);
        Assert.Equal("published", first.Str("status"));
        Assert.True(first.Bool("published"));
        Assert.Equal(2, first.Int("insertedCount"));
        var firstVersionId = first.Str("syncVersionId");

        await client.Assign("cust-1", siteId, "42", "101", T);
        await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
        var previewBefore = await client.Preview("cust-1", "sale", T, DayEnd);
        Assert.Equal(2, previewBefore.P("lines").GetArrayLength());
        Assert.Equal("105", previewBefore.Str("totalAmount"));
        var previewId = previewBefore.Str("statementId");

        fake.WindowFailureCode = SourceErrorCode.IncompleteExport;
        fake.WindowFailureMessage = "Export count mismatch: declared 1, received 2.";
        var failed = await client.Sync(connId, T, DayEnd);
        Assert.Equal("failed", failed.Str("status"));
        Assert.False(failed.Bool("published"));
        Assert.False(failed.Bool("preview"));
        Assert.False(failed.Bool("settlementEligible"));
        Assert.Equal("IncompleteExport", failed.P("error").Str("code"));
        Assert.Contains("count mismatch", failed.P("error").Str("message"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(T, DateTimeOffset.Parse(failed.P("affectedRange").Str("from")));
        Assert.Equal(DayEnd, DateTimeOffset.Parse(failed.P("affectedRange").Str("to")));
        Assert.Equal(0, failed.Int("insertedCount"));
        Assert.Equal(0, failed.Int("eventCount"));
        Assert.Equal(firstVersionId, failed.P("previousSuccess").Str("syncVersionId"));
        Assert.Equal(1, failed.P("previousSuccess").Int("version"));
        Assert.Equal(2, failed.P("previousSuccess").Int("eventCount"));

        // The previous published version still provides the events; no new billing happened.
        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage");
        Assert.Equal("complete", usage.P("coverage").Str("status"));
        Assert.Equal(2, usage.P("items").GetArrayLength());
        Assert.All(usage.P("items").EnumerateArray(), i => Assert.True(i.Bool("settlementEligible")));

        var syncs = (await client.GetJson($"/v1/sites/{siteId}/syncs")).Ok(200, "syncs");
        var versions = syncs.P("items").EnumerateArray().ToList();
        Assert.Equal(2, versions.Count);
        Assert.Equal("failed", versions[0].Str("status"));
        Assert.Equal("IncompleteExport", versions[0].Str("errorCode"));
        Assert.Contains("count mismatch", versions[0].Str("errorMessage"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(T, DateTimeOffset.Parse(versions[0].Str("from")));
        Assert.Equal(DayEnd, DateTimeOffset.Parse(versions[0].Str("to")));
        Assert.Equal("published", versions[1].Str("status"));

        var draftAfter = (await client.GetJson($"/v1/statements/{previewId}")).Ok(200, "draft");
        Assert.Equal("draft", draftAfter.Str("status"));
        Assert.Equal("105", draftAfter.Str("totalAmount"));
        Assert.Equal(2, draftAfter.P("lines").GetArrayLength());

        // Rate limiting is also a failure that preserves the previous version.
        fake.WindowFailureCode = SourceErrorCode.RateLimited;
        var limited = await client.Sync(connId, T, DayEnd);
        Assert.Equal("failed", limited.Str("status"));
        Assert.Equal("RateLimited", limited.P("error").Str("code"));
        Assert.Equal(firstVersionId, limited.P("previousSuccess").Str("syncVersionId"));
        var allSyncs = (await client.GetJson($"/v1/sites/{siteId}/syncs")).Ok(200, "syncs").P("items").EnumerateArray().ToList();
        Assert.Equal(3, allSyncs.Count);
        Assert.Equal("failed", allSyncs[0].Str("status"));
        Assert.Equal("RateLimited", allSyncs[0].Str("errorCode"));
        Assert.Equal("published", allSyncs[2].Str("status"));

        // The preview made before the failures is still confirmable and settles the original two events once.
        var confirmed = await client.Confirm(previewId, 1, "tc05-confirm");
        Assert.Equal("105", confirmed.Str("totalAmount"));
        Assert.Equal(2, confirmed.P("ledgerIds").GetArrayLength());
    }

    [Fact]
    public async Task TC06_ExportDisabled_FallsBackToPagination_MarksCoverageUnverifiable_AndBlocksAutoSettlement()
    {
        var clock = new TestClock(T);
        var fake = NewFake();
        fake.ExportEnabled = false;
        fake.Events.Add(Consume("42", "101", T.AddHours(1), 1000m, id: "e1"));
        using var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();

        var site = await client.CreateSite("Fallback Site", "fake");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId);
        var connId = conn.Str("connectionId");
        var probe = await client.Probe(connId);
        var exportCap = probe.P("capabilities").EnumerateArray().Single(c => c.Str("name") == "usage.export");
        Assert.Equal("not_supported", exportCap.Str("status"));
        Assert.Equal("export_disabled", exportCap.Str("detail"));

        var sync = await client.Sync(connId, T, DayEnd);
        Assert.Equal("preview_unverifiable", sync.Str("status"));
        Assert.False(sync.Bool("published"));
        Assert.True(sync.Bool("preview"));
        Assert.False(sync.Bool("settlementEligible"));
        Assert.Equal("unverifiable", sync.Str("coverage"));
        var notes = sync.P("coverageNotes").EnumerateArray().Select(n => n.GetString()).ToList();
        Assert.Contains("export_disabled", notes);
        Assert.Contains("pagination_fallback", notes);
        Assert.Equal(1, sync.Int("insertedCount"));

        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage");
        usage.AssertNoForbiddenPlatformFields("usage");
        Assert.Equal("unverifiable", usage.P("coverage").Str("status"));
        var siteCov = usage.P("coverage").P("sites").EnumerateArray().Single();
        Assert.Equal("unverifiable", siteCov.Str("status"));
        var item = usage.P("items").EnumerateArray().Single();
        Assert.Equal("unverifiable", item.Str("completeness"));
        Assert.False(item.Bool("settlementEligible"));
        Assert.Equal("1000", item.P("charge").Str("quantity"));
        var previewEventId = item.Str("eventId");

        await client.Assign("cust-1", siteId, "42", "101", T);
        await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
        var preview = await client.Preview("cust-1", "sale", T, DayEnd);
        preview.AssertNoForbiddenPlatformFields("preview");
        Assert.Equal("unverifiable", preview.Str("coverage"));
        Assert.Empty(preview.P("lines").EnumerateArray());
        Assert.Equal("0", preview.Str("totalAmount"));
        var blocker = preview.P("blockers").EnumerateArray().Single();
        Assert.Equal("coverage_unverifiable", blocker.Str("code"));
        Assert.Equal(previewEventId, blocker.Str("eventId"));
        var blockedConfirm = await client.PostJson($"/v1/statements/{preview.Str("statementId")}/confirm", new { revision = 1, basis = "auto" });
        Assert.Equal(409, blockedConfirm.Status);
        Assert.Equal("statement_has_blockers", blockedConfirm.ErrorCode());
        var statement = (await client.GetJson($"/v1/statements/{preview.Str("statementId")}")).Ok(200, "statement");
        Assert.Equal("draft", statement.Str("status"));
        Assert.Empty(statement.P("lines").EnumerateArray());

        // Recovery: after export is enabled and re-probed, a complete sync publishes the window and supersedes preview data.
        fake.ExportEnabled = true;
        var probe2 = await client.Probe(connId);
        Assert.Equal("available", probe2.P("capabilities").EnumerateArray().Single(c => c.Str("name") == "usage.export").Str("status"));
        var sync2 = await client.Sync(connId, T, DayEnd);
        Assert.Equal("published", sync2.Str("status"));
        Assert.True(sync2.Bool("published"));
        Assert.Equal(1, sync2.Int("insertedCount"));
        var usage2 = (await client.GetJson($"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}")).Ok(200, "usage2");
        Assert.Equal("complete", usage2.P("coverage").Str("status"));
        Assert.Equal(1, usage2.P("items").GetArrayLength());
        Assert.All(usage2.P("items").EnumerateArray(), i => Assert.Equal("complete", i.Str("completeness")));
        var preview2 = await client.Preview("cust-1", "sale", T, DayEnd);
        Assert.Empty(preview2.P("blockers").EnumerateArray());
        Assert.Equal(1, preview2.P("lines").GetArrayLength());
        Assert.Equal("70", preview2.Str("totalAmount"));
    }

    [Fact]
    public async Task TC07_CrossSiteSameIds_MultiConnectionDedup_MultiKeyIsolation_AndPostCloseAdjustments()
    {
        var clock = new TestClock(T);
        var fakeA = NewFake("fakeA");
        var fakeB = NewFake("fakeB");
        fakeA.Events.Add(Consume("42", "101", T.AddHours(1), 1000m, id: "shared-101"));
        fakeA.Events.Add(Consume("42", "102", T.AddHours(2), 500m, id: "shared-102"));
        fakeA.Events.Add(Consume("43", "201", T.AddHours(3), 200m, id: "a-extra"));
        fakeB.Events.Add(Consume("42", "101", T.AddHours(1), 1000m, id: "shared-101"));
        fakeB.Events.Add(Consume("42", "102", T.AddHours(2), 500m, id: "shared-102"));
        using var factory = new ApiFactory(clock) { Fake = fakeA };
        factory.ExtraAdapters.Add(fakeB);
        var client = factory.CreateClient();

        var siteA = await client.CreateSite("Site A", "fakeA");
        var siteB = await client.CreateSite("Site B", "fakeB");
        var siteAId = siteA.Str("siteId");
        var siteBId = siteB.Str("siteId");
        var connAdminA = await client.CreateConnection(siteAId, "admin", "cred-admin-a");
        var connPersonalA = await client.CreateConnection(siteAId, "personal", "cred-personal-a", principalRef: "42", name: "personal");
        var connAdminB = await client.CreateConnection(siteBId, "admin", "cred-admin-b");
        var adminAId = connAdminA.Str("connectionId");
        var personalAId = connPersonalA.Str("connectionId");
        var adminBId = connAdminB.Str("connectionId");
        await client.Probe(adminAId);
        var personalProbe = await client.Probe(personalAId);
        Assert.Equal("not_supported", personalProbe.P("capabilities").EnumerateArray().Single(c => c.Str("name") == "accounts").Str("status"));
        Assert.Equal("42", personalProbe.Str("principalRef"));
        await client.Probe(adminBId);

        // Admin and personal connections of the same account in the same window count each record once.
        var syncAdminA = await client.Sync(adminAId, T, DayEnd);
        Assert.Equal("published", syncAdminA.Str("status"));
        Assert.Equal(3, syncAdminA.Int("insertedCount"));
        var syncPersonalA = await client.Sync(personalAId, T, DayEnd);
        Assert.Equal("published", syncPersonalA.Str("status"));
        Assert.Equal(2, syncPersonalA.Int("eventCount"));
        Assert.Equal(0, syncPersonalA.Int("insertedCount"));
        var syncAdminB = await client.Sync(adminBId, T, DayEnd);
        Assert.Equal("published", syncAdminB.Str("status"));
        Assert.Equal(2, syncAdminB.Int("insertedCount"));

        // Repeating the same window does not duplicate events.
        var resync = await client.Sync(adminAId, T, DayEnd);
        Assert.Equal("published", resync.Str("status"));
        Assert.Equal(0, resync.Int("insertedCount"));

        string Window(string siteId) => $"/v1/usage?siteId={siteId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}";
        var usageA = (await client.GetJson(Window(siteAId))).Ok(200, "usage A");
        Assert.Equal(3, usageA.P("items").GetArrayLength());
        Assert.Equal("complete", usageA.P("coverage").Str("status"));
        var usageB = (await client.GetJson(Window(siteBId))).Ok(200, "usage B");
        Assert.Equal(2, usageB.P("items").GetArrayLength());

        // Ownership: same numeric account/key on both sites, keys split across two customers.
        await client.Assign("cust-a", siteAId, "42", "101", T);
        await client.Assign("cust-b", siteAId, "42", "102", T);
        await client.Assign("cust-a", siteBId, "42", "101", T);
        await client.Assign("cust-b", siteBId, "42", "102", T);

        var sameKeyConflict = await client.PostJson("/v1/customers/cust-b/assignments", new Dictionary<string, object?> { ["siteId"] = siteAId, ["accountId"] = "42", ["keyId"] = "101", ["validFrom"] = T.ToString("o") });
        Assert.Equal(409, sameKeyConflict.Status);
        Assert.Equal("assignment_conflict", sameKeyConflict.ErrorCode());
        var wholeAccountConflict = await client.PostJson("/v1/customers/cust-c/assignments", new Dictionary<string, object?> { ["siteId"] = siteAId, ["accountId"] = "42", ["validFrom"] = T.ToString("o") });
        Assert.Equal(409, wholeAccountConflict.Status);
        Assert.Equal("assignment_conflict", wholeAccountConflict.ErrorCode());
        await client.Assign("cust-whole", siteAId, "77", null, T);
        var splitAfterWhole = await client.PostJson("/v1/customers/cust-key/assignments", new Dictionary<string, object?> { ["siteId"] = siteAId, ["accountId"] = "77", ["keyId"] = "5", ["validFrom"] = T.ToString("o") });
        Assert.Equal(409, splitAfterWhole.Status);
        Assert.Equal("assignment_conflict", splitAfterWhole.ErrorCode());

        string CustomerUsage(string customerId) => $"/v1/usage?customerId={customerId}&from={Uri.EscapeDataString(T.ToString("o"))}&to={Uri.EscapeDataString(DayEnd.ToString("o"))}";
        var usageCustA = (await client.GetJson(CustomerUsage("cust-a"))).Ok(200, "usage cust-a");
        var itemsA = usageCustA.P("items").EnumerateArray().ToList();
        Assert.Equal(2, itemsA.Count);
        Assert.All(itemsA, i => Assert.Equal("101", i.Str("keyRef")));
        Assert.All(itemsA, i => Assert.Equal("cust-a", i.Str("customerId")));
        Assert.Equal(new[] { siteAId, siteBId }.OrderBy(x => x), itemsA.Select(i => i.Str("siteId")).Distinct().OrderBy(x => x));
        var usageCustB = (await client.GetJson(CustomerUsage("cust-b"))).Ok(200, "usage cust-b");
        var itemsB = usageCustB.P("items").EnumerateArray().ToList();
        Assert.Equal(2, itemsB.Count);
        Assert.All(itemsB, i => Assert.Equal("102", i.Str("keyRef")));
        Assert.All(itemsB, i => Assert.Equal("cust-b", i.Str("customerId")));
        Assert.DoesNotContain(itemsB, i => i.Str("keyRef") == "101");
        Assert.DoesNotContain(itemsA, i => i.Str("keyRef") == "102");

        // Price and confirm customer A across both sites: 70 + 70 = 140.
        await client.PublishPrice("cust-a", "sale", siteAId, "gpt", "gpt-4o", T);
        await client.PublishPrice("cust-a", "sale", siteBId, "gpt", "gpt-4o", T);
        var previewA = await client.Preview("cust-a", "sale", T, DayEnd);
        Assert.Empty(previewA.P("blockers").EnumerateArray());
        var linesA = previewA.P("lines").EnumerateArray().ToList();
        Assert.Equal(2, linesA.Count);
        Assert.Equal(2, linesA.Select(l => l.Str("siteId")).Distinct().Count());
        Assert.Equal("140", previewA.Str("totalAmount"));
        var settledEventIds = linesA.Select(l => l.Str("eventId")).ToList();
        var statementId = previewA.Str("statementId");
        var confirmedA = await client.Confirm(statementId, previewA.Int("revision"), "tc07-confirm-a");
        Assert.Equal("140", confirmedA.Str("totalAmount"));
        Assert.Equal(2, confirmedA.P("ledgerIds").GetArrayLength());
        var statementNo = confirmedA.Str("statementNo");

        // A late event for the closed period is added to the adjustment list, not to the confirmed statement.
        fakeA.Events.Add(Consume("42", "101", T.AddHours(5), 300m, id: "late-a"));
        var lateSync = await client.Sync(adminAId, T, DayEnd);
        Assert.Equal("published", lateSync.Str("status"));
        Assert.Equal(1, lateSync.Int("insertedCount"));
        Assert.NotEmpty(lateSync.P("adjustmentIds").EnumerateArray());
        var adjustments = (await client.GetJson("/v1/adjustments?customerId=cust-a")).Ok(200, "adjustments").P("items").EnumerateArray().ToList();
        var lateAdj = adjustments.Single(a => a.Str("kind") == "late_event");
        Assert.Equal(siteAId, lateAdj.Str("siteId"));
        Assert.Equal(statementId, lateAdj.Str("statementId"));
        Assert.Equal("cust-a", lateAdj.Str("customerId"));
        Assert.Equal("pending", lateAdj.Str("status"));
        var lateEventId = lateAdj.Str("eventId");

        var oldStmt = (await client.GetJson($"/v1/statements/{statementId}")).Ok(200, "old statement");
        Assert.Equal("confirmed", oldStmt.Str("status"));
        Assert.Equal(statementNo, oldStmt.Str("statementNo"));
        Assert.Equal("140", oldStmt.Str("totalAmount"));
        Assert.Equal(2, oldStmt.P("lines").GetArrayLength());
        Assert.Equal(2, confirmedA.P("ledgerIds").GetArrayLength());

        var previewAfter = await client.Preview("cust-a", "sale", T, DayEnd);
        Assert.Empty(previewAfter.P("blockers").EnumerateArray());
        var lateLine = previewAfter.P("lines").EnumerateArray().Single();
        Assert.Equal(lateEventId, lateLine.Str("eventId"));
        Assert.Equal("21", lateLine.Str("amount"));
        Assert.Equal("21", previewAfter.Str("totalAmount"));
        var excluded = previewAfter.P("excludedSettledEventIds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.All(settledEventIds, id => Assert.Contains(id, excluded));

        // A previously published settled event missing from a later complete sync is reported as an adjustment; stored facts stay.
        var removed = fakeA.Events.Single(e => e.SourceRecordId == "shared-101");
        fakeA.Events.Remove(removed);
        var missingSync = await client.Sync(adminAId, T, DayEnd);
        Assert.Equal("published", missingSync.Str("status"));
        Assert.Equal(0, missingSync.Int("insertedCount"));
        var adjustments2 = (await client.GetJson("/v1/adjustments?customerId=cust-a")).Ok(200, "adjustments 2").P("items").EnumerateArray().ToList();
        var missingAdj = adjustments2.Single(a => a.Str("kind") == "missing_on_resync");
        Assert.Equal(statementId, missingAdj.Str("statementId"));
        Assert.Contains(missingAdj.Str("eventId"), settledEventIds);
        var oldStmt2 = (await client.GetJson($"/v1/statements/{statementId}")).Ok(200, "old statement 2");
        Assert.Equal("140", oldStmt2.Str("totalAmount"));
        Assert.Equal(2, oldStmt2.P("lines").GetArrayLength());
        var usageA3 = (await client.GetJson(Window(siteAId))).Ok(200, "usage A3");
        Assert.Contains(missingAdj.Str("eventId"), usageA3.P("items").EnumerateArray().Select(i => i.Str("eventId")));
        // Customer B never saw customer A's keys or events.
        var usageCustB2 = (await client.GetJson(CustomerUsage("cust-b"))).Ok(200, "usage cust-b 2");
        Assert.All(usageCustB2.P("items").EnumerateArray(), i => Assert.Equal("102", i.Str("keyRef")));
        Assert.Equal(2, usageCustB2.P("items").GetArrayLength());
    }
}
