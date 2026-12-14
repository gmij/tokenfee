using TokenFee.Core.Persistence;
using TokenFee.Core.State;

namespace TokenFee.Core.Services;

public sealed record ConnectionCreateInput(string? SiteId, string? Name, string? AuthMode, string? Credential, string? PrincipalRef, string Actor);

public sealed class ConnectionService
{
    private readonly BillingStore _store;
    private readonly AdapterRegistry _registry;
    private readonly IClock _clock;

    public ConnectionService(BillingStore store, AdapterRegistry registry, IClock clock)
    {
        _store = store;
        _registry = registry;
        _clock = clock;
    }

    public static AuthMode ParseAuthMode(string? text)
    {
        ServiceHelpers.RequireText(text, "authMode");
        return text!.Trim().ToLowerInvariant() switch
        {
            "admin" => AuthMode.Admin,
            "personal" => AuthMode.Personal,
            _ => throw new DomainException(400, "validation_error", "authMode must be 'admin' or 'personal'.", new { field = "authMode" })
        };
    }

    public async Task<ConnectionState> CreateConnectionAsync(ConnectionCreateInput input, CancellationToken ct = default)
    {
        var siteId = ServiceHelpers.RequireText(input.SiteId, "siteId");
        var authMode = ParseAuthMode(input.AuthMode);
        var credential = ServiceHelpers.RequireText(input.Credential, "credential");
        var principalRef = string.IsNullOrWhiteSpace(input.PrincipalRef) ? null : input.PrincipalRef!.Trim();
        var now = _clock.UtcNow.ToUniversalTime();
        return await _store.WriteAsync(state =>
        {
            if (!state.Sites.TryGetValue(siteId, out var site))
            {
                throw new DomainException(404, "not_found", "Site was not found.");
            }
            var descriptor = _registry.GetDescriptor(site.PlatformType);
            SiteService.EnsurePlatformAvailable(descriptor);
            var connection = new ConnectionState
            {
                Id = Ids.New("conn"),
                SiteId = siteId,
                Name = input.Name?.Trim() ?? "",
                AuthMode = authMode,
                Credential = credential,
                PrincipalRef = principalRef,
                CreatedAt = now,
                CreatedBy = input.Actor
            };
            state.Connections[connection.Id] = connection;
            return connection;
        }, ct);
    }

    public static string CredentialLast4(string credential)
    {
        return credential.Length <= 4 ? new string('*', credential.Length) : credential[^4..];
    }
}

public sealed class ProbeService
{
    private readonly BillingStore _store;
    private readonly AdapterRegistry _registry;
    private readonly IClock _clock;

    public ProbeService(BillingStore store, AdapterRegistry registry, IClock clock)
    {
        _store = store;
        _registry = registry;
        _clock = clock;
    }

    private static ProbeSnapshotState UnavailableSnapshot(SiteState site, ConnectionState connection, DateTimeOffset now, SourceErrorInfo error)
    {
        return new ProbeSnapshotState
        {
            Id = Ids.New("probe"),
            SiteId = site.Id,
            ConnectionId = connection.Id,
            ProbedAt = now,
            AdapterAvailable = false,
            Available = false,
            Platform = site.PlatformType,
            AuthMode = connection.AuthMode,
            PrincipalRef = connection.PrincipalRef,
            Version = null,
            Meter = null,
            Capabilities = new List<CapabilityState>(),
            Errors = new List<SourceErrorInfo> { error }
        };
    }

    public async Task<ProbeSnapshotState> ProbeAsync(string connectionId, CancellationToken ct = default)
    {
        var (site, connection) = await _store.ReadAsync(state =>
        {
            if (!state.Connections.TryGetValue(connectionId, out var c))
            {
                throw new DomainException(404, "not_found", "Connection was not found.");
            }
            if (!state.Sites.TryGetValue(c.SiteId, out var s))
            {
                throw new DomainException(404, "not_found", "Site was not found.");
            }
            return (s, c);
        }, ct);

        var now = _clock.UtcNow.ToUniversalTime();
        var descriptor = _registry.GetDescriptor(site.PlatformType);
        ProbeSnapshotState snapshot;
        if (descriptor.Status != AdapterStatus.Available)
        {
            var error = new SourceErrorInfo(SourceErrorCode.PlatformUnavailable, $"Platform '{site.PlatformType}' adapter is not available ({descriptor.Reason}).");
            snapshot = UnavailableSnapshot(site, connection, now, error);
        }
        else
        {
            var adapter = _registry.Resolve(site.PlatformType)!;
            var request = new ProbeRequest(site.Id, connection.Id, site.BaseUrl, connection.Credential, connection.AuthMode, connection.PrincipalRef, now);
            ProbeResult result;
            try
            {
                result = await adapter.ProbeAsync(request, ct);
            }
            catch (SourceAdapterException ex)
            {
                result = new ProbeResult(site.PlatformType, connection.AuthMode, false, connection.PrincipalRef, null, null, Array.Empty<CapabilityState>(), new[] { new SourceErrorInfo(ex.Code, ex.Message, ex.Capability) }, now);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                result = new ProbeResult(site.PlatformType, connection.AuthMode, false, connection.PrincipalRef, null, null, Array.Empty<CapabilityState>(), new[] { new SourceErrorInfo(SourceErrorCode.Transient, "The source platform could not be reached.") }, now);
            }
            catch (Exception)
            {
                result = new ProbeResult(site.PlatformType, connection.AuthMode, false, connection.PrincipalRef, null, null, Array.Empty<CapabilityState>(), new[] { new SourceErrorInfo(SourceErrorCode.InvalidResponse, "The adapter probe failed unexpectedly.") }, now);
            }
            // The real subject observed from the platform is authoritative. A manually supplied principalRef
            // that conflicts with it is rejected and nothing is persisted; the account must use a new connection.
            if (!string.IsNullOrWhiteSpace(result.PrincipalRef) && !string.IsNullOrWhiteSpace(connection.PrincipalRef)
                && !string.Equals(result.PrincipalRef, connection.PrincipalRef, StringComparison.Ordinal))
            {
                throw new DomainException(409, "principal_mismatch", "The principal observed from the platform does not match the principal bound to this connection; create a new connection for the changed account.", new { connectionId = connection.Id });
            }
            snapshot = new ProbeSnapshotState
            {
                Id = Ids.New("probe"),
                SiteId = site.Id,
                ConnectionId = connection.Id,
                ProbedAt = result.ProbedAt.ToUniversalTime(),
                AdapterAvailable = true,
                Available = result.Available,
                Platform = result.Platform,
                AuthMode = result.AuthMode,
                PrincipalRef = result.PrincipalRef ?? connection.PrincipalRef,
                Version = result.Version,
                Meter = result.Meter,
                Capabilities = result.Capabilities.ToList(),
                Errors = result.Errors.ToList()
            };
        }

        return await _store.WriteAsync(state =>
        {
            snapshot.Sequence = state.ProbeSnapshots.Count + 1;
            state.ProbeSnapshots.Add(snapshot);
            if (state.Connections.TryGetValue(connectionId, out var current))
            {
                current.LastProbeAt = snapshot.ProbedAt;
                current.LastProbeAvailable = snapshot.AdapterAvailable && snapshot.Available;
                // When no principal was supplied manually, bind the real subject observed by the probe.
                if (string.IsNullOrWhiteSpace(current.PrincipalRef) && !string.IsNullOrWhiteSpace(snapshot.PrincipalRef))
                {
                    current.PrincipalRef = snapshot.PrincipalRef;
                }
            }
            return snapshot;
        }, ct);
    }
}
