using TokenFee.Adapters.Testing;

namespace TokenFee.Tests;

public class ConcurrencyAndIdempotencyApiTests
{
    private static readonly DateTimeOffset T = TestTimes.T0;
    private static readonly DateTimeOffset DayEnd = TestTimes.T0.AddDays(1);

    private static async Task<(ApiFactory Factory, HttpClient Client, string EventId)> SetupAsync(TestClock clock)
    {
        var fake = new FakeSourceAdapter { PlatformType = "fake", UnitsPerCurrency = 100m, SourceFxRate = 7.3m };
        fake.Events.Add(new FakeEvent { AccountRef = "42", KeyRef = "101", Group = "gpt", Model = "gpt-4o", EventTime = T.AddHours(1), Quantity = 1000m });
        var factory = new ApiFactory(clock) { Fake = fake };
        var client = factory.CreateClient();
        var site = await client.CreateSite("Concurrency Site", "fake");
        var siteId = site.Str("siteId");
        var conn = await client.CreateConnection(siteId);
        var connId = conn.Str("connectionId");
        await client.Probe(connId);
        var sync = await client.Sync(connId, T, DayEnd);
        Assert.Equal(1, sync.Int("insertedCount"));
        await client.Assign("cust-1", siteId, "42", "101", T);
        await client.PublishPrice("cust-1", "sale", siteId, "gpt", "gpt-4o", T);
        var usage = (await client.GetJson($"/v1/usage?siteId={siteId}")).Ok(200, "usage");
        var eventId = usage.P("items").EnumerateArray().Single().Str("eventId");
        return (factory, client, eventId);
    }

    [Fact]
    public async Task Confirm_ConcurrentRequestsWithSameIdempotencyKey_BookTheEventExactlyOnce()
    {
        var clock = new TestClock(T);
        var (factory, client, eventId) = await SetupAsync(clock);
        using (factory)
        {
            var preview = await client.Preview("cust-1", "sale", T, DayEnd);
            var statementId = preview.Str("statementId");
            const string body = "{\"revision\":1,\"basis\":\"ok\"}";
            var results = await Task.WhenAll(
                client.PostRaw($"/v1/statements/{statementId}/confirm", body, idemKey: "same-key"),
                client.PostRaw($"/v1/statements/{statementId}/confirm", body, idemKey: "same-key"));
            Assert.All(results, r => Assert.Equal(200, r.Status));
            Assert.Equal("confirmed", results[0].Body.Str("status"));
            Assert.Equal(results[0].Body.Str("statementNo"), results[1].Body.Str("statementNo"));
            Assert.Equal(results[0].Body.P("ledgerIds").GetRawText(), results[1].Body.P("ledgerIds").GetRawText());
            Assert.Equal(1, results[0].Body.P("ledgerIds").GetArrayLength());
            Assert.Equal("70", results[0].Body.Str("totalAmount"));
            var statementNo = results[0].Body.Str("statementNo");

            // A different idempotency key cannot confirm the already confirmed statement again.
            var third = await client.PostRaw($"/v1/statements/{statementId}/confirm", body, idemKey: "other-key");
            Assert.Equal(409, third.Status);
            Assert.Equal("statement_already_confirmed", third.ErrorCode());

            // The event is settled exactly once: it is excluded from any new preview and the statement is unchanged.
            var again = await client.Preview("cust-1", "sale", T, DayEnd);
            Assert.Empty(again.P("lines").EnumerateArray());
            Assert.Equal("0", again.Str("totalAmount"));
            var excluded = again.P("excludedSettledEventIds").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Equal(new[] { eventId }, excluded);
            var statement = (await client.GetJson($"/v1/statements/{statementId}")).Ok(200, "statement");
            Assert.Equal("confirmed", statement.Str("status"));
            Assert.Equal(statementNo, statement.Str("statementNo"));
            Assert.Equal(1, statement.P("lines").GetArrayLength());
            Assert.Equal("70", statement.Str("totalAmount"));
        }
    }

    [Fact]
    public async Task Confirm_ConcurrentStatementsWithDifferentKeys_OnlyOneBooksTheEvent()
    {
        var clock = new TestClock(T);
        var (factory, client, eventId) = await SetupAsync(clock);
        using (factory)
        {
            var preview1 = await client.Preview("cust-1", "sale", T, DayEnd);
            var preview2 = await client.Preview("cust-1", "sale", T, DayEnd);
            var id1 = preview1.Str("statementId");
            var id2 = preview2.Str("statementId");
            Assert.NotEqual(id1, id2);

            var results = await Task.WhenAll(
                client.PostRaw($"/v1/statements/{id1}/confirm", "{\"revision\":1,\"basis\":\"one\"}", idemKey: "key-1"),
                client.PostRaw($"/v1/statements/{id1}".Replace(id1, id2) + "/confirm", "{\"revision\":1,\"basis\":\"two\"}", idemKey: "key-2"));
            Assert.Equal(1, results.Count(r => r.Status == 200));
            Assert.Equal(1, results.Count(r => r.Status == 409));
            var ok = results.Single(r => r.Status == 200);
            var failed = results.Single(r => r.Status == 409);
            Assert.Equal("event_already_settled", failed.ErrorCode());
            Assert.Equal(1, ok.Body.P("ledgerIds").GetArrayLength());

            var s1 = (await client.GetJson($"/v1/statements/{id1}")).Ok(200, "s1");
            var s2 = (await client.GetJson($"/v1/statements/{id2}")).Ok(200, "s2");
            var statuses = new[] { s1.Str("status"), s2.Str("status") };
            Assert.Equal(1, statuses.Count(s => s == "confirmed"));
            Assert.Equal(1, statuses.Count(s => s == "draft"));
            var draftId = s1.Str("status") == "draft" ? id1 : id2;
            var retry = await client.PostRaw($"/v1/statements/{draftId}/confirm", "{\"revision\":1,\"basis\":\"retry\"}", idemKey: "key-3");
            Assert.Equal(409, retry.Status);
            Assert.Equal("event_already_settled", retry.ErrorCode());

            var after = await client.Preview("cust-1", "sale", T, DayEnd);
            Assert.Empty(after.P("lines").EnumerateArray());
            Assert.Equal(new[] { eventId }, after.P("excludedSettledEventIds").EnumerateArray().Select(e => e.GetString()).ToArray());
        }
    }

    [Fact]
    public async Task Writes_PreviewIdempotency_RevisionConflict_Expiry_AndConfirmReplay()
    {
        var clock = new TestClock(T);
        var (factory, client, _) = await SetupAsync(clock);
        using (factory)
        {
            // Preview with the same Idempotency-Key and same parameters returns the same draft.
            var p1 = await client.Preview("cust-1", "sale", T, DayEnd, idemKey: "preview-k");
            var p2 = await client.Preview("cust-1", "sale", T, DayEnd, idemKey: "preview-k");
            Assert.Equal(p1.Str("statementId"), p2.Str("statementId"));
            Assert.Equal(1, p1.Int("revision"));
            var differentPreview = await client.PostJson("/v1/statements/preview", new { customerId = "cust-other", direction = "sale", from = T.ToString("o"), to = DayEnd.ToString("o") }, idemKey: "preview-k");
            Assert.Equal(409, differentPreview.Status);
            Assert.Equal("idempotency_key_conflict", differentPreview.ErrorCode());

            var statementId = p1.Str("statementId");
            var noRevision = await client.PostRaw($"/v1/statements/{statementId}/confirm", "{\"basis\":\"x\"}", idemKey: "c-missing");
            Assert.Equal(400, noRevision.Status);
            Assert.Equal("validation_error", noRevision.ErrorCode());

            var wrongRevision = await client.PostRaw($"/v1/statements/{statementId}/confirm", "{\"revision\":2,\"basis\":\"x\"}", idemKey: "c-wrong");
            Assert.Equal(409, wrongRevision.Status);
            Assert.Equal("revision_conflict", wrongRevision.ErrorCode());
            var stillDraft = (await client.GetJson($"/v1/statements/{statementId}")).Ok(200, "draft");
            Assert.Equal("draft", stillDraft.Str("status"));

            // Confirm with Idempotency-Key replays the original response on retry, and rejects changed parameters.
            var ok = await client.PostRaw($"/v1/statements/{statementId}/confirm", "{\"revision\":1,\"basis\":\"accepted\"}", idemKey: "c-ok");
            Assert.Equal(200, ok.Status);
            var replay = await client.PostRaw($"/v1/statements/{statementId}/confirm", "{\"revision\":1,\"basis\":\"accepted\"}", idemKey: "c-ok");
            Assert.Equal(200, replay.Status);
            Assert.Equal(ok.Body.Str("statementNo"), replay.Body.Str("statementNo"));
            Assert.Equal(ok.Body.P("ledgerIds").GetRawText(), replay.Body.P("ledgerIds").GetRawText());
            var conflict = await client.PostRaw($"/v1/statements/{statementId}/confirm", "{\"revision\":1,\"basis\":\"something-else\"}", idemKey: "c-ok");
            Assert.Equal(409, conflict.Status);
            Assert.Equal("idempotency_key_conflict", conflict.ErrorCode());

            // Preview expiry: a preview older than the TTL cannot be confirmed.
            var expiring = await client.Preview("cust-1", "sale", T, DayEnd);
            Assert.Empty(expiring.P("lines").EnumerateArray()); // the only event is already settled
            var draftExpiring = await client.Preview("cust-1", "sale", T, DayEnd);
            var expiringId = expiring.Str("statementId");
            _ = draftExpiring;
            clock.AdvanceMinutes(61);
            var expired = await client.PostJson($"/v1/statements/{expiringId}/confirm", new { revision = 1, basis = "late" }, "c-expired");
            Assert.Equal(409, expired.Status);
            Assert.Equal("preview_expired", expired.ErrorCode());
            var expiredStatement = (await client.GetJson($"/v1/statements/{expiringId}")).Ok(200, "expired");
            Assert.Equal("draft", expiredStatement.Str("status"));

            // A fresh preview after the clock advance is confirmable.
            var fresh = await client.Preview("cust-1", "sale", T, DayEnd);
            var freshConfirm = await client.Confirm(fresh.Str("statementId"), fresh.Int("revision"), "c-fresh");
            Assert.Equal("confirmed", freshConfirm.Str("status"));
        }
    }
}
