using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace JellyfinBookReader.Tests.Ci;

/// <summary>
/// Tests the release-time manifest updater.
///
/// The workflow this replaces wrote <c>manifest.json</c> with a heredoc containing a
/// single version entry, so every release destroyed the whole version history. Users
/// on an older server lost the last build compatible with it, and a rollback had no
/// entry to roll back to. The entire point of the script under test is that it
/// *appends*, so most of what follows is an assertion about what survives a run.
///
/// The script is exercised as a subprocess rather than reimplemented in C# — the
/// thing that has to be correct is the file that CI actually runs.
/// </summary>
public sealed class ManifestUpdateScriptTests : IDisposable
{
    private const string PluginGuid = "a1b2c3d4-e5f6-7890-abcd-ef1234567890";

    private static readonly string ScriptPath = Path.Combine(
        RepoRoot(), ".github", "scripts", "update_manifest.py");

    private readonly string _tempDir;
    private readonly string _manifestPath;

    public ManifestUpdateScriptTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"jf_manifest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _manifestPath = Path.Combine(_tempDir, "manifest.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    //  Appending

    [Fact]
    public void Run_KeepsEveryPreviouslyReleasedVersion()
    {
        // The regression this suite exists for.
        WriteManifest("1.2.0.0", "1.1.0.0");

        Run(version: "2.0.0.0");

        Assert.Equal(new[] { "2.0.0.0", "1.2.0.0", "1.1.0.0" }, Versions());
    }

    [Fact]
    public void Run_PutsTheNewestVersionFirst()
    {
        // Jellyfin's plugin catalogue surfaces the first compatible entry it finds,
        // so a newest-last ordering would offer users a stale build.
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0");

        Assert.Equal("2.0.0.0", Versions().First());
    }

    [Fact]
    public void Run_SortsByVersionRatherThanInsertionOrder()
    {
        // Re-publishing an older line (a 1.x security backport after 2.0 shipped)
        // must not jump the queue ahead of 2.0.
        WriteManifest("2.0.0.0");

        Run(version: "1.2.0.2");

        Assert.Equal(new[] { "2.0.0.0", "1.2.0.2" }, Versions());
    }

    [Fact]
    public void Run_IsIdempotentForAVersionAlreadyPresent()
    {
        // Re-running a release job must not leave two entries for one version;
        // Jellyfin would then offer the same build twice.
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0", checksum: "aaa");
        Run(version: "2.0.0.0", checksum: "bbb");

        Assert.Equal(new[] { "2.0.0.0", "1.2.0.0" }, Versions());
        Assert.Equal("bbb", Entry("2.0.0.0")["checksum"]!.GetValue<string>());
    }

    //  Entry contents

    [Fact]
    public void Run_RecordsTheTargetAbiItWasGiven()
    {
        // Each entry carries its own ABI: that is what lets a 10.11 server keep
        // installing 1.2.0.1 while a 12.x server gets 2.0.0.0.
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0", targetAbi: "12.0.0.0");

        Assert.Equal("12.0.0.0", Entry("2.0.0.0")["targetAbi"]!.GetValue<string>());
    }

    [Fact]
    public void Run_LeavesOlderEntriesTargetAbiUntouched()
    {
        // Rewriting the old entries' ABI to the new one is how a 10.11 user ends up
        // offered a build that cannot load.
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0", targetAbi: "12.0.0.0");

        Assert.Equal("10.11.0.0", Entry("1.2.0.0")["targetAbi"]!.GetValue<string>());
    }

    [Fact]
    public void Run_RecordsTheChecksumAndSourceUrl()
    {
        WriteManifest();

        Run(version: "2.0.0.0", checksum: "deadbeef", sourceUrl: "https://example.test/v2.zip");

        var entry = Entry("2.0.0.0");
        Assert.Equal("deadbeef", entry["checksum"]!.GetValue<string>());
        Assert.Equal("https://example.test/v2.zip", entry["sourceUrl"]!.GetValue<string>());
    }

    [Fact]
    public void Run_RecordsTheChangelogItWasGiven()
    {
        WriteManifest();

        Run(version: "2.0.0.0", changelog: "Jellyfin 12.x support");

        Assert.Equal("Jellyfin 12.x support", Entry("2.0.0.0")["changelog"]!.GetValue<string>());
    }

    [Fact]
    public void Run_StampsAUtcTimestamp()
    {
        WriteManifest();

        Run(version: "2.0.0.0");

        var timestamp = Entry("2.0.0.0")["timestamp"]!.GetValue<string>();

        Assert.EndsWith("Z", timestamp, StringComparison.Ordinal);
        Assert.Equal(
            DateTime.UtcNow,
            DateTime.Parse(timestamp, null, System.Globalization.DateTimeStyles.AdjustToUniversal),
            TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Run_EmitsOnlyTheFieldsJellyfinReads()
    {
        // An unexpected key is not fatal, but the official repo's entries carry
        // exactly these six — drift here usually means a typo in a field name that
        // *is* read, which would otherwise pass silently.
        WriteManifest();

        Run(version: "2.0.0.0");

        Assert.Equal(
            new[] { "changelog", "checksum", "sourceUrl", "targetAbi", "timestamp", "version" },
            Entry("2.0.0.0").Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal));
    }

    //  Plugin-level metadata

    [Fact]
    public void Run_PreservesThePluginsOwnMetadata()
    {
        // The heredoc version re-stated description/owner/category on every release,
        // so a wording fix in the repo was reverted by the next publish.
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0");

        var plugin = Plugin();
        Assert.Equal("Book Reader", plugin["name"]!.GetValue<string>());
        Assert.Equal("codevardhan", plugin["owner"]!.GetValue<string>());
        Assert.Equal("General", plugin["category"]!.GetValue<string>());
    }

    [Fact]
    public void Run_DoesNotAddASecondPluginEntry()
    {
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0");

        Assert.Single(Manifest().AsArray());
    }

    //  Failure modes

    [Fact]
    public void Run_FailsWhenTheGuidIsNotInTheManifest()
    {
        // Inventing a plugin entry would publish a catalogue the server treats as a
        // *different* plugin, so existing installs would never see the update.
        WriteManifest("1.2.0.0");

        var exit = TryRun(out var stderr, "--guid", "ffffffff-ffff-ffff-ffff-ffffffffffff");

        Assert.NotEqual(0, exit);
        Assert.Contains("guid", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Run_FailsWithoutOverwritingWhenTheManifestIsMalformed()
    {
        // The whole value of the script is that history survives; a parse failure
        // must leave the file for a human rather than replacing it.
        File.WriteAllText(_manifestPath, "{ this is not json");

        var exit = TryRun(out _);

        Assert.NotEqual(0, exit);
        Assert.Equal("{ this is not json", File.ReadAllText(_manifestPath));
    }

    [Fact]
    public void Run_FailsOnAVersionThatIsNotFourParts()
    {
        // Jellyfin parses these with System.Version; a malformed value makes the
        // whole catalogue unreadable, not just the one entry.
        WriteManifest();

        Assert.NotEqual(0, TryRun(out _, "--version", "2.0"));
    }

    [Fact]
    public void Run_FailsOnATargetAbiThatIsNotFourParts()
    {
        WriteManifest();

        Assert.NotEqual(0, TryRun(out _, "--target-abi", "12.0"));
    }

    //  Output shape

    [Fact]
    public void Run_WritesJsonThatRoundTripsAndEndsWithANewline()
    {
        // The file is committed, so a missing trailing newline makes every release
        // produce a spurious one-line diff.
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0");

        var text = File.ReadAllText(_manifestPath);
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        Assert.NotNull(JsonNode.Parse(text));
    }

    [Fact]
    public void Run_PreservesNonAsciiCharactersLiterally()
    {
        // The description contains an em dash. Escaping it to \u2014 on every run
        // produces diff noise and renders badly in some catalogue clients.
        WriteManifest("1.2.0.0");

        Run(version: "2.0.0.0");

        Assert.Contains("—", File.ReadAllText(_manifestPath), StringComparison.Ordinal);
    }

    //  Helpers

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "build.yaml")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    /// <summary>Writes a manifest carrying the given already-released versions.</summary>
    private void WriteManifest(params string[] versions)
    {
        var entries = string.Join(",\n", versions.Select(v => $$"""
                  {
                    "version": "{{v}}",
                    "changelog": "release {{v}}",
                    "targetAbi": "10.11.0.0",
                    "sourceUrl": "https://example.test/{{v}}.zip",
                    "checksum": "0000",
                    "timestamp": "2026-04-06T01:04:47Z"
                  }
            """));

        File.WriteAllText(_manifestPath, $$"""
            [
              {
                "guid": "{{PluginGuid}}",
                "name": "Book Reader",
                "description": "REST API for book reading apps — browse library.",
                "overview": "Book reading API for Jellyfin",
                "owner": "codevardhan",
                "category": "General",
                "imageUrl": "",
                "versions": [
            {{entries}}
                ]
              }
            ]
            """);
    }

    private void Run(
        string version = "2.0.0.0",
        string targetAbi = "12.0.0.0",
        string checksum = "0123456789abcdef",
        string sourceUrl = "https://example.test/plugin.zip",
        string changelog = "changes")
    {
        var exit = TryRun(
            out var stderr,
            "--version", version,
            "--target-abi", targetAbi,
            "--checksum", checksum,
            "--source-url", sourceUrl,
            "--changelog", changelog);

        Assert.True(exit == 0, $"update_manifest.py exited {exit}: {stderr}");
    }

    /// <summary>
    /// Invokes the script, letting later arguments override the defaults so a test
    /// can supply exactly one malformed value.
    /// </summary>
    private int TryRun(out string stderr, params string[] overrides)
    {
        var args = new List<string>
        {
            ScriptPath,
            _manifestPath,
            "--guid", PluginGuid,
            "--version", "2.0.0.0",
            "--target-abi", "12.0.0.0",
            "--checksum", "0123456789abcdef",
            "--source-url", "https://example.test/plugin.zip",
            "--changelog", "changes",
        };
        args.AddRange(overrides);

        var info = new ProcessStartInfo("python3")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info)!;
        stderr = process.StandardError.ReadToEnd() + process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode;
    }

    private JsonNode Manifest() => JsonNode.Parse(File.ReadAllText(_manifestPath))!;

    private JsonObject Plugin() => Manifest().AsArray()[0]!.AsObject();

    private IEnumerable<string> Versions() =>
        Plugin()["versions"]!.AsArray().Select(v => v!["version"]!.GetValue<string>());

    private JsonObject Entry(string version) =>
        Plugin()["versions"]!.AsArray()
            .Single(v => v!["version"]!.GetValue<string>() == version)!
            .AsObject();
}
