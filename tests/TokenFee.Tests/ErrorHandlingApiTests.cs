using System.Text;
using System.Text.Json;

namespace TokenFee.Tests;

public class ErrorHandlingApiTests
{
    private static void AssertUnifiedEnvelope(JsonElement body, string expectedCode = "invalid_request")
    {
        Assert.Equal(JsonValueKind.Object, body.ValueKind);
        Assert.True(body.TryGetProperty("error", out var error), $"missing error envelope: {body.GetRawText()}");
        Assert.Equal(JsonValueKind.Object, error.ValueKind);
        Assert.True(error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String);
        Assert.Equal(expectedCode, code.GetString());
        Assert.True(error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(message.GetString()));
        Assert.True(error.TryGetProperty("details", out _), $"missing details field: {body.GetRawText()}");
    }

    [Fact]
    public async Task MalformedOrEmptyJsonBody_ReturnsUnifiedErrorEnvelope_WithoutPersistingAnything()
    {
        using var factory = new ApiFactory(new TestClock(TestTimes.T0));
        var client = factory.CreateClient();

        // Malformed JSON.
        var malformed = await client.PostRaw("/v1/sites", "{\"name\": \"broken\",");
        Assert.Equal(400, malformed.Status);
        AssertUnifiedEnvelope(malformed.Body);

        // Empty body with a JSON content type.
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/v1/sites"))
        {
            request.Content = new StringContent("", Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.Equal(400, (int)response.StatusCode);
            using var doc = JsonDocument.Parse(raw);
            AssertUnifiedEnvelope(doc.RootElement.Clone());
        }

        // Malformed body on another write endpoint.
        var malformedSync = await client.PostRaw("/v1/connections/conn_missing/sync", "not-json");
        Assert.Equal(400, malformedSync.Status);
        AssertUnifiedEnvelope(malformedSync.Body);

        // Malformed body with an Idempotency-Key must not create or store anything.
        var malformedWithKey = await client.PostRaw("/v1/sites", "{bad json", idemKey: "err-key-1");
        Assert.Equal(400, malformedWithKey.Status);
        AssertUnifiedEnvelope(malformedWithKey.Body);
        Assert.Equal(0, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());

        // Non-JSON content type is also normalized into the same envelope.
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/v1/sites"))
        {
            request.Content = new StringContent("{\"name\":\"x\",\"platformType\":\"newapi\",\"baseUrl\":\"http://source.test\"}", Encoding.UTF8, "text/plain");
            using var response = await client.SendAsync(request);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode is 400 or 415, $"unexpected status {(int)response.StatusCode}: {raw}");
            using var doc = JsonDocument.Parse(raw);
            AssertUnifiedEnvelope(doc.RootElement.Clone());
        }
        Assert.Equal(0, (await client.GetJson("/v1/sites")).Ok(200, "sites").P("sites").GetArrayLength());
        Assert.Empty(factory.DefaultThrowingHandler!.Requests);
    }

    [Fact]
    public async Task DomainAndRoutingErrors_UseTheSameErrorEnvelope()
    {
        using var factory = new ApiFactory(new TestClock(TestTimes.T0));
        var client = factory.CreateClient();

        // Domain validation error.
        var validation = await client.PostJson("/v1/sites", new Dictionary<string, object?> { ["name"] = "X", ["platformType"] = "newapi", ["baseUrl"] = "http://source.test", ["fxRate"] = "0" });
        Assert.Equal(400, validation.Status);
        AssertUnifiedEnvelope(validation.Body, "validation_error");

        // Missing resource.
        var notFound = await client.GetJson("/v1/statements/stmt_missing");
        Assert.Equal(404, notFound.Status);
        AssertUnifiedEnvelope(notFound.Body, "not_found");

        // Invalid JSON request body to an endpoint that expects fields.
        var badBody = await client.PostRaw("/v1/prices", "[]");
        Assert.Equal(400, badBody.Status);
        AssertUnifiedEnvelope(badBody.Body, "validation_error");
    }
}
