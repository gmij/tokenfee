using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TokenFee.Core;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public static class DecimalText
{
    public const string GeneralFormat = "0.############################";

    public static string Format(decimal value) => value.ToString(GeneralFormat, CultureInfo.InvariantCulture);

    public static bool TryParse(string? text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        return decimal.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParsePositive(string? text, out decimal value)
    {
        return TryParse(text, out value) && value > 0m;
    }

    public static decimal RoundMoney(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    public static string FormatMoney(decimal value) => Format(RoundMoney(value));
}

public sealed class DomainException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }
    public object? Details { get; }

    public DomainException(int statusCode, string code, string message, object? details = null) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
        Details = details;
    }
}

public sealed class IdempotencyConflictException : Exception
{
    public IdempotencyConflictException(string message) : base(message) { }
}

public static class Hashing
{
    public static string Sha256Hex(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

public enum AuthMode
{
    Admin,
    Personal
}

public enum AdapterStatus
{
    Available,
    Disabled,
    NotImplemented,
    Unknown
}

public enum SourceErrorCode
{
    AuthExpired,
    PermissionDenied,
    NotSupported,
    RateLimited,
    ExportBusy,
    WindowRejected,
    Transient,
    IncompleteExport,
    InvalidResponse,
    PlatformUnavailable
}

public class SourceAdapterException : Exception
{
    public SourceErrorCode Code { get; }
    public string? Capability { get; }

    public SourceAdapterException(SourceErrorCode code, string message, string? capability = null) : base(message)
    {
        Code = code;
        Capability = capability;
    }
}

public enum CapabilityStatus
{
    Available,
    MissingPermission,
    NotSupported,
    Disabled,
    Error
}

public static class Capabilities
{
    public const string Identity = "identity";
    public const string Accounts = "accounts";
    public const string UsageDetail = "usage.detail";
    public const string UsageExport = "usage.export";
    public const string UsageStats = "usage.stats";
    public const string Groups = "groups";
    public const string PricingReference = "pricing.reference";
    public const string ChannelMap = "channel_map";
    public const string Wallet = "wallet";
    public const string Keys = "keys";

    public static readonly string[] All =
    {
        Identity, Accounts, UsageDetail, UsageExport, UsageStats, Groups,
        PricingReference, ChannelMap, Wallet, Keys
    };
}

public sealed record SourceErrorInfo(SourceErrorCode Code, string Message, string? Capability = null);

public sealed record CapabilityState(string Name, CapabilityStatus Status, string? Detail = null);

public sealed record MeterSnapshot(
    decimal? UnitsPerCurrency,
    string? DisplayMode,
    string? DisplayCurrency,
    decimal? SourceFxRate,
    string? SourceCurrency,
    string? QuoteCurrency,
    DateTimeOffset CapturedAt);

public sealed record ProbeResult(
    string Platform,
    AuthMode AuthMode,
    bool Available,
    string? PrincipalRef,
    string? Version,
    MeterSnapshot? Meter,
    IReadOnlyList<CapabilityState> Capabilities,
    IReadOnlyList<SourceErrorInfo> Errors,
    DateTimeOffset ProbedAt);

public sealed record AccountSnapshot(
    string AccountRef,
    string? DisplayName,
    string? Group,
    decimal? RemainingAmount,
    decimal? UsedAmount,
    long? RequestCount);

public sealed record WalletSnapshot(
    string AccountRef,
    decimal? RemainingAmount,
    decimal? UsedAmount,
    string? Currency,
    string? Note);

public sealed record GroupInfo(string Name, decimal? Ratio);

public sealed record PricingReference(string Model, string? Group, decimal? InputPrice, decimal? OutputPrice, string? Currency);

public sealed record ChannelMapEntry(string Ref, string? Label);

public sealed record ProbeRequest(
    string SiteId,
    string ConnectionId,
    string BaseUrl,
    string Credential,
    AuthMode AuthMode,
    string? PrincipalRef,
    DateTimeOffset Now);

public sealed record AdapterCallContext(
    string SiteId,
    string ConnectionId,
    string BaseUrl,
    string Credential,
    AuthMode AuthMode,
    string? PrincipalRef,
    DateTimeOffset Now,
    MeterSnapshot? Meter,
    IReadOnlyList<CapabilityState>? Capabilities = null);

public sealed record SourceWindow(DateTimeOffset From, DateTimeOffset To);

public sealed record AccountQuery(string? Keyword, int Limit);

public enum UsageEventKind
{
    Consume,
    Refund,
    Other
}

public sealed record MeasuredCharge(decimal Quantity, decimal? UnitsPerCurrency, string Currency);

public sealed record NormalizedUsageEvent(
    string? SourceRecordId,
    string AccountRef,
    string? KeyRef,
    string? Group,
    string? Model,
    UsageEventKind Kind,
    DateTimeOffset EventTime,
    MeasuredCharge? Charge,
    decimal? StandardUsdAmount,
    decimal? Multiplier,
    string? BillingSource,
    bool NeedsReview = false,
    string? ReviewReason = null,
    string? RawEvidence = null,
    string? Fingerprint = null);

public enum CoverageProof
{
    Complete,
    Unprovable
}

public sealed record UsageWindowReadResult(
    bool Success,
    IReadOnlyList<NormalizedUsageEvent> Events,
    CoverageProof Coverage,
    SourceErrorInfo? Error,
    IReadOnlyList<string>? CoverageNotes = null)
{
    public static UsageWindowReadResult Complete(IReadOnlyList<NormalizedUsageEvent> events) =>
        new(true, events, CoverageProof.Complete, null);

    public static UsageWindowReadResult Unprovable(IReadOnlyList<NormalizedUsageEvent> events, IReadOnlyList<string> notes) =>
        new(true, events, CoverageProof.Unprovable, null, notes);

    public static UsageWindowReadResult Failed(SourceErrorCode code, string message, string? capability = null) =>
        new(false, Array.Empty<NormalizedUsageEvent>(), CoverageProof.Unprovable, new SourceErrorInfo(code, message, capability));
}

public interface ISourceAdapter
{
    string PlatformType { get; }
    AdapterStatus DefaultStatus { get; }
    Task<ProbeResult> ProbeAsync(ProbeRequest request, CancellationToken ct = default);
}

public interface IUsageReader
{
    Task<UsageWindowReadResult> ReadWindowAsync(AdapterCallContext context, SourceWindow window, CancellationToken ct = default);
}

public interface IAccountReader
{
    Task<IReadOnlyList<AccountSnapshot>> ReadAccountsAsync(AdapterCallContext context, AccountQuery query, CancellationToken ct = default);
}

public interface IGroupCatalogReader
{
    Task<IReadOnlyList<GroupInfo>> ReadGroupsAsync(AdapterCallContext context, CancellationToken ct = default);
}

public interface IPricingReferenceReader
{
    Task<IReadOnlyList<PricingReference>> ReadPricingReferencesAsync(AdapterCallContext context, CancellationToken ct = default);
}

public interface IChannelMapReader
{
    Task<IReadOnlyList<ChannelMapEntry>> ReadChannelMapAsync(AdapterCallContext context, CancellationToken ct = default);
}

public interface IWalletReader
{
    Task<WalletSnapshot> ReadWalletAsync(AdapterCallContext context, string accountRef, CancellationToken ct = default);
}

public sealed record AdapterDescriptor(string PlatformType, AdapterStatus Status, string? Reason);

public sealed class AdapterRegistry
{
    private readonly List<ISourceAdapter> _adapters = new();
    private readonly HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);

    public AdapterRegistry(IEnumerable<ISourceAdapter> adapters, IEnumerable<string>? disabledPlatforms = null)
    {
        foreach (var adapter in adapters)
        {
            if (_adapters.Any(a => string.Equals(a.PlatformType, adapter.PlatformType, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Duplicate adapter registration for platform '{adapter.PlatformType}'.");
            }
            _adapters.Add(adapter);
        }
        if (disabledPlatforms != null)
        {
            foreach (var p in disabledPlatforms)
            {
                if (!string.IsNullOrWhiteSpace(p))
                {
                    _disabled.Add(p.Trim());
                }
            }
        }
    }

    public AdapterDescriptor GetDescriptor(string platformType)
    {
        var adapter = _adapters.FirstOrDefault(a => string.Equals(a.PlatformType, platformType, StringComparison.OrdinalIgnoreCase));
        if (adapter == null)
        {
            return new AdapterDescriptor(platformType, AdapterStatus.Unknown, "adapter_not_registered");
        }
        return Describe(adapter);
    }

    public ISourceAdapter? Resolve(string platformType)
    {
        var adapter = _adapters.FirstOrDefault(a => string.Equals(a.PlatformType, platformType, StringComparison.OrdinalIgnoreCase));
        if (adapter == null || Describe(adapter).Status != AdapterStatus.Available)
        {
            return null;
        }
        return adapter;
    }

    public IReadOnlyList<AdapterDescriptor> List() => _adapters.Select(Describe).ToList();

    private AdapterDescriptor Describe(ISourceAdapter adapter)
    {
        if (_disabled.Contains(adapter.PlatformType))
        {
            return new AdapterDescriptor(adapter.PlatformType, AdapterStatus.Disabled, "adapter_disabled");
        }
        if (adapter.DefaultStatus == AdapterStatus.NotImplemented)
        {
            return new AdapterDescriptor(adapter.PlatformType, AdapterStatus.NotImplemented, "not_implemented");
        }
        if (adapter.DefaultStatus != AdapterStatus.Available)
        {
            return new AdapterDescriptor(adapter.PlatformType, adapter.DefaultStatus, "adapter_unavailable");
        }
        return new AdapterDescriptor(adapter.PlatformType, AdapterStatus.Available, null);
    }
}
