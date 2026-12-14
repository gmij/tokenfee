using System.Reflection;
using TokenFee.Core;

namespace TokenFee.Tests;

public class ArchitectureTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "tokenfee.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Repository root with tokenfee.sln was not found.");
    }

    [Fact]
    public void Core_DoesNotReference_Adapters_Or_Api_Or_Framework_Persistence()
    {
        var refs = typeof(DecimalText).Assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToList();
        Assert.DoesNotContain(refs, n => n.StartsWith("TokenFee.Adapters", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, n => n.StartsWith("TokenFee.Api", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, n => n.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, n => n.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
    }

    [Fact]
    public void Adapters_And_Api_Reference_Core()
    {
        var coreName = typeof(DecimalText).Assembly.GetName().Name;
        var newApiRefs = typeof(TokenFee.Adapters.NewApi.NewApiAdapter).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        var sub2Refs = typeof(TokenFee.Adapters.Sub2Api.Sub2ApiAdapterPlaceholder).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.Contains(coreName, newApiRefs);
        Assert.Contains(coreName, sub2Refs);
        Assert.DoesNotContain(newApiRefs, n => n != null && n.StartsWith("TokenFee.Adapters.Sub2Api", StringComparison.Ordinal));
        Assert.DoesNotContain(sub2Refs, n => n != null && n.StartsWith("TokenFee.Adapters.NewApi", StringComparison.Ordinal));
    }

    [Fact]
    public void Core_Source_Contains_No_Platform_Specific_Tokens_Paths_Or_Type_Codes()
    {
        var coreDir = Path.Combine(RepoRoot(), "src", "TokenFee.Core");
        var files = Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();
        Assert.NotEmpty(files);
        string[] forbidden =
        {
            "newapi", "new api", "sub2api", "/api/", "sk-", "nap_", "quota", "quota_per_unit",
            "user_group_ratio", "group_ratio", "usd_exchange_rate", "log_export_enabled", "token_name",
            "new-api-user", "channel_id", "channel_name", "logtype", "logtypeconsume"
        };
        foreach (var file in files)
        {
            var text = File.ReadAllText(file).ToLowerInvariant();
            foreach (var token in forbidden)
            {
                Assert.False(text.Contains(token, StringComparison.Ordinal), $"Core source {Path.GetFileName(file)} contains platform-specific token '{token}'.");
            }
        }
    }

    [Fact]
    public void Core_Public_Contract_Has_No_Platform_Specific_Field_Or_Type_Names()
    {
        string[] forbidden =
        {
            "group_ratio", "user_group_ratio", "quota", "channel_id", "channel_name", "usd_exchange",
            "token_name", "newapi", "sub2api", "sk-", "log_export"
        };
        var assembly = typeof(DecimalText).Assembly;
        foreach (var type in assembly.GetExportedTypes())
        {
            Assert.False(ContainsForbidden(type.Name, forbidden), $"Exported core type '{type.Name}' has a platform-specific name.");
            var members = type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            foreach (var member in members)
            {
                Assert.False(ContainsForbidden(member.Name, forbidden), $"Core contract member '{type.Name}.{member.Name}' has a platform-specific name.");
            }
        }
    }

    private static bool ContainsForbidden(string name, IEnumerable<string> forbidden)
    {
        var lower = name.ToLowerInvariant();
        return forbidden.Any(f => lower.Contains(f, StringComparison.Ordinal));
    }

    [Fact]
    public void Core_Event_Contract_Uses_Platform_Neutral_Fields()
    {
        var names = typeof(NormalizedUsageEvent).GetProperties().Select(p => p.Name).ToList();
        Assert.Contains("AccountRef", names);
        Assert.Contains("KeyRef", names);
        Assert.Contains("Kind", names);
        Assert.Contains("Charge", names);
        Assert.Contains("Multiplier", names);
        Assert.Contains("RawEvidence", names);
        Assert.DoesNotContain("Other", names);
        Assert.DoesNotContain("Channel", names);
        Assert.DoesNotContain("Ip", names);
        Assert.DoesNotContain("Type", names);
        Assert.DoesNotContain("Quota", names);
    }
}
