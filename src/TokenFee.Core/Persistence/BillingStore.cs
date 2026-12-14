using System.Text.Json;
using System.Text.Json.Serialization;
using TokenFee.Core.State;

namespace TokenFee.Core.Persistence;

public sealed record StoredResponse(int StatusCode, string Body, bool Replayed = false);

/// <summary>
/// Single-writer transactional store. Every top-level mutation runs against a deep clone under a
/// process-wide async lock, is persisted atomically (temp file + replace) and only then becomes visible.
/// Nested reads/writes started inside an enclosing write flow share the same working state through an
/// AsyncLocal transaction scope, so application services can be composed inside one idempotent action.
/// This is the seam to replace with PostgreSQL / EF Core: keep the method shapes and swap the implementation.
/// </summary>
public sealed class BillingStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string? _filePath;
    private readonly AsyncLocal<AppState?> _txState = new();
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private AppState _state;

    public string? FilePath => _filePath;

    public BillingStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFullPath(filePath);
        _state = Load();
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private AppState Load()
    {
        if (_filePath == null || !File.Exists(_filePath))
        {
            return new AppState();
        }
        var json = File.ReadAllText(_filePath);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new AppState();
        }
        return JsonSerializer.Deserialize<AppState>(json, JsonOptions) ?? new AppState();
    }

    private static AppState Clone(AppState state)
    {
        var json = JsonSerializer.Serialize(state, JsonOptions);
        return JsonSerializer.Deserialize<AppState>(json, JsonOptions) ?? new AppState();
    }

    private void Persist(AppState state)
    {
        if (_filePath == null)
        {
            return;
        }
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var tmp = _filePath + ".tmp";
        var json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(tmp, json);
        File.Move(tmp, _filePath, overwrite: true);
    }

    public async Task<T> ReadAsync<T>(Func<AppState, T> reader, CancellationToken ct = default)
    {
        var tx = _txState.Value;
        if (tx != null)
        {
            return reader(tx);
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return reader(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<T> WriteAsync<T>(Func<AppState, T> mutator, CancellationToken ct = default)
    {
        var tx = _txState.Value;
        if (tx != null)
        {
            return mutator(tx);
        }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var working = Clone(_state);
            var result = mutator(working);
            Persist(working);
            _state = working;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs an async write with optional Idempotency-Key semantics. A repeated key with the same request hash
    /// replays the stored response; a repeated key with a different hash throws IdempotencyConflictException.
    /// Non-2xx responses are returned without being stored and without persisting any mutation.
    /// </summary>
    public async Task<StoredResponse> ExecuteIdempotentAsync(
        string scope,
        string? idempotencyKey,
        string requestHash,
        Func<AppState, Task<StoredResponse>> action,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var hasKey = !string.IsNullOrWhiteSpace(idempotencyKey);
            var key = hasKey ? idempotencyKey!.Trim() : "";
            var mapKey = scope + "\n" + key;
            if (hasKey && _state.Idempotency.TryGetValue(mapKey, out var existing))
            {
                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                {
                    throw new IdempotencyConflictException("Idempotency-Key was already used with different request parameters.");
                }
                return new StoredResponse(existing.StatusCode, existing.ResponseBody, true);
            }

            var working = Clone(_state);
            var previous = _txState.Value;
            _txState.Value = working;
            StoredResponse result;
            try
            {
                result = await action(working).ConfigureAwait(false);
            }
            finally
            {
                _txState.Value = previous;
            }
            if (result.StatusCode >= 400)
            {
                return new StoredResponse(result.StatusCode, result.Body, false);
            }
            if (hasKey)
            {
                working.Idempotency[mapKey] = new IdempotencyRecordState
                {
                    Scope = scope,
                    Key = key,
                    RequestHash = requestHash,
                    StatusCode = result.StatusCode,
                    ResponseBody = result.Body
                };
            }
            Persist(working);
            _state = working;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }
}
