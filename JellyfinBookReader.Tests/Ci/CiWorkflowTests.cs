using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace JellyfinBookReader.Tests.Ci;

/// <summary>
/// Structural assertions over the CI definitions.
///
/// These are plain text checks rather than a YAML parse: adding a YAML dependency
/// to the test project only to read seven small files is not worth it, and the
/// properties that matter here ("does this delegate to the official workflow",
/// "is this action pinned") are all answerable from the text.
///
/// The gap being closed: the repository previously ran no workflow on any pull
/// request, so a 600-test suite gated nothing, and the release job rewrote
/// <c>manifest.json</c> from scratch on every publish.
/// </summary>
public class CiWorkflowTests
{
    private const string OfficialWorkflows = "jellyfin/jellyfin-meta-plugins/.github/workflows";

    private static readonly string Root = RepoRoot();

    private static readonly string WorkflowDir = Path.Combine(Root, ".github", "workflows");

    //  Delegation to the official reusable workflows

    [Theory]
    [InlineData("build.yaml")]
    [InlineData("test.yaml")]
    [InlineData("scan-codeql.yaml")]
    [InlineData("changelog.yaml")]
    public void Workflow_DelegatesToTheOfficialReusableWorkflow(string file)
    {
        // Every official plugin's workflows are thin stubs over these. Reusing them
        // means the jprm invocation and the targetAbi bump stay correct without this
        // repository tracking them by hand — which is how the ABI went stale.
        var text = Workflow(file);

        Assert.Contains($"{OfficialWorkflows}/{file}@", text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWorkflow_UsesJprmRatherThanAHandRolledZip()
    {
        // jprm is what generates meta.json from build.yaml; a hand-rolled `zip`
        // step is what let `artifacts` and `assemblies` drift apart.
        Assert.DoesNotContain("zip -r", Workflow("build.yaml"), StringComparison.Ordinal);
    }

    //  Triggers

    [Theory]
    [InlineData("build.yaml")]
    [InlineData("test.yaml")]
    public void Workflow_RunsOnPullRequests(string file)
    {
        // The headline fix: nothing ran on a PR before, so the test suite could not
        // block a regression from merging.
        Assert.Matches(new Regex(@"^\s*pull_request:", RegexOptions.Multiline), Workflow(file));
    }

    [Theory]
    [InlineData("build.yaml")]
    [InlineData("test.yaml")]
    public void Workflow_RunsOnPushToMain(string file)
    {
        Assert.Matches(new Regex(@"^\s*push:", RegexOptions.Multiline), Workflow(file));
    }

    [Fact]
    public void CodeQlWorkflow_RunsOnASchedule()
    {
        // Advisories land against dependencies long after the last commit, so a
        // push-only scan goes stale on a plugin that is not actively developed.
        Assert.Contains("schedule:", Workflow("scan-codeql.yaml"), StringComparison.Ordinal);
        Assert.Contains("cron:", Workflow("scan-codeql.yaml"), StringComparison.Ordinal);
    }

    [Fact]
    public void PublishWorkflow_TriggersOnAPublishedRelease()
    {
        // Tag-push triggers fire before release notes exist, so the changelog the
        // manifest records would be empty.
        var text = Workflow("publish.yaml");

        Assert.Contains("release:", text, StringComparison.Ordinal);
        Assert.Contains("released", text, StringComparison.Ordinal);
    }

    //  Publish behaviour

    [Fact]
    public void PublishWorkflow_AppendsToTheManifestViaTheScript()
    {
        // The script is what preserves version history; inlining the logic back into
        // the workflow would put it beyond the reach of ManifestUpdateScriptTests.
        Assert.Contains(
            "update_manifest.py", Workflow("publish.yaml"), StringComparison.Ordinal);
    }

    [Fact]
    public void NoWorkflow_RewritesTheManifestFromScratch()
    {
        // The specific regression: `cat > manifest.json << EOF` discarded every
        // previously published version on each release.
        foreach (var file in Workflows())
        {
            Assert.DoesNotMatch(
                new Regex(@">\s*manifest\.json"), File.ReadAllText(file));
        }
    }

    [Fact]
    public void PublishWorkflow_PublishesChecksumSidecars()
    {
        // The manifest records an md5; shipping the sidecars lets a user verify a
        // download without reading the catalogue.
        var text = Workflow("publish.yaml");

        Assert.Contains("md5sum", text, StringComparison.Ordinal);
        Assert.Contains("sha256sum", text, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishWorkflow_DerivesTheChecksumFromTheArtifactItUploads()
    {
        // The retired workflow re-downloaded the zip from the release URL to hash
        // it, so a CDN hiccup produced a manifest checksum for a truncated file.
        Assert.DoesNotContain("curl -sL", Workflow("publish.yaml"), StringComparison.Ordinal);
    }

    //  Supply chain

    [Fact]
    public void ThirdPartyActions_ArePinnedToACommitSha()
    {
        // A floating tag is mutable, so `@v4` silently changes what runs in CI.
        // Workflows owned by jellyfin are exempt, matching official plugin practice.
        var unpinned = UsesReferences()
            .Where(r => !r.StartsWith("jellyfin/", StringComparison.Ordinal))
            .Where(r => !r.StartsWith("./", StringComparison.Ordinal))
            .Where(r => !Regex.IsMatch(r.Split('@').Last(), "^[0-9a-f]{40}$"))
            .ToList();

        Assert.Empty(unpinned);
    }

    [Fact]
    public void PinnedActions_CarryTheTagTheyPinAsAComment()
    {
        // A bare SHA is unreviewable; the trailing `# v4.2.2` is what makes a
        // Renovate bump legible in review.
        foreach (var file in Workflows())
        {
            foreach (Match match in Regex.Matches(
                File.ReadAllText(file), @"uses:\s*(?!jellyfin/|\./)\S+@[0-9a-f]{40}(.*)$",
                RegexOptions.Multiline))
            {
                Assert.Contains("#", match.Groups[1].Value, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Workflows_GrantContentsWriteOnlyWhereTheyPublish()
    {
        // A read-only default token limits the blast radius of a compromised action
        // in the build and test jobs, which have nothing to write.
        foreach (var file in Workflows().Where(f => Path.GetFileName(f) != "publish.yaml"
            && Path.GetFileName(f) != "changelog.yaml"))
        {
            Assert.DoesNotContain("contents: write", File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    //  Toolchain agreement

    [Fact]
    public void Workflows_DoNotPinARetiredDotNetVersion()
    {
        // The release workflow asked for 9.0.x long after the project moved to
        // net10.0, so a release build would have failed at restore.
        foreach (var file in Workflows())
        {
            Assert.DoesNotContain("9.0.x", File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Workflows_RequestTheSameDotNetMajorAsGlobalJson()
    {
        var sdkMajor = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "global.json")))
            .RootElement.GetProperty("sdk").GetProperty("version").GetString()!
            .Split('.')[0];

        foreach (var file in Workflows())
        {
            foreach (Match match in Regex.Matches(
                File.ReadAllText(file), @"dotnet-version:\s*""?(\d+)\."))
            {
                Assert.Equal(sdkMajor, match.Groups[1].Value);
            }
        }
    }

    [Fact]
    public void Workflows_TargetTheSameFrameworkAsTheProject()
    {
        foreach (var file in Workflows())
        {
            foreach (Match match in Regex.Matches(
                File.ReadAllText(file), @"dotnet-target:\s*""?(net[\d.]+)"))
            {
                Assert.Equal("net10.0", match.Groups[1].Value);
            }
        }
    }

    //  Retired definitions

    [Theory]
    [InlineData("build-release.yml")]
    [InlineData("update-manifest.yml")]
    public void RetiredWorkflow_HasBeenRemoved(string file)
    {
        // Leaving these in place means two publish paths race on a tag push, and the
        // overwriting one wins.
        Assert.False(File.Exists(Path.Combine(WorkflowDir, file)));
    }

    //  Dependency automation

    [Fact]
    public void Renovate_ExtendsTheOfficialJellyfinPluginPreset()
    {
        // The preset groups the Jellyfin packages and, critically, disables the
        // datasources below.
        Assert.Contains(
            "jellyfin/.github",
            File.ReadAllText(Path.Combine(Root, ".github", "renovate.json")),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Microsoft.")]
    [InlineData("System.")]
    public void Renovate_DoesNotBumpServerProvidedPackages(string prefix)
    {
        // The plugin binds to the server's copy at load time. A bot bumping
        // Microsoft.Data.Sqlite past what the server ships produces a plugin that
        // installs and then fails to load, with no error that names the cause.
        var text = File.ReadAllText(Path.Combine(Root, ".github", "renovate.json"));

        Assert.Contains(prefix, text, StringComparison.Ordinal);
        Assert.Contains("\"enabled\": false", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Renovate_IsValidJson()
    {
        // Renovate silently ignores a config it cannot parse, so a typo disables
        // dependency updates entirely without any signal.
        Assert.NotNull(JsonDocument.Parse(
            File.ReadAllText(Path.Combine(Root, ".github", "renovate.json"))));
    }

    [Fact]
    public void ReleaseDrafter_IsConfigured()
    {
        // changelog.yaml delegates to release-drafter, which does nothing without
        // this file.
        Assert.True(File.Exists(Path.Combine(Root, ".github", "release-drafter.yml")));
    }

    //  Helpers

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.yaml")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Workflow(string file)
    {
        var path = Path.Combine(WorkflowDir, file);
        Assert.True(File.Exists(path), $"missing workflow: {file}");
        return File.ReadAllText(path);
    }

    private static IEnumerable<string> Workflows() =>
        Directory.EnumerateFiles(WorkflowDir).OrderBy(f => f, StringComparer.Ordinal);

    private static IEnumerable<string> UsesReferences() =>
        Workflows()
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"uses:\s*(\S+)"))
            .Select(m => m.Groups[1].Value);
}
