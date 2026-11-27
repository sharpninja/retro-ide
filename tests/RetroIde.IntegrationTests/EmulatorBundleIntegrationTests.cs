using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RetroIde.Testing;
using Xunit;

namespace RetroIde.IntegrationTests;

/// <summary>Exercises the independently published Git bucket used to verify emulator installation and version pins.</summary>
public sealed partial class EmulatorBundleIntegrationTests
{
    private const string ManifestPath = "bucket/fixture-emulator.json";
    private const string BindingPath = "adapter/Fixture.Binding.dll";

    /// <remarks>TEST-RETRO-009#ac-test-bucket-platforms; TEST-RETRO-009#ac-test-bundle-versions.</remarks>
    [Fact]
    public async Task Fixture_bucket_retains_distinct_platform_archives_at_both_published_revisions()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var git = await GitWorktreeFixture.CreateAsync("git", token).ConfigureAwait(true);

        var first = await PublishAsync(git, "1.0.0", token).ConfigureAwait(true);
        var updated = await PublishAsync(git, "1.1.0", token).ConfigureAwait(true);
        Assert.NotEqual(first.ManifestRevision, updated.ManifestRevision, StringComparer.Ordinal);

        await VerifyPublishedReleaseAsync(git, first, token).ConfigureAwait(true);
        await VerifyPublishedReleaseAsync(git, updated, token).ConfigureAwait(true);
        var tip = await git.GitAsync(git.Remote, token, "rev-parse", "refs/heads/main").ConfigureAwait(true);
        Assert.Equal(updated.ManifestRevision, tip.Trim(), StringComparer.Ordinal);
        Assert.NotEqual(first.Linux.Sha256, updated.Linux.Sha256, StringComparer.Ordinal);
        Assert.NotEqual(first.Windows.Sha256, updated.Windows.Sha256, StringComparer.Ordinal);
    }

    private static async Task<PublishedRelease> PublishAsync(GitWorktreeFixture git, string version, CancellationToken token)
    {
        var linux = MakeArtifact(version, "linux-x64", "bin/fixture-emulator");
        var windows = MakeArtifact(version, "win-x64", "bin/fixture-emulator.exe");
        var manifest = new
        {
            schemaVersion = 1,
            id = "fixture-emulator",
            version,
            name = "Fixture Emulator",
            description = "Synthetic emulator bundle used for local verification.",
            homepage = "https://emulator-fixture.invalid",
            license = "MIT",
            adapterId = "fixture-adapter",
            adapterApi = new[] { 1 },
            targets = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [linux.Runtime] = Target(linux),
                [windows.Runtime] = Target(windows),
            },
        };
        GitWorktreeFixture.Write(git.Primary, ManifestPath, JsonSerializer.Serialize(manifest));
        await git.GitAsync(git.Primary, token, "--literal-pathspecs", "add", "--", ManifestPath).ConfigureAwait(false);
        await git.GitAsync(git.Primary, token, "commit", "-m", $"Publish fixture emulator {version}").ConfigureAwait(false);
        await git.GitAsync(git.Primary, token, "push", "origin", "main").ConfigureAwait(false);
        var revision = await git.GitAsync(git.Primary, token, "rev-parse", "HEAD").ConfigureAwait(false);
        return new PublishedRelease(version, revision.Trim(), linux, windows);

        static object Target(FixtureArtifact artifact) => new
        {
            archiveUrl = artifact.ArchiveUrl,
            sha256 = artifact.Sha256,
            entryPoints = new { adapter = BindingPath, emulator = artifact.EmulatorPath },
        };
    }

    private static FixtureArtifact MakeArtifact(string version, string runtime, string emulatorPath)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, BindingPath, $"fixture binding {version} {runtime}");
            WriteEntry(zip, emulatorPath, $"fixture emulator {version} {runtime}");
        }

        var data = stream.ToArray();
        return new FixtureArtifact(runtime, $"https://emulator-fixture.invalid/{version}/{runtime}.zip", emulatorPath,
            Convert.ToHexStringLower(SHA256.HashData(data)), data);

        static void WriteEntry(ZipArchive zip, string path, string value)
        {
            var entry = zip.CreateEntry(path);
            entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var output = entry.Open();
            output.Write(Encoding.UTF8.GetBytes(value));
        }
    }

    private static async Task VerifyPublishedReleaseAsync(GitWorktreeFixture git, PublishedRelease release, CancellationToken token)
    {
        var json = await git.GitAsync(git.Remote, token, "show", $"{release.ManifestRevision}:{ManifestPath}").ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(release.Version, root.GetProperty("version").GetString());
        var targets = root.GetProperty("targets");
        Assert.Equal(2, targets.EnumerateObject().Count());
        Assert.NotEqual(release.Linux.Sha256, release.Windows.Sha256, StringComparer.Ordinal);
        foreach (var artifact in new[] { release.Linux, release.Windows })
        {
            var target = targets.GetProperty(artifact.Runtime);
            Assert.Equal(artifact.ArchiveUrl, target.GetProperty("archiveUrl").GetString());
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(artifact.Data)), target.GetProperty("sha256").GetString());
            using var archiveStream = new MemoryStream(artifact.Data, writable: false);
            using var archive = new ZipArchive(archiveStream);
            var entries = target.GetProperty("entryPoints");
            var binding = Assert.IsType<ZipArchiveEntry>(archive.GetEntry(entries.GetProperty("adapter").GetString()!));
            var emulator = Assert.IsType<ZipArchiveEntry>(archive.GetEntry(entries.GetProperty("emulator").GetString()!));
            Assert.Equal(BindingPath, binding.FullName);
            using var reader = new StreamReader(emulator.Open());
            Assert.Equal($"fixture emulator {release.Version} {artifact.Runtime}",
                await reader.ReadToEndAsync(token).ConfigureAwait(false));
        }
    }

    private sealed record FixtureArtifact(string Runtime, string ArchiveUrl, string EmulatorPath, string Sha256, byte[] Data);

    private sealed record PublishedRelease(string Version, string ManifestRevision, FixtureArtifact Linux, FixtureArtifact Windows);
}
