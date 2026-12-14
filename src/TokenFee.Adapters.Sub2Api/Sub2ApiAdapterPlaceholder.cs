using TokenFee.Core;

namespace TokenFee.Adapters.Sub2Api;

/// <summary>
/// Phase-one disabled placeholder for the Sub2API platform. It carries no HTTP client, no credentials
/// and never performs network requests: every operation reports NotSupported so the composition root
/// can keep a registration slot for a future adapter.
/// </summary>
public sealed class Sub2ApiAdapterPlaceholder :
    ISourceAdapter, IUsageReader, IAccountReader, IGroupCatalogReader,
    IPricingReferenceReader, IChannelMapReader, IWalletReader
{
    public const string PlatformTypeKey = "sub2api";

    public string PlatformType => PlatformTypeKey;

    public AdapterStatus DefaultStatus => AdapterStatus.NotImplemented;

    private static SourceAdapterException Disabled(string? capability) =>
        new(SourceErrorCode.NotSupported, "Sub2API adapter is not implemented in this phase; support is planned for a later phase.", capability);

    public Task<ProbeResult> ProbeAsync(ProbeRequest request, CancellationToken ct = default) => throw Disabled(Capabilities.Identity);

    public Task<UsageWindowReadResult> ReadWindowAsync(AdapterCallContext context, SourceWindow window, CancellationToken ct = default) => throw Disabled(Capabilities.UsageDetail);

    public Task<IReadOnlyList<AccountSnapshot>> ReadAccountsAsync(AdapterCallContext context, AccountQuery query, CancellationToken ct = default) => throw Disabled(Capabilities.Accounts);

    public Task<IReadOnlyList<GroupInfo>> ReadGroupsAsync(AdapterCallContext context, CancellationToken ct = default) => throw Disabled(Capabilities.Groups);

    public Task<IReadOnlyList<PricingReference>> ReadPricingReferencesAsync(AdapterCallContext context, CancellationToken ct = default) => throw Disabled(Capabilities.PricingReference);

    public Task<IReadOnlyList<ChannelMapEntry>> ReadChannelMapAsync(AdapterCallContext context, CancellationToken ct = default) => throw Disabled(Capabilities.ChannelMap);

    public Task<WalletSnapshot> ReadWalletAsync(AdapterCallContext context, string accountRef, CancellationToken ct = default) => throw Disabled(Capabilities.Wallet);
}
