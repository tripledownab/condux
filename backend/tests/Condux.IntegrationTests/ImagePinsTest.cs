using System.Text.RegularExpressions;
using Condux.IntegrationTests.Fixtures;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// Every third party image the deployment runs names a release and the digest of one exact build of it,
/// never a floating tag. A host resolves a tag once, at its first pull: the deploy pulls only an image it
/// lacks, so <c>postgres:17-alpine</c> kept production on a minor release that later ones had patched.
/// Nothing noticed. A release tag alone has the same gap one level down: upstream rebuilds a release
/// under the same tag to ship a base image fix (CVE-2026-124747 in BusyBox was the case). The host,
/// already holding that tag, never pulls the rebuild. With the digest in the file, Dependabot proposes
/// the rebuild as a change to it, the host lacks the new digest and the next deploy pulls it. The tag
/// stays so a reader and Dependabot can tell which release it is. A plain file check, so it runs in the
/// unit pass, which ci.yml runs for a change to any of these files.
/// </summary>
public sealed class ImagePinsTest
{
    // How many numeric parts a release of each image has. Postgres numbers a release major.minor (17.11);
    // the rest major.minor.patch or more (24.8.14.39), so for them two parts (24.8) still floats.
    private static readonly Dictionary<string, int> ReleaseParts = new() { ["postgres"] = 2 };
    private const int DefaultReleaseParts = 3;

    [Fact]
    public void Every_compose_image_names_a_release_and_a_digest()
    {
        var deploy = Path.Combine(RepoFiles.FindRoot(), "deploy");
        var images = Directory.EnumerateFiles(deploy, "docker-compose*.yml")
            .SelectMany(path => File.ReadLines(path)
                .Select((line, index) => (File: Path.GetFileName(path), Number: index + 1, Text: line.Trim())))
            .Where(line => line.Text.StartsWith("image: ", StringComparison.Ordinal))
            .ToList();

        var floating = images
            .Where(line => !IsPinned(line.Text["image: ".Length..].Trim()))
            .Select(line => $"{line.File}:{line.Number} {line.Text}")
            .ToList();

        // A scan that read nothing passes too, so prove it found the stack's own images.
        Assert.True(images.Count >= 5, $"read only {images.Count} image lines");
        Assert.True(floating.Count == 0, $"pin a release tag and its digest: {string.Join(", ", floating)}");
    }

    [Fact]
    public void Each_image_the_stack_runs_has_one_release()
    {
        // The postgres and clickhouse images each appear twice (the service and its migration job),
        // and a fixture reads one of them, so two releases would leave a test running the other one.
        // Every repository the file names, so an image added later is covered without editing this.
        var repositories = File.ReadLines(Path.Combine(RepoFiles.FindRoot(), "deploy", "docker-compose.yml"))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("image: ", StringComparison.Ordinal))
            .Select(line => line["image: ".Length..].Trim())
            .Select(image => ToRepository(image))
            .Distinct()
            .ToList();

        Assert.True(repositories.Count >= 5, $"read only {repositories.Count} repositories");
        foreach (var repository in repositories)
        {
            ComposeImages.For(repository);
        }
    }

    [Fact]
    public void The_migrations_image_runs_the_clickhouse_the_stack_runs()
    {
        var dockerfile = File.ReadAllLines(Path.Combine(RepoFiles.FindRoot(), "deploy", "migrations.Dockerfile"));

        Assert.Contains($"FROM {ComposeImages.For("clickhouse/clickhouse-server")}", dockerfile);
    }

    [Theory]
    [InlineData("postgres:17-alpine" + Digest, false)]
    [InlineData("postgres:17.11-alpine" + Digest, true)]
    [InlineData("postgres:17.11-alpine", false)]
    [InlineData("postgres" + Digest, false)]
    [InlineData("postgres:17.11-alpine@sha256:0123", false)]
    [InlineData("clickhouse/clickhouse-server:24.8" + Digest, false)]
    [InlineData("clickhouse/clickhouse-server:24.8.14.39" + Digest, true)]
    [InlineData("caddy:2-alpine" + Digest, false)]
    [InlineData("axllent/mailpit:latest" + Digest, false)]
    [InlineData("redpandadata/redpanda:v24.2.7" + Digest, true)]
    [InlineData("ghcr.io/rustfs/rustfs:1.0.0" + Digest, true)]
    public void A_pin_names_a_release_and_a_digest(string image, bool pinned)
    {
        Assert.Equal(pinned, IsPinned(image));
    }

    private const string Digest = "@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    // The repository an image belongs to: everything before the tag, with the digest dropped first, since
    // the digest holds a colon of its own.
    private static string ToRepository(string image)
    {
        var tagged = image.Split('@')[0];
        var colon = tagged.LastIndexOf(':');
        return colon < 0 ? tagged : tagged[..colon];
    }

    private static bool IsPinned(string image)
    {
        var at = image.IndexOf('@');
        if (at < 0 || !Regex.IsMatch(image[(at + 1)..], "^sha256:[0-9a-f]{64}$"))
        {
            return false;
        }
        return IsRelease(image[..at]);
    }

    private static bool IsRelease(string image)
    {
        var colon = image.LastIndexOf(':');
        if (colon < 0)
        {
            return false;
        }
        var repository = image[..colon];
        var parts = ReleaseParts.GetValueOrDefault(repository, DefaultReleaseParts);
        return Regex.IsMatch(image[(colon + 1)..], $@"^v?\d+(\.\d+){{{parts - 1},}}(-[\w.]+)?$");
    }
}
