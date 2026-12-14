using TokenFee.Core;

namespace TokenFee.Adapters.Testing;

public sealed class FakeEvent
{
    public string? SourceRecordId { get; set; }
    public string AccountRef { get; set; } = "";
    public string? KeyRef { get; set; }
    public string? Group { get; set; }
    public string? Model { get; set; }
    public UsageEventKind Kind { get; set; } = UsageEventKind.Consume;
    public DateTimeOffset EventTime { get; set; }
    public decimal? Quantity { get; set; }
    public decimal? UnitsPerCurrency { get; set; }
    public decimal? StandardUsdAmount { get; set; }
    public decimal? Multiplier { get; set; }
    public bool NeedsReview { get; set; }
    public string? ReviewReason { get; set; }
}

/// <summary>
/// Platform-neutral test double implementing only the Core ports. Used by adapter-isolation and
/// fallback tests; it knows nothing about real source platform wire formats.
/// </summary>
public sealed class FakeSourceAdapter :
    ISourceAdapter, IUsageReader, IAccountReader, IGroupCatalogReader,
    IPricingReferenceReader, IChannelMapReader, IWalletReader
{
    public string PlatformType { get; set; } = "fake";
    public AdapterStatus DefaultStatus => AdapterStatus.Available;
    public string Version { get; set; } = "fake-1.0";
    public bool Reachable { get; set; } = true;
    public decimal? UnitsPerCurrency { get; set; } = 100m;
    public string? DisplayMode { get; set; } = "USD";
    public string? DisplayCurrency { get; set; } = "USD";
    public decimal? SourceFxRate { get; set; } = 7.3m;
    public bool ExportEnabled { get; set; } = true;
    public HashSet<string> MissingCapabilities { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FakeEvent> Events { get; } = new();
    public List<AccountSnapshot> Accounts { get; } = new();
    public List<string> Groups { get; } = new();
    public SourceErrorCode? WindowFailureCode { get; set; }
    public string? WindowFailureMessage { get; set; }
    public List<string> CallLog { get; } = new();

    public Task<ProbeResult> ProbeAsync(ProbeRequest request, CancellationToken ct = default)
    {
        CallLog.Add($"probe:{request.ConnectionId}:{request.AuthMode}");
        var now = request.Now;
        if (!Reachable)
        {
            var failure = new ProbeResult(PlatformType, request.AuthMode, false, request.PrincipalRef, null, null,
                Array.Empty<CapabilityState>(), new[] { new SourceErrorInfo(SourceErrorCode.Transient, "Fake source is unreachable.") }, now);
            return Task.FromResult(failure);
        }
        var caps = new List<CapabilityState>();
        var errors = new List<SourceErrorInfo>();
        void Set(string name, CapabilityStatus status, string? detail = null)
        {
            if (MissingCapabilities.Contains(name))
            {
                caps.Add(new CapabilityState(name, CapabilityStatus.MissingPermission, "simulated_missing_permission"));
                errors.Add(new SourceErrorInfo(SourceErrorCode.PermissionDenied, $"Missing permission for capability {name}.", name));
                return;
            }
            caps.Add(new CapabilityState(name, status, detail));
        }
        Set(Capabilities.Identity, CapabilityStatus.Available);
        bool admin = request.AuthMode == AuthMode.Admin;
        Set(Capabilities.Accounts, admin ? CapabilityStatus.Available : CapabilityStatus.NotSupported, admin ? null : "personal_scope");
        Set(Capabilities.UsageDetail, CapabilityStatus.Available);
        if (ExportEnabled)
        {
            Set(Capabilities.UsageExport, CapabilityStatus.Available);
        }
        else
        {
            caps.Add(new CapabilityState(Capabilities.UsageExport, CapabilityStatus.NotSupported, "export_disabled"));
        }
        Set(Capabilities.UsageStats, CapabilityStatus.Available);
        Set(Capabilities.Groups, admin ? CapabilityStatus.Available : CapabilityStatus.NotSupported, admin ? null : "personal_scope");
        Set(Capabilities.PricingReference, CapabilityStatus.NotSupported);
        Set(Capabilities.ChannelMap, CapabilityStatus.NotSupported);
        Set(Capabilities.Wallet, CapabilityStatus.NotSupported);
        Set(Capabilities.Keys, admin ? CapabilityStatus.Available : CapabilityStatus.NotSupported);
        var meter = new MeterSnapshot(UnitsPerCurrency, DisplayMode, DisplayCurrency, SourceFxRate, "USD", "CNY", now);
        var result = new ProbeResult(PlatformType, request.AuthMode, true, request.PrincipalRef, Version, meter, caps, errors, now);
        return Task.FromResult(result);
    }

    public Task<UsageWindowReadResult> ReadWindowAsync(AdapterCallContext context, SourceWindow window, CancellationToken ct = default)
    {
        CallLog.Add($"window:{context.ConnectionId}:{window.From:o}:{window.To:o}");
        if (!Reachable)
        {
            return Task.FromResult(UsageWindowReadResult.Failed(SourceErrorCode.Transient, "Fake source is unreachable.", Capabilities.UsageDetail));
        }
        if (WindowFailureCode != null)
        {
            return Task.FromResult(UsageWindowReadResult.Failed(WindowFailureCode.Value, WindowFailureMessage ?? "Simulated source failure.", Capabilities.UsageExport));
        }
        var items = Events
            .Where(e => e.EventTime >= window.From && e.EventTime < window.To)
            .Where(e => context.AuthMode != AuthMode.Personal || context.PrincipalRef == null || e.AccountRef == context.PrincipalRef)
            .Select(e => new NormalizedUsageEvent(
                e.SourceRecordId,
                e.AccountRef,
                e.KeyRef,
                e.Group,
                e.Model,
                e.Kind,
                e.EventTime,
                e.Quantity == null ? null : new MeasuredCharge(e.Quantity.Value, e.UnitsPerCurrency ?? context.Meter?.UnitsPerCurrency ?? UnitsPerCurrency, "USD"),
                e.StandardUsdAmount,
                e.Multiplier,
                "metered_usage",
                e.NeedsReview,
                e.ReviewReason,
                null,
                null))
            .ToList();
        if (!ExportEnabled)
        {
            return Task.FromResult(UsageWindowReadResult.Unprovable(items, new[] { "export_disabled", "pagination_fallback" }));
        }
        return Task.FromResult(UsageWindowReadResult.Complete(items));
    }

    public Task<IReadOnlyList<AccountSnapshot>> ReadAccountsAsync(AdapterCallContext context, AccountQuery query, CancellationToken ct = default)
    {
        if (context.AuthMode != AuthMode.Admin)
        {
            throw new SourceAdapterException(SourceErrorCode.NotSupported, "Personal connections cannot enumerate accounts.", Capabilities.Accounts);
        }
        return Task.FromResult<IReadOnlyList<AccountSnapshot>>(Accounts);
    }

    public Task<IReadOnlyList<GroupInfo>> ReadGroupsAsync(AdapterCallContext context, CancellationToken ct = default)
    {
        if (context.AuthMode != AuthMode.Admin)
        {
            throw new SourceAdapterException(SourceErrorCode.NotSupported, "Personal connections cannot read the group catalog.", Capabilities.Groups);
        }
        return Task.FromResult<IReadOnlyList<GroupInfo>>(Groups.Select(g => new GroupInfo(g, null)).ToList());
    }

    public Task<IReadOnlyList<PricingReference>> ReadPricingReferencesAsync(AdapterCallContext context, CancellationToken ct = default) =>
        throw new SourceAdapterException(SourceErrorCode.NotSupported, "Pricing references are not provided by the fake adapter.", Capabilities.PricingReference);

    public Task<IReadOnlyList<ChannelMapEntry>> ReadChannelMapAsync(AdapterCallContext context, CancellationToken ct = default) =>
        throw new SourceAdapterException(SourceErrorCode.NotSupported, "Channel mapping is not provided by the fake adapter.", Capabilities.ChannelMap);

    public Task<WalletSnapshot> ReadWalletAsync(AdapterCallContext context, string accountRef, CancellationToken ct = default) =>
        throw new SourceAdapterException(SourceErrorCode.NotSupported, "Wallets are not provided by the fake adapter.", Capabilities.Wallet);
}
