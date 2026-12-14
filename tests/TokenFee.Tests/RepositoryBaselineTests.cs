using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TokenFee.Tests;

public class RepositoryBaselineTests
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

    private static (int ExitCode, string StdOut, string StdErr) RunGit(string arguments)
    {
        var psi = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = RepoRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git could not be started.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr);
    }

    [Fact]
    public void TC12_NewApi_IsAGitlinkSubmodule_PinnedToBaselineCommit65e80c796()
    {
        var root = RepoRoot();
        var gitmodules = File.ReadAllText(Path.Combine(root, ".gitmodules"));
        Assert.Contains("path = new-api", gitmodules);
        Assert.Contains("url = https://github.com/QuantumNous/new-api.git", gitmodules);
        Assert.True(Directory.Exists(Path.Combine(root, "new-api")), "new-api submodule directory should exist.");

        var lsFiles = RunGit("ls-files -s -- new-api");
        Assert.True(lsFiles.ExitCode == 0, "git ls-files failed: " + lsFiles.StdErr);
        var entry = lsFiles.StdOut.Trim();
        Assert.Matches(new Regex(@"^160000 65e80c796[0-9a-f]{31} \d+\tnew-api$"), entry);

        var status = RunGit("submodule status -- new-api");
        Assert.True(status.ExitCode == 0, "git submodule status failed: " + status.StdErr);
        Assert.Contains("65e80c796", status.StdOut);
        Assert.Contains("new-api", status.StdOut);
        Assert.DoesNotMatch(new Regex(@"^[+-]", RegexOptions.Multiline), status.StdOut.TrimStart());
    }

    [Fact]
    public void TC12_NoVendoredCopy_OfNewApiSourceExistsOutsideTheSubmodule()
    {
        var root = RepoRoot();
        var lsFiles = RunGit("ls-files");
        Assert.True(lsFiles.ExitCode == 0, "git ls-files failed: " + lsFiles.StdErr);
        var tracked = lsFiles.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        Assert.Contains("new-api", tracked); // gitlink only
        Assert.DoesNotContain(tracked, p => p.StartsWith("new-api/", StringComparison.Ordinal));
        var upstreamMarkers = new Regex(@"(^|/)(controller/log\.go|middleware/access_token_routes\.go|service/log_info_generate\.go|go\.mod|go\.sum)$");
        Assert.DoesNotContain(tracked.Where(p => p != "new-api"), p => upstreamMarkers.IsMatch(p));

        // Also scan the working tree (outside .git, new-api and build output) for copied upstream source files.
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(root, "*", options))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.StartsWith(".git/", StringComparison.Ordinal) || relative.StartsWith("new-api/", StringComparison.Ordinal))
            {
                continue;
            }
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }
            Assert.False(upstreamMarkers.IsMatch(relative), $"Found a vendored New API source file outside the submodule: {relative}");
        }
    }
}
