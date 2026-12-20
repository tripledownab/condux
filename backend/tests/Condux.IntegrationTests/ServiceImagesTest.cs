using System.Text.RegularExpressions;
using Condux.IntegrationTests.Fixtures;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// Every service the backend Dockerfile ships runs on a chiseled image, which carries no shell, package
/// manager or OS tools, so a CVE in one of those (login and passwd, say) cannot reach the service while
/// its base image trails the fix. The symbolizer is the one exception, since it installs LLVM with apt.
/// It takes the release's security updates at build instead. A version bump that dropped the suffix
/// would build and pass every other test, which is why this reads the file. A plain file check, so it
/// runs in the unit pass.
/// </summary>
public sealed class ServiceImagesTest
{
    private static readonly Regex Stage = new(@"^FROM\s+(?<image>\S+)\s+AS\s+(?<name>\S+)\s*$", RegexOptions.IgnoreCase);

    // Stages that are not shipped as a service: the SDK build and the one that needs apt.
    private static readonly HashSet<string> NotChiseled = ["build", "symbolizer"];

    [Fact]
    public void Every_service_stage_runs_on_a_chiseled_image()
    {
        var stages = File.ReadLines(Path.Combine(RepoFiles.FindRoot(), "backend", "Dockerfile"))
            .Select(line => Stage.Match(line.Trim()))
            .Where(match => match.Success)
            .Select(match => (Name: match.Groups["name"].Value, Image: match.Groups["image"].Value))
            .ToList();
        var services = stages.Where(stage => !NotChiseled.Contains(stage.Name)).ToList();

        // A scan that read nothing passes too, so prove it found the services and the exceptions.
        Assert.True(services.Count >= 5, $"read only {services.Count} service stages");
        Assert.Contains(stages, stage => stage.Name == "symbolizer");
        var full = services.Where(stage => !stage.Image.Contains("-chiseled", StringComparison.Ordinal))
            .Select(stage => $"{stage.Name} ({stage.Image})")
            .ToList();
        Assert.True(full.Count == 0, $"use the chiseled image: {string.Join(", ", full)}");
    }
}
