using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TokenFee.Tests;

public sealed class FixtureLog
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public long CreatedAt { get; set; }
    public int Type { get; set; } = 2;
    public decimal? Quota { get; set; }
    public string? ModelName { get; set; }
    public string? Group { get; set; }
    public decimal? TokenId { get; set; }
    public string? Other { get; set; }
    public string? Content { get; set; }
    public string? Username { get; set; } = "alice";
    public int Channel { get; set; } = 7;
    public string Ip { get; set; } = "10.9.8.7";

    public string ToJson(int? overrideId = null)
    {
        var dict = new Dictionary<string, object?>
        {
            ["id"] = overrideId ?? Id,
            ["user_id"] = UserId,
            ["created_at"] = CreatedAt,
            ["type"] = Type,
            ["model_name"] = ModelName,
            ["group"] = Group,
            ["token_id"] = TokenId,
            ["other"] = Other ?? "",
            ["content"] = Content ?? "sample content",
            ["username"] = Username,
            ["channel"] = Channel,
            ["channel_name"] = "secret-channel-name",
            ["ip"] = Ip,
            ["token_name"] = "secret-token-name"
        };
        if (Quota.HasValue)
        {
            dict["quota"] = Quota.Value;
        }
        return JsonSerializer.Serialize(dict);
    }

    public FixtureLog CloneWithId(int id)
    {
        return new FixtureLog
        {
            Id = id, UserId = UserId, CreatedAt = CreatedAt, Type = Type, Quota = Quota,
            ModelName = ModelName, Group = Group, TokenId = TokenId, Other = Other,
            Content = Content, Username = Username, Channel = Channel, Ip = Ip
        };
    }
}

public sealed record FixtureRequest(string Method, string PathAndQuery, string? Authorization);

/// <summary>
/// Controlled HTTP fixture for the New API adapter. It emulates the read-only dashboard endpoints
/// and records every outbound request so tests can assert scope, allowlist and absence of writes.
/// </summary>
public sealed class NewApiFixture
{
    public string Version { get; set; } = "v0.9.0-test";
    public decimal QuotaPerUnit { get; set; } = 500000m;
    public decimal UsdExchangeRate { get; set; } = 7.3m;
    public bool UserExportEnabled { get; set; } = true;
    public HashSet<string> AdminScopes { get; } = new(StringComparer.Ordinal) { "user:read", "log:read" };
    public HashSet<string> PersonalScopes { get; } = new(StringComparer.Ordinal) { "profile:read", "usage:read" };
    public bool AuthExpired { get; set; }
    public int PersonalUserId { get; set; } = 42;
    public List<FixtureLog> Logs { get; } = new();
    public bool ExportEndpointMissing { get; set; }
    public int? ExportStatusCodeOverride { get; set; }
    public string? ExportBodyOverride { get; set; }
    public string? GroupBusinessFailureMessage { get; set; }
    public string? StatusDataOverrideJson { get; set; }
    public int FixturePageSize { get; set; } = 2;
    public List<FixtureRequest> Requests { get; } = new();

    public HttpMessageHandler CreateHandler() => new FixtureHandler(this);

    private static HttpResponseMessage Json(object payload, int status = 200)
    {
        return new HttpResponseMessage((System.Net.HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage Text(string body, string mediaType, int status = 200)
    {
        return new HttpResponseMessage((System.Net.HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, mediaType)
        };
    }

    private static string? QueryValue(string query, string name)
    {
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            var key = idx >= 0 ? part[..idx] : part;
            if (string.Equals(key, name, StringComparison.Ordinal))
            {
                return idx >= 0 ? Uri.UnescapeDataString(part[(idx + 1)..]) : "";
            }
        }
        return null;
    }

    private List<FixtureLog> Filter(long start, long end, bool personal)
    {
        return Logs
            .Where(l => l.CreatedAt >= start && l.CreatedAt <= end)
            .Where(l => !personal || l.UserId == PersonalUserId)
            .OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id)
            .ToList();
    }

    internal HttpResponseMessage Handle(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        var query = uri.Query.TrimStart('?');
        var auth = request.Headers.TryGetValues("Authorization", out var values) ? values.FirstOrDefault() : null;
        Requests.Add(new FixtureRequest(request.Method.Method, uri.PathAndQuery, auth));

        if (request.Method != HttpMethod.Get)
        {
            return Json(new Dictionary<string, object?> { ["success"] = false, ["message"] = "method not allowed" }, 405);
        }
        if (AuthExpired)
        {
            return Json(new Dictionary<string, object?> { ["success"] = false, ["message"] = "unauthorized" }, 401);
        }
        bool HasScope(HashSet<string> scopes, string scope) => scopes.Contains(scope);
        HttpResponseMessage Forbidden() => Json(new Dictionary<string, object?> { ["success"] = false, ["message"] = "forbidden: missing permission" }, 403);
        object Page(IEnumerable<FixtureLog> logs, List<FixtureLog> filtered, int page)
        {
            var items = filtered.Skip((page - 1) * FixturePageSize).Take(FixturePageSize).ToList();
            if (path is "/api/log/self" or "/api/log/self/stat" or "/api/log/self/export")
            {
                int startIdx = (page - 1) * FixturePageSize;
                items = items.Select((l, i) => l.CloneWithId(startIdx + i + 1)).ToList();
            }
            return new Dictionary<string, object?>
            {
                ["page"] = page,
                ["page_size"] = FixturePageSize,
                ["total"] = filtered.Count,
                ["items"] = items.Select(l => JsonSerializer.Deserialize<JsonElement>(l.ToJson())).ToList()
            };
        }

        switch (path)
        {
            case "/api/status":
                if (StatusDataOverrideJson != null)
                {
                    return Text("{\"success\":true,\"message\":\"\",\"data\":" + StatusDataOverrideJson + "}", "application/json");
                }
                return Json(new Dictionary<string, object?>
                {
                    ["success"] = true,
                    ["message"] = "",
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["version"] = Version,
                        ["quota_per_unit"] = QuotaPerUnit,
                        ["usd_exchange_rate"] = UsdExchangeRate,
                        ["display_in_currency"] = true,
                        ["quota_display_type"] = "currency",
                        ["display_currency"] = "USD",
                        ["log_export_enabled"] = UserExportEnabled
                    }
                });
            case "/api/user/":
            {
                if (!HasScope(AdminScopes, "user:read")) return Forbidden();
                var page = int.TryParse(QueryValue(query, "p"), out var pv) && pv > 0 ? pv : 1;
                var items = new List<Dictionary<string, object?>>
                {
                    new()
                    {
                        ["id"] = 42, ["username"] = "alice", ["group"] = "default",
                        ["quota"] = 1200000, ["used_quota"] = 300000, ["request_count"] = 12
                    },
                    new()
                    {
                        ["id"] = 43, ["username"] = "bob", ["group"] = "vip",
                        ["quota"] = 800000, ["used_quota"] = 100000, ["request_count"] = 3
                    }
                };
                var slice = page == 1 ? items : new List<Dictionary<string, object?>>();
                return Json(new Dictionary<string, object?>
                {
                    ["success"] = true, ["message"] = "",
                    ["data"] = new Dictionary<string, object?> { ["page"] = page, ["page_size"] = 100, ["total"] = items.Count, ["items"] = slice }
                });
            }
            case "/api/user/self":
            {
                if (!HasScope(PersonalScopes, "profile:read")) return Forbidden();
                return Json(new Dictionary<string, object?>
                {
                    ["success"] = true, ["message"] = "",
                    ["data"] = new Dictionary<string, object?>
                    {
                        ["id"] = PersonalUserId, ["username"] = "alice", ["group"] = "default",
                        ["quota"] = 1200000, ["used_quota"] = 300000, ["request_count"] = 12
                    }
                });
            }
            case "/api/log/":
            case "/api/log/self":
            {
                bool personal = path == "/api/log/self";
                if (!HasScope(personal ? PersonalScopes : AdminScopes, personal ? "usage:read" : "log:read")) return Forbidden();
                long start = long.TryParse(QueryValue(query, "start_timestamp"), out var s) ? s : 0;
                long end = long.TryParse(QueryValue(query, "end_timestamp"), out var e) ? e : long.MaxValue;
                int page = int.TryParse(QueryValue(query, "p"), out var p) ? p : 1;
                var filtered = Filter(start, end, personal);
                return Json(new Dictionary<string, object?>
                {
                    ["success"] = true, ["message"] = "",
                    ["data"] = Page(filtered, filtered, page)
                });
            }
            case "/api/log/stat":
            case "/api/log/self/stat":
            {
                bool personal = path == "/api/log/self/stat";
                if (!HasScope(personal ? PersonalScopes : AdminScopes, personal ? "usage:read" : "log:read")) return Forbidden();
                long start = long.TryParse(QueryValue(query, "start_timestamp"), out var s) ? s : 0;
                long end = long.TryParse(QueryValue(query, "end_timestamp"), out var e) ? e : long.MaxValue;
                var sum = Filter(start, end, personal).Where(l => l.Type == 2).Sum(l => l.Quota ?? 0m);
                return Json(new Dictionary<string, object?>
                {
                    ["success"] = true, ["message"] = "",
                    ["data"] = new Dictionary<string, object?> { ["quota"] = sum, ["rpm"] = 0, ["tpm"] = 0 }
                });
            }
            case "/api/log/export":
            case "/api/log/self/export":
            {
                bool personal = path == "/api/log/self/export";
                if (!HasScope(personal ? PersonalScopes : AdminScopes, personal ? "usage:read" : "log:read")) return Forbidden();
                if (ExportEndpointMissing)
                {
                    return Json(new Dictionary<string, object?> { ["success"] = false, ["message"] = "not found" }, 404);
                }
                if (ExportStatusCodeOverride != null)
                {
                    return Json(new Dictionary<string, object?> { ["success"] = false, ["message"] = "simulated status" }, ExportStatusCodeOverride.Value);
                }
                if (ExportBodyOverride != null)
                {
                    return Text(ExportBodyOverride, "application/x-ndjson");
                }
                long start = long.TryParse(QueryValue(query, "start_timestamp"), out var s) ? s : 0;
                long end = long.TryParse(QueryValue(query, "end_timestamp"), out var e) ? e : long.MaxValue;
                var logs = Filter(start, end, personal);
                if (personal)
                {
                    logs = logs.Select((l, i) => l.CloneWithId(i + 1)).ToList();
                }
                var sb = new StringBuilder();
                foreach (var log in logs)
                {
                    sb.Append(log.ToJson()).Append('\n');
                }
                sb.Append(JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["success"] = true, ["message"] = "", ["data"] = new Dictionary<string, object?> { ["count"] = logs.Count }
                }));
                return Text(sb.ToString(), "application/x-ndjson");
            }
            case "/api/group/":
            {
                if (!HasScope(AdminScopes, "group:read")) return Forbidden();
                if (GroupBusinessFailureMessage != null)
                {
                    return Json(new Dictionary<string, object?> { ["success"] = false, ["message"] = GroupBusinessFailureMessage });
                }
                return Json(new Dictionary<string, object?> { ["success"] = true, ["message"] = "", ["data"] = new[] { "default", "vip" } });
            }
            default:
                return Json(new Dictionary<string, object?> { ["success"] = false, ["message"] = "not found" }, 404);
        }
    }

    private sealed class FixtureHandler : HttpMessageHandler
    {
        private readonly NewApiFixture _owner;
        public FixtureHandler(NewApiFixture owner) { _owner = owner; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_owner.Handle(request));
        }
    }
}
