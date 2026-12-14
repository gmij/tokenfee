using TokenFee.Adapters.NewApi;
using Microsoft.AspNetCore.Routing;
using TokenFee.Adapters.Sub2Api;
using TokenFee.Adapters.Testing;
using TokenFee.Core;
using TokenFee.Core.Persistence;
using TokenFee.Core.Services;

namespace TokenFee.Api;

public static class TokenFeeServiceCollectionExtensions
{
    public static IServiceCollection AddTokenFee(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var enableFake = configuration.GetValue<bool>("Adapters:EnableFake");

        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        });
        // Let body-binding failures surface as BadHttpRequestException so the API middleware can return
        // the unified error envelope instead of the framework's empty 400/415 response.
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.AddSingleton<IClock, SystemClock>();
        // Configuration that tests may override through the host builder is resolved lazily from IConfiguration.
        services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var ttlMinutes = cfg.GetValue<double?>("TokenFee:PreviewTtlMinutes") ?? 30d;
            return new TokenFeeOptions { PreviewTtl = TimeSpan.FromMinutes(ttlMinutes) };
        });
        services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var env = sp.GetRequiredService<IHostEnvironment>();
            var dataFile = cfg["TokenFee:DataFile"];
            if (string.IsNullOrWhiteSpace(dataFile))
            {
                dataFile = Path.Combine(env.ContentRootPath, "data", "tokenfee-state.json");
            }
            return new BillingStore(dataFile);
        });

        // Adapter registrations are the only place platform names are wired. Tests may replace the
        // ISourceAdapter registrations to inject fixture-backed adapters or a disabled configuration.
        services.AddSingleton<ISourceAdapter>(_ =>
        {
            var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            return new NewApiAdapter(client);
        });
        if (enableFake)
        {
            services.AddSingleton<ISourceAdapter>(_ => new FakeSourceAdapter());
        }
        services.AddSingleton<ISourceAdapter>(_ => new Sub2ApiAdapterPlaceholder());
        services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var disabled = cfg.GetSection("Adapters:Disabled").Get<string[]>() ?? Array.Empty<string>();
            return new AdapterRegistry(sp.GetServices<ISourceAdapter>(), disabled);
        });

        services.AddSingleton<SiteService>();
        services.AddSingleton<ConnectionService>();
        services.AddSingleton<ProbeService>();
        services.AddSingleton<AssignmentService>();
        services.AddSingleton<PricingService>();
        services.AddSingleton<SyncService>();
        services.AddSingleton<UsageQueryService>();
        services.AddSingleton<StatementService>();
        return services;
    }
}
