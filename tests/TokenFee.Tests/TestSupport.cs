using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TokenFee.Adapters.NewApi;
using TokenFee.Adapters.Sub2Api;
using TokenFee.Adapters.Testing;
using TokenFee.Core;
using Xunit.Sdk;

namespace TokenFee.Tests;

public sealed class TestClock : IClock
{
    public TestClock(DateTimeOffset start) { UtcNow = start; }
    public DateTimeOffset UtcNow { get; set; }
    public void Advance(TimeSpan by) => UtcNow = UtcNow + by;
    public void AdvanceMinutes(double minutes) => UtcNow = UtcNow.AddMinutes(minutes);
}

public static class TestTimes
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
}

public sealed class ThrowingHandler : HttpMessageHandler
{
    public List<string> Requests { get; } = new();
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request.Method + " " + request.RequestUri);
        throw new InvalidOperationException("Unexpected outbound HTTP request: " + request.RequestUri);
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public TestClock Clock { get; }
    public string DataFile { get; }
    private readonly string? _ownedDir;
    public FakeSourceAdapter? Fake { get; set; }
    public List<ISourceAdapter> ExtraAdapters { get; } = new();
    public HttpMessageHandler? NewApiHandler { get; set; }
    public ThrowingHandler? DefaultThrowingHandler { get; private set; }
    public bool IncludeNewApi { get; set; } = true;
    public bool IncludeFake { get; set; } = true;
    public string[] Disabled { get; set; } = Array.Empty<string>();
    public double PreviewTtlMinutes { get; set; } = 60;

    public ApiFactory(TestClock? clock = null, string? dataFile = null)
    {
        Clock = clock ?? new TestClock(TestTimes.T0);
        if (dataFile == null)
        {
            _ownedDir = Path.Combine(Path.GetTempPath(), "tokenfee-tests", Guid.NewGuid().ToString("N"));
            DataFile = Path.Combine(_ownedDir, "state.json");
        }
        else
        {
            DataFile = dataFile;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((context, config) =>
        {
            var values = new Dictionary<string, string?>
            {
                ["TokenFee:DataFile"] = DataFile,
                ["TokenFee:PreviewTtlMinutes"] = PreviewTtlMinutes.ToString(CultureInfo.InvariantCulture)
            };
            for (int i = 0; i < Disabled.Length; i++)
            {
                values[$"Adapters:Disabled:{i}"] = Disabled[i];
            }
            config.AddInMemoryCollection(values);
        });
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IClock>();
            services.AddSingleton<IClock>(Clock);
            services.RemoveAll<ISourceAdapter>();
            if (IncludeNewApi)
            {
                var handler = NewApiHandler;
                if (handler == null)
                {
                    DefaultThrowingHandler = new ThrowingHandler();
                    handler = DefaultThrowingHandler;
                }
                var fixtureHandler = handler;
                services.AddSingleton<ISourceAdapter>(_ => new NewApiAdapter(new HttpClient(fixtureHandler, disposeHandler: false)));
            }
            if (IncludeFake && Fake != null)
            {
                services.AddSingleton<ISourceAdapter>(Fake);
            }
            foreach (var extra in ExtraAdapters)
            {
                services.AddSingleton<ISourceAdapter>(extra);
            }
            services.AddSingleton<ISourceAdapter>(_ => new Sub2ApiAdapterPlaceholder());
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && _ownedDir != null && Directory.Exists(_ownedDir))
        {
            try { Directory.Delete(_ownedDir, true); } catch { }
        }
    }
}

public static class JsonTestExtensions
{
    public static JsonElement P(this JsonElement e, string name) => e.GetProperty(name);

    public static string Str(this JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String)
        {
            throw new XunitException($"Expected string property '{name}' in {e.GetRawText()}");
        }
        return v.GetString() ?? "";
    }

    public static string? StrOrNull(this JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
    }

    public static decimal Dec(this JsonElement e, string name)
    {
        var raw = e.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText()) : null;
        if (raw == null || !decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
        {
            throw new XunitException($"Expected decimal property '{name}' in {e.GetRawText()}");
        }
        return d;
    }

    public static bool Bool(this JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || (v.ValueKind != JsonValueKind.True && v.ValueKind != JsonValueKind.False))
        {
            throw new XunitException($"Expected bool property '{name}' in {e.GetRawText()}");
        }
        return v.GetBoolean();
    }

    public static int Int(this JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number) throw new XunitException($"Expected int property '{name}'");
        return v.GetInt32();
    }

    public static bool HasKeyRecursive(this JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
                if (prop.Value.HasKeyRecursive(name)) return true;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                if (item.HasKeyRecursive(name)) return true;
            }
        }
        return false;
    }

    public static IEnumerable<string> AllStringValues(this JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            yield return element.GetString() ?? "";
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                foreach (var s in prop.Value.AllStringValues()) yield return s;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                foreach (var s in item.AllStringValues()) yield return s;
            }
        }
    }

    public static void AssertNoForbiddenPlatformFields(this JsonElement element, string context)
    {
        string[] forbidden =
        {
            "channel", "channel_id", "channel_name", "ip", "other", "otherRaw", "token_name",
            "quota", "quota_per_unit", "group_ratio", "user_group_ratio", "usd_exchange_rate",
            "log_export_enabled", "type", "rawError", "raw"
        };
        foreach (var key in forbidden)
        {
            Assert.False(element.HasKeyRecursive(key), $"{context}: response exposes platform-specific field '{key}': {element.GetRawText()}");
        }
        foreach (var value in element.AllStringValues())
        {
            Assert.DoesNotContain("sk-", value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/api/", value, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("newapi", value, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public static class ApiTestClient
{
    public sealed record ApiResponse(int Status, JsonElement Body, string Raw);

    public static async Task<ApiResponse> SendAsync(this HttpClient client, HttpMethod method, string url, string? json = null, string? idemKey = null, string? actor = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json != null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        if (idemKey != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
        if (actor != null) request.Headers.TryAddWithoutValidation("X-Operator-Id", actor);
        using var response = await client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        JsonElement body = default;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try { using var doc = JsonDocument.Parse(raw); body = doc.RootElement.Clone(); } catch (JsonException) { }
        }
        return new ApiResponse((int)response.StatusCode, body, raw);
    }

    public static Task<ApiResponse> PostJson(this HttpClient client, string url, object payload, string? idemKey = null, string? actor = null)
        => client.SendAsync(HttpMethod.Post, url, JsonSerializer.Serialize(payload), idemKey, actor);

    public static Task<ApiResponse> PostRaw(this HttpClient client, string url, string json, string? idemKey = null, string? actor = null)
        => client.SendAsync(HttpMethod.Post, url, json, idemKey, actor);

    public static Task<ApiResponse> GetJson(this HttpClient client, string url) => client.SendAsync(HttpMethod.Get, url);

    public static JsonElement Ok(this ApiResponse r, int expected, string what)
    {
        if (r.Status != expected)
        {
            throw new XunitException($"{what}: expected HTTP {expected}, got {r.Status}: {r.Raw}");
        }
        return r.Body;
    }

    public static string ErrorCode(this ApiResponse r)
    {
        if (!r.Body.TryGetProperty("error", out var err) || !err.TryGetProperty("code", out var code))
        {
            throw new XunitException($"Expected error envelope, got {r.Status}: {r.Raw}");
        }
        return code.GetString() ?? "";
    }

    public static async Task<JsonElement> CreateSite(this HttpClient client, string name, string platformType = "fake", string? fxRate = "__OMIT__", string? baseUrl = "http://source.test", string? idemKey = null, string? actor = null, int expected = 201)
    {
        var payload = new Dictionary<string, object?> { ["name"] = name, ["platformType"] = platformType, ["baseUrl"] = baseUrl };
        if (fxRate != "__OMIT__") payload["fxRate"] = fxRate;
        var r = await client.PostJson("/v1/sites", payload, idemKey, actor);
        return r.Ok(expected, "create site");
    }

    public static async Task<JsonElement> CreateConnection(this HttpClient client, string siteId, string authMode = "admin", string credential = "nap_test_admin_0001", string? principalRef = null, string name = "primary")
    {
        var payload = new Dictionary<string, object?> { ["siteId"] = siteId, ["name"] = name, ["authMode"] = authMode, ["credential"] = credential };
        if (principalRef != null) payload["principalRef"] = principalRef;
        var r = await client.PostJson("/v1/connections", payload);
        return r.Ok(201, "create connection");
    }

    public static async Task<JsonElement> Probe(this HttpClient client, string connectionId)
    {
        var r = await client.PostRaw($"/v1/connections/{connectionId}/probe", "{}");
        return r.Ok(200, "probe");
    }

    public static async Task<JsonElement> Sync(this HttpClient client, string connectionId, DateTimeOffset from, DateTimeOffset to)
    {
        var r = await client.PostJson($"/v1/connections/{connectionId}/sync", new { from = from.ToUniversalTime().ToString("o"), to = to.ToUniversalTime().ToString("o") });
        return r.Ok(200, "sync");
    }

    public static async Task<JsonElement> Assign(this HttpClient client, string customerId, string siteId, string accountId, string? keyId, DateTimeOffset validFrom, DateTimeOffset? validTo = null)
    {
        var payload = new Dictionary<string, object?> { ["siteId"] = siteId, ["accountId"] = accountId, ["validFrom"] = validFrom.ToUniversalTime().ToString("o") };
        if (keyId != null) payload["keyId"] = keyId;
        if (validTo != null) payload["validTo"] = validTo.Value.ToUniversalTime().ToString("o");
        var r = await client.PostJson($"/v1/customers/{customerId}/assignments", payload);
        return r.Ok(201, "assign");
    }

    public static async Task<JsonElement> PublishPrice(this HttpClient client, string partyId, string layer, string siteId, string group, string model, DateTimeOffset validFrom, string basis = "source_deduction", string factor = "1", string fxPolicy = "site", string? fxRate = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["partyId"] = partyId, ["layer"] = layer, ["siteId"] = siteId, ["group"] = group, ["model"] = model,
            ["basis"] = basis, ["factor"] = factor, ["fxPolicy"] = fxPolicy, ["validFrom"] = validFrom.ToUniversalTime().ToString("o")
        };
        if (fxRate != null) payload["fxRate"] = fxRate;
        var r = await client.PostJson("/v1/prices", payload);
        return r.Ok(201, "publish price");
    }

    public static async Task<JsonElement> Preview(this HttpClient client, string customerId, string direction, DateTimeOffset from, DateTimeOffset to, string[]? siteIds = null, string[]? groups = null, string? idemKey = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["customerId"] = customerId, ["direction"] = direction,
            ["from"] = from.ToUniversalTime().ToString("o"), ["to"] = to.ToUniversalTime().ToString("o")
        };
        if (siteIds != null) payload["siteIds"] = siteIds;
        if (groups != null) payload["groups"] = groups;
        var r = await client.PostJson("/v1/statements/preview", payload, idemKey);
        return r.Ok(201, "statement preview");
    }

    public static async Task<JsonElement> Confirm(this HttpClient client, string statementId, int revision, string? idemKey = null, string basis = "verified")
    {
        var r = await client.PostJson($"/v1/statements/{statementId}/confirm", new { revision, basis }, idemKey);
        return r.Ok(200, "statement confirm");
    }
}
